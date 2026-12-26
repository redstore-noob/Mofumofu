//! 命令行与无窗口路径：静默安装、启动器自动更新、卸载、提权补写。
//!
//! 这一层不依赖界面框架：界面模式和无窗口模式共用同一套参数与提权逻辑。

use std::path::PathBuf;

use crate::installer::{self, InstallOptions};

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
    /// 不申请提权。由整合包清单的 silent 推出（落点用户可写时不弹 UAC），不是命令行开关。
    pub no_elevate: bool,
}

/// --solo-package 的值：空串按「没给」处理
pub fn solo_package_path(options: &CliOptions) -> Option<PathBuf> {
    options
        .solo_package
        .as_deref()
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
}

/// 解析命令行，支持 --key value 与 --key=value 两种写法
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

/// 启动即申请管理员权限：没提权就把自己以管理员身份重开一次，本进程等它跑完再退出。
///
/// 返回 Some(退出码) 表示本进程只是「提权跳板」，应当立刻退出；
/// 返回 None 表示本进程已经是管理员（或被要求跳过提权），继续往下跑。
pub fn ensure_elevated(raw_args: &[String], options: &CliOptions) -> Option<i32> {
    if installer::is_elevated()
        || options.elevated
        || options.no_elevate
        || installer::skip_elevation()
    {
        return None;
    }

    let arguments = elevated_arguments(raw_args, options);

    // 界面模式必须让子进程显示窗口；无窗口路径（静默安装 / 卸载 / 补写）藏起来
    let headless =
        options.silent || options.uninstall || options.register_only || options.files_only;

    match installer::relaunch_elevated_wait(&arguments, !headless) {
        Ok(code) => Some(code),
        Err(error) => {
            eprintln!("[installer] {error}");
            if !headless {
                installer::show_message(
                    &format!("安装 Mofumofu 需要管理员权限。\n\n{error}"),
                    "Mofumofu 安装器",
                );
            }
            Some(1)
        }
    }
}

/// 提权子进程的命令行：原样带走参数，补上 --owner 与 --elevated
fn elevated_arguments(raw_args: &[String], options: &CliOptions) -> String {
    // 静默安装 / 卸载 / 整合包路径一个都不能丢，带空格的路径按 MSVC 规则加引号
    let mut arguments = raw_args
        .iter()
        .map(|arg| installer::quote_arg(arg))
        .collect::<Vec<_>>()
        .join(" ");
    // 提权后可能是另一个管理员账户：把发起安装的账户带过去，装完把文件权限还给他
    if options.owner.is_none() {
        if let Some(owner) = installer::current_user_account() {
            arguments.push_str(&format!(" --owner {}", installer::quote_arg(&owner)));
        }
    }
    // 提权万一没生效（UAC 被策略拦下），这一位能挡住无限套娃
    arguments.push_str(" --elevated");
    arguments
}

/// 无窗口模式：卸载，或静默安装。返回退出码；都不需要时返回 None，交给界面。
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

    // 带整合包载荷就走整合包落地：包是自包含的（files/ 里就有启动器），
    // 不再顺带装一份软件，装完按 --launch 拉起包内启动器。
    let package = solo_package_path(options);
    if crate::solo::detect_payload(package.as_deref()).is_some() {
        return Some(run_solo_headless(options, package));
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

    let owner = options
        .owner
        .clone()
        .or_else(installer::current_user_account);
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
        let mut arguments = format!("--silent --files-only --dir {}", installer::quote_arg(&dir));
        if let Some(owner) = &owner {
            arguments.push_str(&format!(" --owner {}", installer::quote_arg(owner)));
        }
        if let Some(pid) = options.wait_pid {
            arguments.push_str(&format!(" --wait-pid {}", pid));
        }
        let code = match installer::relaunch_elevated_wait(&arguments, false) {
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
            let report = installer::integrate_with_kernel(&dir, !options.no_shortcuts);
            if !report.success {
                eprintln!("[installer] {}", report.message);
                return Some(1);
            }
            // 注册项 / 快捷方式没写上：文件已经装好，不算失败（退出码仍是 0），但必须留痕
            if let Some(warning) = &report.warning {
                eprintln!("[installer] {warning}");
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
        if let Ok(0) = installer::relaunch_elevated_wait(&arguments, false) {
            report.warning = None;
        }
    }

    // 注册项 / 快捷方式没写上：文件已经装好，不算失败（退出码仍是 0）。
    // 自动更新走的就是这条无窗口路径，不留痕的话「应用和功能」里的条目会悄悄消失。
    if let Some(warning) = &report.warning {
        eprintln!("[installer] {warning}");
    }

    if options.launch {
        if let Err(e) = installer::launch_app(&root) {
            eprintln!("[installer] {}", e);
        }
    }
    Some(0)
}

/// 无窗口安装整合包：清单里的 silent 会走到这里（也可以 --silent --solo-package 手动触发）。
/// 落点由 --dir 决定，缺省用清单展示名推出的用户目录；失败按阶段清单回滚，退出码非 0。
fn run_solo_headless(options: &CliOptions, package: Option<PathBuf>) -> i32 {
    if let Some(pid) = options.wait_pid {
        installer::wait_for_process(pid);
    }

    let target = crate::solo::headless_target_dir(package.as_deref(), options.dir.as_deref());
    let install_options = crate::solo::SoloInstallOptions {
        target_dir: target,
        package_path: package,
        create_shortcut: !options.no_shortcuts,
        launch_after: options.launch,
        portable: false,
    };

    let report = crate::solo::install(&install_options, &mut |_| {});
    if !report.success {
        eprintln!("[installer] {}", report.message);
        return 1;
    }
    // 快捷方式没写上之类的问题不算失败，但要留痕
    if let Some(warning) = &report.warning {
        eprintln!("[installer] {warning}");
    }
    0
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
        return match installer::relaunch_elevated_wait(&arguments, false) {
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

    let report = installer::integrate_with_kernel(&dir, !options.no_shortcuts);
    if !report.success {
        eprintln!("[installer] {}", report.message);
        return 1;
    }
    0
}

/// 提权卸载子进程的命令行。目录必须按 MSVC 规则加引号：直接套双引号时，
/// 末尾带反斜杠的目录会把右引号转义掉，整条命令行被拆坏（--wait-pid 被吞进 --dir）。
fn uninstall_arguments(root: &std::path::Path, pid: u32) -> String {
    format!(
        "--uninstall --silent --dir {} --wait-pid {}",
        installer::quote_arg(&root.display().to_string()),
        pid
    )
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

    // 卸载项写在 HKLM（提权补写过 / 装进 Program Files）时同样需要管理员权限才能删掉。
    // 只认 InstallLocation 指向本安装目录的 HKLM 记录：机器上别处残留的卸载项不该触发提权。
    let need_admin = !installer::skip_elevation()
        && (installer::needs_elevation(&root) || installer::machine_uninstall_entry_matches(&root));
    if need_admin && !installer::is_elevated() {
        let arguments = uninstall_arguments(&root, std::process::id());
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn elevated_arguments_keep_original_flags_and_quote_paths() {
        let args = vec![
            "--silent".to_string(),
            "--dir".to_string(),
            "C:\\Program Files\\Mofumofu".to_string(),
            "--wait-pid".to_string(),
            "4321".to_string(),
            "--launch".to_string(),
        ];
        let options = parse_cli(args.clone());
        let line = elevated_arguments(&args, &options);

        assert!(line.contains("--silent"));
        assert!(line.contains("--dir \"C:\\Program Files\\Mofumofu\""));
        assert!(line.contains("--wait-pid 4321"));
        assert!(line.contains("--launch"));
        // 提权标记必须在最后：子进程靠它不再申请一次
        assert!(line.trim_end().ends_with("--elevated"));
    }

    #[test]
    fn uninstall_arguments_quote_paths_with_trailing_backslashes() {
        let line = uninstall_arguments(std::path::Path::new("C:\\Program Files\\Mofumofu\\"), 9876);
        assert_eq!(
            line,
            "--uninstall --silent --dir \"C:\\Program Files\\Mofumofu\\\\\" --wait-pid 9876"
        );
        // The closing quote must stay a real quote so --wait-pid remains a separate argument.
        assert!(line.ends_with("--wait-pid 9876"));

        let plain = uninstall_arguments(std::path::Path::new("D:\\Mofumofu"), 42);
        assert_eq!(
            plain,
            "--uninstall --silent --dir D:\\Mofumofu --wait-pid 42"
        );
    }

    #[test]
    fn elevated_arguments_do_not_duplicate_owner() {
        let args = vec![
            "--silent".to_string(),
            "--owner".to_string(),
            "MOSS\\someone".to_string(),
        ];
        let options = parse_cli(args.clone());
        let line = elevated_arguments(&args, &options);

        assert_eq!(line.matches("--owner").count(), 1);
        assert!(line.contains("MOSS\\someone"));
    }

    #[test]
    fn parse_cli_understands_elevated_marker() {
        let options = parse_cli(vec!["--elevated".to_string()]);
        assert!(options.elevated);
    }

    #[test]
    fn no_elevate_skips_the_uac_round_trip() {
        // 静默整合包落在用户可写目录时不该弹 UAC：这里必须直接放行，不能去拉提权子进程
        let options = CliOptions {
            no_elevate: true,
            ..CliOptions::default()
        };
        assert!(ensure_elevated(&[], &options).is_none());
    }

    #[test]
    fn solo_package_path_ignores_blank_values() {
        let options = parse_cli(vec!["--solo-package".to_string(), "   ".to_string()]);
        assert!(solo_package_path(&options).is_none());

        let options = parse_cli(vec!["--solo-package=C:\\packs\\demo.zip".to_string()]);
        assert_eq!(
            solo_package_path(&options),
            Some(PathBuf::from("C:\\packs\\demo.zip"))
        );
    }
}
