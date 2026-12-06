// 发布版隐藏 Windows 控制台窗口
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    let mut options = mofumofu_installer_lib::parse_cli(std::env::args().skip(1));

    // 安装目录里的 uninstall.exe 不带任何参数也要走卸载：
    // 「应用和功能」里的 UninstallString 就是一条裸路径，用户在资源管理器里双击也没有参数。
    if mofumofu_installer_lib::is_uninstaller_exe() {
        options.uninstall = true;
    }

    // 写 HKLM 卸载项 / 公共快捷方式 / Program Files 都要管理员权限：
    // 启动就申请，别等被拦了再补（那样用户双击时根本看不到 UAC）。
    if let Some(code) = mofumofu_installer_lib::elevate_at_startup(&options) {
        std::process::exit(code);
    }

    // 卸载 / 静默安装（启动器自动更新）不开窗口，直接干完就退出
    if let Some(code) = mofumofu_installer_lib::run_headless(&options) {
        std::process::exit(code);
    }
    mofumofu_installer_lib::run(options)
}
