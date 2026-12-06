// 发布版隐藏 Windows 控制台窗口
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    let mut options = mofumofu_installer_lib::parse_cli(std::env::args().skip(1));

    // 安装目录里的 uninstall.exe 不带任何参数也要走卸载：
    // 「应用和功能」里的 UninstallString 就是一条裸路径，用户在资源管理器里双击也没有参数。
    if mofumofu_installer_lib::is_uninstaller_exe() {
        options.uninstall = true;
    }

    // 不在启动时申请管理员权限：默认按用户安装，全程不需要 UAC。
    // 只有用户自己选了 Program Files 这类写不进去的目录，才在真正动手时提权一次。

    // 卸载 / 静默安装（启动器自动更新）不开窗口，直接干完就退出
    if let Some(code) = mofumofu_installer_lib::run_headless(&options) {
        std::process::exit(code);
    }
    mofumofu_installer_lib::run(options)
}
