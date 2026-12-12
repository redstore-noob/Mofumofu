//! Mofumofu 安装器（CPUI 壳）。
//!
//! 外层入口仍然是这个 exe：启动器自动更新下载并拉起的就是它。
//! 真正的安装动作由尾随块里的 NSIS 内核完成，界面只负责收集参数、显示进度。

// 发布版隐藏 Windows 控制台窗口
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod app;
mod cli;
mod i18n;
mod installer;
mod snapshot;
mod solo;

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();

    // 开发自检：不开窗口，把每一步渲染成 PNG
    if let Some(index) = args.iter().position(|arg| arg == "--snapshot") {
        let Some(dir) = args.get(index + 1) else {
            eprintln!("用法：mofumofu-installer --snapshot <输出目录>");
            std::process::exit(2);
        };
        if let Err(error) = snapshot::run(dir) {
            eprintln!("[installer] 离屏自检失败：{error}");
            std::process::exit(1);
        }
        return;
    }

    let mut options = cli::parse_cli(args.clone());

    // 安装目录里的 Uninstall.exe 不带任何参数也要走卸载：
    // 「应用和功能」里的 UninstallString 就是一条裸路径，用户在资源管理器里双击也没有参数。
    if installer::is_uninstaller_exe() {
        options.uninstall = true;
    }

    // 整合包清单里的 silent＝即开即玩：不开界面，装完直接拉起启动器并自动进游戏。
    // 必须在提权之前决定——静默路径要不要开窗口、要不要弹 UAC 都由它说了算。
    if !options.uninstall && !options.register_only && !options.files_only {
        let package = cli::solo_package_path(&options);
        if solo::manifest_silent(package.as_deref()) {
            options.silent = true;
            options.launch = true;
            // 默认落点在用户目录：可写就别弹 UAC，否则「即开即玩」会被授权弹窗打断，
            // 启动器也会被以管理员身份拉起。用户显式指定了机器目录时照常提权。
            let target = solo::headless_target_dir(package.as_deref(), options.dir.as_deref());
            options.no_elevate = !installer::needs_elevation(&target);
        }
    }

    // 启动就申请管理员权限：普通用户令牌在很多机器上写不了临时目录、注册表和桌面，
    // 装到一半再提权已经晚了。没提权就把自己以管理员身份重开一次，本进程等它跑完再退出。
    if let Some(code) = cli::ensure_elevated(&args, &options) {
        std::process::exit(code);
    }

    // 卸载 / 静默安装（启动器自动更新）不开窗口，直接干完就退出
    if let Some(code) = cli::run_headless(&options) {
        std::process::exit(code);
    }

    // 已经有安装器界面在跑就直接退出
    if !installer::acquire_single_instance() {
        return;
    }

    let shell = app::Shell::new(options);
    if let Err(error) = cpui::run(app::window_options(), shell) {
        eprintln!("[installer] 界面启动失败：{}", error);
        std::process::exit(1);
    }
}
