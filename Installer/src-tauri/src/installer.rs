//! Mofumofu 安装器 —— 系统操作模块
//!
//! 负责实际安装动作：创建目录、复制文件、写注册表卸载项、创建快捷方式。
//! Windows 相关调用使用 windows-rs（Win32 API），无额外运行时依赖。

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

    // 找不到 payload 必须报错：以前是静默跳过，结果「安装成功」但目录是空的。
    // 需要在没有负载的情况下跑通界面时，用 MOFUMOFU_INSTALLER_ALLOW_EMPTY_PAYLOAD=1 显式开启演示模式。
    let payload = match payload_dir() {
        Some(payload) => payload,
        None if allow_empty_payload() => {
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
        None => {
            return fail(
                "未找到安装包文件（payload 目录缺失），请重新下载安装器；\
                 调试界面可设置环境变量 MOFUMOFU_INSTALLER_ALLOW_EMPTY_PAYLOAD=1"
                    .into(),
            )
        }
    };

    on_progress(ProgressPayload {
        percent: COPY_PERCENT_START,
        message: "复制程序文件…".into(),
    });
    if let Err(e) = copy_payload(&payload, &root, &mut *on_progress) {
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

/// payload 目录位置。
///
/// 不能依赖当前工作目录：安装器一般是从「下载」等任意目录双击启动的，
/// 相对路径 `payload` 会指向启动目录而不是安装器所在目录。
/// 因此优先取 exe 同级目录（Tauri 的 bundle.resources 也是拷到这里的），
/// 其次是资源目录，最后才回退到 CWD（方便命令行调试）。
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
    match payload_dir() {
        Some(payload) => {
            let size = dir_size(&payload);
            if size == 0 {
                ESTIMATED_PAYLOAD_SIZE
            } else {
                size
            }
        }
        None => ESTIMATED_PAYLOAD_SIZE,
    }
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

/// 复制 payload 目录中的文件到安装目录，并按已复制字节数回报进度。
fn copy_payload(
    payload: &Path,
    root: &Path,
    on_progress: &mut dyn FnMut(ProgressPayload),
) -> std::io::Result<()> {
    let total = dir_size(payload);
    let mut copier = Copier {
        total,
        copied: 0,
        last_percent: COPY_PERCENT_START,
        on_progress,
    };
    copier.copy_dir(payload, root)
}

/// 带进度统计的递归复制器
struct Copier<'a> {
    total: u64,
    copied: u64,
    last_percent: u8,
    on_progress: &'a mut dyn FnMut(ProgressPayload),
}

impl Copier<'_> {
    /// 累加已复制字节数，百分比每前进 1% 才发一次事件，避免事件风暴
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

    fn copy_dir(&mut self, src: &Path, dst: &Path) -> std::io::Result<()> {
        std::fs::create_dir_all(dst)?;
        for entry in std::fs::read_dir(src)? {
            let entry = entry?;
            let from = entry.path();
            let to = dst.join(entry.file_name());
            // metadata 跟随符号链接，目录链接按目录递归而不是当成文件复制
            let meta = std::fs::metadata(&from)?;
            if meta.is_dir() {
                self.copy_dir(&from, &to)?;
            } else {
                clear_readonly(&to);
                std::fs::copy(&from, &to).map_err(|e| {
                    let hint = if e.kind() == std::io::ErrorKind::PermissionDenied {
                        "（目标文件可能正在运行，请先关闭 Mofumofu 后重试）"
                    } else {
                        ""
                    };
                    std::io::Error::new(e.kind(), format!("{}{}{}", from.display(), e, hint))
                })?;
                self.advance(meta.len());
            }
        }
        Ok(())
    }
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
