//! Mofumofu 安装器 —— 系统操作模块
//!
//! 负责实际安装动作：创建目录、复制文件、写注册表卸载项、创建快捷方式。
//! Windows 相关调用使用 windows-rs（Win32 API），无额外运行时依赖。

use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};

/// 应用元数据：按需修改成你的实际配置
pub struct AppConfig {
    pub name: &'static str,
    pub version: &'static str,
    pub publisher: &'static str,
    pub exe_name: &'static str,
}

pub const CONFIG: AppConfig = AppConfig {
    name: "Mofumofu",
    version: "2.4.0",
    publisher: "Mofumofu Project",
    exe_name: "Mofumofu.Launcher.exe",
};

/// 安装标记：启动器靠它区分「安装版」和「便携版」，决定自动更新走哪条路
pub const INSTALL_MARKER: &str = "mofumofu.install.json";

/// 安装结果
#[derive(Debug, Clone, serde::Serialize)]
pub struct InstallReport {
    pub success: bool,
    pub message: String,
}

/// 进度事件负载
#[derive(Debug, Clone, serde::Serialize)]
pub struct ProgressPayload {
    pub percent: u8,
    pub message: String,
}

/// payload 缺失时的体积估算（界面展示用）
const ESTIMATED_PAYLOAD_SIZE: u64 = 248 * 1024 * 1024;

/// 复制阶段占用的进度区间
const COPY_PERCENT_START: u8 = 20;
const COPY_PERCENT_END: u8 = 60;

/// 默认安装目录：优先使用 Program Files，权限不足时退回用户目录
pub fn default_install_path() -> String {
    if let Some(dir) = program_files_dir() {
        // 只有真的写得进去才用 Program Files，否则非管理员用户会在「创建安装目录」这一步直接失败
        if is_writable_dir(&dir) {
            return dir.join(CONFIG.name).to_string_lossy().to_string();
        }
    }
    if let Some(home) = std::env::var_os("LOCALAPPDATA") {
        return PathBuf::from(home)
            .join("Programs")
            .join(CONFIG.name)
            .to_string_lossy()
            .to_string();
    }
    "C:\\Program Files\\Mofumofu".to_string()
}

fn program_files_dir() -> Option<PathBuf> {
    std::env::var_os("ProgramFiles").map(PathBuf::from)
}

/// 探测目录是否可写：建一个临时目录再删掉，失败即视为不可写
fn is_writable_dir(dir: &Path) -> bool {
    if !dir.is_dir() {
        return false;
    }
    let probe = dir.join(format!(".mofumofu-write-probe-{}", std::process::id()));
    match std::fs::create_dir(&probe) {
        Ok(()) => {
            let _ = std::fs::remove_dir(&probe);
            true
        }
        Err(_) => false,
    }
}

/// 安装主流程（同步执行，应在后台线程中运行）
pub fn install(target_dir: &str, on_progress: &mut dyn FnMut(ProgressPayload)) -> InstallReport {
    let root = PathBuf::from(target_dir);

    on_progress(ProgressPayload { percent: 5, message: "检查安装目录…".into() });
    if let Err(e) = ensure_directory(&root) {
        return fail(format!("无法创建安装目录：{}", e));
    }

    // 找不到载荷必须报错：以前是静默跳过，结果「安装成功」但目录是空的。
    // 需要在没有负载的情况下跑通界面时，用 MOFUMOFU_INSTALLER_ALLOW_EMPTY_PAYLOAD=1 显式开启演示模式。
    let Some(payload) = payload() else {
        if allow_empty_payload() {
            on_progress(ProgressPayload {
                percent: 100,
                message: "演示模式：未找到 payload，未安装任何文件".into(),
            });
            return InstallReport {
                success: true,
                message: format!(
                    "演示模式：仅创建了目录 {}，未安装任何文件",
                    root.display()
                ),
            };
        }
        return fail(
            "未找到安装包文件（安装器未内嵌 payload），请重新下载安装器；\
             调试界面可设置环境变量 MOFUMOFU_INSTALLER_ALLOW_EMPTY_PAYLOAD=1"
                .into(),
        );
    };

    on_progress(ProgressPayload {
        percent: COPY_PERCENT_START,
        message: "复制程序文件…".into(),
    });
    let mut progress = Progress::new(payload.total_size(), &mut *on_progress);
    let copied = match &payload {
        Payload::Embedded {
            exe,
            payload_offset,
            files,
        } => extract_embedded(exe, *payload_offset, files, &root, &mut progress),
        Payload::Directory(dir) => copy_dir(dir, &root, &mut progress),
    };
    if let Err(e) = copied {
        return fail(format!("复制文件失败：{}", e));
    }

    // 复制完必须真的存在主程序，否则说明 payload 放错了内容
    let exe = root.join(CONFIG.exe_name);
    if !exe.is_file() {
        return fail(format!(
            "安装包不完整：未在安装目录中找到 {}",
            CONFIG.exe_name
        ));
    }

    // 标记写在安装目录里，启动器据此判断自己该走「下载安装器静默升级」而不是「覆盖自身 exe」
    if let Err(e) = write_install_marker(&root) {
        return fail(format!("写入安装标记失败：{}", e));
    }

    on_progress(ProgressPayload { percent: 70, message: "注册卸载信息…".into() });
    if let Err(e) = register_uninstall_entry(&root) {
        return fail(format!("写入卸载注册项失败：{}", e));
    }

    on_progress(ProgressPayload { percent: 85, message: "创建快捷方式…".into() });
    if let Err(e) = create_shortcuts(&root) {
        // 快捷方式失败通常不致命，记录但不中断
        eprintln!("[installer] 创建快捷方式失败：{}", e);
    }

    on_progress(ProgressPayload { percent: 100, message: "安装完成".into() });
    InstallReport {
        success: true,
        message: format!("已安装到 {}", root.display()),
    }
}

fn fail(message: String) -> InstallReport {
    InstallReport { success: false, message }
}

fn ensure_directory(path: &Path) -> std::io::Result<()> {
    std::fs::create_dir_all(path)
}

/// 演示模式开关：允许在没有 payload 的情况下「安装成功」（只建目录），
/// 用于调试界面流程。必须显式设置环境变量，避免正式安装包静默装出空目录。
fn allow_empty_payload() -> bool {
    matches!(
        std::env::var("MOFUMOFU_INSTALLER_ALLOW_EMPTY_PAYLOAD").as_deref(),
        Ok("1") | Ok("true") | Ok("TRUE") | Ok("yes")
    )
}

/// 待安装的程序文件。
///
/// 正式分发包是单文件：payload 由 `scripts/pack_payload.py` 追加在安装器 exe 尾部，
/// 运行时从自身 exe 里读出来。开发构建没有尾部，退化成 exe 同级的 payload 目录。
pub enum Payload {
    Embedded {
        exe: PathBuf,
        /// payload 数据块在 exe 中的起始偏移
        payload_offset: u64,
        files: Vec<PayloadFile>,
    },
    Directory(PathBuf),
}

/// 内嵌载荷里的单个文件
pub struct PayloadFile {
    /// 已校验过的相对路径（不含 `..`、绝对路径与盘符）
    path: PathBuf,
    /// 相对 payload 数据块起点的偏移
    offset: u64,
    size: u64,
}

#[derive(serde::Deserialize)]
struct RawPayloadFile {
    path: String,
    offset: u64,
    size: u64,
}

#[derive(serde::Deserialize)]
struct RawPayloadIndex {
    files: Vec<RawPayloadFile>,
}

/// 尾部固定 40 字节：magic + payload_offset + payload_len + index_offset + index_len
const TRAILER_MAGIC: &[u8; 8] = b"MOFUPKG1";
const TRAILER_SIZE: u64 = 8 + 8 * 4;

pub fn payload() -> Option<Payload> {
    if let Some(embedded) = embedded_payload() {
        return Some(embedded);
    }
    payload_dir().map(Payload::Directory)
}

impl Payload {
    /// 安装所需空间
    fn total_size(&self) -> u64 {
        match self {
            Payload::Embedded { files, .. } => files.iter().map(|f| f.size).sum(),
            Payload::Directory(dir) => dir_size(dir),
        }
    }
}

/// 读取自身 exe 尾部的内嵌载荷；没有尾部（开发构建）或尾部损坏时返回 None
fn embedded_payload() -> Option<Payload> {
    let exe = std::env::current_exe().ok()?;
    let mut file = std::fs::File::open(&exe).ok()?;
    let len = file.metadata().ok()?.len();
    if len < TRAILER_SIZE {
        return None;
    }

    file.seek(SeekFrom::Start(len - TRAILER_SIZE)).ok()?;
    let mut trailer = [0u8; TRAILER_SIZE as usize];
    file.read_exact(&mut trailer).ok()?;
    if &trailer[..8] != TRAILER_MAGIC {
        return None;
    }
    let payload_offset = u64::from_le_bytes(trailer[8..16].try_into().ok()?);
    let payload_len = u64::from_le_bytes(trailer[16..24].try_into().ok()?);
    let index_offset = u64::from_le_bytes(trailer[24..32].try_into().ok()?);
    let index_len = u64::from_le_bytes(trailer[32..40].try_into().ok()?);

    // 各段必须首尾相接且都在尾部之前，否则这个包是坏的
    if index_len == 0
        || payload_offset > index_offset
        || payload_offset.checked_add(payload_len)? > index_offset
        || index_offset.checked_add(index_len)? > len - TRAILER_SIZE
    {
        return None;
    }

    file.seek(SeekFrom::Start(index_offset)).ok()?;
    let mut index_bytes = vec![0u8; index_len as usize];
    file.read_exact(&mut index_bytes).ok()?;
    let index: RawPayloadIndex = serde_json::from_slice(&index_bytes).ok()?;

    let mut files = Vec::with_capacity(index.files.len());
    for raw in index.files {
        let path = safe_relative_path(&raw.path)?;
        if raw.offset.checked_add(raw.size)? > payload_len {
            return None;
        }
        files.push(PayloadFile {
            path,
            offset: raw.offset,
            size: raw.size,
        });
    }
    if files.is_empty() {
        return None;
    }

    Some(Payload::Embedded {
        exe,
        payload_offset,
        files,
    })
}

/// 索引路径由打包脚本生成，这里仍然拒绝 `..`、绝对路径与盘符，
/// 避免坏包把文件写到安装目录之外。
fn safe_relative_path(path: &str) -> Option<PathBuf> {
    if path.is_empty() {
        return None;
    }
    let mut out = PathBuf::new();
    for segment in path.split('/') {
        if segment.is_empty() || segment == "." || segment == ".." {
            return None;
        }
        if segment.contains('\\') || segment.contains(':') {
            return None;
        }
        out.push(segment);
    }
    Some(out)
}

/// 开发用的 payload 目录位置。
///
/// 正式单文件包里 payload 已经内嵌，只有本地 `cargo run` / `tauri dev` 调试才会走到这里。
/// 不能依赖当前工作目录：安装器一般是从「下载」等任意目录双击启动的，
/// 相对路径 `payload` 会指向启动目录而不是安装器所在目录。
fn payload_dir() -> Option<PathBuf> {
    let mut candidates = Vec::new();
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            candidates.push(dir.join("payload"));
            candidates.push(dir.join("resources").join("payload"));
        }
    }
    candidates.push(PathBuf::from("payload"));
    candidates.into_iter().find(|p| p.is_dir())
}

/// 安装所需空间：优先按 payload 实际体积，payload 不存在时用估算值。
pub fn required_size() -> u64 {
    match payload() {
        Some(payload) => {
            let size = payload.total_size();
            if size == 0 {
                ESTIMATED_PAYLOAD_SIZE
            } else {
                size
            }
        }
        None => ESTIMATED_PAYLOAD_SIZE,
    }
}

/// 写入安装标记，内容只有版本号，启动器只关心它在不在
fn write_install_marker(root: &Path) -> std::io::Result<()> {
    std::fs::write(
        root.join(INSTALL_MARKER),
        format!("{{\"version\":\"{}\"}}\n", CONFIG.version),
    )
}

fn dir_size(dir: &Path) -> u64 {
    let mut total = 0;
    let Ok(entries) = std::fs::read_dir(dir) else {
        return 0;
    };
    for entry in entries.flatten() {
        // 用 metadata（跟随符号链接），避免把目录链接当成文件漏算体积
        let Ok(meta) = std::fs::metadata(entry.path()) else {
            continue;
        };
        if meta.is_dir() {
            total += dir_size(&entry.path());
        } else {
            total += meta.len();
        }
    }
    total
}

/// 目标目录所在卷的可用 / 总空间（字节）。目录不存在时向上找最近的已存在父目录。
pub fn disk_space(target: &str) -> (u64, u64) {
    let mut current = PathBuf::from(target);
    loop {
        if let Some(space) = query_disk_space(&current) {
            return space;
        }
        if !current.pop() {
            return (0, 0);
        }
    }
}

#[cfg(windows)]
fn query_disk_space(dir: &Path) -> Option<(u64, u64)> {
    use windows::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;

    let wide = to_wide(&dir.to_string_lossy());
    let mut free_to_caller: u64 = 0;
    let mut total: u64 = 0;
    let mut total_free: u64 = 0;
    let ok = unsafe {
        GetDiskFreeSpaceExW(
            windows::core::PCWSTR(wide.as_ptr()),
            Some(&mut free_to_caller),
            Some(&mut total),
            Some(&mut total_free),
        )
    };
    if ok.is_ok() {
        Some((free_to_caller, total))
    } else {
        None
    }
}

#[cfg(not(windows))]
fn query_disk_space(_dir: &Path) -> Option<(u64, u64)> {
    None
}

/// 复制/解包进度：按已处理字节数换算成百分比
struct Progress<'a> {
    total: u64,
    copied: u64,
    last_percent: u8,
    on_progress: &'a mut dyn FnMut(ProgressPayload),
}

impl<'a> Progress<'a> {
    fn new(total: u64, on_progress: &'a mut dyn FnMut(ProgressPayload)) -> Self {
        Self {
            total,
            copied: 0,
            last_percent: COPY_PERCENT_START,
            on_progress,
        }
    }

    /// 累加已处理字节数，百分比每前进 1% 才发一次事件，避免事件风暴
    fn advance(&mut self, bytes: u64) {
        self.copied = self.copied.saturating_add(bytes);
        let span = (COPY_PERCENT_END - COPY_PERCENT_START) as u64;
        let percent = if self.total == 0 {
            COPY_PERCENT_END
        } else {
            COPY_PERCENT_START + ((self.copied.min(self.total) * span) / self.total) as u8
        };
        if percent > self.last_percent {
            self.last_percent = percent;
            (self.on_progress)(ProgressPayload {
                percent,
                message: "复制程序文件…".into(),
            });
        }
    }
}

/// 目标文件被占用时给出可操作的提示
fn copy_error(path: &Path, e: std::io::Error) -> std::io::Error {
    let hint = if e.kind() == std::io::ErrorKind::PermissionDenied {
        "（目标文件可能正在运行，请先关闭 Mofumofu 后重试）"
    } else {
        ""
    };
    std::io::Error::new(e.kind(), format!("{}{}{}", path.display(), e, hint))
}

/// 复制 payload 目录中的文件到安装目录（开发构建用）
fn copy_dir(src: &Path, dst: &Path, progress: &mut Progress) -> std::io::Result<()> {
    std::fs::create_dir_all(dst)?;
    for entry in std::fs::read_dir(src)? {
        let entry = entry?;
        let from = entry.path();
        let to = dst.join(entry.file_name());
        // metadata 跟随符号链接，目录链接按目录递归而不是当成文件复制
        let meta = std::fs::metadata(&from)?;
        if meta.is_dir() {
            copy_dir(&from, &to, progress)?;
        } else {
            clear_readonly(&to);
            std::fs::copy(&from, &to).map_err(|e| copy_error(&from, e))?;
            progress.advance(meta.len());
        }
    }
    Ok(())
}

/// 从安装器自身 exe 里把内嵌载荷写到安装目录
fn extract_embedded(
    exe: &Path,
    payload_offset: u64,
    files: &[PayloadFile],
    root: &Path,
    progress: &mut Progress,
) -> std::io::Result<()> {
    let mut source = std::fs::File::open(exe)?;
    for file in files {
        let to = root.join(&file.path);
        if let Some(parent) = to.parent() {
            std::fs::create_dir_all(parent)?;
        }
        clear_readonly(&to);
        source.seek(SeekFrom::Start(payload_offset + file.offset))?;
        let mut target = std::fs::File::create(&to).map_err(|e| copy_error(&to, e))?;
        let written = std::io::copy(&mut (&mut source).take(file.size), &mut target)?;
        if written != file.size {
            return Err(std::io::Error::new(
                std::io::ErrorKind::InvalidData,
                format!(
                    "{} 数据不完整（应为 {} 字节，实际 {} 字节）",
                    file.path.display(),
                    file.size,
                    written
                ),
            ));
        }
        progress.advance(file.size);
    }
    Ok(())
}

/// 覆盖安装时目标文件可能带只读属性，std::fs::copy 会直接失败，先清掉
fn clear_readonly(path: &Path) {
    let Ok(meta) = std::fs::metadata(path) else {
        return;
    };
    if meta.permissions().readonly() {
        let mut perms = meta.permissions();
        perms.set_readonly(false);
        let _ = std::fs::set_permissions(path, perms);
    }
}

/// 启动安装目录中的主程序
pub fn launch_app(root: &Path) -> Result<(), String> {
    let exe = root.join(CONFIG.exe_name);
    if !exe.exists() {
        return Err(format!("找不到主程序：{}", exe.display()));
    }
    std::process::Command::new(&exe)
        .spawn()
        .map(|_| ())
        .map_err(|e| format!("启动失败：{}", e))
}

/// 等待指定进程退出。
///
/// 静默升级时启动器把自身 pid 传过来：必须等它退出才能覆盖正在运行的 exe。
/// 进程已经结束或无权打开时直接继续，不能因此卡住升级。
pub fn wait_for_process(pid: u32) {
    #[cfg(windows)]
    {
        use windows::Win32::Foundation::CloseHandle;
        use windows::Win32::System::Threading::{
            OpenProcess, WaitForSingleObject, PROCESS_SYNCHRONIZE,
        };

        unsafe {
            if let Ok(handle) = OpenProcess(PROCESS_SYNCHRONIZE, false, pid) {
                WaitForSingleObject(handle, 60_000);
                let _ = CloseHandle(handle);
            }
        }
    }
    #[cfg(not(windows))]
    {
        let _ = pid;
    }
}

/// 目标目录（尚不存在时取最近的已存在父目录）当前用户是否写不进去
pub fn needs_elevation(target: &Path) -> bool {
    let mut current = target.to_path_buf();
    loop {
        if current.is_dir() {
            return !is_writable_dir(&current);
        }
        if !current.pop() {
            return false;
        }
    }
}

/// 以管理员身份重新拉起自身（UAC 弹窗由系统出），用于装进 Program Files 这类目录
pub fn relaunch_elevated(arguments: &str) -> Result<(), String> {
    #[cfg(windows)]
    {
        use windows::Win32::UI::Shell::ShellExecuteW;
        use windows::Win32::UI::WindowsAndMessaging::SW_HIDE;

        let exe = std::env::current_exe().map_err(|e| format!("无法定位安装器：{}", e))?;
        let exe_w = to_wide(&exe.to_string_lossy());
        let verb_w = to_wide("runas");
        let args_w = to_wide(arguments);
        let result = unsafe {
            ShellExecuteW(
                None,
                windows::core::PCWSTR(verb_w.as_ptr()),
                windows::core::PCWSTR(exe_w.as_ptr()),
                windows::core::PCWSTR(args_w.as_ptr()),
                windows::core::PCWSTR::null(),
                SW_HIDE,
            )
        };
        // ShellExecuteW 的返回值大于 32 才表示真的启动成功
        if result.0 as isize > 32 {
            Ok(())
        } else {
            Err(format!("提权启动失败（错误码 {}）", result.0 as isize))
        }
    }
    #[cfg(not(windows))]
    {
        let _ = arguments;
        Err("当前平台不支持提权安装".into())
    }
}

#[cfg(windows)]
fn register_uninstall_entry(root: &Path) -> Result<(), Box<dyn std::error::Error>> {
    use windows::Win32::System::Registry::{
        RegCloseKey, RegCreateKeyW, HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE,
    };

    let subkey = format!(
        "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{}",
        CONFIG.name
    );
    let wide = to_wide(&subkey);
    let mut hkey = HKEY::default();
    // 装进 Program Files 说明进程有管理员权限，此时必须写 HKLM，否则「应用和功能」里看不到
    let hive = if is_under_program_files(root) {
        HKEY_LOCAL_MACHINE
    } else {
        HKEY_CURRENT_USER
    };

    unsafe {
        RegCreateKeyW(hive, windows::core::PCWSTR(wide.as_ptr()), &mut hkey).ok()?;

        set_reg_sz(hkey, "DisplayName", CONFIG.name)?;
        set_reg_sz(hkey, "DisplayVersion", CONFIG.version)?;
        set_reg_sz(hkey, "Publisher", CONFIG.publisher)?;
        set_reg_sz(hkey, "InstallLocation", &root.to_string_lossy())?;
        set_reg_sz(
            hkey,
            "DisplayIcon",
            &root.join(CONFIG.exe_name).to_string_lossy(),
        )?;

        // 只有真的带了卸载器才写卸载命令，否则「应用和功能」里会出现一个卸不掉的条目
        let uninstaller = root.join("uninstall.exe");
        if uninstaller.is_file() {
            set_reg_sz(hkey, "UninstallString", &uninstaller.to_string_lossy())?;
        } else {
            eprintln!("[installer] 未找到 uninstall.exe，已跳过 UninstallString");
        }

        RegCloseKey(hkey).ok()?;
    }
    Ok(())
}

#[cfg(windows)]
fn is_under_program_files(path: &Path) -> bool {
    match program_files_dir() {
        Some(pf) => path.starts_with(&pf),
        None => false,
    }
}

#[cfg(windows)]
fn set_reg_sz(
    hkey: windows::Win32::System::Registry::HKEY,
    name: &str,
    value: &str,
) -> windows::core::Result<()> {
    use windows::Win32::System::Registry::{RegSetValueExW, REG_SZ};

    let name_w = to_wide(name);
    let value_bytes = to_wide(value);
    // REG_SZ 数据以 UTF-16 字节序列写入，末尾含 NUL
    let bytes: &[u8] = unsafe {
        std::slice::from_raw_parts(
            value_bytes.as_ptr() as *const u8,
            value_bytes.len() * std::mem::size_of::<u16>(),
        )
    };
    unsafe {
        RegSetValueExW(
            hkey,
            windows::core::PCWSTR(name_w.as_ptr()),
            None,
            REG_SZ,
            Some(bytes),
        )
        .ok()
    }
    .map_err(Into::into)
}

#[cfg(not(windows))]
fn register_uninstall_entry(_root: &Path) -> Result<(), Box<dyn std::error::Error>> {
    Ok(())
}

#[cfg(windows)]
fn create_shortcuts(root: &Path) -> Result<(), Box<dyn std::error::Error>> {
    use windows::core::Interface;
    use windows::Win32::System::Com::{
        CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_ALL, COINIT_APARTMENTTHREADED,
        IPersistFile,
    };
    use windows::Win32::UI::Shell::{FOLDERID_Desktop, FOLDERID_StartMenu, IShellLinkW, ShellLink};

    let exe = root.join(CONFIG.exe_name);
    if !exe.exists() {
        return Ok(());
    }

    let targets = [
        known_folder_path(&FOLDERID_Desktop)?.join(format!("{}.lnk", CONFIG.name)),
        known_folder_path(&FOLDERID_StartMenu)?.join(format!("{}.lnk", CONFIG.name)),
    ];

    unsafe {
        // CoInitializeEx 成功（S_OK / S_FALSE）才需要配对 CoUninitialize；
        // 失败（如 RPC_E_CHANGED_MODE）时不能调 CoUninitialize，否则会破坏线程已有的 COM 状态
        let initialized = CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_ok();
        let result = (|| -> windows::core::Result<()> {
            let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_ALL)?;
            let exe_w = to_wide(&exe.to_string_lossy());
            link.SetPath(windows::core::PCWSTR(exe_w.as_ptr()))?;
            // 工作目录指向安装目录，避免主程序按 CWD 找资源时落到快捷方式所在目录
            let dir_w = to_wide(&root.to_string_lossy());
            link.SetWorkingDirectory(windows::core::PCWSTR(dir_w.as_ptr()))?;
            let desc_w = to_wide(CONFIG.name);
            link.SetDescription(windows::core::PCWSTR(desc_w.as_ptr()))?;
            let persist: IPersistFile = link.cast()?;
            for target in &targets {
                let path_w = to_wide(&target.to_string_lossy());
                persist.Save(windows::core::PCWSTR(path_w.as_ptr()), true)?;
            }
            Ok(())
        })();
        if initialized {
            CoUninitialize();
        }
        result?;
    }
    Ok(())
}

#[cfg(windows)]
fn known_folder_path(folder_id: &windows::core::GUID) -> Result<PathBuf, Box<dyn std::error::Error>> {
    use windows::Win32::System::Com::CoTaskMemFree;
    use windows::Win32::UI::Shell::{KNOWN_FOLDER_FLAG, SHGetKnownFolderPath};

    let path = unsafe { SHGetKnownFolderPath(folder_id, KNOWN_FOLDER_FLAG(0), None)? };
    let text = unsafe { path.to_string() };
    // SHGetKnownFolderPath 返回的缓冲区由调用方用 CoTaskMemFree 释放，否则每次调用都泄漏
    unsafe { CoTaskMemFree(Some(path.as_ptr() as *const core::ffi::c_void)) };
    Ok(PathBuf::from(text?))
}

#[cfg(not(windows))]
fn create_shortcuts(_root: &Path) -> Result<(), Box<dyn std::error::Error>> {
    Ok(())
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}
