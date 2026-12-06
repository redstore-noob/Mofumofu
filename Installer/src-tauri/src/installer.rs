//! Mofumofu 安装器 —— 系统操作模块
//!
//! 负责实际安装动作：创建目录、复制文件、写注册表卸载项、创建快捷方式。
//! Windows 相关调用使用 windows-rs（Win32 API），无额外运行时依赖。

use std::io::{Read, Seek, SeekFrom, Write};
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

/// 卸载程序文件名：安装时由安装器自己（去掉 payload 的前半段）写进安装目录
pub const UNINSTALLER_NAME: &str = "uninstall.exe";

/// 安装选项
#[derive(Debug, Clone, Copy)]
pub struct InstallOptions {
    /// 是否创建桌面 / 开始菜单快捷方式
    pub shortcuts: bool,
}

impl Default for InstallOptions {
    fn default() -> Self {
        Self { shortcuts: true }
    }
}

/// 安装清单：写在安装标记里，启动器只看文件在不在，卸载器靠它知道该删哪些文件
#[derive(Debug, Clone, serde::Serialize, serde::Deserialize)]
pub struct InstallManifest {
    pub version: String,
    /// 已安装文件的相对路径（`/` 分隔）
    #[serde(default)]
    pub files: Vec<String>,
}

/// 安装结果
#[derive(Debug, Clone, serde::Serialize)]
pub struct InstallReport {
    pub success: bool,
    pub message: String,
    /// 安装成功但有非致命问题（卸载注册项被拦、快捷方式建不出来等），界面需要让用户看见
    pub warning: Option<String>,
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
pub fn install(
    target_dir: &str,
    options: InstallOptions,
    on_progress: &mut dyn FnMut(ProgressPayload),
) -> InstallReport {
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
                warning: None,
            };
        }
        return fail(
            "未找到安装包文件（安装器未内嵌 payload），请重新下载安装器；\
             调试界面可设置环境变量 MOFUMOFU_INSTALLER_ALLOW_EMPTY_PAYLOAD=1"
                .into(),
        );
    };

    // 空间不够就先别写半个目录再失败：直接拦住，给出可读的数字
    let required = payload.total_size();
    let (free, _) = disk_space(&root);
    if required > 0 && free > 0 && required > free {
        return fail(format!(
            "磁盘空间不足：需要 {}，可用 {}",
            human_size(required),
            human_size(free)
        ));
    }

    // 升级前先读旧清单，装完用它清掉「上一版有、这一版没有」的文件
    let old_files = read_manifest(&root).map(|m| m.files).unwrap_or_default();

    on_progress(ProgressPayload {
        percent: COPY_PERCENT_START,
        message: "复制程序文件…".into(),
    });
    let mut progress = Progress::new(required, &mut *on_progress);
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

    on_progress(ProgressPayload { percent: 62, message: "写入卸载程序…".into() });
    if let Err(e) = write_uninstaller(&root, &payload) {
        return fail(format!("写入卸载程序失败：{}", e));
    }

    let mut files = payload.relative_files();
    files.push(UNINSTALLER_NAME.to_string());

    on_progress(ProgressPayload { percent: 66, message: "清理旧版本文件…".into() });
    let removed = remove_stale_files(&root, &old_files, &files);
    if removed > 0 {
        eprintln!("[installer] 已清理 {} 个旧版本文件", removed);
    }

    // 标记写在安装目录里，启动器据此判断自己该走「下载安装器静默升级」而不是「覆盖自身 exe」
    if let Err(e) = write_manifest(&root, &files) {
        return fail(format!("写入安装标记失败：{}", e));
    }

    let mut warnings: Vec<String> = Vec::new();

    on_progress(ProgressPayload { percent: 70, message: "注册卸载信息…".into() });
    if let Err(e) = register_uninstall_entry(&root, is_elevated()) {
        // 写卸载注册项失败（安全软件拦截、注册表被锁）不能让整个安装失败：
        // 程序文件已经装好，用户仍可以从安装目录里的 uninstall.exe 卸载。
        let text = format!(
            "未能写入卸载注册项（{}）：「应用和功能」里可能看不到 Mofumofu，可运行安装目录中的 {} 卸载",
            e, UNINSTALLER_NAME
        );
        eprintln!("[installer] {}", text);
        warnings.push(text);
    }

    if options.shortcuts {
        on_progress(ProgressPayload { percent: 85, message: "创建快捷方式…".into() });
        if let Err(e) = create_shortcuts(&root, is_elevated()) {
            let text = format!("未能创建快捷方式（{}）", e);
            eprintln!("[installer] {}", text);
            warnings.push(text);
        }
    }

    on_progress(ProgressPayload { percent: 100, message: "安装完成".into() });
    InstallReport {
        success: true,
        message: format!("已安装到 {}", root.display()),
        warning: if warnings.is_empty() {
            None
        } else {
            Some(warnings.join("；"))
        },
    }
}

fn fail(message: String) -> InstallReport {
    InstallReport {
        success: false,
        message,
        warning: None,
    }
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

    /// payload 里的相对路径清单（`/` 分隔），写进安装清单
    fn relative_files(&self) -> Vec<String> {
        match self {
            Payload::Embedded { files, .. } => files
                .iter()
                .map(|f| join_relative(&f.path))
                .collect(),
            Payload::Directory(dir) => {
                let mut out = Vec::new();
                collect_relative_files(dir, dir, &mut out);
                out
            }
        }
    }

    /// 安装器本体（不含 payload）在自身 exe 里的长度：卸载程序只需要这一段
    fn prefix_len(&self) -> Option<u64> {
        match self {
            Payload::Embedded { payload_offset, .. } => Some(*payload_offset),
            Payload::Directory(_) => None,
        }
    }
}

fn join_relative(path: &Path) -> String {
    path.iter()
        .map(|segment| segment.to_string_lossy().to_string())
        .collect::<Vec<_>>()
        .join("/")
}

fn collect_relative_files(root: &Path, dir: &Path, out: &mut Vec<String>) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let Ok(meta) = std::fs::metadata(&path) else {
            continue;
        };
        if meta.is_dir() {
            collect_relative_files(root, &path, out);
        } else if let Ok(relative) = path.strip_prefix(root) {
            out.push(join_relative(relative));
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

fn manifest_path(root: &Path) -> PathBuf {
    root.join(INSTALL_MARKER)
}

/// 读安装清单；旧版本写的标记只有版本号，files 为空（不会触发任何清理）
fn read_manifest(root: &Path) -> Option<InstallManifest> {
    let text = std::fs::read_to_string(manifest_path(root)).ok()?;
    serde_json::from_str(&text).ok()
}

/// 写入安装清单：版本号给启动器看，文件列表给卸载器看
fn write_manifest(root: &Path, files: &[String]) -> std::io::Result<()> {
    let manifest = InstallManifest {
        version: CONFIG.version.to_string(),
        files: files.to_vec(),
    };
    let mut text = serde_json::to_string_pretty(&manifest).map_err(std::io::Error::other)?;
    text.push('\n');
    std::fs::write(manifest_path(root), text)
}

/// 把安装器自身（不含 payload 的前半段）写成卸载程序。
///
/// 单文件安装器动辄几百 MB，整份复制进安装目录既慢又占空间；
/// 卸载只需要「删文件 + 删注册项 + 删快捷方式」，不需要 payload，
/// 所以只截取 exe 本体那一段。
fn write_uninstaller(root: &Path, payload: &Payload) -> std::io::Result<()> {
    let exe = std::env::current_exe()?;
    let target = root.join(UNINSTALLER_NAME);
    clear_readonly(&target);

    let mut source = std::fs::File::open(&exe)?;
    let mut out = std::fs::File::create(&target).map_err(|e| copy_error(&target, e))?;
    match payload.prefix_len() {
        Some(len) => {
            std::io::copy(&mut (&mut source).take(len), &mut out)?;
        }
        // 开发构建没有尾部 payload，整个 exe 复制过去即可
        None => {
            std::io::copy(&mut source, &mut out)?;
        }
    }
    out.flush()?;
    Ok(())
}

/// 删掉旧清单里有、新清单里没有的文件，返回删除数量。
/// 覆盖安装不清旧文件的话，上一版被移除的 dll 会一直留在安装目录里。
fn remove_stale_files(root: &Path, old: &[String], new: &[String]) -> usize {
    if old.is_empty() {
        return 0;
    }
    let keep: std::collections::HashSet<&str> = new.iter().map(|s| s.as_str()).collect();
    let mut removed = 0;
    for rel in old {
        if keep.contains(rel.as_str()) || rel == UNINSTALLER_NAME || rel == INSTALL_MARKER {
            continue;
        }
        let Some(path) = safe_relative_path(rel) else {
            continue;
        };
        let target = root.join(path);
        if !target.is_file() {
            continue;
        }
        clear_readonly(&target);
        if std::fs::remove_file(&target).is_ok() {
            removed += 1;
        }
    }
    if removed > 0 {
        prune_empty_dirs(root);
    }
    removed
}

/// 自底向上删掉空目录（根目录保留）
fn prune_empty_dirs(root: &Path) {
    fn walk(dir: &Path, root: &Path) {
        let Ok(entries) = std::fs::read_dir(dir) else {
            return;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                walk(&path, root);
            }
        }
        if dir == root {
            return;
        }
        let empty = std::fs::read_dir(dir)
            .map(|mut it| it.next().is_none())
            .unwrap_or(false);
        if empty {
            let _ = std::fs::remove_dir(dir);
        }
    }
    walk(root, root);
}

/// 卸载：按清单删文件、删快捷方式与卸载注册项，最后自删除。
///
/// 有文件删不掉（多半是启动器还开着）时整体失败并保留清单与卸载程序，
/// 用户关掉程序后可以再点一次卸载。
pub fn uninstall(root: &Path, on_progress: &mut dyn FnMut(ProgressPayload)) -> InstallReport {
    on_progress(ProgressPayload { percent: 5, message: "读取安装记录…".into() });
    let Some(manifest) = read_manifest(root) else {
        return fail(format!(
            "未在 {} 找到安装记录（{}），无法自动卸载",
            root.display(),
            INSTALL_MARKER
        ));
    };

    on_progress(ProgressPayload { percent: 20, message: "删除快捷方式…".into() });
    remove_shortcuts();

    on_progress(ProgressPayload { percent: 35, message: "移除卸载信息…".into() });
    remove_uninstall_entry();

    on_progress(ProgressPayload { percent: 50, message: "删除程序文件…".into() });
    let mut locked = Vec::new();
    for rel in &manifest.files {
        // 卸载程序自己正在运行，交给最后的自删除脚本处理
        if rel == UNINSTALLER_NAME {
            continue;
        }
        let Some(path) = safe_relative_path(rel) else {
            continue;
        };
        let target = root.join(path);
        if !target.exists() {
            continue;
        }
        clear_readonly(&target);
        if let Err(e) = std::fs::remove_file(&target) {
            locked.push(format!("{}（{}）", rel, e));
        }
    }

    if !locked.is_empty() {
        return fail(format!(
            "有 {} 个文件无法删除，请先关闭 Mofumofu 后重试：{}",
            locked.len(),
            locked.join("；")
        ));
    }

    let _ = std::fs::remove_file(manifest_path(root));
    prune_empty_dirs(root);

    on_progress(ProgressPayload { percent: 90, message: "正在完成卸载…".into() });
    schedule_self_delete(root);

    on_progress(ProgressPayload { percent: 100, message: "卸载完成".into() });
    InstallReport {
        success: true,
        message: format!("已从 {} 卸载 Mofumofu", root.display()),
        warning: None,
    }
}

/// 卸载程序删不掉自己：交给一个 `cmd /c` 单行命令，等进程退出后删 uninstall.exe，再删空安装目录。
///
/// 不落地任何脚本文件：安装器在部分机器上（安全软件按进程镜像拦截）连 %TEMP% 都写不进去，
/// 脚本写不出来 uninstall.exe 就会永远留在安装目录里。整条命令由 cmd 一次解析完，
/// 所以删掉正在运行的批处理也不会影响后续命令——这也是不用 .cmd 文件的原因之一。
fn schedule_self_delete(root: &Path) {
    let uninstaller = root.join(UNINSTALLER_NAME);
    // 等待用 ping 而不是 timeout：卸载程序是窗口进程，没有控制台时 timeout 会直接报错退出
    // rmdir 用非递归的：安装目录里如果还有用户自己放的东西，不能连着一起删
    let command = format!(
        "ping -n 3 127.0.0.1 >nul & del /f /q \"{uninstaller}\" & if exist \"{uninstaller}\" (ping -n 3 127.0.0.1 >nul & del /f /q \"{uninstaller}\") & rmdir \"{root}\" 2>nul & ping -n 2 127.0.0.1 >nul & rmdir \"{root}\" 2>nul",
        uninstaller = uninstaller.display(),
        root = root.display()
    );

    // cmd 的工作目录不能是安装目录本身：用户在资源管理器里双击 uninstall.exe 时，
    // 进程 CWD 就是安装目录，而 Windows 不允许删除任何进程正在使用的当前目录。
    let workdir = root
        .parent()
        .map(Path::to_path_buf)
        .unwrap_or_else(std::env::temp_dir);

    // 必须用 raw_arg 原样传：Command::arg 会按 MSVC 规则把参数里的引号转义成 \"，
    // cmd /c 不认这种转义，整条命令会被拆坏、什么都不删。
    #[cfg(windows)]
    let spawned = {
        use std::os::windows::process::CommandExt;
        std::process::Command::new("cmd.exe")
            .arg("/c")
            .raw_arg(&command)
            .current_dir(&workdir)
            .spawn()
    };
    #[cfg(not(windows))]
    let spawned = std::process::Command::new("cmd.exe")
        .arg("/c")
        .arg(&command)
        .current_dir(&workdir)
        .spawn();

    if let Err(e) = spawned {
        eprintln!("[installer] 无法启动收尾清理：{}", e);
    }
}

/// 当前进程是否已提权（管理员）
#[cfg(windows)]
pub fn is_elevated() -> bool {
    use windows::Win32::Foundation::{CloseHandle, HANDLE};
    use windows::Win32::Security::{
        GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY,
    };
    use windows::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

    unsafe {
        let mut token = HANDLE::default();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token).is_err() {
            return false;
        }
        let mut elevation = TOKEN_ELEVATION::default();
        let mut returned = 0u32;
        let ok = GetTokenInformation(
            token,
            TokenElevation,
            Some(&mut elevation as *mut _ as *mut core::ffi::c_void),
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut returned,
        )
        .is_ok();
        let _ = CloseHandle(token);
        ok && elevation.TokenIsElevated != 0
    }
}

#[cfg(not(windows))]
pub fn is_elevated() -> bool {
    false
}

/// 卸载确认框（「应用和功能」里点卸载时弹）
#[cfg(windows)]
pub fn confirm_uninstall(root: &Path) -> bool {
    use windows::Win32::UI::WindowsAndMessaging::{
        MessageBoxW, IDYES, MB_DEFBUTTON2, MB_ICONQUESTION, MB_SETFOREGROUND, MB_TOPMOST,
        MB_YESNO,
    };

    let text = to_wide(&format!(
        "确定要卸载 Mofumofu 吗？\n\n安装位置：{}\n\n游戏实例与账号数据保存在用户目录，不会被删除。",
        root.display()
    ));
    let caption = to_wide("卸载 Mofumofu");
    unsafe {
        MessageBoxW(
            None,
            windows::core::PCWSTR(text.as_ptr()),
            windows::core::PCWSTR(caption.as_ptr()),
            // 默认按钮必须是「否」：直接关掉对话框或按回车落到默认按钮，
            // 默认「是」的话误触一下就把程序卸了。
            MB_YESNO | MB_ICONQUESTION | MB_TOPMOST | MB_SETFOREGROUND | MB_DEFBUTTON2,
        ) == IDYES
    }
}

#[cfg(not(windows))]
pub fn confirm_uninstall(_root: &Path) -> bool {
    true
}

/// 单实例保护：已经有安装器界面在跑时返回 false，后来者应当直接退出。
///
/// 安装器被重复启动（用户双击两次，或安全软件把未知程序隔离重跑）时，
/// 两个实例会同时初始化 WebView2 并抢同一个用户数据目录，
/// 后启动的那个会以 0x800700AA（请求的资源在使用中）启动失败。
#[cfg(windows)]
pub fn acquire_single_instance() -> bool {
    use windows::Win32::Foundation::{GetLastError, ERROR_ALREADY_EXISTS};
    use windows::Win32::System::Threading::CreateMutexW;

    let name = to_wide("Local\\MofumofuInstallerSingleInstance");
    unsafe {
        match CreateMutexW(None, true, windows::core::PCWSTR(name.as_ptr())) {
            Ok(handle) => {
                let first = GetLastError() != ERROR_ALREADY_EXISTS;
                // 句柄故意不关：关掉就等于释放互斥量，别的实例又能挤进来。
                // windows-rs 的 HANDLE 没有 Drop，绑定到局部变量不会提前释放，进程退出时由系统回收。
                let _keep_alive = handle;
                first
            }
            // 拿不到互斥量（权限等）就不拦，别把正常安装挡在门外
            Err(_) => true,
        }
    }
}

#[cfg(not(windows))]
pub fn acquire_single_instance() -> bool {
    true
}

fn human_size(bytes: u64) -> String {
    const UNITS: [&str; 5] = ["B", "KB", "MB", "GB", "TB"];
    let mut value = bytes as f64;
    let mut index = 0;
    while value >= 1024.0 && index < UNITS.len() - 1 {
        value /= 1024.0;
        index += 1;
    }
    if index == 0 {
        format!("{} {}", bytes, UNITS[index])
    } else {
        format!("{:.1} {}", value, UNITS[index])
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
pub fn disk_space<P: AsRef<Path>>(target: P) -> (u64, u64) {
    let mut current = target.as_ref().to_path_buf();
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

    // 装进 Program Files 时安装器是提权进程，直接 spawn 会让启动器也以管理员身份运行
    // （它写 %AppData% 会留下权限问题）。借 explorer.exe 用普通用户令牌拉起。
    if is_elevated() {
        if std::process::Command::new("explorer.exe")
            .arg(&exe)
            .spawn()
            .is_ok()
        {
            return Ok(());
        }
        eprintln!("[installer] 通过 explorer.exe 降权启动失败，改为直接启动（将以管理员身份运行）");
    }

    std::process::Command::new(&exe)
        // 工作目录指向安装目录：主程序按 CWD 找资源时不能落到安装器所在目录
        .current_dir(root)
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

/// 本进程是否已经申请过管理员权限但被拒绝。
///
/// 用户在 UAC 弹窗上点「否」之后，后续流程（装进 Program Files、补写注册项等）不能再弹第二次：
/// 每次都弹会变成骚扰，而且用户已经明确表态了。重新双击安装器才会再问一次。
static ELEVATION_DENIED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

fn elevation_denied() -> bool {
    ELEVATION_DENIED.load(std::sync::atomic::Ordering::SeqCst)
}

fn mark_elevation_denied() {
    ELEVATION_DENIED.store(true, std::sync::atomic::Ordering::SeqCst);
}

/// 以管理员身份重新拉起自身（UAC 弹窗由系统出）。
///
/// `show_window`：提权后的子进程要不要显示窗口。界面模式必须为 true，
/// 否则安装器窗口会被 ShellExecute 的 SW_HIDE 一起藏起来。
pub fn relaunch_elevated(arguments: &str, show_window: bool) -> Result<(), String> {
    #[cfg(windows)]
    {
        use windows::Win32::UI::Shell::ShellExecuteW;
        use windows::Win32::UI::WindowsAndMessaging::{SW_HIDE, SW_SHOWNORMAL};

        if elevation_denied() {
            return Err("已申请过管理员权限但未获授权".into());
        }
        if skip_elevation() {
            return Err("已跳过管理员权限申请（MOFUMOFU_INSTALLER_NO_ELEVATE）".into());
        }

        let exe = std::env::current_exe().map_err(|e| format!("无法定位安装器：{}", e))?;
        let exe_w = to_wide(&exe.to_string_lossy());
        let verb_w = to_wide("runas");
        let args_w = to_wide(arguments);
        let show = if show_window { SW_SHOWNORMAL } else { SW_HIDE };
        let result = unsafe {
            ShellExecuteW(
                None,
                windows::core::PCWSTR(verb_w.as_ptr()),
                windows::core::PCWSTR(exe_w.as_ptr()),
                windows::core::PCWSTR(args_w.as_ptr()),
                windows::core::PCWSTR::null(),
                show,
            )
        };
        // ShellExecuteW 的返回值大于 32 才表示真的启动成功
        if result.0 as isize > 32 {
            Ok(())
        } else {
            mark_elevation_denied();
            Err(format!("提权启动失败（错误码 {}）", result.0 as isize))
        }
    }
    #[cfg(not(windows))]
    {
        let _ = (arguments, show_window);
        Err("当前平台不支持提权安装".into())
    }
}

/// 自动化验证用：设置 `MOFUMOFU_INSTALLER_NO_ELEVATE=1` 时不申请管理员权限。
///
/// 无界面测试环境里没人点 UAC 弹窗，不跳过的话安装器会一直等授权。
pub fn skip_elevation() -> bool {
    matches!(
        std::env::var("MOFUMOFU_INSTALLER_NO_ELEVATE").as_deref(),
        Ok("1") | Ok("true") | Ok("TRUE") | Ok("yes")
    )
}

/// 当前进程是不是卸载程序（安装目录里的 uninstall.exe）。
///
/// 「应用和功能」里的 UninstallString 不带任何参数，用户在资源管理器里双击 uninstall.exe 也没有参数，
/// 只能靠文件名判断，否则会打开安装界面而不是卸载。
pub fn is_uninstaller_exe() -> bool {
    std::env::current_exe()
        .ok()
        .and_then(|exe| {
            exe.file_name()
                .map(|name| name.to_string_lossy().to_string())
        })
        .map(|name| name.eq_ignore_ascii_case(UNINSTALLER_NAME))
        .unwrap_or(false)
}

/// 把自己收到的命令行参数原样重拼一遍，并追加 `--elevated`。
///
/// 不能手写 `--silent --dir "..."`：安装目录可能带空格和引号，
/// 这里按 MSVC 命令行规则重新转义，保证提权子进程拿到和本进程完全一样的参数。
pub fn self_arguments_elevated() -> String {
    let mut parts: Vec<String> = std::env::args_os()
        .skip(1)
        .map(|arg| quote_arg(&arg.to_string_lossy()))
        .collect();
    parts.push("--elevated".to_string());
    parts.join(" ")
}

/// 按 MSVC 命令行解析规则给单个参数加引号
fn quote_arg(arg: &str) -> String {
    if !arg.is_empty() && !arg.contains([' ', '\t', '"']) {
        return arg.to_string();
    }

    let mut out = String::with_capacity(arg.len() + 2);
    out.push('"');
    let mut backslashes = 0usize;
    for ch in arg.chars() {
        match ch {
            '\\' => backslashes += 1,
            '"' => {
                // 引号前的反斜杠要翻倍，再加一个转义引号本身
                out.push_str(&"\\".repeat(backslashes * 2 + 1));
                out.push('"');
                backslashes = 0;
            }
            _ => {
                out.push_str(&"\\".repeat(backslashes));
                backslashes = 0;
                out.push(ch);
            }
        }
    }
    out.push_str(&"\\".repeat(backslashes * 2));
    out.push('"');
    out
}

/// 以管理员身份重新拉起自身并等它跑完，返回子进程退出码。
///
/// 界面模式下用它代替「提权后开第二个窗口」：两个实例会抢同一个 WebView2 用户数据目录，
/// 第二个实例会以 0x800700AA（请求的资源在使用中）启动失败。
pub fn relaunch_elevated_wait(arguments: &str) -> Result<i32, String> {
    #[cfg(windows)]
    {
        use windows::Win32::Foundation::{CloseHandle, HANDLE};

        if elevation_denied() {
            return Err("已申请过管理员权限但未获授权".into());
        }
        if skip_elevation() {
            return Err("已跳过管理员权限申请（MOFUMOFU_INSTALLER_NO_ELEVATE）".into());
        }
        use windows::Win32::System::Threading::{GetExitCodeProcess, WaitForSingleObject};
        use windows::Win32::UI::Shell::{
            ShellExecuteExW, SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW,
        };
        use windows::Win32::UI::WindowsAndMessaging::SW_HIDE;

        let exe = std::env::current_exe().map_err(|e| format!("无法定位安装器：{}", e))?;
        let exe_w = to_wide(&exe.to_string_lossy());
        let verb_w = to_wide("runas");
        let args_w = to_wide(arguments);

        let mut info = SHELLEXECUTEINFOW {
            cbSize: std::mem::size_of::<SHELLEXECUTEINFOW>() as u32,
            fMask: SEE_MASK_NOCLOSEPROCESS,
            lpVerb: windows::core::PCWSTR(verb_w.as_ptr()),
            lpFile: windows::core::PCWSTR(exe_w.as_ptr()),
            lpParameters: windows::core::PCWSTR(args_w.as_ptr()),
            nShow: SW_HIDE.0,
            ..Default::default()
        };

        unsafe {
            ShellExecuteExW(&mut info).map_err(|e| {
                mark_elevation_denied();
                format!("提权启动失败：{}", e)
            })?;
            let handle: HANDLE = info.hProcess;
            if handle.is_invalid() {
                return Err("提权启动失败：没有拿到进程句柄".into());
            }
            // 解包上百 MB 的 payload 要几分钟，别提前放弃
            WaitForSingleObject(handle, 600_000);
            let mut code = 0u32;
            let ok = GetExitCodeProcess(handle, &mut code).is_ok();
            let _ = CloseHandle(handle);
            if !ok {
                return Err("无法读取提权安装进程的退出码".into());
            }
            Ok(code as i32)
        }
    }
    #[cfg(not(windows))]
    {
        let _ = arguments;
        Err("当前平台不支持提权安装".into())
    }
}

#[cfg(windows)]
fn register_uninstall_entry(root: &Path, machine: bool) -> Result<(), Box<dyn std::error::Error>> {
    use windows::Win32::System::Registry::{
        RegCloseKey, RegCreateKeyExW, HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE,
        KEY_QUERY_VALUE, KEY_SET_VALUE, REG_OPTION_NON_VOLATILE,
    };

    let wide = to_wide(&uninstall_subkey());
    let mut hkey = HKEY::default();
    // machine=true（进程已提权）时写 HKLM：当前用户的 HKCU 可能被安全软件按进程拦截，
    // 而「应用和功能」同样会列出 HKLM 的条目；装进 Program Files 本来也必须写 HKLM。
    let hive = if machine || is_under_program_files(root) {
        HKEY_LOCAL_MACHINE
    } else {
        HKEY_CURRENT_USER
    };

    unsafe {
        // 只申请「写值 + 读值」：RegCreateKeyW 默认要 KEY_ALL_ACCESS，
        // 在被安全软件收紧过的注册表上会直接被拒（ERROR_ACCESS_DENIED），安装就白装了。
        let code = RegCreateKeyExW(
            hive,
            windows::core::PCWSTR(wide.as_ptr()),
            None,
            windows::core::PCWSTR::null(),
            REG_OPTION_NON_VOLATILE,
            KEY_SET_VALUE | KEY_QUERY_VALUE,
            None,
            &mut hkey,
            None,
        );
        code.ok()?;

        macro_rules! reg {
            ($call:expr, $what:expr) => {
                if let Err(e) = $call {
                    eprintln!("[installer] 写注册表值 {} 失败：{}", $what, e);
                    return Err(e.into());
                }
            };
        }

        reg!(set_reg_sz(hkey, "DisplayName", CONFIG.name), "DisplayName");
        reg!(set_reg_sz(hkey, "DisplayVersion", CONFIG.version), "DisplayVersion");
        reg!(set_reg_sz(hkey, "Publisher", CONFIG.publisher), "Publisher");
        reg!(set_reg_sz(hkey, "InstallLocation", &root.to_string_lossy()), "InstallLocation");
        reg!(
            set_reg_sz(
                hkey,
                "DisplayIcon",
                &root.join(CONFIG.exe_name).to_string_lossy(),
            ),
            "DisplayIcon"
        );

        // 只有真的带了卸载器才写卸载命令，否则「应用和功能」里会出现一个卸不掉的条目
        let uninstaller = root.join(UNINSTALLER_NAME);
        if uninstaller.is_file() {
            let quoted = format!("\"{}\"", uninstaller.display());
            reg!(set_reg_sz(hkey, "UninstallString", &quoted), "UninstallString");
            reg!(set_reg_sz(hkey, "QuietUninstallString", &format!("{} --silent", quoted)), "QuietUninstallString");
            // 「应用和功能」里不显示「修改 / 修复」按钮：安装器没有这两个功能
            reg!(set_reg_dword(hkey, "NoModify", 1), "NoModify");
            reg!(set_reg_dword(hkey, "NoRepair", 1), "NoRepair");
            // 估算占用（KB），让列表里能显示体积
            reg!(set_reg_dword(hkey, "EstimatedSize", (dir_size(root) / 1024) as u32), "EstimatedSize");
        } else {
            eprintln!("[installer] 未找到 {}，已跳过 UninstallString", UNINSTALLER_NAME);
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

#[cfg(windows)]
fn set_reg_dword(
    hkey: windows::Win32::System::Registry::HKEY,
    name: &str,
    value: u32,
) -> windows::core::Result<()> {
    use windows::Win32::System::Registry::{RegSetValueExW, REG_DWORD};

    let name_w = to_wide(name);
    let bytes = value.to_le_bytes();
    unsafe {
        RegSetValueExW(
            hkey,
            windows::core::PCWSTR(name_w.as_ptr()),
            None,
            REG_DWORD,
            Some(&bytes),
        )
        .ok()
    }
}

/// 卸载注册项的子键名（写入与删除共用）
#[cfg(windows)]
fn uninstall_subkey() -> String {
    format!(
        "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{}",
        CONFIG.name
    )
}

/// 删除卸载注册项。两个 hive 都试一遍：安装时可能写的是 HKCU 也可能是 HKLM
#[cfg(windows)]
fn remove_uninstall_entry() {
    use windows::Win32::System::Registry::{RegDeleteTreeW, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};

    let wide = to_wide(&uninstall_subkey());
    unsafe {
        for hive in [HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE] {
            let code = RegDeleteTreeW(hive, windows::core::PCWSTR(wide.as_ptr()));
            // 键本来就不存在（装到另一个 hive / 已经被删过）不算失败
            if code.0 != 0 && code.0 != 2 {
                eprintln!("[installer] 无法删除卸载注册项（错误码 {}）", code.0);
            }
        }
    }
}

#[cfg(not(windows))]
fn remove_uninstall_entry() {}

#[cfg(windows)]
fn remove_shortcuts() {
    use windows::Win32::UI::Shell::{
        FOLDERID_CommonStartMenu, FOLDERID_Desktop, FOLDERID_PublicDesktop, FOLDERID_StartMenu,
    };

    // 提权补写过的话，快捷方式在公共位置，两边都要清
    for folder in [
        &FOLDERID_Desktop,
        &FOLDERID_StartMenu,
        &FOLDERID_PublicDesktop,
        &FOLDERID_CommonStartMenu,
    ] {
        let Ok(dir) = known_folder_path(folder) else {
            continue;
        };
        let link = dir.join(format!("{}.lnk", CONFIG.name));
        if link.exists() {
            if let Err(e) = std::fs::remove_file(&link) {
                eprintln!("[installer] 无法删除快捷方式 {}：{}", link.display(), e);
            }
        }
    }
}

#[cfg(not(windows))]
fn remove_shortcuts() {}

#[cfg(not(windows))]
fn register_uninstall_entry(_root: &Path, _machine: bool) -> Result<(), Box<dyn std::error::Error>> {
    Ok(())
}

#[cfg(windows)]
fn create_shortcuts(root: &Path, machine: bool) -> Result<(), Box<dyn std::error::Error>> {
    use windows::core::Interface;
    use windows::Win32::System::Com::{
        CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_ALL, COINIT_APARTMENTTHREADED,
        IPersistFile,
    };
    use windows::Win32::UI::Shell::{
        FOLDERID_CommonStartMenu, FOLDERID_Desktop, FOLDERID_PublicDesktop, FOLDERID_StartMenu,
        IShellLinkW, ShellLink,
    };

    let exe = root.join(CONFIG.exe_name);
    if !exe.exists() {
        return Ok(());
    }

    // machine=true（进程已提权）时写公共桌面 / 公共开始菜单：
    // 当前用户的位置可能被安全软件按进程拦截，公共位置需要管理员权限，正好由提权进程写。
    let folders: [&windows::core::GUID; 2] = if machine {
        [&FOLDERID_PublicDesktop, &FOLDERID_CommonStartMenu]
    } else {
        [&FOLDERID_Desktop, &FOLDERID_StartMenu]
    };
    let mut targets = Vec::with_capacity(folders.len());
    for folder in folders {
        targets.push(known_folder_path(folder)?.join(format!("{}.lnk", CONFIG.name)));
    }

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

/// 只补写系统集成（卸载注册项 + 快捷方式），不碰程序文件。
///
/// 安装时注册项 / 快捷方式被安全软件拦下后，由提权进程跑这一段：
/// 写 HKLM 与公共快捷方式，绕开「按进程镜像拦截当前用户位置」的限制。
pub fn integrate(root: &Path, on_progress: &mut dyn FnMut(ProgressPayload)) -> InstallReport {
    if !root.join(CONFIG.exe_name).is_file() {
        return fail(format!(
            "{} 里没有 {}，无法补写卸载信息",
            root.display(),
            CONFIG.exe_name
        ));
    }

    let mut warnings: Vec<String> = Vec::new();

    on_progress(ProgressPayload { percent: 20, message: "注册卸载信息…".into() });
    if let Err(e) = register_uninstall_entry(root, true) {
        warnings.push(format!("未能写入卸载注册项（{}）", e));
    }

    on_progress(ProgressPayload { percent: 60, message: "创建快捷方式…".into() });
    if let Err(e) = create_shortcuts(root, true) {
        warnings.push(format!("未能创建快捷方式（{}）", e));
    }

    on_progress(ProgressPayload { percent: 100, message: "安装完成".into() });
    if warnings.is_empty() {
        InstallReport {
            success: true,
            message: format!("已补写 {} 的卸载信息与快捷方式", root.display()),
            warning: None,
        }
    } else {
        fail(warnings.join("；"))
    }
}

/// 卸载注册项是否写在 HKLM（提权补写或装进 Program Files 时会这样）。
/// 读 HKLM 普通用户也有权限，用它决定卸载时要不要提权。
#[cfg(windows)]
pub fn machine_uninstall_entry_exists() -> bool {
    use windows::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, HKEY, HKEY_LOCAL_MACHINE, KEY_QUERY_VALUE,
    };

    let wide = to_wide(&uninstall_subkey());
    unsafe {
        let mut key = HKEY::default();
        let code = RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            windows::core::PCWSTR(wide.as_ptr()),
            None,
            KEY_QUERY_VALUE,
            &mut key,
        );
        if code.0 == 0 {
            let _ = RegCloseKey(key);
            true
        } else {
            false
        }
    }
}

#[cfg(not(windows))]
pub fn machine_uninstall_entry_exists() -> bool {
    false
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
fn create_shortcuts(_root: &Path, _machine: bool) -> Result<(), Box<dyn std::error::Error>> {
    Ok(())
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}
