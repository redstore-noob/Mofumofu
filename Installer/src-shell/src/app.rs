//! Mofumofu 安装器 —— CPUI 界面层。
//!
//! 立即模式：每帧重建整棵控件树。安装、整合包、下载都跑在后台线程，
//! 线程把结果写进共享状态，再用 Waker 请求重绘。
//!
//! 布局照搬旧前端：自绘标题栏 + 居中的单面板（五步）+ 底部按钮条。
//! 毛玻璃、极光背景这类效果 CPUI 还没有，用主题色、圆角和阴影近似。

use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use cpui::{
    App, Appearance, BaseColor, Bitmap, Color, FileDialog, IconName, Options, Style, Theme, Ui,
    Waker, Window,
};

use crate::cli::CliOptions;
use crate::i18n::{self, tr, Lang};
use crate::installer::{self, InstallOptions, InstallReport, ProgressPayload};
use crate::solo::{
    self, SoloDownloadProgress, SoloDownloadReport, SoloInstallOptions, SoloInstallReport,
    SoloProgress, SoloStatus,
};

/// 步骤数：0 欢迎 / 1 许可 / 2 位置 / 3 安装中 / 4 完成
const STEP_COUNT: usize = 5;

/// 右下角装饰小方格：边长、间距、列数、行数
const SQUARE: f32 = 10.0;
const SQUARE_GAP: f32 = 4.0;
const SQUARE_COLS: usize = 9;
const SQUARE_ROWS: usize = 7;

/// 整合包安装的 6 个阶段（顺序与 solo.rs 的阶段序号一致）
const SOLO_STEPS: [&str; 6] = [
    "step.check",
    "step.verify",
    "step.extract",
    "step.config",
    "step.minecraft",
    "step.finish",
];

const LICENSE_ORIGINAL: &str = include_str!("../../../LICENSE");
const LICENSE_ZH: &str = include_str!("../../licenses/LICENSE.zh-CN.txt");
const APP_ICON: &[u8] = include_bytes!("../../dist/assets/appicon.png");

/// 主题强调色
pub const ACCENT: u32 = 0x6366f1;

/// 许可页最多轮询多少次「布局好了没有」，防止永远拿不到度量
const LICENSE_PROBE_LIMIT: u32 = 40;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Mode {
    Launcher,
    Pack,
}

/// 后台线程写、界面每帧读的状态
#[derive(Default)]
struct Job {
    progress: Option<ProgressPayload>,
    finished: Option<InstallReport>,
    solo_progress: Option<SoloProgress>,
    solo_finished: Option<SoloInstallReport>,
    download_progress: Option<SoloDownloadProgress>,
    download_finished: Option<SoloDownloadReport>,
}

pub struct Shell {
    /// 0 欢迎 / 1 许可 / 2 位置 / 3 安装中 / 4 完成
    step: usize,
    agreed: bool,
    license_read: bool,
    license_original: bool,
    license_probes: u32,
    path: String,
    busy: bool,
    failed: bool,
    error: String,
    lang: Lang,
    dark: bool,
    percent: u8,
    status_key: Option<&'static str>,
    status_raw: String,
    mode: Mode,
    /// 发起安装的账户：提权后可能是另一个管理员账户，装完把文件权限还给他
    owner: Option<String>,
    pack: SoloStatus,
    package_path: String,
    pack_path: String,
    software_installed: bool,
    pack_shortcut: bool,
    pack_portable: bool,
    pack_launch: bool,
    pending_solo: bool,
    solo_active: bool,
    solo_step: u8,
    solo_detail: String,
    solo_log: Vec<String>,
    downloading: bool,
    download_percent: u8,
    download_detail: String,
    download_note: String,
    done_path: String,
    done_pack: String,
    done_warning: String,
    launch_after: bool,
    disk_path: String,
    disk_known: bool,
    need_bytes: u64,
    free_bytes: u64,
    quit: bool,
    title_set: Option<String>,
    job: Arc<Mutex<Job>>,
    waker: Option<Waker>,
    icon: Option<Bitmap>,
}

/// 界面主题：Zinc 底色 + 强调色 + 圆角 10。窗口与离屏自检共用，免得两边走样
pub fn theme(dark: bool) -> Theme {
    let base = if dark { Theme::dark() } else { Theme::light() };
    base.with_base_color(BaseColor::Zinc)
        .with_accent(Color::hex(ACCENT))
        .with_radius(12.0)
}

/// 窗口配置：980×660、无系统边框（自绘标题栏）、默认深色
pub fn window_options() -> Options {
    let options = Options::new("Mofumofu 安装器")
        .size(980.0, 660.0)
        .centered()
        .resizable(false)
        .decorations(false)
        .appearance(Appearance::Dark)
        .themes(theme(false), theme(true));

    match Bitmap::from_png(APP_ICON) {
        Ok(icon) => options.icon(icon),
        Err(_) => options,
    }
}

/// 路径校验：返回字典 key，None 表示合法
fn path_error(raw: &str) -> Option<&'static str> {
    let value = raw.trim();
    if value.is_empty() {
        return Some("path.err.empty");
    }
    let bytes = value.as_bytes();
    let absolute = bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && (bytes[2] == b'\\' || bytes[2] == b'/');
    if !absolute {
        return Some("path.err.absolute");
    }
    if value[2..]
        .chars()
        .any(|c| matches!(c, '<' | '>' | ':' | '"' | '|' | '?' | '*'))
    {
        return Some("path.err.illegal");
    }
    if value.ends_with('.') || value.ends_with(' ') {
        return Some("path.err.trailing");
    }
    if value.chars().count() > 200 {
        return Some("path.err.long");
    }
    None
}

/// 右下角的装饰小方格：越靠近角越亮，个别格子点亮；纯静态，不触发重绘
fn corner_squares(ui: &mut Ui<'_>) {
    let theme = ui.theme();
    let (accent, dim) = (theme.accent, theme.muted_foreground);

    ui.container(Style::column().fill().items_end().justify_end())
        .children(|ui| {
            for row in 0..SQUARE_ROWS {
                ui.container(Style::row().gap(SQUARE_GAP)).children(|ui| {
                    for col in 0..SQUARE_COLS {
                        // 离右下角越远越淡
                        let dx = (SQUARE_COLS - 1 - col) as f32;
                        let dy = (SQUARE_ROWS - 1 - row) as f32;
                        let falloff = 1.0 - (dx + dy) / (SQUARE_COLS + SQUARE_ROWS - 2) as f32;
                        // 固定的伪随机：同一个格子每帧画出来都一样
                        let seed = (row * 7 + col * 13 + row * col * 3) % 11;
                        let (color, alpha) = match seed {
                            0 | 5 => (accent, 0.10 + 0.45 * falloff),
                            3 => (dim, 0.10 + 0.20 * falloff),
                            _ => (accent, 0.04 + 0.16 * falloff),
                        };
                        ui.container(
                            Style::column()
                                .w(SQUARE)
                                .h(SQUARE)
                                .rounded(2.0)
                                .bg(color.alpha(alpha)),
                        );
                    }
                });
            }
        });
}

fn format_bytes(bytes: u64) -> String {
    if bytes == 0 {
        return "—".to_string();
    }
    const UNITS: [&str; 5] = ["B", "KB", "MB", "GB", "TB"];
    let mut value = bytes as f64;
    let mut index = 0;
    while value >= 1024.0 && index < UNITS.len() - 1 {
        value /= 1024.0;
        index += 1;
    }
    if value >= 100.0 || index < 2 {
        format!("{:.0} {}", value, UNITS[index])
    } else {
        format!("{:.1} {}", value, UNITS[index])
    }
}

/// 安装启动器：与无窗口路径同一套提权逻辑，只是进度要回传给界面
fn run_install(
    path: &str,
    owner: Option<String>,
    emit: &mut dyn FnMut(ProgressPayload),
) -> InstallReport {
    let root = PathBuf::from(path);
    let needs_admin = installer::needs_elevation(&root)
        && !installer::is_elevated()
        && !installer::skip_elevation();

    if needs_admin {
        emit(ProgressPayload {
            percent: 5,
            message: "等待管理员授权…".into(),
        });
        let mut arguments = format!("--silent --files-only --dir {}", installer::quote_arg(path));
        if let Some(owner) = installer::current_user_account() {
            arguments.push_str(&format!(" --owner {}", installer::quote_arg(&owner)));
        }
        let code = match installer::relaunch_elevated_wait(&arguments, false) {
            Ok(code) => code,
            Err(e) => {
                return InstallReport {
                    success: false,
                    message: e,
                    warning: None,
                }
            }
        };
        if code != 0 {
            return InstallReport {
                success: false,
                message: format!("提权安装失败（退出码 {}）", code),
                warning: None,
            };
        }

        // 用户级集成由本进程写：提权进程可能是另一个管理员账户，
        // 它写的 HKCU 和桌面都属于管理员，用户自己反而看不到、也删不掉。
        return if installer::scope_for(&root) == installer::IntegrationScope::User {
            emit(ProgressPayload {
                percent: 92,
                message: "注册卸载信息…".into(),
            });
            installer::integrate_with_kernel(path, true)
        } else {
            InstallReport {
                success: true,
                message: format!("已安装到 {}", path),
                warning: None,
            }
        };
    }

    let mut report = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        installer::install(
            path,
            InstallOptions {
                owner,
                ..InstallOptions::default()
            },
            emit,
        )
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
            installer::quote_arg(path)
        );
        if let Ok(0) = installer::relaunch_elevated_wait(&arguments, false) {
            report.warning = None;
        }
    }

    report
}

impl Shell {
    pub fn new(options: CliOptions) -> Shell {
        let package = options
            .solo_package
            .as_deref()
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .map(PathBuf::from);

        let mut pack = solo::status(package.as_deref());
        if let Some(installed) = installer::detect_installed_mofumofu() {
            pack.software_installed = true;
            pack.software_path = Some(installed.install_location);
        }
        let software_installed = pack.software_installed;
        let pack_path = pack.default_pack_dir.clone();
        // 简单模式＝作者替玩家选好设置：装完直接启动，界面上不再给这些开关
        let simple_mode = pack
            .manifest
            .as_ref()
            .is_some_and(|manifest| manifest.simple_mode);

        let owner = options
            .owner
            .clone()
            .or_else(installer::current_user_account);

        // 安装器自己是什么类型由载荷说了算：带整合包（自身尾部 NKSOLO1 尾标，或 --solo-package 指定的 ZIP）
        // 就是整合包安装器，否则就是只装启动器的安装器。界面上不再给切换入口。
        let mode = if pack.has_payload {
            Mode::Pack
        } else {
            Mode::Launcher
        };

        let path = options
            .dir
            .clone()
            .map(|dir| dir.trim().to_string())
            .filter(|dir| !dir.is_empty())
            .unwrap_or_else(installer::default_install_path);

        let package_path = package
            .as_ref()
            .map(|path| path.to_string_lossy().to_string())
            .unwrap_or_default();

        Shell {
            step: 0,
            agreed: false,
            license_read: false,
            license_original: false,
            license_probes: 0,
            path,
            busy: false,
            failed: false,
            error: String::new(),
            lang: Lang::default(),
            dark: true,
            percent: 0,
            status_key: None,
            status_raw: String::new(),
            mode,
            owner,
            pack,
            package_path,
            pack_path,
            software_installed,
            pack_shortcut: true,
            pack_portable: false,
            pack_launch: simple_mode,
            pending_solo: false,
            solo_active: false,
            solo_step: 0,
            solo_detail: String::new(),
            solo_log: Vec::new(),
            downloading: false,
            download_percent: 0,
            download_detail: String::new(),
            download_note: String::new(),
            done_path: String::new(),
            done_pack: String::new(),
            done_warning: String::new(),
            launch_after: true,
            disk_path: String::new(),
            disk_known: false,
            need_bytes: 0,
            free_bytes: 0,
            quit: false,
            title_set: None,
            job: Arc::new(Mutex::new(Job::default())),
            waker: None,
            icon: Bitmap::from_png(APP_ICON).ok(),
        }
    }

    /// 自检用：直接摆到第 `step` 步，并填上像样的假状态（不起后台线程）
    pub fn prepare_snapshot(&mut self, step: usize) {
        self.step = step.min(STEP_COUNT - 1);
        self.busy = false;
        self.failed = false;
        self.error.clear();
        self.pending_solo = false;
        self.solo_active = false;
        self.solo_log.clear();
        self.downloading = false;
        self.quit = false;

        match self.step {
            0 => {}
            1 => {
                self.agreed = true;
                self.license_read = true;
            }
            2 => {
                self.agreed = true;
                self.license_read = true;
                self.disk_known = false;
            }
            3 => {
                self.busy = true;
                self.percent = 42;
                self.status_key = Some("status.copy");
                self.status_raw.clear();
            }
            _ => {
                self.done_path = self.path.clone();
                self.done_pack.clear();
                self.done_warning.clear();
                self.launch_after = true;
            }
        }
    }

    /// 自检用：强制按整合包安装器渲染（开发机上编出来的 exe 没有载荷尾标）
    pub fn prepare_pack_snapshot(&mut self, step: usize) {
        self.prepare_snapshot(step);
        self.mode = Mode::Pack;
    }

    /// 自检用：塞一份演示清单，才能看到简单模式与更新入口长什么样
    pub fn set_pack_manifest_for_snapshot(&mut self, manifest: solo::SoloManifestSummary) {
        self.pack.has_payload = true;
        self.pack.payload_kind = "embedded".to_string();
        self.pack.manifest = Some(manifest);
    }

    fn t(&self, key: &str) -> String {
        tr(self.lang, key)
    }

    /// 后端发来的进度文案是固定中文，这里映射到字典 key；识别不了就原样显示
    fn set_status(&mut self, message: &str) {
        let key = match message {
            "正在准备…" => Some("status.preparing"),
            "检查安装目录…" => Some("status.checkDir"),
            "复制程序文件…" => Some("status.copy"),
            "写入卸载程序…" => Some("status.uninstaller"),
            "等待管理员授权…" => Some("status.elevated"),
            "清理旧版本文件…" => Some("status.cleanup"),
            "注册卸载信息…" => Some("status.register"),
            "创建快捷方式…" => Some("status.shortcut"),
            "安装完成" => Some("status.done"),
            "演示模式：未找到 payload，未安装任何文件" => Some("status.demo"),
            _ => i18n::key_if_known(message),
        };
        match key {
            Some(key) => {
                self.status_key = Some(key);
                self.status_raw.clear();
            }
            None => {
                self.status_key = None;
                self.status_raw = message.to_string();
            }
        }
    }

    fn status_text(&self) -> String {
        match self.status_key {
            Some(key) => self.t(key),
            None => self.status_raw.clone(),
        }
    }

    fn license_text(&self) -> String {
        let original = LICENSE_ORIGINAL.trim();
        let translated = LICENSE_ZH.trim();
        let use_translated =
            self.lang == Lang::ZhCn && !translated.is_empty() && !self.license_original;
        if use_translated {
            translated.to_string()
        } else if original.is_empty() {
            self.t("license.missing")
        } else {
            original.to_string()
        }
    }

    /// 当前步骤里的路径是否合法：整合包模式下要同时看整合包位置与（必要时）软件位置
    fn current_path_error(&self) -> Option<&'static str> {
        if self.mode != Mode::Pack {
            return path_error(&self.path);
        }
        let embedded = self.pack.payload_kind == "embedded";
        if !embedded && self.package_path.trim().is_empty() {
            return Some("pack.needPackage");
        }
        if let Some(error) = path_error(&self.pack_path) {
            return Some(error);
        }
        // 本机已经装过 Mofumofu、或简单模式只装整合包时，不再询问软件安装位置
        if !self.software_installed && !self.simple_mode() {
            if let Some(error) = path_error(&self.path) {
                return Some(error);
            }
        }
        None
    }

    /// 整合包文件来源提示：外部 ZIP / 内嵌载荷 / 还没选
    fn package_hint(&self) -> String {
        let external = self.package_path.trim();
        if !external.is_empty() {
            return external.to_string();
        }
        if self.pack.payload_kind == "embedded" {
            return self.t("pack.embedded");
        }
        self.t("pack.external")
    }

    /// 清单里的简单模式：作者要求一键安装，界面收起可改项，也不顺带装软件
    fn simple_mode(&self) -> bool {
        self.mode == Mode::Pack
            && self
                .pack
                .manifest
                .as_ref()
                .is_some_and(|manifest| manifest.simple_mode)
    }

    /// 换了整合包文件就重读载荷状态：清单（简单模式 / 更新链接）与默认目录都跟着变
    fn refresh_pack(&mut self) {
        let package = self.package_path.trim().to_string();
        let package = if package.is_empty() {
            None
        } else {
            Some(PathBuf::from(package))
        };
        let previous_default = self.pack.default_pack_dir.clone();
        let mut pack = solo::status(package.as_deref());
        pack.software_installed = self.software_installed;
        pack.software_path = self.pack.software_path.clone();
        // 目录还是上一个包的默认值就跟着新包走；用户自己改过则保留他的选择
        if self.pack_path.trim() == previous_default.trim() {
            self.pack_path = pack.default_pack_dir.clone();
        }
        self.pack = pack;
        self.disk_known = false;
    }

    /// 路径变了才重新查磁盘空间
    fn refresh_disk(&mut self) {
        let target = match self.mode {
            Mode::Pack => self.pack_path.trim().to_string(),
            Mode::Launcher => self.path.trim().to_string(),
        };
        if path_error(&target).is_some() {
            self.disk_known = false;
            self.need_bytes = 0;
            self.free_bytes = 0;
            return;
        }
        if self.disk_known && self.disk_path == target {
            return;
        }
        let (free, _total) = installer::disk_space(&target);
        self.need_bytes = installer::required_size();
        self.free_bytes = free;
        self.disk_path = target;
        self.disk_known = true;
    }

    fn fail(&mut self, message: String) {
        self.busy = false;
        self.failed = true;
        self.error = if message.trim().is_empty() {
            self.t("error.unknown")
        } else {
            message
        };
    }

    /// 把后台线程写进来的状态搬到界面上
    fn pump(&mut self) {
        let (progress, solo_progress, download_progress, download_done, install_done, solo_done) = {
            let Ok(mut job) = self.job.lock() else {
                return;
            };
            (
                job.progress.take(),
                job.solo_progress.take(),
                job.download_progress.take(),
                job.download_finished.take(),
                job.finished.take(),
                job.solo_finished.take(),
            )
        };

        if let Some(payload) = progress {
            self.percent = payload.percent;
            self.set_status(&payload.message);
        }

        if let Some(payload) = solo_progress {
            self.solo_step = payload.step;
            self.solo_detail = payload.detail.clone();
            self.percent = payload.percent;
            let index = (payload.step as usize).min(SOLO_STEPS.len() - 1);
            self.status_key = None;
            self.status_raw = tr(self.lang, SOLO_STEPS[index]);
            for line in payload.log.lines() {
                let line = line.trim();
                if !line.is_empty() {
                    self.solo_log.push(line.to_string());
                }
            }
            if self.solo_log.len() > 200 {
                let extra = self.solo_log.len() - 200;
                self.solo_log.drain(..extra);
            }
        }

        if let Some(payload) = download_progress {
            self.download_percent = payload.percent;
            self.download_detail = payload.detail;
        }

        if let Some(report) = download_done {
            self.downloading = false;
            if report.success {
                if let Some(path) = report.path {
                    self.package_path = path;
                    self.refresh_pack();
                }
                self.download_note = self.t("pack.downloadOk");
            } else {
                self.download_note = format!(
                    "{}：{}",
                    self.t("pack.downloadFail"),
                    if report.message.trim().is_empty() {
                        self.t("error.unknown")
                    } else {
                        report.message
                    }
                );
            }
        }

        if let Some(report) = install_done {
            self.on_install_finished(report);
        }

        if let Some(report) = solo_done {
            self.on_solo_finished(report);
        }
    }

    fn on_install_finished(&mut self, report: InstallReport) {
        // 整合包流程的前置步骤（安装启动器）刚跑完：接着装整合包
        if self.pending_solo {
            self.pending_solo = false;
            if !report.success {
                self.fail(report.message);
                return;
            }
            self.start_solo();
            return;
        }

        if !report.success {
            self.fail(report.message);
            return;
        }
        self.busy = false;
        self.percent = 100;
        self.set_status("安装完成");
        self.done_path = self.path.clone();
        self.done_pack.clear();
        self.done_warning = report.warning.unwrap_or_default();
        self.step = 4;
    }

    fn on_solo_finished(&mut self, report: SoloInstallReport) {
        if !report.success {
            self.fail(report.message);
            return;
        }
        self.busy = false;
        self.solo_active = false;
        self.percent = 100;
        self.set_status("安装完成");
        self.done_path = if report.install_dir.trim().is_empty() {
            self.pack_path.clone()
        } else {
            report.install_dir
        };
        self.done_pack = report.pack_name;
        self.done_warning = report.warning.unwrap_or_default();
        self.step = 4;
    }

    fn start_install(&mut self) {
        if self.busy {
            return;
        }
        self.busy = true;
        self.step = 3;
        self.failed = false;
        self.error.clear();
        self.percent = 0;
        self.solo_active = false;
        self.solo_step = 0;
        self.solo_detail.clear();
        self.solo_log.clear();
        self.set_status("正在准备…");

        let path = self.path.trim().to_string();
        let owner = self.owner.clone();
        let job = self.job.clone();
        let waker = self.waker.clone();
        std::thread::spawn(move || {
            let progress_job = job.clone();
            let progress_waker = waker.clone();
            let mut emit = move |payload: ProgressPayload| {
                if let Ok(mut job) = progress_job.lock() {
                    job.progress = Some(payload);
                }
                if let Some(waker) = &progress_waker {
                    waker.wake();
                }
            };
            let report = run_install(&path, owner, &mut emit);
            if let Ok(mut job) = job.lock() {
                job.finished = Some(report);
            }
            if let Some(waker) = &waker {
                waker.wake();
            }
        });
    }

    /// 开始整合包安装：没装过 Mofumofu 时先装启动器（简单模式除外——包是自包含的）
    fn start_pack_install(&mut self) {
        if self.busy {
            return;
        }
        if self.software_installed || self.simple_mode() {
            self.busy = true;
            self.step = 3;
            self.failed = false;
            self.error.clear();
            self.percent = 0;
            self.solo_log.clear();
            self.set_status("正在准备…");
            self.start_solo();
        } else {
            self.pending_solo = true;
            self.start_install();
        }
    }

    /// 真正开始落地整合包
    fn start_solo(&mut self) {
        self.solo_active = true;
        self.solo_step = 0;
        self.solo_detail.clear();

        let package = self.package_path.trim().to_string();
        let options = SoloInstallOptions {
            target_dir: PathBuf::from(self.pack_path.trim()),
            package_path: if package.is_empty() {
                None
            } else {
                Some(PathBuf::from(package))
            },
            create_shortcut: self.pack_shortcut,
            launch_after: self.pack_launch,
            portable: self.pack_portable,
        };

        let job = self.job.clone();
        let waker = self.waker.clone();
        std::thread::spawn(move || {
            let progress_job = job.clone();
            let progress_waker = waker.clone();
            let mut emit = move |payload: SoloProgress| {
                if let Ok(mut job) = progress_job.lock() {
                    job.solo_progress = Some(payload);
                }
                if let Some(waker) = &progress_waker {
                    waker.wake();
                }
            };

            let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                solo::install(&options, &mut emit)
            }));
            let report = outcome.unwrap_or_else(|_| SoloInstallReport {
                success: false,
                cancelled: false,
                message: "整合包安装过程发生内部错误".into(),
                warning: None,
                pack_id: String::new(),
                pack_name: String::new(),
                install_dir: options.target_dir.to_string_lossy().to_string(),
                file_count: 0,
                written_bytes: 0,
                elapsed_ms: 0,
            });

            if let Ok(mut job) = job.lock() {
                job.solo_finished = Some(report);
            }
            if let Some(waker) = &waker {
                waker.wake();
            }
        });
    }

    fn start_download(&mut self) {
        if self.downloading {
            return;
        }
        self.downloading = true;
        self.download_percent = 0;
        self.download_detail.clear();
        self.download_note = self.t("pack.downloading");

        let job = self.job.clone();
        let waker = self.waker.clone();
        std::thread::spawn(move || {
            let progress_job = job.clone();
            let progress_waker = waker.clone();
            let mut emit = move |payload: SoloDownloadProgress| {
                if let Ok(mut job) = progress_job.lock() {
                    job.download_progress = Some(payload);
                }
                if let Some(waker) = &progress_waker {
                    waker.wake();
                }
            };

            let report = solo::download_release_pack(None, &mut emit).unwrap_or_else(|error| {
                SoloDownloadReport {
                    success: false,
                    message: error,
                    path: None,
                    asset_name: None,
                    size: 0,
                }
            });

            if let Ok(mut job) = job.lock() {
                job.download_finished = Some(report);
            }
            if let Some(waker) = &waker {
                waker.wake();
            }
        });
    }

    fn on_next(&mut self) {
        match self.step {
            0 => self.step = 1,
            1 => {
                if self.agreed {
                    self.step = 2;
                    self.disk_known = false;
                }
            }
            2 => {
                if self.mode == Mode::Pack {
                    self.start_pack_install();
                } else {
                    self.start_install();
                }
            }
            3 => {
                if self.failed {
                    if self.mode == Mode::Pack {
                        self.start_pack_install();
                    } else {
                        self.start_install();
                    }
                }
            }
            _ => {
                // 整合包模式下是否启动由整合包选项决定，避免启动两次
                if self.mode == Mode::Launcher && self.launch_after {
                    let root = PathBuf::from(self.done_path.trim());
                    if let Err(error) = installer::launch_app(&root) {
                        eprintln!("[installer] {}", error);
                    }
                }
                self.quit = true;
            }
        }
    }

    // ---------------------------------------------------------------- 视图

    fn titlebar(&mut self, ui: &mut Ui<'_>) {
        let brand = self.t("app.title");
        let lang_tip = self.t("cap.lang");
        let theme_tip = self.t("cap.theme");
        let minimize_tip = self.t("cap.minimize");
        let close_tip = self.t("cap.close");
        let lang_label = self.lang.other().short();
        let theme_icon = if self.dark {
            IconName::Sun
        } else {
            IconName::Moon
        };
        let busy = self.busy;
        let icon = self.icon.clone();

        ui.container(Style::row().w_fill().px(14).py(10).gap(8).items_center())
            .drag_window()
            .children(|ui| {
                if let Some(icon) = &icon {
                    ui.image(icon).size(20.0, 20.0);
                }
                ui.text(brand).font_semibold();
                ui.spacer();

                if ui
                    .button(lang_label)
                    .small()
                    .ghost()
                    .tooltip(lang_tip)
                    .clicked()
                {
                    self.lang = self.lang.other();
                }
                if ui
                    .button(theme_tip.clone())
                    .small()
                    .ghost()
                    .icon(theme_icon)
                    .icon_only()
                    .tooltip(theme_tip)
                    .clicked()
                {
                    self.dark = !self.dark;
                    ui.set_appearance(if self.dark {
                        Appearance::Dark
                    } else {
                        Appearance::Light
                    });
                }
                if ui
                    .button(minimize_tip.clone())
                    .small()
                    .ghost()
                    .icon(IconName::Minus)
                    .icon_only()
                    .tooltip(minimize_tip)
                    .clicked()
                {
                    ui.minimize_window();
                }
                if ui
                    .button(close_tip.clone())
                    .small()
                    .ghost()
                    .icon(IconName::Close)
                    .icon_only()
                    .tooltip(close_tip)
                    .disabled(busy)
                    .clicked()
                {
                    ui.request_close();
                }
            });
    }

    fn stage(&mut self, ui: &mut Ui<'_>) {
        // 叠放：右下角的装饰方格垫底；内容直接铺在窗口里，没有卡片面板
        ui.container(Style::stack().fill().p(32)).children(|ui| {
            corner_squares(ui);

            ui.container(Style::column().fill().gap(16))
                .children(|ui| match self.step {
                    0 => self.view_hero(ui),
                    1 => self.view_license(ui),
                    2 => self.view_path(ui),
                    3 => self.view_install(ui),
                    _ => self.view_done(ui),
                });
        });
    }

    fn footer(&mut self, ui: &mut Ui<'_>) {
        let step = self.step;
        let back_label = self.t("btn.back");
        let next_label = self.t(match step {
            4 => "btn.finish",
            3 => {
                if self.failed {
                    "btn.retry"
                } else {
                    "btn.installing"
                }
            }
            2 => "btn.start",
            _ => "btn.next",
        });
        let next_disabled = (step == 1 && !self.agreed)
            || (step == 2 && self.current_path_error().is_some())
            || (step == 3 && !self.failed);
        let back_disabled = self.busy;
        let show_back = step != 0 && step != 4;

        ui.container(Style::row().w_fill().px(22).py(14).gap(10).items_center())
            .children(|ui| {
                if show_back
                    && ui
                        .button(back_label)
                        .outline()
                        .disabled(back_disabled)
                        .clicked()
                {
                    self.step = step.saturating_sub(1);
                    self.disk_known = false;
                }
                ui.spacer();
                if ui
                    .button(next_label)
                    .primary()
                    .disabled(next_disabled)
                    .clicked()
                {
                    self.on_next();
                }
            });
    }

    fn view_hero(&mut self, ui: &mut Ui<'_>) {
        let title = self.t("app.title");
        let icon = self.icon.clone();

        ui.container(Style::column().w_fill().items_start().gap(14))
            .children(|ui| {
                if let Some(icon) = &icon {
                    ui.image(icon).size(88.0, 88.0);
                }
                ui.title("Mofumofu");
                ui.text(title).muted();
            });
    }

    fn view_license(&mut self, ui: &mut Ui<'_>) {
        let title = self.t("license.title");
        let agree_label = self.t("license.agree");
        let hint = self.t(if self.license_read {
            "license.hint.ok"
        } else {
            "license.hint.scroll"
        });
        let can_switch = self.lang == Lang::ZhCn;
        let switch_label = self.t(if self.license_original {
            "license.switch.toTranslated"
        } else {
            "license.switch.toOriginal"
        });
        let body = self.license_text();

        ui.heading(title);

        let (_, area) = ui
            .scroll()
            .style(Style::column().w_fill().h(300.0).p(14))
            .bordered()
            .rounded_md()
            .children_with_response(|ui| {
                ui.text(body).text_sm();
            });

        if !self.license_read {
            match ui.scroll_metrics(&area) {
                // 面板还没布局好：拿不到度量就判「已到底」等于绕过门禁，等下一帧再量
                None => {
                    if self.license_probes < LICENSE_PROBE_LIMIT {
                        self.license_probes += 1;
                        ui.request_repaint_after(Duration::from_millis(60));
                    }
                }
                Some(metrics) => {
                    if metrics.max_offset() <= 0.0 || ui.is_scrolled_to_end(&area) {
                        self.license_read = true;
                    }
                }
            }
        }

        ui.container(Style::row().w_fill().gap(10).items_center())
            .children(|ui| {
                ui.checkbox(&mut self.agreed, agree_label)
                    .disabled(!self.license_read);
                ui.spacer();
                if can_switch && ui.button(switch_label).link().small().clicked() {
                    self.license_original = !self.license_original;
                }
                ui.text(hint).muted().text_sm();
            });
    }

    fn view_path(&mut self, ui: &mut Ui<'_>) {
        self.refresh_disk();

        let is_pack = self.mode == Mode::Pack;
        let simple_mode = self.simple_mode();
        let title = self.t("path.title");
        let lead = if !is_pack {
            self.t("path.lead")
        } else if simple_mode {
            // 简单模式只装整合包，不再说「先装启动器」
            self.t("pack.simpleHint")
        } else if self.software_installed {
            self.t("pack.installed")
        } else {
            self.t("pack.notInstalled")
        };
        let software_label = self.t(if is_pack {
            "pack.softwareLabel"
        } else {
            "path.label"
        });
        let browse = self.t("path.browse");
        let pack_path_label = self.t("pack.pathLabel");
        let package_label = self.t("pack.packageLabel");
        let choose = self.t("pack.browsePackage");
        let download = self.t("pack.download");
        let shortcut_label = self.t("pack.shortcut");
        let portable_label = self.t("pack.portable");
        let pack_launch_label = self.t("pack.launch");
        let need_label = self.t("path.need");
        let free_label = self.t("path.free");
        let need_text = if self.disk_known {
            format_bytes(self.need_bytes)
        } else {
            "—".to_string()
        };
        let free_text = if self.disk_known {
            format_bytes(self.free_bytes)
        } else {
            "—".to_string()
        };
        let usage = if self.disk_known && self.free_bytes > 0 {
            (self.need_bytes as f64 / self.free_bytes as f64).min(1.0)
        } else {
            0.0
        };
        let over_capacity = self.disk_known && self.need_bytes > self.free_bytes;

        let pack_error = if is_pack {
            path_error(&self.pack_path).filter(|_| !self.pack_path.trim().is_empty())
        } else {
            None
        };
        let pack_error_text = pack_error.map(|key| self.t(key)).unwrap_or_default();
        let software_error = if is_pack && (self.software_installed || simple_mode) {
            None
        } else {
            path_error(&self.path).filter(|_| !self.path.trim().is_empty())
        };
        let software_error_text = software_error.map(|key| self.t(key)).unwrap_or_default();
        let package_hint = self.package_hint();
        let package_display = self.package_path.trim().to_string();
        let downloading = self.downloading;
        let download_percent = self.download_percent;
        let download_note = self.download_note.clone();
        let show_software = !(is_pack && (self.software_installed || simple_mode));
        let space_label = self.t("path.spaceLabel");
        let danger = ui.theme().danger;

        ui.heading(title);
        ui.text(lead).muted().text_sm();

        if is_pack {
            if simple_mode {
                // 简单模式：落点与设置都由作者定好了，这里只告知，不给可改项
                ui.text(pack_path_label).muted().text_sm();
                ui.text(self.pack_path.trim()).text_sm().truncate();
            } else {
                ui.text(pack_path_label).muted().text_sm();
                ui.container(Style::row().w_fill().gap(8).items_center())
                    .children(|ui| {
                        ui.text_input(&mut self.pack_path).w_fill();
                        if ui.button(browse.clone()).outline().clicked() {
                            ui.show_file_dialog(
                                "pack-dir",
                                FileDialog::open_folder().title(browse.clone()),
                            );
                        }
                    });
                if !pack_error_text.is_empty() {
                    ui.text(pack_error_text).text_color(danger).text_sm();
                }

                ui.text(package_label).muted().text_sm();
                ui.container(Style::row().w_fill().gap(8).items_center())
                    .children(|ui| {
                        ui.text(package_display).text_sm().truncate().w_fill();
                        if ui.button(choose.clone()).outline().clicked() {
                            ui.show_file_dialog(
                                "pack-file",
                                FileDialog::open_file()
                                    .title(choose)
                                    .filter("整合包", &["zip"]),
                            );
                        }
                        if ui
                            .button(download)
                            .outline()
                            .disabled(downloading)
                            .clicked()
                        {
                            self.start_download();
                        }
                    });
                if downloading {
                    ui.progress(download_percent as f64 / 100.0);
                }
                if !download_note.is_empty() {
                    ui.text(download_note).muted().text_sm();
                } else {
                    ui.text(package_hint).muted().text_sm();
                }

                ui.container(Style::column().w_fill().gap(6))
                    .children(|ui| {
                        ui.checkbox(&mut self.pack_shortcut, shortcut_label);
                        ui.checkbox(&mut self.pack_portable, portable_label);
                        ui.checkbox(&mut self.pack_launch, pack_launch_label);
                    });
            }
        }

        if show_software {
            ui.text(software_label).muted().text_sm();
            ui.container(Style::row().w_fill().gap(8).items_center())
                .children(|ui| {
                    ui.text_input(&mut self.path).w_fill();
                    if ui.button(browse.clone()).outline().clicked() {
                        ui.show_file_dialog("install-dir", FileDialog::open_folder().title(browse));
                    }
                });
            if !software_error_text.is_empty() {
                ui.text(software_error_text).text_color(danger).text_sm();
            }
        }

        // 磁盘占用
        ui.container(Style::column().w_fill().gap(6).p(12))
            .rounded_md()
            .bg_muted()
            .children(|ui| {
                ui.container(Style::row().w_fill().gap(8)).children(|ui| {
                    ui.text(need_label).muted().text_sm();
                    ui.spacer();
                    ui.text(need_text).text_sm().tabular_nums(true);
                });
                ui.container(Style::row().w_fill().gap(8)).children(|ui| {
                    ui.text(free_label).muted().text_sm();
                    ui.spacer();
                    ui.text(free_text).text_sm().tabular_nums(true);
                });
                ui.progress(usage);
                if over_capacity {
                    ui.text(space_label.clone()).text_color(danger).text_sm();
                }
            });

        // 文件对话框的结果在关闭的那一帧回来
        if let Some([chosen]) = ui.file_dialog_result("install-dir") {
            let chosen = chosen.to_string_lossy().to_string();
            self.path = chosen;
            self.disk_known = false;
        }
        if let Some([chosen]) = ui.file_dialog_result("pack-dir") {
            let chosen = chosen.to_string_lossy().to_string();
            self.pack_path = chosen;
            self.disk_known = false;
        }
        if let Some([chosen]) = ui.file_dialog_result("pack-file") {
            let chosen = chosen.to_string_lossy().to_string();
            self.package_path = chosen;
            self.refresh_pack();
        }
    }

    fn view_install(&mut self, ui: &mut Ui<'_>) {
        let title = self.t(if self.failed {
            "install.failedTitle"
        } else {
            "install.title"
        });
        let lead = self.t(if self.failed {
            "install.failedLead"
        } else {
            "install.lead"
        });
        let danger = ui.theme().danger;

        ui.heading(title);
        ui.text(lead).muted().text_sm();

        if self.failed {
            let message = self.error.clone();
            ui.container(Style::row().w_fill().gap(10).p(12))
                .rounded_md()
                .bordered()
                .children(|ui| {
                    ui.icon(IconName::Warning).text_color(danger);
                    ui.text(message).text_color(danger).w_fill();
                });
            return;
        }

        let percent = self.percent;
        let status = self.status_text();
        ui.progress(percent as f64 / 100.0);
        ui.container(Style::row().w_fill().gap(8).items_center())
            .children(|ui| {
                ui.text(status).muted().text_sm().w_fill();
                ui.text(format!("{}%", percent))
                    .text_sm()
                    .tabular_nums(true);
            });

        if self.solo_active {
            let theme = ui.theme();
            let current = self.solo_step as usize;
            let detail = self.solo_detail.clone();
            let cancel = self.t("btn.cancel");

            ui.container(Style::column().w_fill().gap(6))
                .children(|ui| {
                    for (index, key) in SOLO_STEPS.iter().enumerate() {
                        let label = tr(self.lang, key);
                        let done = index < current;
                        let active = index == current;
                        let color = if done {
                            theme.success
                        } else if active {
                            theme.accent
                        } else {
                            theme.muted_foreground
                        };
                        let icon = if done {
                            IconName::Check
                        } else {
                            IconName::Loader
                        };
                        let step_detail = if active {
                            detail.clone()
                        } else {
                            String::new()
                        };
                        ui.container(Style::row().w_fill().gap(8).items_center())
                            .children(|ui| {
                                ui.icon(icon).text_color(color);
                                ui.text(label).text_color(if active {
                                    theme.foreground
                                } else {
                                    theme.muted_foreground
                                });
                                ui.spacer();
                                ui.text(step_detail).muted().text_sm();
                            });
                    }
                });

            if !self.solo_log.is_empty() {
                let lines = self.solo_log.clone();
                ui.scroll()
                    .style(Style::column().h(120.0).p(10).gap(2))
                    .bordered()
                    .rounded_md()
                    .stick_to_end()
                    .children(|ui| {
                        for line in &lines {
                            ui.text(line).mono().text_sm().muted();
                        }
                    });
            }

            if ui.button(cancel).outline().small().clicked() {
                solo::request_cancel();
            }
        }
    }

    fn view_done(&mut self, ui: &mut Ui<'_>) {
        let title = self.t("done.title");
        let lead = self.t("done.lead");
        let path_label = self.t("done.path");
        let version_label = self.t("done.version");
        let pack_label = self.t("done.pack");
        let launch_label = self.t("done.launch");
        let version = installer::CONFIG.version.to_string();
        let path = self.done_path.clone();
        let pack = self.done_pack.clone();
        let warning = self.done_warning.clone();
        let show_launch = self.mode == Mode::Launcher;
        // 清单里的更新地址：只在整合包模式、且确实是 http/https 时才给入口
        let update_link = self
            .pack
            .manifest
            .as_ref()
            .map(|manifest| manifest.update_link.trim().to_string())
            .filter(|link| {
                let lower = link.to_ascii_lowercase();
                lower.starts_with("http://") || lower.starts_with("https://")
            })
            .unwrap_or_default();
        let update_label = self.t("done.updateLink");
        let danger = ui.theme().danger;

        ui.heading(title);
        ui.text(lead).muted().text_sm();

        ui.container(Style::column().w_fill().gap(8).p(14))
            .rounded_md()
            .bg_muted()
            .children(|ui| {
                ui.container(Style::row().w_fill().gap(12)).children(|ui| {
                    ui.text(path_label).muted().text_sm().w(96.0);
                    ui.text(path).text_sm().w_fill();
                });
                ui.container(Style::row().w_fill().gap(12)).children(|ui| {
                    ui.text(version_label).muted().text_sm().w(96.0);
                    ui.text(version).text_sm().w_fill();
                });
                if !pack.is_empty() {
                    ui.container(Style::row().w_fill().gap(12)).children(|ui| {
                        ui.text(pack_label).muted().text_sm().w(96.0);
                        ui.text(pack).text_sm().w_fill();
                    });
                }
            });

        if !warning.is_empty() {
            ui.container(Style::row().w_fill().gap(10).p(12))
                .rounded_md()
                .bordered()
                .children(|ui| {
                    ui.icon(IconName::Warning).text_color(danger);
                    ui.text(warning).text_color(danger).w_fill();
                });
        }

        if self.mode == Mode::Pack
            && !update_link.is_empty()
            && ui.button(update_label).outline().clicked()
        {
            if let Err(error) = installer::open_url(&update_link) {
                self.done_warning = error;
            }
        }

        if show_launch {
            ui.checkbox(&mut self.launch_after, launch_label);
        }
    }
}

impl App for Shell {
    fn ui(&mut self, ui: &mut Ui<'_>) {
        self.pump();
        self.waker = Some(ui.waker());

        let title = self.t("app.title");
        if self.title_set.as_deref() != Some(title.as_str()) {
            ui.set_title(title.clone());
            self.title_set = Some(title);
        }

        if self.quit {
            ui.quit();
            return;
        }

        ui.column().fill().children(|ui| {
            self.titlebar(ui);
            self.stage(ui);
            self.footer(ui);
        });
    }

    /// 安装中途退出会留下半成品目录，直接拦截
    fn close_requested(&mut self, _window: Window) -> bool {
        !self.busy
    }
}
