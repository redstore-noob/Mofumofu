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
    /// 预留元数据；卸载注册项的 DisplayPublisher 目前由 NSIS 内核写入。
    #[allow(dead_code)]
    pub publisher: &'static str,
    pub exe_name: &'static str,
}

/// 安装器版本：构建时由 build.rs 注入，规则与启动器的 Directory.Build.props 一致——
/// CI 用当前 tag（MOFU_BUILD_TAG），本地 / 分支构建一律 Mofu_Snapshot。
pub const VERSION: &str = env!("MOFUMOFU_VERSION");

pub const CONFIG: AppConfig = AppConfig {
    name: "Mofumofu",
    version: VERSION,
    publisher: "Mofumofu Project",
    exe_name: "Mofumofu.Launcher.exe",
};

/// 安装标记：启动器靠它区分「安装版」和「便携版」，决定自动更新走哪条路
pub const INSTALL_MARKER: &str = "mofumofu.install.json";

/// 卸载程序文件名：由 NSIS 内核的 WriteUninstaller 写进安装目录
pub const UNINSTALLER_NAME: &str = "Uninstall.exe";

/// NSIS 内核在尾随块里的文件名（与 Installer/scripts/pack_kernel.py 的 KERNEL_NAME 一致）
const KERNEL_NAME: &str = "Mofumofu-Kernel.exe";

/// 内核退出码：文件已经装好，但注册项 / 快捷方式写入失败
const KERNEL_EXIT_INTEGRATE_FAILED: i32 = 3;

/// 安装选项
#[derive(Debug, Clone)]
pub struct InstallOptions {
    /// 是否创建桌面 / 开始菜单快捷方式
    pub shortcuts: bool,
    /// 只复制程序文件，不做系统集成。
    /// 提权子进程用它：HKCU 与用户桌面属于发起安装的账户，提权进程去写会写到管理员那边。
    pub files_only: bool,
    /// 发起安装的用户账户（提权后可能变成另一个管理员账户），用来把文件权限还给他
    pub owner: Option<String>,
}

impl Default for InstallOptions {
    fn default() -> Self {
        Self {
            shortcuts: true,
            files_only: false,
            owner: None,
        }
    }
}

/// 系统集成范围：机器级写 HKLM 与公共快捷方式，用户级写 HKCU 与个人快捷方式
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IntegrationScope {
    User,
    Machine,
}

/// 按安装目录判断集成范围：只有装进 Program Files 才是机器级安装
pub fn scope_for(root: &Path) -> IntegrationScope {
    if is_under_program_files(root) {
        IntegrationScope::Machine
    } else {
        IntegrationScope::User
    }
}

/// 当前登录用户的账户名（DOMAIN\\user），提权前记下来传给提权子进程
pub fn current_user_account() -> Option<String> {
    let name = std::env::var("USERNAME").ok()?;
    let name = name.trim();
    if name.is_empty() {
        return None;
    }
    match std::env::var("USERDOMAIN") {
        Ok(domain) if !domain.trim().is_empty() => Some(format!("{}\\{}", domain.trim(), name)),
        _ => Some(name.to_string()),
    }
}

/// 把安装目录（含子项）的完全控制权授予指定账户。
///
/// 提权安装可能用的是另一个管理员账户：文件属主变成管理员后，
/// 真正的用户既没法自更新也删不掉。用 icacls 递归授权（(OI)(CI)F = 对象与容器继承、完全控制）。
fn grant_owner_access(root: &Path, owner: &str) -> Result<(), String> {
    if owner.trim().is_empty() {
        return Ok(());
    }

    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;

        let output = std::process::Command::new("icacls")
            .arg(root)
            .arg("/grant")
            .arg(format!("{}:(OI)(CI)F", owner))
            .arg("/T")
            .arg("/C")
            .arg("/Q")
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .map_err(|e| format!("无法运行 icacls：{e}"))?;

        if output.status.success() {
            Ok(())
        } else {
            Err(format!(
                "icacls 退出码 {}：{}",
                output.status.code().unwrap_or(-1),
                String::from_utf8_lossy(&output.stdout).trim()
            ))
        }
    }
    #[cfg(not(windows))]
    {
        let _ = (root, owner);
        Ok(())
    }
}

/// 安装清单：写在安装标记里，启动器只看文件在不在，卸载器靠它知道该删哪些文件
#[derive(Debug, Clone, serde::Serialize, serde::Deserialize)]
pub struct InstallManifest {
    pub version: String,
    /// 已安装文件的相对路径（`/` 分隔）
    #[serde(default)]
    pub files: Vec<String>,
    /// 发起安装的用户账户：卸载时用来把注册项与快捷方式清干净
    #[serde(default)]
    pub owner: Option<String>,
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
    // 默认按用户安装：%LOCALAPPDATA%\Programs 不需要管理员权限，也就不会弹 UAC。
    // 想给所有用户装，用户自己在界面里把路径改成 Program Files，安装器到那时才申请提权。
    if let Some(home) = std::env::var_os("LOCALAPPDATA").filter(|value| !value.is_empty()) {
        return PathBuf::from(home)
            .join("Programs")
            .join(CONFIG.name)
            .to_string_lossy()
            .to_string();
    }
    "C:\\Program Files\\Mofumofu".to_string()
}

fn program_files_dir() -> Option<PathBuf> {
    // 空值会让 starts_with 对任何路径都为真，整台机器都会被误判成机器级安装
    std::env::var_os("ProgramFiles")
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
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

/// 安装：把 NSIS 内核释放到临时目录并静默运行。
///
/// 内核负责释放文件、写安装标记、写卸载注册项、建快捷方式、生成卸载器；
/// 壳只负责准备目录、跑内核、校验结果、清掉旧版本文件、把权限还给用户。
pub fn install(
    target_dir: &str,
    options: InstallOptions,
    on_progress: &mut dyn FnMut(ProgressPayload),
) -> InstallReport {
    let root = normalize_root(Path::new(target_dir));

    on_progress(ProgressPayload {
        percent: 5,
        message: "检查安装目录…".into(),
    });
    if let Err(e) = ensure_directory(&root) {
        return fail(format!("无法创建安装目录：{}", e));
    }

    // 空间不够就先别写半个目录再失败：直接拦住，给出可读的数字
    let required = required_size();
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
        percent: 8,
        message: "准备安装内核…".into(),
    });
    let workspace = match KernelWorkspace::create() {
        Ok(workspace) => workspace,
        Err(e) => return fail(e),
    };

    let scope = scope_for(&root);
    // 提权子进程装用户级目录时只放文件：HKCU 与用户桌面属于发起安装的那个账户，
    // 提权进程（可能是另一个管理员账户）去写会落到管理员那边，用户自己反而看不到。
    // 机器级目录本来就要管理员权限写 HKLM 与公共快捷方式，直接一起做完。
    let integrate = !(options.files_only && scope == IntegrationScope::User);

    let code = match run_kernel(
        &workspace,
        &root,
        scope,
        true,
        integrate,
        options.shortcuts,
        on_progress,
    ) {
        Ok(code) => code,
        Err(e) => return fail(e),
    };

    let mut warnings: Vec<String> = Vec::new();
    match code {
        0 => {}
        KERNEL_EXIT_INTEGRATE_FAILED => warnings.push(format!(
            "未能写入卸载注册项或快捷方式：「应用和功能」里可能看不到 Mofumofu，             可运行安装目录中的 {UNINSTALLER_NAME} 卸载"
        )),
        other => return fail(format!("安装内核执行失败（退出码 {other}）")),
    }

    // 内核说装完了，但主程序与安装标记必须真的在，否则不能算成功
    if !root.join(CONFIG.exe_name).is_file() {
        return fail(format!(
            "安装包不完整：未在安装目录中找到 {}",
            CONFIG.exe_name
        ));
    }
    if !manifest_path(&root).is_file() {
        return fail(format!(
            "安装标记 {} 未写入：启动器会把自己当成便携版，自动更新会走错分支",
            INSTALL_MARKER
        ));
    }

    on_progress(ProgressPayload {
        percent: 90,
        message: "清理旧版本文件…".into(),
    });
    let new_files = read_manifest(&root).map(|m| m.files).unwrap_or_default();
    let removed = remove_stale_files(&root, &old_files, &new_files);
    if removed > 0 {
        eprintln!("[installer] 已清理 {} 个旧版本文件", removed);
    }

    // 提权安装可能用的是另一个管理员账户：文件属主变成管理员后，
    // 真正的用户既没法自更新也删不掉，这里把权限还回去。
    // 现在启动就提权，整趟安装都在管理员进程里跑，所以只要是提权进程装用户级目录就要还。
    if (options.files_only || is_elevated()) && scope == IntegrationScope::User {
        if let Some(owner) = options.owner.as_deref() {
            on_progress(ProgressPayload {
                percent: 94,
                message: "归还文件权限…".into(),
            });
            if let Err(e) = grant_owner_access(&root, owner) {
                let text = format!("未能把安装目录的权限授予 {owner}（{e}）");
                eprintln!("[installer] {text}");
                warnings.push(text);
            }
        }
    }

    on_progress(ProgressPayload {
        percent: 100,
        message: "安装完成".into(),
    });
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

/// 统一路径分隔符：界面与命令行允许用户输入 `C:/Program Files/Mofumofu` 这样的正斜杠路径，
/// 而 NSIS 内核的 SetOutPath 不认正斜杠（会直接以退出码 2 失败），cmd 自删除也一样。
/// 所有目录落盘前先转成 Windows 原生反斜杠。
pub(crate) fn normalize_root(path: &Path) -> PathBuf {
    #[cfg(windows)]
    {
        let text = path.to_string_lossy();
        if text.contains('/') {
            return PathBuf::from(text.replace('/', "\\"));
        }
    }
    path.to_path_buf()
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
    /// 装完后占用的字节数（pack_kernel.py 写入）；旧包没有这个字段
    #[serde(default)]
    installed_size: u64,
}

/// 尾部固定 40 字节：magic + payload_offset + payload_len + index_offset + index_len
const TRAILER_MAGIC: &[u8; 8] = b"MOFUPKG1";
const TRAILER_SIZE: u64 = 8 + 8 * 4;

/// 读取自身 exe 尾部的数据块；没有尾部（开发构建）或尾部损坏时返回 None
fn embedded_payload() -> Option<EmbeddedPayload> {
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

    Some(EmbeddedPayload {
        exe,
        payload_offset,
        files,
        installed_size: index.installed_size,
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

/// 安装所需空间：优先用打包时记下的实际体积，没有就用估算值。
pub fn required_size() -> u64 {
    match embedded_payload() {
        Some(payload) if payload.installed_size > 0 => payload.installed_size,
        _ => ESTIMATED_PAYLOAD_SIZE,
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

/// 删掉旧清单里有、新清单里没有的文件，返回删除数量。
/// 覆盖安装不清旧文件的话，上一版被移除的 dll 会一直留在安装目录里。
fn remove_stale_files(root: &Path, old: &[String], new: &[String]) -> usize {
    if old.is_empty() {
        return 0;
    }
    // Windows 文件系统不区分大小写：旧清单写 A.dll、新清单写 a.dll 时它们是同一个文件，
    // 按大小写敏感比较会把刚装好的新文件当成「旧版本残留」删掉，启动器直接坏掉。
    let keep: std::collections::HashSet<String> = new
        .iter()
        .map(|rel| rel.replace('\\', "/").to_lowercase())
        .collect();
    let mut removed = 0;
    for rel in old {
        if is_protected(rel) || keep.contains(&rel.replace('\\', "/").to_lowercase()) {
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
    let root = normalize_root(root);
    let root = root.as_path();
    on_progress(ProgressPayload {
        percent: 5,
        message: "读取安装记录…".into(),
    });
    let Some(manifest) = read_manifest(root) else {
        return fail(format!(
            "未在 {} 找到安装记录（{}），无法自动卸载",
            root.display(),
            INSTALL_MARKER
        ));
    };

    on_progress(ProgressPayload {
        percent: 30,
        message: "删除程序文件…".into(),
    });
    let mut locked = Vec::new();
    for rel in &manifest.files {
        // 卸载程序自己正在运行，交给最后的自删除脚本处理
        if rel.eq_ignore_ascii_case(UNINSTALLER_NAME) {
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
        // 程序文件没删干净时不能先把快捷方式和「应用和功能」条目删掉：否则用户
        // 关掉启动器后无处重试，只留下一个半卸载的目录。整趟卸载在文件删完之前
        // 不改动系统集成。
        return fail(format!(
            "有 {} 个文件无法删除，请先关闭 Mofumofu 后重试：{}",
            locked.len(),
            locked.join("；")
        ));
    }

    on_progress(ProgressPayload {
        percent: 70,
        message: "删除快捷方式…".into(),
    });
    remove_shortcuts();

    on_progress(ProgressPayload {
        percent: 78,
        message: "移除卸载信息…".into(),
    });
    remove_uninstall_entry(root);

    let _ = std::fs::remove_file(manifest_path(root));
    prune_empty_dirs(root);

    on_progress(ProgressPayload {
        percent: 90,
        message: "正在完成卸载…".into(),
    });
    schedule_self_delete(root);

    on_progress(ProgressPayload {
        percent: 100,
        message: "卸载完成".into(),
    });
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
        MessageBoxW, IDYES, MB_DEFBUTTON2, MB_ICONQUESTION, MB_SETFOREGROUND, MB_TOPMOST, MB_YESNO,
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

/// 提示框：提权被拒这类没有窗口可依托的场景（父进程只是提权跳板，自己不开窗口）
#[cfg(windows)]
pub fn show_message(text: &str, caption: &str) {
    use windows::Win32::UI::WindowsAndMessaging::{
        MessageBoxW, MB_ICONWARNING, MB_OK, MB_SETFOREGROUND, MB_TOPMOST,
    };

    let text = to_wide(text);
    let caption = to_wide(caption);
    unsafe {
        MessageBoxW(
            None,
            windows::core::PCWSTR(text.as_ptr()),
            windows::core::PCWSTR(caption.as_ptr()),
            MB_OK | MB_ICONWARNING | MB_TOPMOST | MB_SETFOREGROUND,
        );
    }
}

#[cfg(not(windows))]
pub fn show_message(_text: &str, _caption: &str) {}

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

/// 覆盖安装时目标文件可能带只读属性，std::fs::copy 会直接失败，先清掉
// Windows 下清只读位不影响其他权限位（clippy 的 Unix 世界可写警告在这里不适用）。
#[allow(clippy::permissions_set_readonly_false)]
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

/// 启动指定程序并带上命令行参数（整合包安装完拉起启动器用）。
///
/// 提权进程直接 spawn 会让启动器、乃至它拉起的游戏都变成管理员进程，
/// 所以借 explorer.exe 用普通用户令牌启动。explorer.exe 不转发命令行参数
/// （实测会整段丢掉），参数只能写进一个临时快捷方式，由 shell 按 .lnk 的 Arguments 启动。
pub fn launch_program(exe: &Path, working_dir: &Path, arguments: &[String]) -> Result<(), String> {
    if !exe.is_file() {
        return Err(format!("找不到 {}", exe.display()));
    }

    #[cfg(windows)]
    if is_elevated() && !skip_elevation() {
        match launch_deelevated(exe, working_dir, arguments) {
            Ok(()) => return Ok(()),
            Err(e) => {
                eprintln!("[installer] 降权启动失败（{e}），改为直接启动（将以管理员身份运行）")
            }
        }
    }

    std::process::Command::new(exe)
        .args(arguments)
        .current_dir(working_dir)
        .spawn()
        .map(|_| ())
        .map_err(|e| format!("启动失败：{}", e))
}

/// 提权进程里的降权启动：临时 .lnk + explorer.exe。
#[cfg(windows)]
fn launch_deelevated(exe: &Path, working_dir: &Path, arguments: &[String]) -> Result<(), String> {
    let link = std::env::temp_dir().join(format!("mofumofu-launch-{}.lnk", std::process::id()));
    let joined = arguments
        .iter()
        .map(|arg| quote_arg(arg))
        .collect::<Vec<_>>()
        .join(" ");
    write_shortcut(&link, exe, working_dir, &joined, CONFIG.name)?;

    let result = std::process::Command::new("explorer.exe")
        .arg(&link)
        .spawn()
        .map(|_| ())
        .map_err(|e| format!("explorer.exe 启动失败：{}", e));

    // shell 读 .lnk 是异步的，立刻删会让它找不到目标：过几秒再清理这个临时文件
    std::thread::spawn(move || {
        std::thread::sleep(std::time::Duration::from_secs(5));
        let _ = std::fs::remove_file(&link);
    });
    result
}

/// 用系统默认浏览器打开链接（整合包更新地址）。只接受 http/https，
/// 免得清单里的任意字符串被当成命令或本地路径执行。
pub fn open_url(url: &str) -> Result<(), String> {
    let trimmed = validate_update_url(url)?;

    // explorer.exe 会按当前登录用户的令牌打开默认浏览器，提权进程也不会把浏览器带成管理员
    std::process::Command::new("explorer.exe")
        .arg(trimmed)
        .spawn()
        .map(|_| ())
        .map_err(|e| format!("打开链接失败：{}", e))
}

/// 校验更新链接并返回去掉首尾空白的地址。
///
/// 只接受干净的 http/https 地址：清单来自整合包作者，空白、引号、控制字符或
/// 命令行元字符可能被 explorer.exe 当成参数分隔或命令行开关，不能原样交出去。
fn validate_update_url(url: &str) -> Result<&str, String> {
    let trimmed = url.trim();
    let lower = trimmed.to_ascii_lowercase();
    let scheme_len = if lower.starts_with("https://") {
        "https://".len()
    } else if lower.starts_with("http://") {
        "http://".len()
    } else {
        return Err("更新链接必须是 http/https 地址".to_string());
    };
    if trimmed.len() <= scheme_len {
        return Err("更新链接缺少主机名".to_string());
    }
    if trimmed.chars().any(|ch| {
        ch.is_control()
            || ch.is_whitespace()
            || matches!(ch, '"' | '\'' | '\\' | '<' | '>' | '|' | '^' | '`')
    }) {
        return Err("更新链接包含非法字符".to_string());
    }
    Ok(trimmed)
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

/// 按 MSVC 命令行解析规则给单个参数加引号
pub fn quote_arg(arg: &str) -> String {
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
/// `show_window`：提权后的子进程要不要显示窗口。界面模式必须为 true，
/// 否则安装器窗口会被 ShellExecute 的 SW_HIDE 一起藏起来。
pub fn relaunch_elevated_wait(arguments: &str, show_window: bool) -> Result<i32, String> {
    #[cfg(windows)]
    {
        use windows::Win32::Foundation::{CloseHandle, HANDLE};
        // WaitForSingleObject 的「永不超时」
        const INFINITE: u32 = 0xFFFF_FFFF;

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
        use windows::Win32::UI::WindowsAndMessaging::{SW_HIDE, SW_SHOWNORMAL};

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
            nShow: if show_window {
                SW_SHOWNORMAL.0
            } else {
                SW_HIDE.0
            },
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
            // 父进程只是「提权跳板」：子进程跑多久就等多久，退出码必须如实传回去。
            // 提前放弃会让自动更新以为装完了，子进程却还在写文件。
            WaitForSingleObject(handle, INFINITE);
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
        let _ = (arguments, show_window);
        Err("当前平台不支持提权安装".into())
    }
}

/// 词法归一化路径：解析 `.` 与 `..`（不访问文件系统，目录可以还不存在）
fn lexical_normalize(path: &Path) -> PathBuf {
    use std::path::Component;

    let mut out = PathBuf::new();
    for component in path.components() {
        match component {
            Component::CurDir => {}
            Component::ParentDir => match out.components().next_back() {
                Some(Component::Normal(_)) => {
                    out.pop();
                }
                // 根目录之上没有上一级，留在根上
                Some(Component::RootDir | Component::Prefix(_)) => {}
                _ => out.push(".."),
            },
            other => out.push(other.as_os_str()),
        }
    }
    out
}

/// path 是否位于 base 之下：先词法归一化（`..` 不能把 Program Files 变成别处，也不能反过来），
/// 再按路径分量不区分大小写比较，避免 "Program FilesX" 被当成在 Program Files 下。
fn path_starts_with_dir(path: &Path, base: &Path) -> bool {
    fn parts(path: &Path) -> Vec<String> {
        lexical_normalize(path)
            .components()
            .map(|c| c.as_os_str().to_string_lossy().to_lowercase())
            .collect()
    }

    let base_parts = parts(base);
    if base_parts.is_empty() {
        return false;
    }
    parts(path).starts_with(&base_parts)
}

#[cfg(windows)]
fn is_under_program_files(path: &Path) -> bool {
    let Some(pf) = program_files_dir() else {
        return false;
    };
    path_starts_with_dir(path, &pf)
}

#[cfg(not(windows))]
fn is_under_program_files(_path: &Path) -> bool {
    false
}

/// 卸载注册项的子键名（写入与删除共用）
#[cfg(windows)]
fn uninstall_subkey() -> String {
    format!(
        "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{}",
        CONFIG.name
    )
}

/// 归一化目录字符串用于注册表 InstallLocation 比较：正反斜杠等价、解析 `.`/`..`、
/// 去掉尾随分隔符、忽略大小写。与 Installer/nsis/path_helpers.nsh 的规则保持一致。
fn normalize_install_dir(raw: &str) -> String {
    let replaced = raw.trim().replace('/', "\\");
    if replaced.is_empty() {
        return String::new();
    }
    let has_root = replaced.starts_with('\\');
    let mut parts: Vec<&str> = Vec::new();
    for part in replaced.split('\\') {
        match part {
            "" | "." => {}
            ".." => match parts.last() {
                Some(last) if *last != ".." && !last.ends_with(':') => {
                    parts.pop();
                }
                Some(_) => {}
                None if !has_root => parts.push(".."),
                None => {}
            },
            other => parts.push(other),
        }
    }
    let mut text = parts.join("\\");
    if has_root {
        text.insert(0, '\\');
    }
    text.to_lowercase()
}

/// 注册表里的 InstallLocation 是否指向 root 这个安装目录
fn same_install_dir(install_location: &str, root: &Path) -> bool {
    let left = normalize_install_dir(install_location);
    !left.is_empty() && left == normalize_install_dir(&root.to_string_lossy())
}

/// 只删除指向本次安装目录的卸载注册项。
///
/// 两个 hive 都看一遍（安装时可能写的是 HKCU 也可能是 HKLM），但机器上可能残留
/// 另一次安装（或测试）的条目，不能把别人的「应用和功能」记录一起删掉。
#[cfg(windows)]
fn remove_uninstall_entry(root: &Path) {
    use windows::Win32::System::Registry::{RegDeleteTreeW, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};

    let wide = to_wide(&uninstall_subkey());
    for hive in [HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE] {
        let Some(location) = read_install_location(hive) else {
            continue;
        };
        if !same_install_dir(&location, root) {
            continue;
        }
        let code = unsafe { RegDeleteTreeW(hive, windows::core::PCWSTR(wide.as_ptr())) };
        // 键本来就不存在（已经被删过）不算失败
        if code.0 != 0 && code.0 != 2 {
            eprintln!("[installer] 无法删除卸载注册项（错误码 {}）", code.0);
        }
    }
}

#[cfg(not(windows))]
fn remove_uninstall_entry(_root: &Path) {}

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

/// 机器级卸载项（HKLM）是否指向 root 这个安装目录。
/// 读 HKLM 普通用户也有权限，用它决定卸载时要不要提权；
/// 只认 InstallLocation 对得上的条目，别处残留的机器级记录不该让用户级卸载也弹 UAC。
#[cfg(windows)]
pub fn machine_uninstall_entry_matches(root: &Path) -> bool {
    use windows::Win32::System::Registry::HKEY_LOCAL_MACHINE;

    read_install_location(HKEY_LOCAL_MACHINE)
        .is_some_and(|location| same_install_dir(&location, root))
}

#[cfg(not(windows))]
pub fn machine_uninstall_entry_matches(_root: &Path) -> bool {
    false
}

#[cfg(windows)]
fn known_folder_path(
    folder_id: &windows::core::GUID,
) -> Result<PathBuf, Box<dyn std::error::Error>> {
    use windows::Win32::System::Com::CoTaskMemFree;
    use windows::Win32::UI::Shell::{SHGetKnownFolderPath, KNOWN_FOLDER_FLAG};

    let path = unsafe { SHGetKnownFolderPath(folder_id, KNOWN_FOLDER_FLAG(0), None)? };
    let text = unsafe { path.to_string() };
    // SHGetKnownFolderPath 返回的缓冲区由调用方用 CoTaskMemFree 释放，否则每次调用都泄漏
    unsafe { CoTaskMemFree(Some(path.as_ptr() as *const core::ffi::c_void)) };
    Ok(PathBuf::from(text?))
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

// =====================================================================
// 整合包支持（供 solo.rs 调用）
// =====================================================================

/// 已安装的 Mofumofu 信息
#[derive(Debug, Clone, serde::Serialize)]
pub struct InstalledMofumofu {
    /// 安装目录
    pub install_location: String,
    /// 发现方式：registry-hkcu / registry-hklm / marker
    pub source: String,
}

/// 读取卸载注册项里的 InstallLocation
#[cfg(windows)]
fn read_install_location(hive: windows::Win32::System::Registry::HKEY) -> Option<String> {
    use windows::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, RegQueryValueExW, KEY_QUERY_VALUE,
    };

    let wide = to_wide(&uninstall_subkey());
    unsafe {
        let mut key = windows::Win32::System::Registry::HKEY::default();
        let code = RegOpenKeyExW(
            hive,
            windows::core::PCWSTR(wide.as_ptr()),
            None,
            KEY_QUERY_VALUE,
            &mut key,
        );
        if code.0 != 0 {
            return None;
        }

        let name = to_wide("InstallLocation");
        // REG_SZ 数据是 UTF-16 字节序列，size 返回的是字节数（含结尾 NUL）
        let mut buffer = vec![0u16; 2048];
        let mut size = (buffer.len() * 2) as u32;
        let status = RegQueryValueExW(
            key,
            windows::core::PCWSTR(name.as_ptr()),
            None,
            None,
            Some(buffer.as_mut_ptr() as *mut u8),
            Some(&mut size),
        );
        let _ = RegCloseKey(key);
        if status.0 != 0 {
            return None;
        }

        let length = (size as usize / 2).saturating_sub(1);
        let text = String::from_utf16_lossy(&buffer[..length])
            .trim()
            .to_string();
        if text.is_empty() {
            None
        } else {
            Some(text)
        }
    }
}

/// 默认安装目录候选：%LOCALAPPDATA%\Programs\Mofumofu 与 %ProgramFiles%\Mofumofu
fn default_install_candidates() -> Vec<PathBuf> {
    let mut candidates = Vec::new();
    if let Some(local) = std::env::var_os("LOCALAPPDATA").filter(|value| !value.is_empty()) {
        candidates.push(PathBuf::from(local).join("Programs").join(CONFIG.name));
    }
    if let Some(pf) = program_files_dir() {
        candidates.push(pf.join(CONFIG.name));
    }
    candidates
}

/// 检测本机是否已安装 Mofumofu。
///
/// 先读卸载注册项（HKCU 与 HKLM 都查）的 InstallLocation；
/// 注册项被安全软件清理掉时，兜底检查默认路径下的安装标记文件。
pub fn detect_installed_mofumofu() -> Option<InstalledMofumofu> {
    #[cfg(windows)]
    {
        use windows::Win32::System::Registry::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};

        if let Some(location) = read_install_location(HKEY_CURRENT_USER) {
            return Some(InstalledMofumofu {
                install_location: location,
                source: "registry-hkcu".into(),
            });
        }
        if let Some(location) = read_install_location(HKEY_LOCAL_MACHINE) {
            return Some(InstalledMofumofu {
                install_location: location,
                source: "registry-hklm".into(),
            });
        }
    }

    for dir in default_install_candidates() {
        if dir.join(INSTALL_MARKER).is_file() {
            return Some(InstalledMofumofu {
                install_location: dir.to_string_lossy().to_string(),
                source: "marker".into(),
            });
        }
    }
    None
}

/// 按当前用户账户在桌面上建一个快捷方式（整合包安装用，名字由调用方给）。
///
/// 与 create_shortcuts 的区别：只写当前用户的桌面，不碰公共桌面与开始菜单，
/// 也不写卸载注册项——整合包不是一次软件安装。
#[cfg(windows)]
pub fn create_user_desktop_shortcut(
    name: &str,
    target_exe: &Path,
    working_dir: &Path,
) -> Result<(), String> {
    use windows::Win32::UI::Shell::FOLDERID_Desktop;

    if !target_exe.is_file() {
        return Err(format!("找不到 {}", target_exe.display()));
    }

    let desktop =
        known_folder_path(&FOLDERID_Desktop).map_err(|e| format!("无法定位桌面目录：{e}"))?;
    let link_path = desktop.join(format!("{}.lnk", sanitize_file_name(name)));
    write_shortcut(&link_path, target_exe, working_dir, "", name)
}

/// 写一个 .lnk：目标、工作目录、命令行参数与描述。参数按 MSVC 规则加引号。
#[cfg(windows)]
fn write_shortcut(
    link_path: &Path,
    target_exe: &Path,
    working_dir: &Path,
    arguments: &str,
    description: &str,
) -> Result<(), String> {
    use windows::core::Interface;
    use windows::Win32::System::Com::{
        CoCreateInstance, CoInitializeEx, CoUninitialize, IPersistFile, CLSCTX_ALL,
        COINIT_APARTMENTTHREADED,
    };
    use windows::Win32::UI::Shell::{IShellLinkW, ShellLink};

    unsafe {
        // CoInitializeEx 成功才配对 CoUninitialize；失败时不能调，否则会破坏线程已有的 COM 状态
        let initialized = CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_ok();
        let result = (|| -> windows::core::Result<()> {
            let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_ALL)?;
            let exe_w = to_wide(&target_exe.to_string_lossy());
            link.SetPath(windows::core::PCWSTR(exe_w.as_ptr()))?;
            // 工作目录指向整合包目录，启动器按 CWD 找资源时才不会落到桌面
            let dir_w = to_wide(&working_dir.to_string_lossy());
            link.SetWorkingDirectory(windows::core::PCWSTR(dir_w.as_ptr()))?;
            if !arguments.is_empty() {
                let args_w = to_wide(arguments);
                link.SetArguments(windows::core::PCWSTR(args_w.as_ptr()))?;
            }
            let desc_w = to_wide(description);
            link.SetDescription(windows::core::PCWSTR(desc_w.as_ptr()))?;
            let persist: IPersistFile = link.cast()?;
            let path_w = to_wide(&link_path.to_string_lossy());
            persist.Save(windows::core::PCWSTR(path_w.as_ptr()), true)?;
            Ok(())
        })();
        if initialized {
            CoUninitialize();
        }
        result.map_err(|e| e.to_string())
    }
}

#[cfg(not(windows))]
pub fn create_user_desktop_shortcut(
    _name: &str,
    _target_exe: &Path,
    _working_dir: &Path,
) -> Result<(), String> {
    Ok(())
}

/// 快捷方式文件名：非法文件名字符替换为 _
fn sanitize_file_name(name: &str) -> String {
    let mut result = String::with_capacity(name.len());
    for ch in name.chars() {
        if matches!(ch, '\\' | '/' | ':' | '*' | '?' | '"' | '<' | '>' | '|') {
            result.push('_');
        } else {
            result.push(ch);
        }
    }
    let trimmed = result.trim().to_string();
    if trimmed.is_empty() {
        CONFIG.name.to_string()
    } else {
        trimmed
    }
}

// ---------------------------------------------------------------------------
// NSIS 内核
// ---------------------------------------------------------------------------

/// 追加在壳 exe 尾部的数据块：正式包里只有一个文件——NSIS 内核
pub struct EmbeddedPayload {
    exe: PathBuf,
    payload_offset: u64,
    files: Vec<PayloadFile>,
    /// 装完后占用的字节数（构建期由 pack_kernel.py 写进索引）
    installed_size: u64,
}

/// 内核来源：正式包里在自身 exe 尾部，开发构建放在 exe 同级的 kernel/ 目录
enum KernelSource {
    Embedded {
        exe: PathBuf,
        offset: u64,
        size: u64,
    },
    File(PathBuf),
}

fn kernel_source() -> Option<KernelSource> {
    if let Some(embedded) = embedded_payload() {
        for file in &embedded.files {
            if file.path == Path::new(KERNEL_NAME) {
                return Some(KernelSource::Embedded {
                    exe: embedded.exe.clone(),
                    offset: embedded.payload_offset + file.offset,
                    size: file.size,
                });
            }
        }
    }

    let exe = std::env::current_exe().ok()?;
    let candidate = exe.parent()?.join("kernel").join(KERNEL_NAME);
    candidate.is_file().then_some(KernelSource::File(candidate))
}

/// 把尾随块里的内核写到目标路径
fn extract_kernel(exe: &Path, offset: u64, size: u64, target: &Path) -> std::io::Result<()> {
    let mut source = std::fs::File::open(exe)?;
    source.seek(SeekFrom::Start(offset))?;
    let mut out = std::fs::File::create(target)?;
    let written = std::io::copy(&mut (&mut source).take(size), &mut out)?;
    if written != size {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            format!("安装内核数据不完整（应为 {size} 字节，实际 {written} 字节）"),
        ));
    }
    out.flush()?;
    Ok(())
}

/// 内核的工作目录：内核 exe 与进度文件都放这里，结束（无论成败）时整个删掉。
///
/// 内核必须在临时目录里运行：它启动时要把自己的插件释放到临时目录。
struct KernelWorkspace {
    dir: PathBuf,
    kernel: PathBuf,
    status: PathBuf,
}

impl KernelWorkspace {
    fn create() -> Result<Self, String> {
        let dir = std::env::temp_dir().join(format!("mofumofu-setup-{}", std::process::id()));
        std::fs::create_dir_all(&dir).map_err(|e| format!("无法创建临时目录：{}", e))?;

        let kernel = dir.join(KERNEL_NAME);
        match kernel_source() {
            Some(KernelSource::Embedded { exe, offset, size }) => {
                extract_kernel(&exe, offset, size, &kernel)
                    .map_err(|e| format!("无法释放安装内核：{}", e))?;
            }
            Some(KernelSource::File(path)) => {
                std::fs::copy(&path, &kernel).map_err(|e| format!("无法复制安装内核：{}", e))?;
            }
            None => return Err("未找到安装内核（安装器未内嵌 NSIS 内核），请重新下载安装器".into()),
        }

        let status = dir.join("status.txt");
        Ok(Self {
            dir,
            kernel,
            status,
        })
    }
}

impl Drop for KernelWorkspace {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

/// 静默运行内核，轮询进度文件回传百分比，返回内核退出码
fn run_kernel(
    workspace: &KernelWorkspace,
    root: &Path,
    scope: IntegrationScope,
    files: bool,
    integrate: bool,
    shortcuts: bool,
    on_progress: &mut dyn FnMut(ProgressPayload),
) -> Result<i32, String> {
    let mut command = std::process::Command::new(&workspace.kernel);
    command
        .arg("/S")
        .env("MOFUMOFU_INSTDIR", root)
        .env(
            "MOFUMOFU_SCOPE",
            match scope {
                IntegrationScope::User => "user",
                IntegrationScope::Machine => "machine",
            },
        )
        .env("MOFUMOFU_FILES", if files { "1" } else { "0" })
        .env("MOFUMOFU_INTEGRATE", if integrate { "1" } else { "0" })
        .env("MOFUMOFU_SHORTCUTS", if shortcuts { "1" } else { "0" })
        .env("MOFUMOFU_STATUS", &workspace.status);

    let mut child = command
        .spawn()
        .map_err(|e| format!("无法启动安装内核：{}", e))?;

    let span = (COPY_PERCENT_END - COPY_PERCENT_START) as u64;
    let mut last_percent = 0u8;
    loop {
        match child.try_wait() {
            Ok(Some(status)) => return Ok(status.code().unwrap_or(-1)),
            Ok(None) => {}
            Err(e) => return Err(format!("等待安装内核失败：{}", e)),
        }

        if let Ok(text) = std::fs::read_to_string(&workspace.status) {
            if let Ok(kernel_percent) = text.trim().parse::<u8>() {
                let kernel_percent = kernel_percent.min(100);
                let percent = COPY_PERCENT_START + ((kernel_percent as u64 * span) / 100) as u8;
                if percent > last_percent {
                    last_percent = percent;
                    on_progress(ProgressPayload {
                        percent,
                        message: if kernel_percent >= 100 {
                            "注册卸载信息…".into()
                        } else {
                            "复制程序文件…".into()
                        },
                    });
                }
            }
        }

        std::thread::sleep(std::time::Duration::from_millis(200));
    }
}

/// 只补系统集成（卸载注册项 + 快捷方式），不碰程序文件：内核的「只集成」模式。
///
/// 提权进程只放文件时由发起安装的用户进程调用：注册项与快捷方式必须写在用户自己的
/// HKCU 与桌面上，提权进程（可能是另一个管理员账户）去写会落到管理员那边。
pub fn integrate_with_kernel(target_dir: &str, shortcuts: bool) -> InstallReport {
    let root = normalize_root(Path::new(target_dir));
    if !root.join(CONFIG.exe_name).is_file() {
        return fail(format!(
            "{} 里没有 {}，无法补写卸载信息",
            root.display(),
            CONFIG.exe_name
        ));
    }

    let workspace = match KernelWorkspace::create() {
        Ok(workspace) => workspace,
        Err(e) => return fail(e),
    };

    let scope = scope_for(&root);
    let code = match run_kernel(
        &workspace,
        &root,
        scope,
        false,
        true,
        shortcuts,
        &mut |_| {},
    ) {
        Ok(code) => code,
        Err(e) => return fail(e),
    };

    let message = format!("已补写 {} 的卸载信息与快捷方式", root.display());
    match code {
        0 => InstallReport {
            success: true,
            message,
            warning: None,
        },
        KERNEL_EXIT_INTEGRATE_FAILED => InstallReport {
            success: true,
            message,
            warning: Some("未能写入卸载注册项或快捷方式".into()),
        },
        other => fail(format!("安装内核执行失败（退出码 {other}）")),
    }
}

/// 清理旧文件时必须留下的：NSIS 卸载器与安装标记
fn is_protected(rel: &str) -> bool {
    rel.eq_ignore_ascii_case(UNINSTALLER_NAME) || rel.eq_ignore_ascii_case(INSTALL_MARKER)
}

/// 权限模型的回归测试：默认用户级安装不弹 UAC，只有 Program Files 才提权。
#[cfg(test)]
mod permission_tests {
    use super::*;
    use std::path::{Path, PathBuf};

    /// 测试只能在仓库里写：target 目录已被 git 忽略。
    fn workspace_temp(name: &str) -> PathBuf {
        let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("target")
            .join("permission-tests")
            .join(name);
        std::fs::create_dir_all(&dir).expect("创建测试目录");
        dir
    }

    #[test]
    fn default_install_path_is_user_scope() {
        let path = default_install_path();
        assert!(
            path.to_lowercase()
                .ends_with(&format!("programs\\{}", CONFIG.name.to_lowercase())),
            "默认路径应落在 %LOCALAPPDATA%\\Programs 下：{path}"
        );
        assert_eq!(scope_for(Path::new(&path)), IntegrationScope::User);

        // needs_elevation 必须与"最近的已存在父目录能不能写"一致。
        // 受限沙箱里仓库外的目录可能写不进去，那种情况下两者都应为 true；
        // 正常机器上默认目录可写，两者都应为 false（也就是全程不弹 UAC）。
        let mut nearest = PathBuf::from(&path);
        while !nearest.is_dir() {
            if !nearest.pop() {
                break;
            }
        }

        assert_eq!(
            needs_elevation(Path::new(&path)),
            !is_writable_dir(&nearest),
            "提权判定与实际可写性不一致：{}",
            nearest.display()
        );
    }

    #[test]
    fn workspace_directory_is_user_scope_and_writable() {
        let dir = workspace_temp("user-scope");
        assert_eq!(scope_for(&dir), IntegrationScope::User);
        assert!(!needs_elevation(&dir));

        // 目录还不存在时，应往上找到已存在的可写父目录
        let deep = dir.join("a").join("b").join("c");
        assert!(!needs_elevation(&deep));
    }

    #[test]
    fn program_files_is_machine_scope() {
        let Some(pf) = program_files_dir() else {
            return;
        };

        let target = pf.join(CONFIG.name);
        assert_eq!(scope_for(&target), IntegrationScope::Machine);

        // 用户手输的路径大小写可能不同：c:\program files\... 也必须算机器级，
        // 否则会写进 HKCU 与个人桌面，装出来的并不是机器级安装。
        let shouted = PathBuf::from(pf.to_string_lossy().to_uppercase()).join(CONFIG.name);
        assert_eq!(
            scope_for(&shouted),
            IntegrationScope::Machine,
            "Program Files 判定必须忽略大小写：{}",
            shouted.display()
        );
    }

    #[test]
    fn program_files_needs_elevation_for_normal_user() {
        let Some(pf) = program_files_dir() else {
            return;
        };
        if is_elevated() {
            // 管理员进程本来就能写 Program Files
            return;
        }

        assert!(
            needs_elevation(&pf.join(CONFIG.name)),
            "非管理员装进 Program Files 必须提权"
        );
    }

    #[test]
    fn quote_arg_follows_msvc_rules() {
        assert_eq!(quote_arg("simple"), "simple");
        assert_eq!(quote_arg(""), "\"\"");
        assert_eq!(
            quote_arg("C:\\Program Files\\Mofumofu"),
            "\"C:\\Program Files\\Mofumofu\""
        );
        assert_eq!(quote_arg("a\"b"), "\"a\\\"b\"");
        // 结尾反斜杠在引号前要翻倍，否则会转义掉收尾引号
        assert_eq!(quote_arg("C:\\my dir\\"), "\"C:\\my dir\\\\\"");
    }

    #[test]
    fn current_user_account_is_domain_qualified() {
        let Some(account) = current_user_account() else {
            return;
        };

        assert!(!account.trim().is_empty());
        if std::env::var("USERDOMAIN")
            .map(|d| !d.trim().is_empty())
            .unwrap_or(false)
        {
            assert!(
                account.contains('\\'),
                "有域信息时应返回 DOMAIN\\user：{account}"
            );
        }
    }
}

/// 第三轮审计补充：路径范围、卸载注册项匹配、旧文件清理、更新链接校验
#[cfg(test)]
mod audit_tests {
    use super::*;

    fn audit_temp(name: &str) -> PathBuf {
        let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("target")
            .join("audit-tests")
            .join(format!("{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).expect("创建测试目录");
        dir
    }

    #[test]
    fn program_files_scope_normalizes_dotdot_and_case() {
        let pf = Path::new(r"C:\Program Files");
        assert!(path_starts_with_dir(
            Path::new(r"C:\Program Files\Mofumofu"),
            pf
        ));
        // Windows 不区分大小写，正反斜杠等价
        assert!(path_starts_with_dir(
            Path::new(r"c:\program files\mofumofu"),
            pf
        ));
        assert!(path_starts_with_dir(
            Path::new("C:/Program Files/Mofumofu"),
            pf
        ));
        // 从 Program Files 出去又绕回来，实际仍在 Program Files 下
        assert!(path_starts_with_dir(
            Path::new(r"C:\Program Files\..\Program Files\Mofumofu"),
            pf
        ));
        assert!(path_starts_with_dir(
            Path::new(r"C:\Users\Public\..\..\Program Files\Mofumofu"),
            pf
        ));
        // 从 Program Files 用 .. 逃到别处：不能算机器级安装
        assert!(!path_starts_with_dir(
            Path::new(r"C:\Program Files\..\Users\Public\Mofumofu"),
            pf
        ));
        assert!(!path_starts_with_dir(
            Path::new(r"C:\Users\Public\..\..\Program FilesX\Mofumofu"),
            pf
        ));
        assert!(!path_starts_with_dir(
            Path::new(r"C:\Program FilesX\Mofumofu"),
            pf
        ));
        assert!(!path_starts_with_dir(
            Path::new(r"D:\Program Files\Mofumofu"),
            pf
        ));
        // 空基准不能匹配任何路径（否则整机都会被判成机器级安装）
        assert!(!path_starts_with_dir(
            Path::new(r"C:\Program Files\Mofumofu"),
            Path::new("")
        ));
    }

    #[test]
    fn scope_for_normalizes_dotdot_before_program_files_check() {
        // 带 .. 的路径必须按实际落点判定集成范围，否则会写错 hive / 该提权的不提权
        assert_eq!(
            scope_for(Path::new(r"C:\Program Files\..\Users\Public\Mofumofu")),
            IntegrationScope::User
        );
        assert_eq!(
            scope_for(Path::new(r"C:\Users\Public\..\..\Program Files\Mofumofu")),
            IntegrationScope::Machine
        );
    }

    #[cfg(windows)]
    #[test]
    fn normalize_root_converts_forward_slashes() {
        // 界面允许用户输入正斜杠路径；内核的 SetOutPath 只认反斜杠
        assert_eq!(
            normalize_root(Path::new("C:/Program Files/Mofumofu")),
            PathBuf::from(r"C:\Program Files\Mofumofu")
        );
        assert_eq!(
            normalize_root(Path::new(r"D:\Games\Mofumofu")),
            PathBuf::from(r"D:\Games\Mofumofu")
        );
    }

    #[test]
    fn install_location_matching_normalizes_trailing_slash_and_case() {
        let root = Path::new(r"C:\Program Files\Mofumofu");
        assert!(same_install_dir(r"C:\Program Files\Mofumofu\", root));
        assert!(same_install_dir(r"c:\program files\mofumofu", root));
        assert!(same_install_dir("C:/Program Files/Mofumofu/", root));
        assert!(same_install_dir(r"C:\Program Files\Sub\..\Mofumofu", root));

        // 同前缀的另一目录、空值、盘符根都不能算同一个安装
        assert!(!same_install_dir(r"C:\Program Files\Mofumofu2", root));
        assert!(!same_install_dir(
            r"C:\Program Files\Mofumofu\..\Other",
            root
        ));
        assert!(!same_install_dir("", root));
        assert!(!same_install_dir("   ", root));
        assert!(same_install_dir(r"C:\", Path::new(r"C:\")));
        assert!(!same_install_dir(r"C:\", root));
    }

    #[test]
    fn stale_cleanup_compares_case_insensitively() {
        let root = audit_temp("stale");
        std::fs::write(root.join("A.dll"), b"new").unwrap();
        std::fs::write(root.join("old.txt"), b"old").unwrap();
        std::fs::write(root.join("keep.txt"), b"keep").unwrap();

        // 旧清单写 a.dll、新清单写 A.dll：Windows 上是同一个文件，不能当残留删掉
        let removed = remove_stale_files(
            &root,
            &["a.dll".into(), "old.txt".into()],
            &["A.dll".into(), "keep.txt".into()],
        );
        assert_eq!(removed, 1, "只应删掉真正不在新清单里的旧文件");
        assert!(
            root.join("A.dll").is_file(),
            "新清单里的文件不能被当成旧残留删掉"
        );
        assert!(!root.join("old.txt").exists());
        assert!(root.join("keep.txt").is_file());
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn update_url_rejects_command_characters() {
        assert_eq!(
            validate_update_url("  https://github.com/owner/repo/releases  ").unwrap(),
            "https://github.com/owner/repo/releases"
        );
        assert!(validate_update_url("http://example.com/pack?a=1&b=2#top").is_ok());
        assert!(validate_update_url("HTTPS://example.com/ok").is_ok());

        for bad in [
            "javascript:alert(1)",
            "file:///C:/Windows/System32/calc.exe",
            "https://",
            "https://example.com/a b",
            "https://example.com/a\" & calc.exe",
            "https://example.com/a\nb",
            "https://example.com/a\tb",
            "https://example.com/a'calc",
            "https://example.com/a|calc",
            "https://example.com/a<calc",
        ] {
            assert!(
                validate_update_url(bad).is_err(),
                "应当拒绝危险链接：{bad:?}"
            );
        }
    }
}
