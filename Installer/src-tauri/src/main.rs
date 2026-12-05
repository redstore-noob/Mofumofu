// 发布版隐藏 Windows 控制台窗口
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    // 静默模式（启动器自动更新）不开窗口，直接装完就退出
    let options = mofumofu_installer_lib::parse_cli(std::env::args().skip(1));
    if let Some(code) = mofumofu_installer_lib::run_headless(&options) {
        std::process::exit(code);
    }
    mofumofu_installer_lib::run()
}
