//! Mofumofu 安装器 —— Tauri 命令层
//!
//! 前端通过 `invoke` 调用这里的命令，安装进度通过事件回传。

use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};

use tauri::{AppHandle, Emitter, Manager, Window};

mod installer;

use crate::installer::{InstallReport, ProgressPayload};

/// 静默模式命令行（启动器自动更新时用）
#[derive(Debug, Default)]
pub struct CliOptions {
    /// 不开窗口，直接安装
    pub silent: bool,
    /// 安装目录，缺省用默认安装目录
    pub dir: Option<String>,
    /// 安装前先等这个进程退出（启动器自己）
    pub wait_pid: Option<u32>,
    /// 安装完成后启动主程序
    pub launch: bool,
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
            "--dir" => options.dir = inline.or_else(|| args.next()),
            "--wait-pid" => {
                options.wait_pid = inline.or_else(|| args.next()).and_then(|v| v.parse().ok());
            }
            _ => {}
        }
    }
    options
}

/// 静默模式：不创建窗口，直接安装并返回退出码；非静默时返回 None，交给 Tauri 界面。
pub fn run_headless(options: &CliOptions) -> Option<i32> {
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
    // 提权后不再传 --launch：不能让启动器以管理员身份跑起来（它写 %AppData% 会留下权限问题）。
    if installer::needs_elevation(&root) {
        let mut arguments = format!("--silent --dir \"{}\"", dir);
        if let Some(pid) = options.wait_pid {
            arguments.push_str(&format!(" --wait-pid {}", pid));
        }
        return match installer::relaunch_elevated(&arguments) {
            Ok(()) => Some(0),
            Err(e) => {
                eprintln!("[installer] {}", e);
                Some(1)
            }
        };
    }

    let report = installer::install(&dir, &mut |_| {});
    if !report.success {
        eprintln!("[installer] {}", report.message);
        return Some(1);
    }

    if options.launch {
        if let Err(e) = installer::launch_app(&root) {
            eprintln!("[installer] {}", e);
        }
    }
    Some(0)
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
}

/// 磁盘空间信息
#[derive(serde::Serialize)]
struct DiskInfo {
    free_bytes: u64,
    total_bytes: u64,
    required_bytes: u64,
}

#[tauri::command]
fn app_info() -> AppInfo {
    AppInfo {
        name: installer::CONFIG.name,
        version: installer::CONFIG.version,
        publisher: installer::CONFIG.publisher,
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
    if path.trim().is_empty() {
        return Err("安装目录不能为空".into());
    }
    // 连点「开始安装」/「重试」会开出多个安装线程同时写同一目录，必须挡住
    if INSTALLING.swap(true, Ordering::SeqCst) {
        return Err("安装已在进行中".into());
    }
    std::thread::spawn(move || {
        let _guard = InstallingGuard;
        let mut emit = |payload: ProgressPayload| {
            let _ = app.emit("install://progress", payload);
        };

        // 安装线程 panic 时也要给前端一个失败结果，否则界面永远停在「安装中」
        let report = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            installer::install(&path, &mut emit)
        }))
        .unwrap_or_else(|_| InstallReport {
            success: false,
            message: "安装过程发生内部错误".into(),
        });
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

pub fn run() {
    tauri::Builder::default()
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
        .expect("error while running Mofumofu installer");
}
