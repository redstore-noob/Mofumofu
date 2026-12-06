//! Mofumofu 安装器 —— Tauri 命令层
//!
//! 前端通过 `invoke` 调用这里的命令，安装进度通过事件回传。

use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};

use tauri::{AppHandle, Emitter, Manager, Window};

mod installer;
mod solo;

use crate::installer::{InstallOptions, InstallReport, ProgressPayload};
use crate::solo::{
    SoloDownloadProgress, SoloDownloadReport, SoloInstallOptions, SoloInstallReport, SoloProgress,
    SoloStatus,
};

/// 命令行选项
#[derive(Debug, Default, Clone)]
pub struct CliOptions {
    /// 不开窗口，直接安装（或直接卸载）
    pub silent: bool,
    /// 安装 / 卸载目录，缺省用默认安装目录（卸载时缺省取卸载程序所在目录）
    pub dir: Option<String>,
    /// 动手前先等这个进程退出（启动器自己，或未提权的卸载程序）
    pub wait_pid: Option<u32>,
    /// 安装完成后启动主程序
    pub launch: bool,
    /// 不创建快捷方式（自动化验证用）
    pub no_shortcuts: bool,
    /// 卸载模式
    pub uninstall: bool,
    /// 只补写卸载注册项与快捷方式（必须提权），不碰程序文件
    pub register_only: bool,
    /// 本进程是提权重开的子进程：不能再申请一次，否则提权失败会无限套娃
    pub elevated: bool,
    /// 提权子进程只复制程序文件，不做系统集成（注册项 / 快捷方式留给发起安装的用户进程）
    pub files_only: bool,
    /// 发起安装的用户账户（提权后可能是另一个管理员账户），用来把文件权限还给他
    pub owner: Option<String>,
    /// 外部整合包 ZIP 路径：不给就用安装器自身尾部的内嵌载荷
    pub solo_package: Option<String>,
}

/// 解析命令行，支持 `--key value` 与 `--key=value` 两种写法
pub fn parse_cli<I: IntoIterator<Item = String>>(args: I) -> CliOptions {
    let mut options = CliOptions::default();
    let mut args = args.into_iter();
    while let Some(arg) = args.next() {
        let (key, inline) = match arg.split_once('=') {
            Some((key, value)) => (key.to_string(), Some(value.to_string())),
            None => (arg, None),
        };
        match key.as_str() {
            "--silent" | "/S" => options.silent = true,
            "--launch" => options.launch = true,
            "--no-shortcuts" => options.no_shortcuts = true,
            "--uninstall" | "/U" => options.uninstall = true,
            "--register-only" => options.register_only = true,
            "--elevated" => options.elevated = true,
            "--files-only" => options.files_only = true,
            "--owner" => options.owner = inline.or_else(|| args.next()),
            "--solo-package" => options.solo_package = inline.or_else(|| args.next()),
            "--dir" => options.dir = inline.or_else(|| args.next()),
            "--wait-pid" => {
                options.wait_pid = inline.or_else(|| args.next()).and_then(|v| v.parse().ok());
            }
            _ => {}
        }
    }
    options
}

/// 当前进程是不是安装目录里的卸载程序（uninstall.exe）
pub fn is_uninstaller_exe() -> bool {
    installer::is_uninstaller_exe()
}

/// 无窗口模式：卸载，或静默安装。返回退出码；都不需要时返回 None，交给 Tauri 界面。
pub fn run_headless(options: &CliOptions) -> Option<i32> {
    if options.uninstall {
        return Some(run_uninstall(options));
    }
    if options.register_only {
        return Some(run_register_only(options));
    }
    if !options.silent {
        return None;
    }

    // 启动器要先退出，否则覆盖正在运行的 exe 会失败
    if let Some(pid) = options.wait_pid {
        installer::wait_for_process(pid);
    }

    let dir = options
        .dir
        .clone()
        .unwrap_or_else(installer::default_install_path);
    // 空目录会被当成相对路径，装到当前工作目录去，必须挡住
    if dir.trim().is_empty() {
        eprintln!("[installer] 安装目录不能为空");
        return Some(1);
    }
    let root = PathBuf::from(&dir);

    let owner = options.owner.clone().or_else(installer::current_user_account);
    let install_options = InstallOptions {
        shortcuts: !options.no_shortcuts,
        files_only: options.files_only,
        owner: owner.clone(),
    };

    // 目标目录当前用户写不进去（典型是 Program Files）：提权后只复制文件。
    // 用户级集成回到本进程用普通令牌写；机器级集成（HKLM + 公共快捷方式）由提权子进程写。
    // --launch 照传：launch_app 会用 explorer.exe 以普通用户令牌拉起启动器，不会让它变成管理员进程。
    if installer::needs_elevation(&root)
        && !installer::is_elevated()
        && !installer::skip_elevation()
        && !options.files_only
    {
        let mut arguments = format!(
            "--silent --files-only --dir {}",
            installer::quote_arg(&dir)
        );
        if let Some(owner) = &owner {
            arguments.push_str(&format!(" --owner {}", installer::quote_arg(owner)));
        }
        if let Some(pid) = options.wait_pid {
            arguments.push_str(&format!(" --wait-pid {}", pid));
        }
        let code = match installer::relaunch_elevated_wait(&arguments) {
            Ok(code) => code,
            Err(e) => {
                eprintln!("[installer] {}", e);
                return Some(1);
            }
        };
        if code != 0 {
            eprintln!("[installer] 提权安装失败（退出码 {}）", code);
            return Some(code);
        }

        let scope = installer::scope_for(&root);
        if scope == installer::IntegrationScope::User {
            let report = installer::integrate(&root, scope, !options.no_shortcuts, &mut |_| {});
            if !report.success {
                eprintln!("[installer] {}", report.message);
                return Some(1);
            }
        }

        if options.launch {
            if let Err(e) = installer::launch_app(&root) {
                eprintln!("[installer] {}", e);
            }
        }
        return Some(0);
    }

    let mut report = installer::install(&dir, install_options, &mut |_| {});
    if !report.success {
        eprintln!("[installer] {}", report.message);
        return Some(1);
    }

    // 机器级安装的注册项 / 快捷方式被拦下时申请管理员权限补写（写 HKLM 与公共位置）。
    // 用户级安装不补：提权进程写的是管理员自己的 HKCU 与桌面，补了反而让用户删不掉。
    if report.warning.is_some()
        && !installer::is_elevated()
        && installer::scope_for(&root) == installer::IntegrationScope::Machine
    {
        let arguments = format!(
            "--silent --register-only --dir {}",
            installer::quote_arg(&dir)
        );
        if let Ok(0) = installer::relaunch_elevated_wait(&arguments) {
            report.warning = None;
        }
    }

    if options.launch {
        if let Err(e) = installer::launch_app(&root) {
            eprintln!("[installer] {}", e);
        }
    }
    Some(0)
}

/// 只补写卸载注册项与快捷方式。机器级（HKLM + 公共快捷方式）必须提权，用户级直接写。
fn run_register_only(options: &CliOptions) -> i32 {
    let Some(dir) = options.dir.clone().filter(|d| !d.trim().is_empty()) else {
        eprintln!("[installer] --register-only 需要同时给 --dir");
        return 1;
    };
    let root = PathBuf::from(&dir);
    let scope = installer::scope_for(&root);

    if scope == installer::IntegrationScope::Machine && !installer::is_elevated() {
        let arguments = format!(
            "--silent --register-only --dir {}",
            installer::quote_arg(&dir)
        );
        return match installer::relaunch_elevated_wait(&arguments) {
            Ok(0) => 0,
            Ok(code) => {
                eprintln!("[installer] 提权补写失败（退出码 {}）", code);
                1
            }
            Err(e) => {
                eprintln!("[installer] {}", e);
                1
            }
        };
    }

    let report = installer::integrate(&root, scope, !options.no_shortcuts, &mut |_| {});
    if !report.success {
        eprintln!("[installer] {}", report.message);
        return 1;
    }
    0
}

/// 卸载模式：「应用和功能」里的 UninstallString 不带参数，卸载程序就在安装目录里
fn run_uninstall(options: &CliOptions) -> i32 {
    let root = match options.dir.clone() {
        Some(dir) if !dir.trim().is_empty() => PathBuf::from(dir),
        _ => std::env::current_exe()
            .ok()
            .and_then(|exe| exe.parent().map(PathBuf::from))
            .unwrap_or_else(|| PathBuf::from(".")),
    };

    if !options.silent && !installer::confirm_uninstall(&root) {
        return 0;
    }

    // 提权续跑时先等原来的卸载程序退出，否则它自己删不掉
    if let Some(pid) = options.wait_pid {
        installer::wait_for_process(pid);
    }

    // 卸载项写在 HKLM（提权补写过 / 装进 Program Files）时同样需要管理员权限才能删掉
    let need_admin = !installer::skip_elevation()
        && (installer::needs_elevation(&root) || installer::machine_uninstall_entry_exists());
    if need_admin && !installer::is_elevated() {
        let arguments = format!(
            "--uninstall --silent --dir \"{}\" --wait-pid {}",
            root.display(),
            std::process::id()
        );
        return match installer::relaunch_elevated(&arguments, false) {
            Ok(()) => 0,
            Err(e) => {
                eprintln!("[installer] {}", e);
                1
            }
        };
    }

    let report = installer::uninstall(&root, &mut |_| {});
    if !report.success {
        eprintln!("[installer] {}", report.message);
        return 1;
    }
    0
}

/// 是否有安装任务正在执行（防止重复启动 / 安装中途被关闭）
static INSTALLING: AtomicBool = AtomicBool::new(false);

/// 线程结束（含 panic 展开）时复位 INSTALLING，避免安装器卡在「安装中」再也点不动
struct InstallingGuard;

impl Drop for InstallingGuard {
    fn drop(&mut self) {
        INSTALLING.store(false, Ordering::SeqCst);
    }
}

/// 应用元数据
#[derive(serde::Serialize)]
struct AppInfo {
    name: &'static str,
    version: &'static str,
    publisher: &'static str,
    /// 命令行用 --dir 指定的安装目录，界面拿它预填输入框
    install_dir: Option<String>,
}

/// 磁盘空间信息
#[derive(serde::Serialize)]
struct DiskInfo {
    free_bytes: u64,
    total_bytes: u64,
    required_bytes: u64,
}

#[tauri::command]
fn app_info(options: tauri::State<'_, CliOptions>) -> AppInfo {
    AppInfo {
        name: installer::CONFIG.name,
        version: installer::CONFIG.version,
        publisher: installer::CONFIG.publisher,
        install_dir: options.dir.clone(),
    }
}

/// 获取默认安装目录
#[tauri::command]
fn default_install_path() -> String {
    installer::default_install_path()
}

/// 目标目录所在卷的空间信息
#[tauri::command]
fn disk_info(path: String) -> DiskInfo {
    let (free, total) = installer::disk_space(&path);
    DiskInfo {
        free_bytes: free,
        total_bytes: total,
        required_bytes: installer::required_size(),
    }
}

/// 打开文件夹选择对话框
#[tauri::command]
async fn browse_folder() -> Option<String> {
    let picked = rfd::AsyncFileDialog::new()
        .set_title("选择安装位置")
        .pick_folder()
        .await?;
    Some(picked.path().to_string_lossy().to_string())
}

/// 开始安装：在后台线程执行，通过事件回传进度
#[tauri::command]
fn start_install(app: AppHandle, path: String) -> Result<(), String> {
    let path = path.trim().to_string();
    if path.is_empty() {
        return Err("安装目录不能为空".into());
    }
    // 连点「开始安装」/「重试」会开出多个安装线程同时写同一目录，必须挡住
    if INSTALLING.swap(true, Ordering::SeqCst) {
        return Err("安装已在进行中".into());
    }

    // 目标目录当前用户写不进去（例如 Program Files）：提权后只复制文件，这个窗口等它跑完。
    // 不提权开第二个窗口：两个实例会抢同一个 WebView2 用户数据目录，第二个会以 0x800700AA 启动失败。
    let root = PathBuf::from(&path);
    let needs_admin = installer::needs_elevation(&root)
        && !installer::is_elevated()
        && !installer::skip_elevation();

    std::thread::spawn(move || {
        let _guard = InstallingGuard;
        let mut emit = |payload: ProgressPayload| {
            let _ = app.emit("install://progress", payload);
        };

        if needs_admin {
            emit(ProgressPayload {
                percent: 5,
                message: "等待管理员授权…".into(),
            });
            let mut arguments = format!(
                "--silent --files-only --dir {}",
                installer::quote_arg(&path)
            );
            if let Some(owner) = installer::current_user_account() {
                arguments.push_str(&format!(" --owner {}", installer::quote_arg(&owner)));
            }
            let code = match installer::relaunch_elevated_wait(&arguments) {
                Ok(code) => code,
                Err(e) => {
                    let _ = app.emit(
                        "install://finished",
                        InstallReport {
                            success: false,
                            message: e,
                            warning: None,
                        },
                    );
                    return;
                }
            };
            if code != 0 {
                let _ = app.emit(
                    "install://finished",
                    InstallReport {
                        success: false,
                        message: format!("提权安装失败（退出码 {}）", code),
                        warning: None,
                    },
                );
                return;
            }

            // 用户级集成由本进程写：提权进程可能是另一个管理员账户，
            // 它写的 HKCU 和桌面都属于管理员，用户自己反而看不到、也删不掉。
            let scope = installer::scope_for(&root);
            let report = if scope == installer::IntegrationScope::User {
                emit(ProgressPayload {
                    percent: 92,
                    message: "注册卸载信息…".into(),
                });
                installer::integrate(&root, scope, true, &mut emit)
            } else {
                InstallReport {
                    success: true,
                    message: format!("已安装到 {}", path),
                    warning: None,
                }
            };
            let _ = app.emit("install://finished", report);
            return;
        }

        // 安装线程 panic 时也要给前端一个失败结果，否则界面永远停在「安装中」
        let mut report = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            installer::install(&path, InstallOptions::default(), &mut emit)
        }))
        .unwrap_or_else(|_| InstallReport {
            success: false,
            message: "安装过程发生内部错误".into(),
            warning: None,
        });

        // 机器级安装的注册项 / 快捷方式被拦下时申请管理员权限补写（写 HKLM 与公共位置）
        if report.success
            && report.warning.is_some()
            && installer::scope_for(&root) == installer::IntegrationScope::Machine
            && !installer::is_elevated()
        {
            emit(ProgressPayload {
                percent: 95,
                message: "等待管理员授权…".into(),
            });
            let arguments = format!(
                "--silent --register-only --dir {}",
                installer::quote_arg(&path)
            );
            if let Ok(0) = installer::relaunch_elevated_wait(&arguments) {
                report.warning = None;
            }
        }

        let _ = app.emit("install://finished", report);
    });
    Ok(())
}

/// 完成后退出安装器（可选启动主程序）
#[tauri::command]
fn finish_install(app: AppHandle, path: Option<String>, launch: bool) -> Result<(), String> {
    if launch {
        if let Some(p) = path {
            let root = PathBuf::from(p);
            if let Err(e) = installer::launch_app(&root) {
                eprintln!("[installer] {}", e);
            }
        }
    }
    app.exit(0);
    Ok(())
}

/// 打开文件选择对话框（挑外部整合包 ZIP）
#[tauri::command]
async fn browse_file() -> Option<String> {
    let picked = rfd::AsyncFileDialog::new()
        .set_title("选择整合包文件")
        .add_filter("整合包", &["zip"])
        .pick_file()
        .await?;
    Some(picked.path().to_string_lossy().to_string())
}

/// 查询整合包状态：有没有载荷、清单摘要、默认目录，以及本机是否已安装 Mofumofu
#[tauri::command]
fn solo_status(
    options: tauri::State<'_, CliOptions>,
    package_path: Option<String>,
) -> SoloStatus {
    // 界面指定的外部包优先，其次用命令行给的 --solo-package
    let explicit = package_path
        .as_deref()
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
        .or_else(|| {
            options
                .solo_package
                .as_deref()
                .map(str::trim)
                .filter(|value| !value.is_empty())
                .map(PathBuf::from)
        });

    let mut status = solo::status(explicit.as_deref());
    // 已安装检测：注册表卸载项优先，默认路径下的安装标记兜底
    if let Some(installed) = installer::detect_installed_mofumofu() {
        status.software_installed = true;
        status.software_path = Some(installed.install_location);
    }
    status
}

/// 从 GitHub Releases 下载整合包（后台线程执行，进度走事件）
#[tauri::command]
async fn solo_download_release(
    app: AppHandle,
    repo: Option<String>,
) -> Result<SoloDownloadReport, String> {
    let handle = app.clone();
    tauri::async_runtime::spawn_blocking(move || {
        let mut emit = |progress: SoloDownloadProgress| {
            let _ = handle.emit("solo://download-progress", progress);
        };
        solo::download_release_pack(repo.as_deref(), &mut emit)
    })
    .await
    .map_err(|e| format!("下载任务异常：{e}"))?
}

/// 整合包安装是否在进行中
static SOLO_INSTALLING: AtomicBool = AtomicBool::new(false);

/// 线程结束（含 panic 展开）时复位 SOLO_INSTALLING
struct SoloInstallingGuard;

impl Drop for SoloInstallingGuard {
    fn drop(&mut self) {
        SOLO_INSTALLING.store(false, Ordering::SeqCst);
    }
}

/// 开始整合包安装：后台线程执行，通过 solo://progress / solo://finished 回传
#[tauri::command]
fn solo_start_install(
    app: AppHandle,
    pack_dir: String,
    package_path: Option<String>,
    create_shortcut: bool,
    launch: bool,
    portable: bool,
) -> Result<(), String> {
    let pack_dir = pack_dir.trim().to_string();
    if pack_dir.is_empty() {
        return Err("整合包安装目录不能为空".into());
    }
    // 连点「开始安装」会开出多个安装线程同时写同一目录，必须挡住
    if SOLO_INSTALLING.swap(true, Ordering::SeqCst) {
        return Err("整合包安装已在进行中".into());
    }

    let package = package_path
        .as_deref()
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(PathBuf::from);

    std::thread::spawn(move || {
        let _guard = SoloInstallingGuard;
        let mut emit = |payload: SoloProgress| {
            let _ = app.emit("solo://progress", payload);
        };
        let options = SoloInstallOptions {
            target_dir: PathBuf::from(pack_dir),
            package_path: package,
            create_shortcut,
            launch_after: launch,
            portable,
        };
        let install_dir = options.target_dir.to_string_lossy().to_string();

        // 安装线程 panic 时也要给前端一个失败结果，否则界面永远停在「安装中」
        let outcome =
            std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| solo::install(&options, &mut emit)));
        let report = match outcome {
            Ok(report) => report,
            Err(_) => SoloInstallReport {
                success: false,
                cancelled: false,
                message: "整合包安装过程发生内部错误".into(),
                warning: None,
                pack_id: String::new(),
                pack_name: String::new(),
                install_dir,
                file_count: 0,
                written_bytes: 0,
                elapsed_ms: 0,
            },
        };
        let _ = app.emit("solo://finished", report);
    });
    Ok(())
}

/// 取消整合包安装：正在释放的文件会按阶段清单回滚
#[tauri::command]
fn solo_cancel() -> Result<(), String> {
    solo::request_cancel();
    Ok(())
}

/// 自绘标题栏：最小化
#[tauri::command]
fn window_minimize(window: Window) -> Result<(), String> {
    window.minimize().map_err(|e| e.to_string())
}

/// 自绘标题栏：关闭（等同于点系统关闭按钮）
#[tauri::command]
fn window_close(window: Window) -> Result<(), String> {
    // 安装中途退出会留下半成品目录，直接拦截
    if INSTALLING.load(Ordering::SeqCst) {
        return Err("安装正在进行，请等待安装完成".into());
    }
    window.close().map_err(|e| e.to_string())
}

pub fn run(options: CliOptions) {
    // 已经有安装器界面在跑就直接退出：两个实例会抢同一个 WebView2 用户数据目录
    if !installer::acquire_single_instance() {
        return;
    }

    // 安全软件把未知程序隔离重跑时会出现两个实例同时初始化 WebView2，
    // 抢不到用户数据目录的那个会以 0x800700AA 直接 panic。
    // 等对方退出后重试，总有一个实例能把窗口建起来。
    const ATTEMPTS: u32 = 3;
    let mut last_error = String::new();
    for attempt in 1..=ATTEMPTS {
        let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            tauri::Builder::default()
                .manage(options.clone())
                .invoke_handler(tauri::generate_handler![
                    app_info,
                    default_install_path,
                    disk_info,
                    browse_folder,
                    browse_file,
                    start_install,
                    finish_install,
                    solo_status,
                    solo_download_release,
                    solo_start_install,
                    solo_cancel,
                    window_minimize,
                    window_close
                ])
                .setup(|app| {
                    if let Some(window) = app.get_webview_window("main") {
                        let handle = app.handle().clone();
                        window.on_window_event(move |event| match event {
                            // Alt+F4 之类的系统关闭请求：安装进行中一律拦下
                            tauri::WindowEvent::CloseRequested { api, .. } => {
                                if INSTALLING.load(Ordering::SeqCst) {
                                    api.prevent_close();
                                }
                            }
                            // 窗口关闭时同步退出进程
                            tauri::WindowEvent::Destroyed => handle.exit(0),
                            _ => {}
                        });
                    }
                    Ok(())
                })
                .run(tauri::generate_context!())
        }));

        match outcome {
            Ok(Ok(())) => return,
            Ok(Err(e)) => {
                eprintln!("[installer] 界面启动失败（第 {} 次）：{}", attempt, e);
                last_error = e.to_string();
            }
            Err(payload) => {
                // panic 负载里带着 Tauri / WebView2 的真实原因，别一律吞成一句话
                let detail = if let Some(text) = payload.downcast_ref::<&str>() {
                    (*text).to_string()
                } else if let Some(text) = payload.downcast_ref::<String>() {
                    text.clone()
                } else {
                    "WebView2 初始化异常".to_string()
                };
                eprintln!("[installer] 界面启动失败（第 {} 次）：{}", attempt, detail);
                last_error = detail;
            }
        }

        if attempt < ATTEMPTS {
            std::thread::sleep(std::time::Duration::from_secs(2));
        }
    }

    // 失败原因不一定是"另一个实例占着用户数据目录"：WebView2 没装、配置目录写不进去也会走到这里，
    // 所以把最后一次的真实错误带上，别让用户去关一个并不存在的窗口。
    eprintln!(
        "[installer] 界面连续 {} 次启动失败：{}。若同时开着其他 Mofumofu 安装器窗口请先关闭；\
         仍然失败时请确认已安装 WebView2 运行时，且当前账户能写入 WebView2 的用户数据目录。",
        ATTEMPTS,
        if last_error.is_empty() { "未知错误".to_string() } else { last_error }
    );
}
