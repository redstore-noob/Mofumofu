//! Mofumofu 安装器 —— Tauri 命令层
//!
//! 前端通过 `invoke` 调用这里的命令，安装进度通过事件回传。

use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};

use tauri::{AppHandle, Emitter, Manager, Window};

mod installer;

use crate::installer::{InstallOptions, InstallReport, ProgressPayload};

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

/// 启动即申请管理员权限。
///
/// 安装器要写 HKLM 卸载项、公共桌面 / 开始菜单快捷方式、Program Files，
/// 这些位置普通用户令牌要么写不进去、要么被安全软件按进程拦截。
/// 以前是「被拦了再补一次提权」，结果用户双击安装器时根本看不到 UAC；
/// 现在在跑任何逻辑之前就用 `runas` 把自己重开一遍，弹窗由系统出。
///
/// 返回 `Some(退出码)`：活已经交给提权进程，本进程立刻退出。
/// 返回 `None`：继续以普通权限往下跑（已提权、用户在 UAC 上点了「否」、或自动化环境主动跳过）。
pub fn elevate_at_startup(options: &CliOptions) -> Option<i32> {
    if options.elevated || installer::is_elevated() || installer::skip_elevation() {
        return None;
    }

    let arguments = installer::self_arguments_elevated();

    // 卸载器要删掉自己：让提权进程等本进程退出，本进程立刻退出。
    // 交互式卸载的确认框由提权进程弹，所以要显示窗口。
    if options.uninstall {
        let arguments = format!("{} --wait-pid {}", arguments, std::process::id());
        return match installer::relaunch_elevated(&arguments, !options.silent) {
            Ok(()) => Some(0),
            Err(e) => {
                eprintln!("[installer] {}", e);
                None
            }
        };
    }

    // 无界面模式（静默安装 / 补写注册项）：等提权进程跑完，退出码原样传出去
    if options.silent || options.register_only {
        return match installer::relaunch_elevated_wait(&arguments) {
            Ok(code) => Some(code),
            Err(e) => {
                eprintln!("[installer] {}", e);
                None
            }
        };
    }

    // 界面模式：窗口交给提权进程，本进程立刻退出。
    // 本进程不初始化 WebView2，所以不会和提权进程抢同一个用户数据目录。
    match installer::relaunch_elevated(&arguments, true) {
        Ok(()) => Some(0),
        Err(e) => {
            eprintln!("[installer] {}", e);
            None
        }
    }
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

    // 装进 Program Files 这类目录需要管理员权限，静默升级没法弹失败框，直接提权重跑。
    // --launch 照传：launch_app 会用 explorer.exe 以普通用户令牌拉起启动器，不会让它变成管理员进程。
    if installer::needs_elevation(&root)
        && !installer::is_elevated()
        && !installer::skip_elevation()
    {
        let mut arguments = format!("--silent --dir \"{}\"", dir);
        if let Some(pid) = options.wait_pid {
            arguments.push_str(&format!(" --wait-pid {}", pid));
        }
        if options.launch {
            arguments.push_str(" --launch");
        }
        return match installer::relaunch_elevated(&arguments, false) {
            Ok(()) => Some(0),
            Err(e) => {
                eprintln!("[installer] {}", e);
                Some(1)
            }
        };
    }

    let install_options = InstallOptions {
        shortcuts: !options.no_shortcuts,
    };
    let mut report = installer::install(&dir, install_options, &mut |_| {});
    if !report.success {
        eprintln!("[installer] {}", report.message);
        return Some(1);
    }

    // 注册项 / 快捷方式被拦下时申请管理员权限补写（写 HKLM 与公共位置）
    if report.warning.is_some() && !installer::is_elevated() {
        let arguments = format!("--silent --register-only --dir \"{}\"", dir);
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

/// 只补写卸载注册项与快捷方式：必须提权（写 HKLM 与公共快捷方式）
fn run_register_only(options: &CliOptions) -> i32 {
    let Some(dir) = options.dir.clone().filter(|d| !d.trim().is_empty()) else {
        eprintln!("[installer] --register-only 需要同时给 --dir");
        return 1;
    };
    let root = PathBuf::from(&dir);

    if !installer::is_elevated() {
        let arguments = format!("--silent --register-only --dir \"{}\"", dir);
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

    let report = installer::integrate(&root, &mut |_| {});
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

    // 目标目录当前用户写不进去（例如 Program Files）：提权后静默安装，这个窗口等它跑完。
    // 不提权开第二个窗口：两个实例会抢同一个 WebView2 用户数据目录，第二个会以 0x800700AA 启动失败。
    let root = PathBuf::from(&path);
    if installer::needs_elevation(&root)
        && !installer::is_elevated()
        && !installer::skip_elevation()
    {
        let arguments = format!("--silent --dir \"{}\"", path);
        std::thread::spawn(move || {
            let _guard = InstallingGuard;
            let _ = app.emit(
                "install://progress",
                ProgressPayload {
                    percent: 5,
                    message: "等待管理员授权…".into(),
                },
            );
            let report = match installer::relaunch_elevated_wait(&arguments) {
                Ok(0) => InstallReport {
                    success: true,
                    message: format!("已安装到 {}", path),
                    warning: None,
                },
                Ok(code) => InstallReport {
                    success: false,
                    message: format!("提权安装失败（退出码 {}）", code),
                    warning: None,
                },
                Err(e) => InstallReport {
                    success: false,
                    message: e,
                    warning: None,
                },
            };
            let _ = app.emit("install://finished", report);
        });
        return Ok(());
    }

    std::thread::spawn(move || {
        let _guard = InstallingGuard;
        let mut emit = |payload: ProgressPayload| {
            let _ = app.emit("install://progress", payload);
        };

        // 安装线程 panic 时也要给前端一个失败结果，否则界面永远停在「安装中」
        let mut report = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            installer::install(&path, InstallOptions::default(), &mut emit)
        }))
        .unwrap_or_else(|_| InstallReport {
            success: false,
            message: "安装过程发生内部错误".into(),
            warning: None,
        });

        // 注册项 / 快捷方式被拦下时申请管理员权限补写（写 HKLM 与公共位置），
        // 成功就把告警清掉，用户在完成页看不到「没写上卸载项」这类提示。
        if report.success && report.warning.is_some() && !installer::is_elevated() {
            let _ = app.emit(
                "install://progress",
                ProgressPayload {
                    percent: 95,
                    message: "等待管理员授权…".into(),
                },
            );
            let arguments = format!("--silent --register-only --dir \"{}\"", path);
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
    for attempt in 1..=ATTEMPTS {
        let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            tauri::Builder::default()
                .manage(options.clone())
                .invoke_handler(tauri::generate_handler![
                    app_info,
                    default_install_path,
                    disk_info,
                    browse_folder,
                    start_install,
                    finish_install,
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
            Ok(Err(e)) => eprintln!("[installer] 界面启动失败（第 {} 次）：{}", attempt, e),
            Err(_) => eprintln!("[installer] 界面启动失败（第 {} 次）：WebView2 初始化异常", attempt),
        }

        if attempt < ATTEMPTS {
            std::thread::sleep(std::time::Duration::from_secs(2));
        }
    }

    eprintln!("[installer] 界面多次启动失败，请关闭其他 Mofumofu 安装器窗口后重试");
}
