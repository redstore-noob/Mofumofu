//! Mofumofu 安装器 —— 整合包（NekoSolo 格式）安装模块
//!
//! 载荷有两种形态（格式见 docs/SOLO_FORMAT.md）：
//!   ① 单文件安装包：安装器 exe + ZIP + 32 字节尾标（魔数 `NKSOLO1\x01` + offset/len/CRC32 小端）
//!   ② 外部 ZIP：命令行或界面指定的整合包文件
//!
//! 包内结构：`manifest.json`、`icon.png`、`files/`（启动器本体）、`minecraft/`、`jre/`
//! （兼容旧包把启动器放在 `overrides/` 下）。落地规则：
//!   `files/` → `<install>/`；`minecraft/` → `<install>/.minecraft/`；
//!   `jre/` → `<install>/.minecraft/runtime/jre/`；另写 `solo.json`、`portable.flag`、
//!   `.nekosolo-installed`。
//!
//! 安装流程是 6 步状态机：检查 → 校验 → 释放 → 配置 → 游戏文件 → 完成，
//! 进度是「当前步比例 0..1」而不是全局单值。失败或取消时按 `.nekosolo-installing`
//! 阶段清单回滚本次写出的文件，避免半成品残留。

use std::fs::File;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde_json::Value;
use sha2::{Digest, Sha256};

// ---- 常量 ----

/// 整合包主启动器文件名：缺少它的包一律拒绝安装
pub const LAUNCHER_FILE_NAME: &str = "Mofumofu.Launcher.exe";

/// 启动器读取的整合包配置
pub const CONFIG_FILE_NAME: &str = "solo.json";
/// 便携模式标记
pub const PORTABLE_FLAG_NAME: &str = "portable.flag";
/// 安装完成标记（key=value 文本）
pub const INSTALL_MARKER_NAME: &str = ".nekosolo-installed";
/// 安装阶段清单：失败/取消时按它回滚
pub const STAGE_MARKER_NAME: &str = ".nekosolo-installing";
/// 覆盖已有文件前的留底目录：回滚时据此还原旧版本，成功后删除
const STAGE_BACKUP_NAME: &str = ".nekosolo-backup";

/// 尾标魔数：`NKSOLO1` + 0x01
const TRAILER_MAGIC: &[u8; 8] = b"NKSOLO1\x01";
/// 尾标长度：魔数 8 + offset 8 + length 8 + crc32 4 + 保留 4
const TRAILER_SIZE: u64 = 32;

/// 体积上限（与 docs/SOLO_FORMAT.md 的约定保持一致，避免各处硬编码不同上限形成旁路）
const MANIFEST_MAX_BYTES: u64 = 1024 * 1024;
const ARCHIVE_MAX_BYTES: u64 = 4 * 1024 * 1024 * 1024;
const ENTRY_MAX_BYTES: u64 = 2 * 1024 * 1024 * 1024;
const EXTRACTED_MAX_BYTES: u64 = 8 * 1024 * 1024 * 1024;
const MAX_ENTRIES: usize = 100_000;

/// 默认整合包安装根目录（%UserProfile%\NekoSolo）
const DEFAULT_PACK_ROOT: &str = "NekoSolo";

/// GitHub Release 仓库（可用环境变量 NEKOSOLO_RELEASE_REPO 覆盖）
const DEFAULT_RELEASE_REPO: &str = "redstore-noob/Mofumofu";
/// 下载重定向最多跟几跳
const MAX_REDIRECTS: usize = 10;

// ---- 载荷 ----

/// 整合包载荷位置
#[derive(Debug, Clone)]
pub enum PayloadKind {
    /// 内嵌在安装器 exe 尾部
    Embedded {
        exe: PathBuf,
        offset: u64,
        length: u64,
        crc32: u32,
    },
    /// 外部 ZIP 文件
    Archive { path: PathBuf },
}

impl PayloadKind {
    /// 载荷种类（界面展示用）
    pub fn kind_name(&self) -> &'static str {
        match self {
            PayloadKind::Embedded { .. } => "embedded",
            PayloadKind::Archive { .. } => "archive",
        }
    }

    /// 载荷来源路径（界面展示用）
    pub fn source(&self) -> String {
        match self {
            PayloadKind::Embedded { exe, .. } => exe.to_string_lossy().to_string(),
            PayloadKind::Archive { path } => path.to_string_lossy().to_string(),
        }
    }
}

/// 取消标记：安装过程中被置位后立刻停止并回滚
static CANCELLED: AtomicBool = AtomicBool::new(false);

/// 请求取消当前整合包安装
pub fn request_cancel() {
    CANCELLED.store(true, Ordering::SeqCst);
}

/// 复位取消标记（每次新安装开始前调用）
pub fn reset_cancel() {
    CANCELLED.store(false, Ordering::SeqCst);
}

fn cancelled() -> bool {
    CANCELLED.load(Ordering::SeqCst)
}

// ---- 清单 ----

/// 整合包清单（manifest.json）
#[derive(Debug, Clone)]
pub struct SoloManifest {
    pub format: i64,
    pub pack_id: String,
    pub pack_name: String,
    pub pack_version: String,
    pub author: String,
    pub description: String,
    pub mc_version: String,
    pub loader_name: String,
    pub loader_version: String,
    pub version_id: String,
    pub simple_mode: bool,
    pub has_java: bool,
    pub icon_path: String,
    pub silent: bool,
    pub update_link: String,
}

impl SoloManifest {
    /// 展示名：包名 → 包 ID → NekoSolo
    pub fn display_name(&self) -> String {
        if !self.pack_name.trim().is_empty() {
            self.pack_name.clone()
        } else if !self.pack_id.trim().is_empty() {
            self.pack_id.clone()
        } else {
            "NekoSolo".to_string()
        }
    }

    /// 版本展示：缺省 1.0.0
    pub fn version_display(&self) -> String {
        if self.pack_version.trim().is_empty() {
            "1.0.0".to_string()
        } else {
            self.pack_version.clone()
        }
    }

    /// 加载器展示
    pub fn loader_display(&self) -> String {
        if self.loader_name.trim().is_empty() {
            "Vanilla".to_string()
        } else if self.loader_version.trim().is_empty() {
            self.loader_name.clone()
        } else {
            format!("{} {}", self.loader_name, self.loader_version)
        }
    }

    /// 解析 manifest.json。字段缺失一律拒绝（fail-closed）。
    pub fn parse(json: &str) -> Result<Self, String> {
        let text = json.trim_start_matches('\u{feff}');
        let root: Value =
            serde_json::from_str(text).map_err(|e| format!("manifest.json 解析失败：{e}"))?;
        let obj = root
            .as_object()
            .ok_or_else(|| "manifest.json 根节点必须是对象".to_string())?;

        // 身份字段缺失直接拒绝：这些值会拼进安装路径、solo.json 与 marker
        let pack_id = required_text(obj, &["packId", "PackId"], "packId")?;
        let pack_name = required_text(obj, &["packName", "PackName"], "packName")?;
        let pack_version = required_text(obj, &["packVersion", "PackVersion"], "packVersion")?;
        let mc_version = required_text(obj, &["mcVersion", "McVersion"], "mcVersion")?;
        let version_id = required_text(obj, &["versionId", "VersionId"], "versionId")?;

        let manifest = SoloManifest {
            format: optional_i64(obj, &["format", "Format"]).unwrap_or(1),
            pack_id: validate_identifier(&pack_id, "packId")?,
            pack_name: validate_identifier(&pack_name, "packName")?,
            pack_version: validate_identifier(&pack_version, "packVersion")?,
            author: validate_identifier(&optional_text(obj, &["author", "Author"]), "author")?,
            description: validate_text(
                &optional_text(obj, &["description", "Description"]),
                "description",
                true,
            )?,
            mc_version: validate_identifier(&mc_version, "mcVersion")?,
            loader_name: validate_identifier(
                &optional_text(obj, &["loaderName", "LoaderName"]),
                "loaderName",
            )?,
            loader_version: validate_identifier(
                &optional_text(obj, &["loaderVersion", "LoaderVersion"]),
                "loaderVersion",
            )?,
            version_id: validate_identifier(&version_id, "versionId")?,
            simple_mode: optional_bool(obj, &["simpleMode", "SimpleMode"]).unwrap_or(false),
            has_java: optional_bool(obj, &["hasJava", "HasJava"]).unwrap_or(false),
            icon_path: validate_zip_path(
                &optional_text(obj, &["iconPath", "IconPath"]),
                "iconPath",
            )?,
            silent: optional_bool(obj, &["silent", "Silent"]).unwrap_or(false),
            update_link: validate_text(
                &optional_text(obj, &["updateLink", "UpdateLink"]),
                "updateLink",
                false,
            )?,
        };
        Ok(manifest)
    }
}

/// 清单摘要（界面展示用）
#[derive(Debug, Clone, serde::Serialize)]
pub struct SoloManifestSummary {
    pub format: i64,
    pub pack_id: String,
    pub pack_name: String,
    pub pack_version: String,
    pub mc_version: String,
    pub loader_name: String,
    pub loader_version: String,
    pub version_id: String,
    pub author: String,
    pub description: String,
    pub icon_path: String,
    pub has_java: bool,
    pub simple_mode: bool,
    pub silent: bool,
    pub update_link: String,
    pub display_name: String,
}

impl From<&SoloManifest> for SoloManifestSummary {
    fn from(manifest: &SoloManifest) -> Self {
        SoloManifestSummary {
            format: manifest.format,
            pack_id: manifest.pack_id.clone(),
            pack_name: manifest.pack_name.clone(),
            pack_version: manifest.pack_version.clone(),
            mc_version: manifest.mc_version.clone(),
            loader_name: manifest.loader_name.clone(),
            loader_version: manifest.loader_version.clone(),
            version_id: manifest.version_id.clone(),
            author: manifest.author.clone(),
            description: manifest.description.clone(),
            icon_path: manifest.icon_path.clone(),
            has_java: manifest.has_java,
            simple_mode: manifest.simple_mode,
            silent: manifest.silent,
            update_link: manifest.update_link.clone(),
            display_name: manifest.display_name(),
        }
    }
}

/// 从 JSON 对象里取必填文本字段（两种大小写都认）
fn required_text(
    obj: &serde_json::Map<String, Value>,
    names: &[&str],
    field: &str,
) -> Result<String, String> {
    match lookup(obj, names) {
        Some(Value::String(text)) => Ok(text.clone()),
        Some(_) => Err(format!("manifest.json 字段 {field} 必须是字符串")),
        None => Err(format!("manifest.json 缺少必填字段 {field}")),
    }
}

/// 取可选文本字段
fn optional_text(obj: &serde_json::Map<String, Value>, names: &[&str]) -> String {
    match lookup(obj, names) {
        Some(Value::String(text)) => text.clone(),
        _ => String::new(),
    }
}

/// 取可选布尔字段
fn optional_bool(obj: &serde_json::Map<String, Value>, names: &[&str]) -> Option<bool> {
    match lookup(obj, names) {
        Some(Value::Bool(value)) => Some(*value),
        _ => None,
    }
}

/// 取可选整数字段
fn optional_i64(obj: &serde_json::Map<String, Value>, names: &[&str]) -> Option<i64> {
    match lookup(obj, names) {
        Some(Value::Number(value)) => value.as_i64(),
        _ => None,
    }
}

/// 按候选名字查找字段（先精确匹配，再忽略大小写）
fn lookup<'a>(obj: &'a serde_json::Map<String, Value>, names: &[&str]) -> Option<&'a Value> {
    for name in names {
        if let Some(value) = obj.get(*name) {
            return Some(value);
        }
    }
    for (key, value) in obj {
        if names.iter().any(|name| key.eq_ignore_ascii_case(name)) {
            return Some(value);
        }
    }
    None
}

/// 标识符类字段：会拼进路径、文件名或 marker 行，校验最严格
fn validate_identifier(value: &str, field: &str) -> Result<String, String> {
    if value.chars().count() > 256 {
        return Err(format!("manifest.json 字段 {field} 长度超过上限"));
    }
    for ch in value.chars() {
        if ch == '/' || ch == '\\' || ch.is_control() {
            return Err(format!("manifest.json 字段 {field} 含非法字符"));
        }
    }
    if value.contains("..") {
        return Err(format!("manifest.json 字段 {field} 含 .. 路径片段"));
    }
    Ok(value.to_string())
}

/// zip 内条目名：允许 / 子路径，拒绝 .. 段、反斜杠、绝对路径与控制字符
fn validate_zip_path(value: &str, field: &str) -> Result<String, String> {
    if value.chars().count() > 256 {
        return Err(format!("manifest.json 字段 {field} 长度超过上限"));
    }
    if value.contains('\\') {
        return Err(format!("manifest.json 字段 {field} 含反斜杠"));
    }
    if value.starts_with('/') {
        return Err(format!("manifest.json 字段 {field} 是绝对路径"));
    }
    for part in value.split('/') {
        if part == ".." || part == "." {
            return Err(format!("manifest.json 字段 {field} 含 .. 路径片段"));
        }
    }
    if value.chars().any(|ch| ch.is_control()) {
        return Err(format!("manifest.json 字段 {field} 含控制字符"));
    }
    Ok(value.to_string())
}

/// 自由文本：允许常见标点，仍拒绝控制字符与超长值
fn validate_text(value: &str, field: &str, allow_newlines: bool) -> Result<String, String> {
    if value.chars().count() > 4096 {
        return Err(format!("manifest.json 字段 {field} 长度超过上限"));
    }
    for ch in value.chars() {
        let allowed = allow_newlines && matches!(ch, '\n' | '\r' | '\t');
        if ch.is_control() && !allowed {
            return Err(format!("manifest.json 字段 {field} 含控制字符"));
        }
    }
    Ok(value.to_string())
}

// ---- 状态机 ----

/// 安装阶段
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SoloStep {
    Check = 0,
    Verify = 1,
    Extract = 2,
    Config = 3,
    Minecraft = 4,
    Finish = 5,
}

impl SoloStep {
    /// 全部阶段（界面步骤列表用；目前只有测试在用）
    #[allow(dead_code)]
    pub fn all() -> [SoloStep; 6] {
        [
            SoloStep::Check,
            SoloStep::Verify,
            SoloStep::Extract,
            SoloStep::Config,
            SoloStep::Minecraft,
            SoloStep::Finish,
        ]
    }

    /// 阶段中文名
    pub fn title(self) -> &'static str {
        match self {
            SoloStep::Check => "检查安装包",
            SoloStep::Verify => "校验安装包",
            SoloStep::Extract => "释放启动器",
            SoloStep::Config => "写入配置",
            SoloStep::Minecraft => "释放游戏文件",
            SoloStep::Finish => "完成",
        }
    }
}

/// 进度负载（事件 solo://progress）
#[derive(Debug, Clone, serde::Serialize)]
pub struct SoloProgress {
    /// 当前阶段序号 0..5
    pub step: u8,
    /// 当前阶段名
    pub step_name: String,
    /// 当前阶段内的比例 0..1
    pub step_ratio: f32,
    /// 全局百分比 0..100（阶段序号 + 阶段比例折算）
    pub percent: u8,
    /// 当前阶段详情
    pub detail: String,
    /// 增量日志（可为空）
    pub log: String,
    /// 已写出文件数
    pub file_count: u64,
    /// 已写出字节数
    pub written_bytes: u64,
}

/// 安装选项
#[derive(Debug, Clone)]
pub struct SoloInstallOptions {
    /// 整合包安装目录
    pub target_dir: PathBuf,
    /// 外部整合包 ZIP（没有时用安装器内嵌载荷）
    pub package_path: Option<PathBuf>,
    /// 是否创建桌面快捷方式
    pub create_shortcut: bool,
    /// 安装完成后是否启动启动器
    pub launch_after: bool,
    /// 是否写便携模式标记
    pub portable: bool,
}

/// 安装结果
#[derive(Debug, Clone, serde::Serialize)]
pub struct SoloInstallReport {
    pub success: bool,
    pub cancelled: bool,
    pub message: String,
    pub warning: Option<String>,
    pub pack_id: String,
    pub pack_name: String,
    pub install_dir: String,
    pub file_count: u64,
    pub written_bytes: u64,
    pub elapsed_ms: u64,
}

/// 整合包状态（命令 solo_status 的返回）
#[derive(Debug, Clone, serde::Serialize)]
pub struct SoloStatus {
    /// 是否找到可用的整合包载荷
    pub has_payload: bool,
    /// 载荷种类：embedded / archive / none
    pub payload_kind: String,
    /// 载荷来源
    pub payload_source: Option<String>,
    /// 清单摘要
    pub manifest: Option<SoloManifestSummary>,
    /// 默认整合包安装目录
    pub default_pack_dir: String,
    /// 当前生效的外部整合包路径
    pub package_path: Option<String>,
    /// 本机是否已安装 Mofumofu（由 lib.rs 填充）
    pub software_installed: bool,
    /// 已安装 Mofumofu 的位置
    pub software_path: Option<String>,
}

// ---- 载荷定位 ----

/// 探测整合包载荷：优先用外部 ZIP，其次看安装器自身尾部
pub fn detect_payload(explicit: Option<&Path>) -> Option<PayloadKind> {
    if let Some(path) = explicit {
        let path = path.to_path_buf();
        if path.is_file() {
            return Some(PayloadKind::Archive { path });
        }
        return None;
    }

    let exe = std::env::current_exe().ok()?;
    let (offset, length, crc32) = read_trailer(&exe).ok()??;
    Some(PayloadKind::Embedded {
        exe,
        offset,
        length,
        crc32,
    })
}

/// 解析载荷：找不到时给出明确错误
pub fn resolve_payload(explicit: Option<&Path>) -> Result<PayloadKind, String> {
    if let Some(path) = explicit {
        if !path.is_file() {
            return Err(format!("整合包文件不存在：{}", path.display()));
        }
        return Ok(PayloadKind::Archive {
            path: path.to_path_buf(),
        });
    }

    let exe = std::env::current_exe().map_err(|e| format!("无法确定当前程序路径：{e}"))?;
    match read_trailer(&exe) {
        Ok(Some((offset, length, crc32))) => Ok(PayloadKind::Embedded {
            exe,
            offset,
            length,
            crc32,
        }),
        Ok(None) => Err(
            "未找到整合包载荷：安装器尾部没有 NKSOLO1 尾标，请用整合包安装器或指定外部 ZIP"
                .to_string(),
        ),
        Err(e) => Err(format!("读取整合包尾标失败：{e}")),
    }
}

/// 读取 exe 尾部的 32 字节尾标
fn read_trailer(exe: &Path) -> Result<Option<(u64, u64, u32)>, String> {
    let mut file = File::open(exe).map_err(|e| format!("无法打开安装器自身：{e}"))?;
    let total = file
        .metadata()
        .map_err(|e| format!("无法读取安装器大小：{e}"))?
        .len();
    if total < TRAILER_SIZE {
        return Ok(None);
    }

    file.seek(SeekFrom::End(-(TRAILER_SIZE as i64)))
        .map_err(|e| format!("无法定位安装器尾标：{e}"))?;
    let mut buffer = [0u8; TRAILER_SIZE as usize];
    file.read_exact(&mut buffer)
        .map_err(|e| format!("无法读取安装器尾标：{e}"))?;

    if &buffer[0..8] != TRAILER_MAGIC {
        return Ok(None);
    }

    let offset = u64::from_le_bytes(buffer[8..16].try_into().unwrap());
    let length = u64::from_le_bytes(buffer[16..24].try_into().unwrap());
    let crc32 = u32::from_le_bytes(buffer[24..28].try_into().unwrap());
    if offset == 0
        || length == 0
        || offset > total - TRAILER_SIZE
        || length > total - TRAILER_SIZE - offset
    {
        return Err("整合包载荷位置越界".to_string());
    }
    Ok(Some((offset, length, crc32)))
}

// ---- 读取载荷内容 ----

/// 既可读又可定位的流（zip crate 需要）
trait ReadSeek: Read + Seek {}
impl<T: Read + Seek> ReadSeek for T {}

/// 把文件里的一段（载荷区）包成只读可定位流
struct RangeReader {
    file: File,
    start: u64,
    length: u64,
    pos: u64,
}

impl RangeReader {
    fn open(exe: &Path, offset: u64, length: u64) -> std::io::Result<Self> {
        let mut file = File::open(exe)?;
        file.seek(SeekFrom::Start(offset))?;
        Ok(Self {
            file,
            start: offset,
            length,
            pos: 0,
        })
    }
}

impl Read for RangeReader {
    fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
        let remaining = self.length - self.pos;
        if remaining == 0 {
            return Ok(0);
        }
        let want = buffer.len().min(remaining as usize);
        let read = self.file.read(&mut buffer[..want])?;
        self.pos += read as u64;
        Ok(read)
    }
}

impl Seek for RangeReader {
    fn seek(&mut self, pos: SeekFrom) -> std::io::Result<u64> {
        let target = match pos {
            SeekFrom::Start(offset) => offset as i64,
            SeekFrom::Current(offset) => self.pos as i64 + offset,
            SeekFrom::End(offset) => self.length as i64 + offset,
        };
        if target < 0 || target as u64 > self.length {
            return Err(std::io::Error::new(
                std::io::ErrorKind::InvalidInput,
                "载荷定位越界",
            ));
        }
        self.pos = target as u64;
        self.file.seek(SeekFrom::Start(self.start + self.pos))?;
        Ok(self.pos)
    }
}

/// 打开载荷的 ZIP 内容
fn open_payload_reader(payload: &PayloadKind) -> Result<Box<dyn ReadSeek>, String> {
    match payload {
        PayloadKind::Embedded {
            exe,
            offset,
            length,
            ..
        } => {
            let reader = RangeReader::open(exe, *offset, *length)
                .map_err(|e| format!("无法打开内嵌载荷：{e}"))?;
            Ok(Box::new(reader))
        }
        PayloadKind::Archive { path } => {
            let file = File::open(path).map_err(|e| format!("无法打开整合包文件：{e}"))?;
            Ok(Box::new(file))
        }
    }
}

/// 从载荷里读出 manifest.json
fn read_manifest(archive: &mut zip::ZipArchive<Box<dyn ReadSeek>>) -> Result<SoloManifest, String> {
    let mut index = None;
    for i in 0..archive.len() {
        let entry = archive
            .by_index(i)
            .map_err(|e| format!("读取整合包条目失败：{e}"))?;
        if entry.name().eq_ignore_ascii_case("manifest.json") {
            index = Some(i);
            break;
        }
    }
    let Some(index) = index else {
        return Err("整合包缺少 manifest.json".to_string());
    };

    let mut entry = archive
        .by_index(index)
        .map_err(|e| format!("读取 manifest.json 失败：{e}"))?;
    if entry.size() > MANIFEST_MAX_BYTES {
        return Err(format!("manifest.json 体积超过上限：{} 字节", entry.size()));
    }

    let mut buffer = Vec::new();
    entry
        .read_to_end(&mut buffer)
        .map_err(|e| format!("读取 manifest.json 失败：{e}"))?;
    if buffer.len() as u64 > MANIFEST_MAX_BYTES {
        return Err("manifest.json 体积超过上限".to_string());
    }
    let json =
        String::from_utf8(buffer).map_err(|_| "manifest.json 不是合法的 UTF-8".to_string())?;
    SoloManifest::parse(&json)
}

// ---- 状态查询 ----

/// 读出载荷里的清单：没有载荷、载荷打不开或清单不合法都返回 None。
fn payload_manifest(explicit: Option<&Path>) -> Option<SoloManifest> {
    let kind = detect_payload(explicit)?;
    let reader = open_payload_reader(&kind).ok()?;
    let mut archive = zip::ZipArchive::new(reader).ok()?;
    read_manifest(&mut archive).ok()
}

/// 清单是否要求静默安装（不开界面，装完直接进游戏）。读不到清单一律按 false 处理。
pub fn manifest_silent(explicit: Option<&Path>) -> bool {
    payload_manifest(explicit).is_some_and(|manifest| manifest.silent)
}

/// 无窗口安装的落点：--dir 优先，否则按清单展示名推默认目录。
pub fn headless_target_dir(explicit: Option<&Path>, dir: Option<&str>) -> PathBuf {
    if let Some(dir) = dir.map(str::trim).filter(|dir| !dir.is_empty()) {
        return PathBuf::from(dir);
    }
    match payload_manifest(explicit) {
        Some(manifest) => PathBuf::from(default_pack_dir(&manifest.display_name())),
        None => PathBuf::from(default_pack_dir("NekoSolo")),
    }
}

/// 查询整合包状态
pub fn status(explicit: Option<&Path>) -> SoloStatus {
    let payload = detect_payload(explicit);
    let mut result = SoloStatus {
        has_payload: payload.is_some(),
        payload_kind: payload
            .as_ref()
            .map(|kind| kind.kind_name().to_string())
            .unwrap_or_else(|| "none".to_string()),
        payload_source: payload.as_ref().map(|kind| kind.source()),
        manifest: None,
        default_pack_dir: default_pack_dir("NekoSolo"),
        package_path: explicit
            .filter(|path| path.is_file())
            .map(|path| path.to_string_lossy().to_string()),
        software_installed: false,
        software_path: None,
    };

    if let Some(manifest) = payload_manifest(explicit) {
        result.default_pack_dir = default_pack_dir(&manifest.display_name());
        result.manifest = Some(SoloManifestSummary::from(&manifest));
    }
    result
}

/// 默认整合包安装目录：%UserProfile%\NekoSolo\<展示名>
pub fn default_pack_dir(display_name: &str) -> String {
    let home = std::env::var_os("USERPROFILE")
        .or_else(|| std::env::var_os("HOME"))
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from("."));
    home.join(DEFAULT_PACK_ROOT)
        .join(sanitize_dir_name(display_name))
        .to_string_lossy()
        .to_string()
}

/// 非法文件名字符替换为 _
pub fn sanitize_dir_name(name: &str) -> String {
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
        "NekoSolo".to_string()
    } else {
        trimmed
    }
}

// ---- 安装主流程 ----

/// 安装整合包（同步执行，应在后台线程中运行）
pub fn install(
    options: &SoloInstallOptions,
    on_progress: &mut dyn FnMut(SoloProgress),
) -> SoloInstallReport {
    let started = Instant::now();
    reset_cancel();

    // 不做 canonicalize：目标目录可能还不存在，且 Windows 上会带上 \\?\ 前缀影响展示；
    // 只把正斜杠统一成反斜杠（快捷方式/内核等 Windows API 对正斜杠支持不一致）
    let target = crate::installer::normalize_root(&options.target_dir);

    let mut report = SoloInstallReport {
        success: false,
        cancelled: false,
        message: String::new(),
        warning: None,
        pack_id: String::new(),
        pack_name: String::new(),
        install_dir: target.to_string_lossy().to_string(),
        file_count: 0,
        written_bytes: 0,
        elapsed_ms: 0,
    };

    let outcome = install_inner(options, &target, started, on_progress, &mut report);
    report.elapsed_ms = started.elapsed().as_millis() as u64;
    if let Err(message) = outcome {
        report.success = false;
        report.cancelled = cancelled();
        report.message = if report.cancelled {
            "已取消整合包安装，本次写出的文件已回滚".to_string()
        } else {
            message
        };
    }
    report
}

/// 实际安装流程：准备阶段清单，失败或取消时按清单回滚
fn install_inner(
    options: &SoloInstallOptions,
    target: &Path,
    started: Instant,
    on_progress: &mut dyn FnMut(SoloProgress),
    report: &mut SoloInstallReport,
) -> Result<(), String> {
    let mut log_lines: Vec<String> = Vec::new();
    // 阶段清单：实时记录本次写出的相对路径，失败/取消时按它回滚
    let mut tracker = StageTracker::prepare(target, &mut log_lines)?;
    let result = install_steps(
        options,
        target,
        started,
        &mut tracker,
        &mut log_lines,
        on_progress,
        report,
    );
    if result.is_err() {
        tracker.rollback(&mut log_lines);
    }
    result
}

/// 安装步骤主体
fn install_steps(
    options: &SoloInstallOptions,
    target: &Path,
    started: Instant,
    tracker: &mut StageTracker,
    log_lines: &mut Vec<String>,
    on_progress: &mut dyn FnMut(SoloProgress),
    report: &mut SoloInstallReport,
) -> Result<(), String> {
    let mut step;
    let mut file_count: u64 = 0;
    let mut written_bytes: u64 = 0;

    macro_rules! progress {
        ($ratio:expr, $detail:expr) => {{
            let ratio = $ratio as f32;
            emit_progress(
                on_progress,
                step,
                ratio,
                $detail,
                log_lines.as_slice(),
                file_count,
                written_bytes,
            );
        }};
    }

    // ---- Check ----
    step = SoloStep::Check;
    progress!(0.0, "");
    let payload = resolve_payload(options.package_path.as_deref())?;
    log_lines.push(format!("payload: {}", payload.source()));

    let reader = open_payload_reader(&payload)?;
    let mut archive =
        zip::ZipArchive::new(reader).map_err(|e| format!("整合包不是有效的 ZIP：{e}"))?;
    let manifest = read_manifest(&mut archive)?;
    report.pack_id = manifest.pack_id.clone();
    report.pack_name = manifest.display_name();
    log_lines.push(format!(
        "manifest: {} {}（{}）",
        manifest.display_name(),
        manifest.version_display(),
        manifest.loader_display()
    ));

    if std::fs::create_dir_all(target).is_err() {
        return Err(format!("无法创建整合包安装目录：{}", target.display()));
    }

    // ---- Verify ----
    step = SoloStep::Verify;
    progress!(0.0, "");
    if let PayloadKind::Embedded {
        exe,
        offset,
        length,
        crc32,
    } = &payload
    {
        let actual = verify_crc32(exe, *offset, *length, on_progress, log_lines)?;
        if actual != *crc32 {
            return Err(format!(
                "整合包 CRC32 校验失败（期望 0x{:08X}，实际 0x{:08X}）",
                crc32, actual
            ));
        }
        log_lines.push("crc32: OK".to_string());
    } else {
        let size = archive_size(&mut archive)?;
        if size > ARCHIVE_MAX_BYTES {
            return Err(format!("整合包体积超过上限：{size} 字节"));
        }
        log_lines.push(format!("zip: OK（{size} 字节）"));
    }

    verify_entries(&mut archive, on_progress, log_lines)?;
    let prefix = launcher_prefix(&mut archive)?;
    log_lines.push(format!("launcher: {prefix}{LAUNCHER_FILE_NAME}"));
    progress!(1.0, "");

    // ---- Extract ----
    step = SoloStep::Extract;
    progress!(0.0, "");
    let (count, bytes) = extract_prefix(
        &mut archive,
        &prefix,
        target,
        tracker,
        on_progress,
        log_lines,
    )?;
    if count == 0 {
        return Err("整合包没有可释放的启动器文件".to_string());
    }
    file_count += count;
    written_bytes += bytes;
    report.file_count = file_count;
    report.written_bytes = written_bytes;
    log_lines.push(format!("extract: {count} 个文件 → {}", target.display()));
    progress!(1.0, "");

    // ---- Config ----
    step = SoloStep::Config;
    progress!(0.0, "");
    let config_path = target.join(CONFIG_FILE_NAME);
    tracker.preserve(&config_path);
    write_solo_json(&config_path, &manifest, options)?;
    log_lines.push(format!("config: {}", config_path.display()));

    if options.portable {
        let flag = target.join(PORTABLE_FLAG_NAME);
        tracker.preserve(&flag);
        std::fs::write(&flag, b"").map_err(|e| format!("写入便携模式标记失败：{e}"))?;
        log_lines.push(format!("config: {}", flag.display()));
    }
    progress!(1.0, "");

    // ---- Minecraft ----
    step = SoloStep::Minecraft;
    progress!(0.0, "");
    let mc_target = target.join(".minecraft");
    let (mc_count, mc_bytes) = extract_prefix(
        &mut archive,
        "minecraft/",
        &mc_target,
        tracker,
        on_progress,
        log_lines,
    )?;
    file_count += mc_count;
    written_bytes += mc_bytes;
    if mc_count > 0 {
        log_lines.push(format!(
            "minecraft: minecraft/ → {}（{mc_count} 个文件）",
            mc_target.display()
        ));
    } else {
        log_lines.push("minecraft: 整合包内未附带游戏文件，将在首次启动时补全".to_string());
    }

    let jre_target = mc_target.join("runtime").join("jre");
    let (jre_count, jre_bytes) = extract_prefix(
        &mut archive,
        "jre/",
        &jre_target,
        tracker,
        on_progress,
        log_lines,
    )?;
    file_count += jre_count;
    written_bytes += jre_bytes;
    if jre_count > 0 {
        log_lines.push(format!(
            "java: jre/ → {}（{jre_count} 个文件）",
            jre_target.display()
        ));
    }
    report.file_count = file_count;
    report.written_bytes = written_bytes;
    progress!(1.0, "");

    // ---- Finish ----
    step = SoloStep::Finish;
    progress!(0.0, "");
    let marker_path = target.join(INSTALL_MARKER_NAME);
    tracker.preserve(&marker_path);
    write_install_marker(&marker_path, &manifest, started)?;
    log_lines.push(format!("marker: {}", marker_path.display()));

    // 阶段清单只在安装全部成功后删除
    tracker.finish();
    log_lines.push(format!("done: {:.1}s", started.elapsed().as_secs_f64()));

    if options.create_shortcut {
        let launcher = target.join(LAUNCHER_FILE_NAME);
        match crate::installer::create_user_desktop_shortcut(
            &manifest.display_name(),
            &launcher,
            target,
        ) {
            Ok(()) => log_lines.push(format!("shortcut: {}", manifest.display_name())),
            Err(e) => {
                let text = format!("未能创建桌面快捷方式：{e}");
                log_lines.push(text.clone());
                report.warning = Some(text);
            }
        }
    }

    if options.launch_after {
        let launcher = target.join(LAUNCHER_FILE_NAME);
        let arguments = launcher_arguments(&manifest);
        match crate::installer::launch_program(&launcher, target, &arguments) {
            Ok(()) => log_lines.push(format!("launch: {}", launcher.display())),
            Err(e) => {
                let text = format!("未能启动启动器：{e}");
                log_lines.push(text.clone());
                report.warning = Some(text);
            }
        }
    }

    report.success = true;
    report.message = format!("整合包已安装到 {}", options.target_dir.display());
    progress!(1.0, "");
    Ok(())
}

/// 校验内嵌载荷的 CRC32
fn verify_crc32(
    exe: &Path,
    offset: u64,
    length: u64,
    on_progress: &mut dyn FnMut(SoloProgress),
    log_lines: &[String],
) -> Result<u32, String> {
    let mut file = File::open(exe).map_err(|e| format!("无法打开安装器自身：{e}"))?;
    file.seek(SeekFrom::Start(offset))
        .map_err(|e| format!("无法定位内嵌载荷：{e}"))?;

    let mut hasher = crc32fast::Hasher::new();
    let mut buffer = vec![0u8; 512 * 1024];
    let mut remaining = length;
    while remaining > 0 {
        if cancelled() {
            return Err("已取消".to_string());
        }
        let want = buffer.len().min(remaining as usize);
        let read = file
            .read(&mut buffer[..want])
            .map_err(|e| format!("读取内嵌载荷失败：{e}"))?;
        if read == 0 {
            return Err("内嵌载荷被截断".to_string());
        }
        hasher.update(&buffer[..read]);
        remaining -= read as u64;
        emit_progress(
            on_progress,
            SoloStep::Verify,
            1.0 - (remaining as f32 / length as f32),
            "",
            log_lines,
            0,
            0,
        );
    }
    Ok(hasher.finalize())
}

/// 统计 ZIP 内所有条目的解压后体积
fn archive_size<R: Read + Seek>(archive: &mut zip::ZipArchive<R>) -> Result<u64, String> {
    let mut total: u64 = 0;
    for i in 0..archive.len() {
        let entry = archive
            .by_index(i)
            .map_err(|e| format!("读取整合包条目失败：{e}"))?;
        let size = entry.size();
        if size > ENTRY_MAX_BYTES {
            return Err(format!("整合包条目体积超限：{}", entry.name()));
        }
        total = total.saturating_add(size);
        if total > EXTRACTED_MAX_BYTES {
            return Err("整合包解压后总体积超限".to_string());
        }
    }
    Ok(total)
}

/// 统一校验条目路径（防 zip slip）、体积与完整性
fn verify_entries<R: Read + Seek>(
    archive: &mut zip::ZipArchive<R>,
    on_progress: &mut dyn FnMut(SoloProgress),
    log_lines: &[String],
) -> Result<(), String> {
    let count = archive.len();
    if count == 0 {
        return Err("整合包为空".to_string());
    }
    if count > MAX_ENTRIES {
        return Err(format!("整合包条目数超过上限：{count}"));
    }

    for i in 0..count {
        if cancelled() {
            return Err("已取消".to_string());
        }
        let mut entry = archive
            .by_index(i)
            .map_err(|e| format!("读取整合包条目失败：{e}"))?;
        let name = entry.name().to_string();
        check_entry_name(&name)?;
        let size = entry.size();
        if size > ENTRY_MAX_BYTES {
            return Err(format!("整合包条目体积超限：{name}"));
        }

        // 读尽条目流会触发 zip 的 CRC32 校验：长度对不上说明包被截断或伪造
        let mut actual: u64 = 0;
        let mut buffer = vec![0u8; 128 * 1024];
        loop {
            let read = entry
                .read(&mut buffer)
                .map_err(|e| format!("整合包条目损坏（{name}）：{e}"))?;
            if read == 0 {
                break;
            }
            actual += read as u64;
            if actual > size || actual > ENTRY_MAX_BYTES {
                return Err(format!("整合包条目实际体积超限：{name}"));
            }
        }
        if actual != size {
            return Err(format!("整合包条目长度不符（疑似截断或伪造）：{name}"));
        }

        emit_progress(
            on_progress,
            SoloStep::Verify,
            (i + 1) as f32 / count as f32,
            "",
            log_lines,
            0,
            0,
        );
    }
    Ok(())
}

/// 条目路径合法性：拒绝绝对路径、盘符、.. 段、控制字符、保留设备名与结尾点/空格
fn check_entry_name(name: &str) -> Result<(), String> {
    let normalized = name.replace('\\', "/");
    // 目录条目以 / 结尾（用 zip/7-Zip 打的包常带这种条目），解压阶段会跳过它；
    // 这里只去掉末尾这一个分隔符，中间的空段（"files//x"）仍然非法
    let normalized = normalized.strip_suffix('/').unwrap_or(&normalized);
    if normalized.is_empty()
        || normalized.starts_with('/')
        || normalized.contains(':')
        || normalized.chars().any(|ch| ch.is_control())
    {
        return Err(format!("整合包条目路径非法：{name}"));
    }
    for part in normalized.split('/') {
        if part.is_empty() || part == ".." || part == "." {
            return Err(format!("整合包条目路径非法：{name}"));
        }
        // Windows 会悄悄吞掉结尾的点与空格（"a." 与 "a" 是同一个文件），
        // 保留设备名（CON/NUL/COM1…）会打开设备而不是普通文件，都会让解压落到意料之外的地方。
        if part.ends_with('.') || part.ends_with(' ') {
            return Err(format!(
                "整合包条目路径非法（结尾的点或空格会被 Windows 吞掉）：{name}"
            ));
        }
        if is_windows_reserved_name(part) {
            return Err(format!("整合包条目路径非法（Windows 保留设备名）：{name}"));
        }
    }
    Ok(())
}

/// Windows 保留设备名：主名（第一个点之前、去掉尾随空格）忽略大小写匹配
fn is_windows_reserved_name(part: &str) -> bool {
    let stem = part
        .split('.')
        .next()
        .unwrap_or("")
        .trim_end_matches(' ')
        .to_ascii_uppercase();
    matches!(
        stem.as_str(),
        "CON"
            | "PRN"
            | "AUX"
            | "NUL"
            | "COM1"
            | "COM2"
            | "COM3"
            | "COM4"
            | "COM5"
            | "COM6"
            | "COM7"
            | "COM8"
            | "COM9"
            | "LPT1"
            | "LPT2"
            | "LPT3"
            | "LPT4"
            | "LPT5"
            | "LPT6"
            | "LPT7"
            | "LPT8"
            | "LPT9"
    )
}

/// 找到启动器所在的前缀：新包用 files/，旧包用 overrides/
fn launcher_prefix<R: Read + Seek>(archive: &mut zip::ZipArchive<R>) -> Result<String, String> {
    for i in 0..archive.len() {
        let entry = archive
            .by_index(i)
            .map_err(|e| format!("读取整合包条目失败：{e}"))?;
        let name = entry.name().replace('\\', "/");
        if name.eq_ignore_ascii_case(&format!("files/{LAUNCHER_FILE_NAME}")) {
            return Ok("files/".to_string());
        }
    }
    for i in 0..archive.len() {
        let entry = archive
            .by_index(i)
            .map_err(|e| format!("读取整合包条目失败：{e}"))?;
        let name = entry.name().replace('\\', "/");
        if name.eq_ignore_ascii_case(&format!("overrides/{LAUNCHER_FILE_NAME}")) {
            return Ok("overrides/".to_string());
        }
    }
    Err(format!(
        "整合包缺少 files/{LAUNCHER_FILE_NAME}，请使用新版导出器重新打包"
    ))
}

/// 释放某个前缀下的全部条目
fn extract_prefix<R: Read + Seek>(
    archive: &mut zip::ZipArchive<R>,
    prefix: &str,
    target_root: &Path,
    tracker: &mut StageTracker,
    on_progress: &mut dyn FnMut(SoloProgress),
    log_lines: &[String],
) -> Result<(u64, u64), String> {
    let mut indices: Vec<usize> = Vec::new();
    let mut total: u64 = 0;
    for i in 0..archive.len() {
        let entry = archive
            .by_index(i)
            .map_err(|e| format!("读取整合包条目失败：{e}"))?;
        let name = entry.name().replace('\\', "/");
        if !has_prefix_ignore_ascii_case(&name, prefix) || name.ends_with('/') {
            continue;
        }
        let size = entry.size();
        if size > ENTRY_MAX_BYTES {
            return Err(format!("整合包条目体积超限：{name}"));
        }
        total = total.saturating_add(size);
        if total > EXTRACTED_MAX_BYTES {
            return Err("整合包解压后总体积超限".to_string());
        }
        indices.push(i);
    }
    if indices.len() > MAX_ENTRIES {
        return Err(format!("整合包释放条目数超过上限：{}", indices.len()));
    }
    if indices.is_empty() {
        return Ok((0, 0));
    }

    let mut written: u64 = 0;
    let mut count: u64 = 0;
    for index in indices {
        if cancelled() {
            return Err("已取消".to_string());
        }
        let mut entry = archive
            .by_index(index)
            .map_err(|e| format!("读取整合包条目失败：{e}"))?;
        let name = entry.name().replace('\\', "/");
        if !has_prefix_ignore_ascii_case(&name, prefix) {
            continue;
        }
        // 按 ASCII 前缀长度切片：前缀不区分大小写但字节数不变，边界安全
        let relative = name[prefix.len()..].replace('/', "\\");
        let destination = safe_combine(target_root, &relative)?;
        if let Some(parent) = destination.parent() {
            std::fs::create_dir_all(parent)
                .map_err(|e| format!("无法创建目录 {}：{e}", parent.display()))?;
        }

        // 先登记并备份旧文件再写：写到一半失败（磁盘满、被占用）时目标路径已在清单里，
        // 回滚能删掉半成品；覆盖已有文件则能把旧版本还原回来。
        tracker.preserve(&destination);

        let mut output = File::create(&destination)
            .map_err(|e| format!("无法写入 {}：{e}", destination.display()))?;
        let copied = std::io::copy(&mut entry, &mut output)
            .map_err(|e| format!("写入 {} 失败：{e}", destination.display()))?;
        output
            .flush()
            .map_err(|e| format!("写入 {} 失败：{e}", destination.display()))?;

        written += copied;
        count += 1;
        emit_progress(
            on_progress,
            SoloStep::Extract,
            written as f32 / total.max(1) as f32,
            "",
            log_lines,
            count,
            written,
        );
    }
    Ok((count, written))
}

/// 前缀匹配不区分 ASCII 大小写（清单/解压对 Files/、Minecraft/、JRE/ 等大小写一致）
fn has_prefix_ignore_ascii_case(name: &str, prefix: &str) -> bool {
    name.len() >= prefix.len()
        && name.is_char_boundary(prefix.len())
        && name.as_bytes()[..prefix.len()].eq_ignore_ascii_case(prefix.as_bytes())
}

/// 拼接目标路径并断言没有越界
fn safe_combine(root: &Path, relative: &str) -> Result<PathBuf, String> {
    let mut full = root.to_path_buf();
    let mut first = true;
    for part in relative.split(['\\', '/']) {
        if part.is_empty() || part == "." {
            continue;
        }
        if part == ".." {
            return Err(format!("整合包条目路径越界：{relative}"));
        }
        // 安装器自己的阶段清单 / 备份目录 / 完成标记是保留名，整合包条目不能覆盖或借用
        if first && part.to_ascii_lowercase().starts_with(".nekosolo-") {
            return Err(format!("整合包条目使用了安装器保留名：{relative}"));
        }
        first = false;
        full.push(part);
    }
    // 词法兜底：拼接结果必须仍在根目录内（根目录自身要带分隔符，避免 C:\a 匹配 C:\ab）
    let root_text = root.to_string_lossy().to_lowercase();
    let full_text = full.to_string_lossy().to_lowercase();
    let root_prefix = if root_text.ends_with('\\') || root_text.ends_with('/') {
        root_text.clone()
    } else {
        format!("{}{}", root_text, std::path::MAIN_SEPARATOR)
    };
    if !full_text.starts_with(&root_prefix) {
        return Err(format!("整合包条目路径越界：{relative}"));
    }
    Ok(full)
}

// ---- 配置与标记 ----

/// 安装完拉起启动器时带的参数。
///
/// 静默包＝即开即玩：让启动器跳过首次向导，并在主窗口就绪后自动启动一次选中的实例。
/// 这个参数只由安装器在安装成功后给出，玩家自己双击启动器不会自动进游戏。
fn launcher_arguments(manifest: &SoloManifest) -> Vec<String> {
    if manifest.silent {
        vec!["--solo-autostart".to_string()]
    } else {
        Vec::new()
    }
}

/// 写入 solo.json（字段名必须与启动器读取的一致；非 ASCII 不转义）
fn write_solo_json(
    path: &Path,
    manifest: &SoloManifest,
    options: &SoloInstallOptions,
) -> Result<(), String> {
    let config = SoloConfigFile {
        pack_id: manifest.pack_id.clone(),
        pack_name: manifest.pack_name.clone(),
        pack_version: manifest.pack_version.clone(),
        mc_version: manifest.mc_version.clone(),
        loader_name: manifest.loader_name.clone(),
        loader_version: manifest.loader_version.clone(),
        version_id: manifest.version_id.clone(),
        simple_mode: manifest.simple_mode,
        has_java: manifest.has_java,
        author: manifest.author.clone(),
        update_link: manifest.update_link.clone(),
        silent: manifest.silent,
        launcher_exe: LAUNCHER_FILE_NAME.to_string(),
        portable: options.portable,
        installed_at: iso_timestamp(),
    };

    // serde_json 默认不转义非 ASCII，中文包名会原样写进文件
    let text =
        serde_json::to_string_pretty(&config).map_err(|e| format!("序列化 solo.json 失败：{e}"))?;
    std::fs::write(path, text.as_bytes()).map_err(|e| format!("写入 solo.json 失败：{e}"))
}

/// solo.json 的字段名与启动器 SoloInstallation.cs 读取的完全一致
#[derive(serde::Serialize)]
struct SoloConfigFile {
    #[serde(rename = "PackId")]
    pack_id: String,
    #[serde(rename = "PackName")]
    pack_name: String,
    #[serde(rename = "PackVersion")]
    pack_version: String,
    #[serde(rename = "McVersion")]
    mc_version: String,
    #[serde(rename = "LoaderName")]
    loader_name: String,
    #[serde(rename = "LoaderVersion")]
    loader_version: String,
    #[serde(rename = "VersionId")]
    version_id: String,
    #[serde(rename = "SimpleMode")]
    simple_mode: bool,
    #[serde(rename = "HasJava")]
    has_java: bool,
    #[serde(rename = "Author")]
    author: String,
    #[serde(rename = "UpdateLink")]
    update_link: String,
    #[serde(rename = "Silent")]
    silent: bool,
    #[serde(rename = "LauncherExe")]
    launcher_exe: String,
    #[serde(rename = "Portable")]
    portable: bool,
    #[serde(rename = "InstalledAt")]
    installed_at: String,
}

/// 写入 .nekosolo-installed（key=value 文本）
fn write_install_marker(
    path: &Path,
    manifest: &SoloManifest,
    started: Instant,
) -> Result<(), String> {
    let text = format!(
        "pack={}\nversion={}\nelapsed={:.1}s\n",
        escape_marker_value(&manifest.pack_id),
        escape_marker_value(&manifest.version_display()),
        started.elapsed().as_secs_f64()
    );
    std::fs::write(path, text.as_bytes()).map_err(|e| format!("写入安装标记失败：{e}"))
}

/// 剔除 marker 值里的控制字符，防止伪造 key=value 记录
fn escape_marker_value(value: &str) -> String {
    value.chars().filter(|ch| !ch.is_control()).collect()
}

// ---- 阶段清单（回滚） ----

/// 安装阶段清单：实时记录本次写出的相对路径
struct StageTracker {
    marker_path: PathBuf,
    /// 覆盖已有文件前的留底目录：失败/取消时按清单还原旧版本
    backup_dir: PathBuf,
    root: PathBuf,
    file: Option<File>,
}

impl StageTracker {
    /// 准备阶段清单：先清理上次异常退出留下的残留（有备份就还原），再打开一个空清单
    fn prepare(root: &Path, log_lines: &mut Vec<String>) -> Result<Self, String> {
        let marker_path = root.join(STAGE_MARKER_NAME);
        let backup_dir = root.join(STAGE_BACKUP_NAME);
        if marker_path.is_file() {
            let mut cleaned = 0;
            if let Ok(text) = std::fs::read_to_string(&marker_path) {
                for line in text.lines() {
                    let relative = line.trim();
                    if relative.is_empty() {
                        continue;
                    }
                    if restore_or_delete(root, &backup_dir, relative) {
                        cleaned += 1;
                    }
                }
            }
            if cleaned > 0 {
                log_lines.push(format!(
                    "cleanup: 清理上次未完成安装残留的 {cleaned} 个文件"
                ));
            }
            let _ = std::fs::remove_file(&marker_path);
        }
        // 没有清单的备份目录说明不了改过哪些文件，直接清掉残留
        if backup_dir.exists() {
            let _ = std::fs::remove_dir_all(&backup_dir);
        }

        std::fs::create_dir_all(root).map_err(|e| format!("无法创建安装目录：{e}"))?;
        let file = File::create(&marker_path)
            .map_err(|e| format!("无法创建阶段清单 {}：{e}", marker_path.display()))?;
        Ok(Self {
            marker_path,
            backup_dir,
            root: root.to_path_buf(),
            file: Some(file),
        })
    }

    /// 写出文件之前调用：登记路径；目标位置已有旧文件时先挪进备份目录留底。
    /// 之后写入失败、被取消或后续步骤失败时，回滚会把旧文件还原回原位。
    fn preserve(&mut self, path: &Path) {
        let Some(relative) = self.relative_of(path) else {
            return;
        };
        if path.is_file() {
            if let Ok(backup) = safe_combine(&self.backup_dir, &relative) {
                if !backup.is_file() {
                    if let Some(parent) = backup.parent() {
                        let _ = std::fs::create_dir_all(parent);
                    }
                    if std::fs::rename(path, &backup).is_err() {
                        // 挪不动（被占用 / 跨卷）就复制一份留底
                        if std::fs::copy(path, &backup).is_err() {
                            let _ = std::fs::remove_file(&backup);
                        }
                    }
                }
            }
        }
        self.append_record(&relative);
    }

    fn relative_of(&self, path: &Path) -> Option<String> {
        let relative = path
            .strip_prefix(&self.root)
            .ok()?
            .to_string_lossy()
            .to_string();
        // 不在安装目录内（如桌面快捷方式）或根目录自身不纳入回滚范围
        if relative.is_empty() {
            None
        } else {
            Some(relative)
        }
    }

    fn append_record(&mut self, relative: &str) {
        let Some(file) = self.file.as_mut() else {
            return;
        };
        let _ = writeln!(file, "{relative}");
        let _ = file.flush();
    }

    /// 安装成功：删除阶段清单与备份
    fn finish(&mut self) {
        self.file = None;
        let _ = std::fs::remove_file(&self.marker_path);
        let _ = std::fs::remove_dir_all(&self.backup_dir);
    }

    /// 安装失败或取消：按清单还原旧文件 / 删除本次新写出的文件
    fn rollback(&mut self, log_lines: &mut Vec<String>) {
        self.file = None;
        let mut cleaned = 0;
        if let Ok(text) = std::fs::read_to_string(&self.marker_path) {
            for line in text.lines() {
                let relative = line.trim();
                if relative.is_empty() {
                    continue;
                }
                if restore_or_delete(&self.root, &self.backup_dir, relative) {
                    cleaned += 1;
                }
            }
        }
        let _ = std::fs::remove_file(&self.marker_path);
        let _ = std::fs::remove_dir_all(&self.backup_dir);
        if cleaned > 0 {
            log_lines.push(format!("cleanup: 已回滚 {cleaned} 个文件"));
        }
    }
}

/// 回滚清单里的一个相对路径：有备份就删掉本次写出的文件并把旧文件放回原位，
/// 没有备份则删除本次新写出的文件。返回是否处理成功。
fn restore_or_delete(root: &Path, backup_dir: &Path, relative: &str) -> bool {
    let Ok(full) = safe_combine(root, relative) else {
        return false;
    };
    let backup = safe_combine(backup_dir, relative)
        .ok()
        .filter(|path| path.is_file());
    if let Some(backup) = backup {
        if full.is_file() {
            let _ = std::fs::remove_file(&full);
        }
        if let Some(parent) = full.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        if std::fs::rename(&backup, &full).is_ok() {
            return true;
        }
        // 跨卷等情况 rename 失败：复制回原位再删备份
        if std::fs::copy(&backup, &full).is_ok() {
            let _ = std::fs::remove_file(&backup);
            return true;
        }
        return false;
    }
    if !full.is_file() {
        return false;
    }
    std::fs::remove_file(&full).is_ok()
}

// ---- 进度 ----

/// 汇报进度
fn emit_progress(
    on_progress: &mut dyn FnMut(SoloProgress),
    step: SoloStep,
    ratio: f32,
    detail: &str,
    log_lines: &[String],
    file_count: u64,
    written_bytes: u64,
) {
    let ratio = ratio.clamp(0.0, 1.0);
    let index = step as usize;
    // 全局百分比：阶段序号 + 阶段内比例折算成 0..100
    let percent = (((index as f32 + ratio) / 6.0) * 100.0)
        .round()
        .clamp(0.0, 100.0) as u8;
    on_progress(SoloProgress {
        step: index as u8,
        step_name: step.title().to_string(),
        step_ratio: ratio,
        percent,
        detail: detail.to_string(),
        log: log_lines.last().cloned().unwrap_or_default(),
        file_count,
        written_bytes,
    });
}

// ---- 时间戳 ----

/// 生成 UTC ISO-8601 时间戳（不额外引入时间库）
pub fn iso_timestamp() -> String {
    let seconds = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|value| value.as_secs() as i64)
        .unwrap_or(0);
    let days = seconds.div_euclid(86_400);
    let rest = seconds.rem_euclid(86_400);
    let (year, month, day) = civil_from_days(days);
    format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}Z",
        rest / 3600,
        (rest % 3600) / 60,
        rest % 60
    )
}

/// 儒略日数 → 公历日期
fn civil_from_days(days: i64) -> (i64, u32, u32) {
    let shifted = days + 719_468;
    let era = if shifted >= 0 {
        shifted
    } else {
        shifted - 146_096
    }
    .div_euclid(146_097);
    let day_of_era = shifted - era * 146_097;
    let year_of_era =
        (day_of_era - day_of_era / 1460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let year = year_of_era + era * 400;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let month_part = (5 * day_of_year + 2) / 153;
    let day = (day_of_year - (153 * month_part + 2) / 5 + 1) as u32;
    let month = if month_part < 10 {
        month_part + 3
    } else {
        month_part - 9
    } as u32;
    (if month <= 2 { year + 1 } else { year }, month, day)
}

// ---- GitHub Releases ----

/// Release 资产
#[derive(Debug, Clone, serde::Serialize)]
pub struct ReleaseAsset {
    pub name: String,
    pub download_url: String,
    pub size: u64,
    pub digest: String,
}

/// 下载结果
#[derive(Debug, Clone, serde::Serialize)]
pub struct SoloDownloadReport {
    pub success: bool,
    pub message: String,
    pub path: Option<String>,
    pub asset_name: Option<String>,
    pub size: u64,
}

/// 下载进度
#[derive(Debug, Clone, serde::Serialize)]
pub struct SoloDownloadProgress {
    pub percent: u8,
    pub detail: String,
}

/// 生效的仓库（环境变量可覆盖，非法值回退默认）
pub fn release_repository() -> String {
    let candidate = std::env::var("NEKOSOLO_RELEASE_REPO")
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
        .unwrap_or_else(|| DEFAULT_RELEASE_REPO.to_string());
    if is_valid_repository(&candidate) {
        candidate
    } else {
        DEFAULT_RELEASE_REPO.to_string()
    }
}

/// 严格限定 owner/repo 两段
fn is_valid_repository(value: &str) -> bool {
    let parts: Vec<&str> = value.split('/').collect();
    if parts.len() != 2 {
        return false;
    }
    for part in parts {
        if part.is_empty() || part.len() > 100 || part.chars().all(|ch| ch == '.') {
            return false;
        }
        if !part
            .chars()
            .all(|ch| ch.is_ascii_alphanumeric() || ch == '-' || ch == '_' || ch == '.')
        {
            return false;
        }
    }
    true
}

/// 查询最新 Release 并挑出整合包资产
pub fn download_release_pack(
    repo: Option<&str>,
    on_progress: &mut dyn FnMut(SoloDownloadProgress),
) -> Result<SoloDownloadReport, String> {
    let repository = match repo {
        Some(value) if is_valid_repository(value.trim()) => value.trim().to_string(),
        Some(_) => {
            return Err("仓库名必须是 owner/repo 两段".to_string());
        }
        None => release_repository(),
    };

    let url = format!("https://api.github.com/repos/{repository}/releases/latest");
    on_progress(SoloDownloadProgress {
        percent: 5,
        detail: "查询 GitHub Releases…".to_string(),
    });
    let body = http_get_text(&url)?;
    let release: Value =
        serde_json::from_str(&body).map_err(|e| format!("解析 Release 失败：{e}"))?;

    let assets = release
        .get("assets")
        .and_then(Value::as_array)
        .ok_or_else(|| "Release 里没有资产列表".to_string())?;

    let mut selected: Option<ReleaseAsset> = None;
    for item in assets {
        let name = item
            .get("name")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        let lower = name.to_ascii_lowercase();
        // 只选明确标记的整合包 ZIP，避免误装普通启动器或其他平台的包
        if !lower.ends_with(".zip") || !lower.contains("nekosolo") {
            continue;
        }
        selected = Some(ReleaseAsset {
            name,
            download_url: item
                .get("browser_download_url")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
            size: item.get("size").and_then(Value::as_u64).unwrap_or(0),
            digest: item
                .get("digest")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
        });
        break;
    }

    let asset =
        selected.ok_or_else(|| "Release 里没有名字含 nekosolo 的 .zip 整合包".to_string())?;

    // digest 缺失或格式非法就无法校验完整性，直接拒绝
    let expected = parse_sha256_digest(&asset.digest)?;

    on_progress(SoloDownloadProgress {
        percent: 10,
        detail: format!("下载 {}…", asset.name),
    });

    let directory = std::env::temp_dir().join("Mofumofu-Solo");
    std::fs::create_dir_all(&directory)
        .map_err(|e| format!("无法创建下载目录 {}：{e}", directory.display()))?;
    let target = directory.join(sanitize_dir_name(&asset.name));

    let result = download_asset(&asset, &target, expected, on_progress);
    match result {
        Ok(size) => Ok(SoloDownloadReport {
            success: true,
            message: format!("整合包已下载到 {}", target.display()),
            path: Some(target.to_string_lossy().to_string()),
            asset_name: Some(asset.name),
            size,
        }),
        Err(e) => {
            let _ = std::fs::remove_file(&target);
            Err(e)
        }
    }
}

/// 解析 sha256 digest
fn parse_sha256_digest(digest: &str) -> Result<[u8; 32], String> {
    let trimmed = digest.trim();
    let Some(hex) = trimmed.strip_prefix("sha256:") else {
        return Err("资产缺少合法的 sha256 digest，拒绝下载无法校验完整性的整合包".to_string());
    };
    if hex.len() != 64 || !hex.chars().all(|ch| ch.is_ascii_hexdigit()) {
        return Err("资产 digest 不是合法的 SHA256 十六进制".to_string());
    }
    let mut out = [0u8; 32];
    for (index, chunk) in hex.as_bytes().chunks(2).enumerate() {
        let text = std::str::from_utf8(chunk).unwrap_or("");
        out[index] = u8::from_str_radix(text, 16)
            .map_err(|_| "资产 digest 不是合法的 SHA256 十六进制".to_string())?;
    }
    Ok(out)
}

/// 下载资产：逐跳校验主机、限制跳数、落盘后核对 SHA256 与长度
fn download_asset(
    asset: &ReleaseAsset,
    target: &Path,
    expected_sha256: [u8; 32],
    on_progress: &mut dyn FnMut(SoloDownloadProgress),
) -> Result<u64, String> {
    let mut current = asset.download_url.clone();
    // 初始地址必须来自远程 JSON：HTTPS 且落在 github.com
    validate_download_url(&current, true)?;

    let agent = http_agent();
    let mut redirects = 0usize;
    // 逐跳跟随重定向：禁自动跳转，每一跳都校验主机白名单
    let (mut response, content_length) = loop {
        let response = agent
            .get(&current)
            .call()
            .map_err(|e| format!("下载整合包失败：{e}"))?;
        let status = response.status().as_u16();
        if is_redirect(status) {
            if redirects >= MAX_REDIRECTS {
                return Err("整合包下载重定向次数过多".to_string());
            }
            let location = response
                .headers()
                .get("location")
                .and_then(|value| value.to_str().ok())
                .ok_or_else(|| "整合包下载重定向缺少 Location".to_string())?
                .to_string();
            let next = resolve_url(&current, &location)?;
            // 重定向后的资产 CDN 只允许 githubusercontent.com
            validate_download_url(&next, false)?;
            current = next;
            redirects += 1;
            continue;
        }
        let length = response
            .headers()
            .get("content-length")
            .and_then(|value| value.to_str().ok())
            .and_then(|value| value.parse::<u64>().ok());
        break (response, length);
    };
    let status = response.status().as_u16();

    if !(200..300).contains(&status) {
        return Err(format!("整合包下载失败：HTTP {status}"));
    }

    // 体积上限：声明长度与实际写入都要卡
    if let Some(length) = content_length {
        if length > ARCHIVE_MAX_BYTES {
            return Err(format!("整合包体积超过上限：{length} 字节"));
        }
    }

    let mut file =
        File::create(target).map_err(|e| format!("无法创建下载文件 {}：{e}", target.display()))?;
    let mut hasher = Sha256::new();
    let mut received: u64 = 0;
    let mut buffer = vec![0u8; 128 * 1024];

    let mut reader = response.body_mut().as_reader();
    loop {
        let read = reader
            .read(&mut buffer)
            .map_err(|e| format!("下载整合包失败：{e}"))?;
        if read == 0 {
            break;
        }
        received += read as u64;
        if received > ARCHIVE_MAX_BYTES {
            let _ = std::fs::remove_file(target);
            return Err(format!("整合包下载体积超过上限：{received} 字节"));
        }
        hasher.update(&buffer[..read]);
        file.write_all(&buffer[..read])
            .map_err(|e| format!("写入下载文件失败：{e}"))?;

        let percent = match content_length {
            Some(total) if total > 0 => ((received * 100) / total).min(99) as u8,
            _ => 10,
        };
        on_progress(SoloDownloadProgress {
            percent,
            detail: format!("已下载 {received} 字节"),
        });
    }
    file.flush().map_err(|e| format!("写入下载文件失败：{e}"))?;

    if let Some(total) = content_length {
        if received != total {
            let _ = std::fs::remove_file(target);
            return Err(format!(
                "整合包下载不完整：期望 {total} 字节，实际 {received} 字节"
            ));
        }
    }
    if asset.size > 0 && received != asset.size {
        let _ = std::fs::remove_file(target);
        return Err(format!(
            "整合包长度与 Release 声明不符：期望 {} 字节，实际 {received} 字节",
            asset.size
        ));
    }

    let digest = hasher.finalize();
    if digest.as_slice() != expected_sha256.as_slice() {
        let _ = std::fs::remove_file(target);
        return Err("整合包 SHA256 校验失败（与 Release digest 不符）".to_string());
    }

    on_progress(SoloDownloadProgress {
        percent: 100,
        detail: "下载完成".to_string(),
    });
    Ok(received)
}

/// HTTP 客户端：禁自动跳转、只走 HTTPS
fn http_agent() -> ureq::Agent {
    let tls = ureq::tls::TlsConfig::builder()
        .provider(ureq::tls::TlsProvider::NativeTls)
        .root_certs(ureq::tls::RootCerts::PlatformVerifier)
        .build();
    let config = ureq::Agent::config_builder()
        .tls_config(tls)
        .max_redirects(0)
        .https_only(true)
        .timeout_global(Some(Duration::from_secs(120)))
        .user_agent("Mofumofu-Installer/2.4")
        .build();
    config.into()
}

/// 读取文本响应
fn http_get_text(url: &str) -> Result<String, String> {
    let agent = http_agent();
    let mut response = agent
        .get(url)
        .call()
        .map_err(|e| format!("请求 GitHub API 失败：{e}"))?;
    let status = response.status().as_u16();
    if status == 404 {
        return Err("该仓库还没有发布任何 Release".to_string());
    }
    if !(200..300).contains(&status) {
        return Err(format!("GitHub API 请求失败：HTTP {status}"));
    }
    response
        .body_mut()
        .read_to_string()
        .map_err(|e| format!("读取 GitHub API 响应失败：{e}"))
}

/// 是否是重定向状态码
fn is_redirect(status: u16) -> bool {
    matches!(status, 301 | 302 | 303 | 307 | 308)
}

/// 校验下载地址：HTTPS、无用户信息、默认端口、主机在白名单内
fn validate_download_url(url: &str, is_initial: bool) -> Result<(), String> {
    let rest = url
        .strip_prefix("https://")
        .ok_or_else(|| "整合包下载地址必须使用 HTTPS".to_string())?;
    let authority_end = rest.find(['/', '?', '#']).unwrap_or(rest.len());
    let authority = &rest[..authority_end];
    if authority.is_empty() {
        return Err("整合包下载地址缺少主机名".to_string());
    }
    if authority.contains('@') {
        return Err("整合包下载地址包含非法的用户信息".to_string());
    }

    let host = match authority.rsplit_once(':') {
        Some((host, port)) => {
            if port != "443" {
                return Err("整合包下载地址包含非法的端口".to_string());
            }
            host
        }
        None => authority,
    };
    if host.is_empty() {
        return Err("整合包下载地址缺少主机名".to_string());
    }

    let lower = host.to_ascii_lowercase();
    let allowed = if is_initial {
        lower == "github.com"
    } else {
        lower == "github.com" || lower.ends_with(".githubusercontent.com")
    };
    if !allowed {
        return Err(format!("整合包下载主机不在 GitHub 白名单内：{host}"));
    }
    Ok(())
}

/// 解析相对重定向地址
fn resolve_url(base: &str, location: &str) -> Result<String, String> {
    let location = location.trim();
    if location.is_empty() {
        return Err("整合包下载重定向缺少 Location".to_string());
    }
    if location.starts_with("https://") || location.starts_with("http://") {
        return Ok(location.to_string());
    }
    if location.starts_with('/') {
        let authority_end = base
            .strip_prefix("https://")
            .and_then(|rest| rest.find('/').map(|index| index + "https://".len()))
            .unwrap_or("https://".len());
        return Ok(format!("{}{}", &base[..authority_end], location));
    }
    Err(format!("无法解析的重定向地址：{location}"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;
    use zip::write::SimpleFileOptions;

    const MANIFEST: &str = r#"{"format":2,"packId":"demo","packName":"示例整合包","packVersion":"1.0.0","author":"tester","description":"d","mcVersion":"1.21.1","loaderName":"Fabric","loaderVersion":"0.16.9","versionId":"demo-1.21.1","simpleMode":false,"hasJava":true,"iconPath":"icon.png","silent":false,"updateLink":""}"#;

    /// 造一个临时目录（每个测试用独立名字，避免并行时互相踩）。
    /// 放在 target/ 下：既被 git 忽略，也不会写到工作区之外。
    fn temp_dir(name: &str) -> PathBuf {
        let base = std::env::current_dir()
            .unwrap_or_else(|_| PathBuf::from("."))
            .join("target")
            .join("solo-test")
            .join(format!("{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        std::fs::create_dir_all(&base).expect("创建临时目录失败");
        base
    }

    /// 造一个最小整合包 ZIP
    fn build_package(entries: &[(&str, &[u8])]) -> Vec<u8> {
        let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
        for (name, data) in entries {
            writer
                .start_file(*name, SimpleFileOptions::default())
                .expect("写入条目失败");
            writer.write_all(data).expect("写入条目内容失败");
        }
        writer.finish().expect("结束 ZIP 失败").into_inner()
    }

    fn write_package(dir: &Path, entries: &[(&str, &[u8])]) -> PathBuf {
        let path = dir.join("pack.zip");
        std::fs::write(&path, build_package(entries)).expect("写入 ZIP 失败");
        path
    }

    fn options(target: &Path, package: &Path) -> SoloInstallOptions {
        SoloInstallOptions {
            target_dir: target.to_path_buf(),
            package_path: Some(package.to_path_buf()),
            create_shortcut: false,
            launch_after: false,
            portable: true,
        }
    }

    #[test]
    fn install_writes_expected_layout() {
        let dir = temp_dir("layout");
        let package = write_package(
            &dir,
            &[
                ("manifest.json", MANIFEST.as_bytes()),
                ("icon.png", b"\x89PNG"),
                ("files/Mofumofu.Launcher.exe", b"launcher"),
                ("minecraft/versions/demo/demo.json", b"{}"),
                ("jre/bin/java.exe", b"java"),
            ],
        );
        let target = dir.join("install");

        let mut events: Vec<SoloProgress> = Vec::new();
        let report = install(&options(&target, &package), &mut |event| events.push(event));
        assert!(report.success, "安装应当成功：{}", report.message);

        // files/ → 安装目录
        assert!(target.join("Mofumofu.Launcher.exe").is_file());
        // minecraft/ → .minecraft/
        assert!(target.join(".minecraft/versions/demo/demo.json").is_file());
        // jre/ → .minecraft/runtime/jre/
        assert!(target.join(".minecraft/runtime/jre/bin/java.exe").is_file());
        // 配置与标记
        assert!(target.join("solo.json").is_file());
        assert!(target.join("portable.flag").is_file());
        assert!(target.join(".nekosolo-installed").is_file());
        // 阶段清单在成功后要删掉
        assert!(!target.join(".nekosolo-installing").exists());

        // solo.json 的字段名必须和启动器读到的一致，中文不能被转义
        let text = std::fs::read_to_string(target.join("solo.json")).expect("读取 solo.json 失败");
        assert!(text.contains("\"VersionId\""), "缺少 VersionId：{}", text);
        assert!(text.contains("示例整合包"), "中文不该被转义：{}", text);
        assert!(!text.contains("\\u"), "不该出现 Unicode 转义：{}", text);

        // 六个阶段都要出现过
        let steps: Vec<u8> = events.iter().map(|event| event.step).collect();
        for step in SoloStep::all() {
            assert!(steps.contains(&(step as u8)), "阶段 {:?} 没有出现", step);
        }
        // 进度是「当前步比例」，不是全局单值
        assert!(events
            .iter()
            .all(|event| (0.0..=1.0).contains(&event.step_ratio)));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn install_rejects_package_without_launcher() {
        let dir = temp_dir("nolauncher");
        let package = write_package(&dir, &[("manifest.json", MANIFEST.as_bytes())]);
        let target = dir.join("install");

        let report = install(&options(&target, &package), &mut |_| {});
        assert!(!report.success, "缺少主启动器的包必须被拒绝");
        assert!(!target.join(".nekosolo-installed").exists());
        assert!(!target.join(".nekosolo-installing").exists());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn install_rejects_path_traversal() {
        let dir = temp_dir("slip");
        let package = write_package(
            &dir,
            &[
                ("manifest.json", MANIFEST.as_bytes()),
                ("files/Mofumofu.Launcher.exe", b"launcher"),
                ("files/../../evil.txt", b"evil"),
            ],
        );
        let target = dir.join("install");

        let report = install(&options(&target, &package), &mut |_| {});
        assert!(!report.success, "带 .. 的条目必须被拒绝");
        assert!(!dir.join("evil.txt").exists(), "不能写到目标目录之外");
        assert!(!target.join(".nekosolo-installing").exists());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn trailer_is_detected_and_verified() {
        let dir = temp_dir("trailer");
        let payload = build_package(&[("manifest.json", MANIFEST.as_bytes())]);

        // 造一个「exe 本体 + ZIP + 32 字节尾标」的单文件安装包
        let exe = dir.join("installer.exe");
        let mut bytes = b"EXE-BODY".to_vec();
        let offset = bytes.len() as u64;
        bytes.extend_from_slice(&payload);
        let length = payload.len() as u64;
        let crc = crc32fast::hash(&payload);
        bytes.extend_from_slice(TRAILER_MAGIC);
        bytes.extend_from_slice(&offset.to_le_bytes());
        bytes.extend_from_slice(&length.to_le_bytes());
        bytes.extend_from_slice(&crc.to_le_bytes());
        bytes.extend_from_slice(&0u32.to_le_bytes());
        std::fs::write(&exe, &bytes).expect("写入 exe 失败");

        let (read_offset, read_length, read_crc) =
            read_trailer(&exe).unwrap().expect("应当找到尾标");
        assert_eq!(read_offset, offset);
        assert_eq!(read_length, length);
        assert_eq!(read_crc, crc);

        // CRC32 全量校验：包没坏就对得上，坏一个字节就对不上
        let mut events: Vec<SoloProgress> = Vec::new();
        let actual =
            verify_crc32(&exe, offset, length, &mut |event| events.push(event), &[]).unwrap();
        assert_eq!(actual, crc);
        assert!(!events.is_empty(), "校验过程要回报进度");

        let broken = dir.join("broken.exe");
        let mut broken_bytes = bytes.clone();
        // 破坏载荷区里的一个字节（不是尾标里的 CRC 字段）
        let last = offset as usize + length as usize - 1;
        broken_bytes[last] ^= 0xff;
        std::fs::write(&broken, &broken_bytes).expect("写入坏 exe 失败");
        let actual = verify_crc32(&broken, offset, length, &mut |_| {}, &[]).unwrap();
        assert_ne!(actual, crc, "被篡改的载荷必须校验失败");

        // 内嵌载荷能当成 ZIP 读出清单
        let kind = PayloadKind::Embedded {
            exe: exe.clone(),
            offset,
            length,
            crc32: crc,
        };
        let reader = open_payload_reader(&kind).unwrap();
        let mut archive = zip::ZipArchive::new(reader).expect("内嵌载荷应当是合法 ZIP");
        let manifest = read_manifest(&mut archive).expect("应当读得到 manifest.json");
        assert_eq!(manifest.pack_id, "demo");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn stage_tracker_rolls_back_written_files() {
        let dir = temp_dir("rollback");
        let root = dir.join("install");
        std::fs::create_dir_all(&root).expect("创建目录失败");

        let mut logs: Vec<String> = Vec::new();
        let mut tracker = StageTracker::prepare(&root, &mut logs).expect("准备阶段清单失败");
        let written = root.join("written.txt");
        tracker.preserve(&written);
        std::fs::write(&written, b"x").expect("写入文件失败");
        assert!(
            root.join(".nekosolo-installing").is_file(),
            "阶段清单应当存在"
        );

        tracker.rollback(&mut logs);
        assert!(!written.exists(), "回滚后文件必须被删掉");
        assert!(
            !root.join(".nekosolo-installing").exists(),
            "回滚后清单必须被删掉"
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn manifest_requires_identity_fields() {
        assert!(SoloManifest::parse(r#"{"packName":"只有名字"}"#).is_err());
        assert!(SoloManifest::parse(MANIFEST).is_ok());
        // 路径分隔符与 .. 必须被拒
        assert!(SoloManifest::parse(
            r#"{"packId":"a/b","packName":"n","packVersion":"1","mcVersion":"1","versionId":"v"}"#
        )
        .is_err());
    }

    #[test]
    fn entry_names_are_checked() {
        assert!(check_entry_name("files/Mofumofu.Launcher.exe").is_ok());
        assert!(check_entry_name("../evil.txt").is_err());
        assert!(check_entry_name("/abs.txt").is_err());
        assert!(check_entry_name("C:/abs.txt").is_err());
        assert!(check_entry_name("a/./b.txt").is_err());
    }

    #[test]
    fn repository_must_be_owner_repo() {
        assert!(is_valid_repository("redstore-noob/Mofumofu"));
        assert!(!is_valid_repository("redstore-noob"));
        assert!(!is_valid_repository("a/b/c"));
        assert!(!is_valid_repository("owner/"));
        assert!(!is_valid_repository("../owner"));
    }

    #[test]
    fn download_urls_are_restricted_to_github() {
        assert!(validate_download_url("https://github.com/o/r/releases/x.zip", true).is_ok());
        assert!(validate_download_url("https://evil.com/x.zip", true).is_err());
        assert!(validate_download_url("http://github.com/x.zip", true).is_err());
        assert!(
            validate_download_url("https://objects.githubusercontent.com/x.zip", false).is_ok()
        );
        assert!(validate_download_url("https://evil.com/x.zip", false).is_err());
    }

    /// 整合包结构的字段名是对外契约的一部分（docs/SOLO_FORMAT.md 与旧版前端都按这些名字读）。
    /// 一旦在 Rust 侧改掉，跨版本的包与外部脚本会静默失效（读不到值也不报错），
    /// 所以用测试把字段钉住。
    #[test]
    fn wire_contract_matches_frontend() {
        fn require_keys(value: &serde_json::Value, keys: &[&str], what: &str) {
            for key in keys {
                assert!(
                    value.get(*key).is_some(),
                    "{what} 缺少契约字段 {key}（实际：{value}）"
                );
            }
        }

        let status = SoloStatus {
            has_payload: true,
            payload_kind: "embedded".into(),
            payload_source: Some("installer.exe".into()),
            manifest: None,
            default_pack_dir: "C:\\Users\\demo\\NekoSolo\\pack".into(),
            package_path: None,
            software_installed: true,
            software_path: Some("C:\\Users\\demo\\AppData\\Local\\Programs\\Mofumofu".into()),
        };
        require_keys(
            &serde_json::to_value(&status).unwrap(),
            &[
                "has_payload",
                "payload_kind",
                "payload_source",
                "default_pack_dir",
                "package_path",
                "software_installed",
                "software_path",
            ],
            "solo_status",
        );

        let progress = SoloProgress {
            step: 2,
            step_name: "Extract".into(),
            step_ratio: 0.5,
            percent: 40,
            detail: "解压中".into(),
            log: "payload: installer.exe".into(),
            file_count: 3,
            written_bytes: 1024,
        };
        require_keys(
            &serde_json::to_value(&progress).unwrap(),
            &["step", "detail", "percent", "log"],
            "solo://progress",
        );

        let report = SoloInstallReport {
            success: true,
            cancelled: false,
            message: String::new(),
            warning: None,
            pack_id: "demo".into(),
            pack_name: "示例整合包".into(),
            install_dir: "C:\\Users\\demo\\NekoSolo\\pack".into(),
            file_count: 10,
            written_bytes: 2048,
            elapsed_ms: 1234,
        };
        require_keys(
            &serde_json::to_value(&report).unwrap(),
            &["success", "message", "warning", "pack_name", "install_dir"],
            "solo://finished",
        );

        let download = SoloDownloadReport {
            success: true,
            message: "ok".into(),
            path: Some("C:\\Temp\\pack.zip".into()),
            asset_name: Some("pack.zip".into()),
            size: 1024,
        };
        require_keys(
            &serde_json::to_value(&download).unwrap(),
            &["success", "message", "path"],
            "solo_download_release",
        );

        let download_progress = SoloDownloadProgress {
            percent: 10,
            detail: "下载中".into(),
        };
        require_keys(
            &serde_json::to_value(&download_progress).unwrap(),
            &["percent", "detail"],
            "solo://download-progress",
        );
    }

    #[test]
    fn silent_flag_is_read_from_the_payload() {
        let dir = temp_dir("silent-yes");
        let json = MANIFEST.replace("\"silent\":false", "\"silent\":true");
        let package = write_package(&dir, &[("manifest.json", json.as_bytes())]);
        assert!(
            manifest_silent(Some(&package)),
            "清单声明 silent 时必须走静默安装"
        );
        let _ = std::fs::remove_dir_all(&dir);

        let dir = temp_dir("silent-no");
        let package = write_package(&dir, &[("manifest.json", MANIFEST.as_bytes())]);
        assert!(
            !manifest_silent(Some(&package)),
            "没声明 silent 就不能悄悄装"
        );
        let _ = std::fs::remove_dir_all(&dir);

        // 读不到清单一律按非静默：宁可开界面，也不能跳过用户确认
        let dir = temp_dir("silent-broken");
        let package = write_package(&dir, &[("manifest.json", b"{not json")]);
        assert!(!manifest_silent(Some(&package)));
        assert!(!manifest_silent(Some(&dir.join("missing.zip"))));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn headless_target_dir_prefers_explicit_dir() {
        let dir = temp_dir("silent-target");
        let package = write_package(&dir, &[("manifest.json", MANIFEST.as_bytes())]);
        assert_eq!(
            headless_target_dir(Some(&package), Some("  D:\\Games\\Pack  ")),
            PathBuf::from("D:\\Games\\Pack"),
            "--dir 优先，且要去掉首尾空白"
        );
        let fallback = headless_target_dir(Some(&package), None);
        assert!(
            fallback.ends_with("示例整合包"),
            "没给 --dir 就按清单展示名推默认目录：{}",
            fallback.display()
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn silent_pack_asks_the_launcher_to_autostart() {
        let mut manifest = SoloManifest::parse(MANIFEST).expect("解析清单失败");
        assert!(
            launcher_arguments(&manifest).is_empty(),
            "非静默包不该自动进游戏"
        );
        manifest.silent = true;
        assert_eq!(
            launcher_arguments(&manifest),
            vec!["--solo-autostart".to_string()]
        );
    }

    #[test]
    fn summary_carries_the_switches_the_ui_consumes() {
        let json = MANIFEST
            .replace("\"silent\":false", "\"silent\":true")
            .replace("\"simpleMode\":false", "\"simpleMode\":true")
            .replace(
                "\"updateLink\":\"\"",
                "\"updateLink\":\"https://example.com/pack\"",
            );
        let manifest = SoloManifest::parse(&json).expect("解析清单失败");
        let summary = SoloManifestSummary::from(&manifest);
        assert!(summary.silent);
        assert!(summary.simple_mode);
        assert_eq!(summary.update_link, "https://example.com/pack");
    }

    #[test]
    fn install_persists_the_switches_for_the_launcher() {
        let dir = temp_dir("switches");
        let json = MANIFEST
            .replace("\"silent\":false", "\"silent\":true")
            .replace(
                "\"updateLink\":\"\"",
                "\"updateLink\":\"https://example.com/pack\"",
            );
        let package = write_package(
            &dir,
            &[
                ("manifest.json", json.as_bytes()),
                ("files/Mofumofu.Launcher.exe", b"launcher"),
            ],
        );
        let target = dir.join("install");
        let report = install(&options(&target, &package), &mut |_| {});
        assert!(report.success, "安装应当成功：{}", report.message);

        // 启动器 SoloInstallation.cs 读的是 PascalCase 的 Silent
        let text = std::fs::read_to_string(target.join("solo.json")).expect("读取 solo.json 失败");
        let value: serde_json::Value =
            serde_json::from_str(&text).expect("solo.json 不是合法 JSON");
        assert_eq!(value["Silent"], serde_json::json!(true));
        assert_eq!(value["SimpleMode"], serde_json::json!(false));
        assert_eq!(
            value["UpdateLink"],
            serde_json::json!("https://example.com/pack")
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn extract_prefix_matches_case_and_separators() {
        // Windows 上打的包可能是 Files/、Minecraft/、JRE/ 或反斜杠分隔：
        // launcher_prefix 已经不区分大小写，解压也必须一致，否则校验通过却一个文件都释放不出来
        let dir = temp_dir("mixed-case");
        let package = write_package(
            &dir,
            &[
                ("manifest.json", MANIFEST.as_bytes()),
                ("Files/Mofumofu.Launcher.exe", b"launcher"),
                ("Minecraft/versions/demo/demo.json", b"{}"),
                ("JRE/bin/java.exe", b"java"),
            ],
        );
        let target = dir.join("install");
        let report = install(&options(&target, &package), &mut |_| {});
        assert!(
            report.success,
            "大小写不同的包应当安装成功：{}",
            report.message
        );
        assert!(target.join("Mofumofu.Launcher.exe").is_file());
        assert!(target.join(".minecraft/versions/demo/demo.json").is_file());
        assert!(target.join(".minecraft/runtime/jre/bin/java.exe").is_file());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn entry_names_reject_windows_quirks() {
        // Windows 保留设备名与结尾点/空格：解压会落到设备或其他文件上，必须整包拒绝
        for bad in [
            "files/CON",
            "files/nul.txt",
            "files/COM1",
            "files/LPT9.log",
            "files/aux ",
            "files/foo.",
            "files/foo ",
            "files/sub/CON/x.txt",
        ] {
            assert!(
                check_entry_name(bad).is_err(),
                "应当拒绝 Windows 特殊路径：{bad}"
            );
        }
        for good in ["files/console.txt", "files/.hidden", "files/.minecraft/x"] {
            assert!(check_entry_name(good).is_ok(), "不应误伤：{good}");
        }
    }

    #[test]
    fn entry_names_accept_directory_entries() {
        // 目录条目（以 / 结尾）在解压时会被跳过，校验不能当成非法路径整包拒绝
        for good in ["files/", "Files/sub/", "files\\sub\\"] {
            assert!(check_entry_name(good).is_ok(), "目录条目不应被拒绝：{good}");
        }
        // 只放行末尾一个分隔符，中间空段与根目录仍然非法
        for bad in ["files//sub", "files//", "/"] {
            assert!(check_entry_name(bad).is_err(), "应当拒绝：{bad}");
        }
    }

    #[test]
    fn install_accepts_package_with_directory_entries() {
        use zip::write::SimpleFileOptions;

        let dir = temp_dir("dir-entries");
        let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
        writer
            .add_directory("Files/", SimpleFileOptions::default())
            .expect("写入目录条目失败");
        writer
            .add_directory("Files/sub/", SimpleFileOptions::default())
            .expect("写入目录条目失败");
        for (name, data) in [
            ("manifest.json", MANIFEST.as_bytes()),
            ("Files/Mofumofu.Launcher.exe", b"launcher".as_slice()),
        ] {
            writer
                .start_file(name, SimpleFileOptions::default())
                .expect("写入条目失败");
            writer.write_all(data).expect("写入条目内容失败");
        }
        let bytes = writer.finish().expect("结束 ZIP 失败").into_inner();
        let package = dir.join("pack.zip");
        std::fs::write(&package, bytes).expect("写入 ZIP 失败");

        let target = dir.join("install");
        let report = install(&options(&target, &package), &mut |_| {});
        assert!(
            report.success,
            "带目录条目的包应当安装成功：{}",
            report.message
        );
        assert!(target.join("Mofumofu.Launcher.exe").is_file());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn safe_combine_rejects_installer_reserved_names() {
        let root = Path::new("inst");
        for reserved in [
            ".nekosolo-backup",
            ".nekosolo-backup/x.bin",
            ".nekosolo-installing",
            ".nekosolo-installed",
            ".NEKOSOLO-BACKUP/x",
        ] {
            assert!(
                safe_combine(root, reserved).is_err(),
                "整合包条目不能占用安装器保留名：{reserved}"
            );
        }
        assert!(safe_combine(root, ".minecraft/versions/a.json").is_ok());
        assert!(safe_combine(root, "sub/.nekosolo-backup").is_ok());
    }

    #[test]
    fn rollback_restores_overwritten_files() {
        let dir = temp_dir("restore");
        let root = dir.join("install");
        std::fs::create_dir_all(&root).expect("创建目录失败");
        let existing = root.join("keep.txt");
        let created = root.join("new.txt");
        std::fs::write(&existing, b"old").expect("写入旧文件失败");

        let mut logs: Vec<String> = Vec::new();
        let mut tracker = StageTracker::prepare(&root, &mut logs).expect("准备阶段清单失败");

        // 覆盖已有文件：旧内容先留底，回滚要还原而不是删掉
        tracker.preserve(&existing);
        std::fs::write(&existing, b"new").expect("覆盖文件失败");
        // 新文件：回滚直接删掉
        tracker.preserve(&created);
        std::fs::write(&created, b"fresh").expect("写入新文件失败");

        tracker.rollback(&mut logs);
        assert_eq!(
            std::fs::read(&existing).expect("旧文件应当还在"),
            b"old",
            "覆盖失败回滚必须还原旧版本内容"
        );
        assert!(!created.exists(), "本次新建的文件应当被删掉");
        assert!(!root.join(STAGE_MARKER_NAME).exists());
        assert!(!root.join(STAGE_BACKUP_NAME).exists(), "备份目录必须清理");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn failed_update_restores_previous_files() {
        // 模拟覆盖更新中途失败：旧版本文件不能被回滚删掉
        let dir = temp_dir("failed-update");
        let package = write_package(
            &dir,
            &[
                ("manifest.json", MANIFEST.as_bytes()),
                ("files/Mofumofu.Launcher.exe", b"new-launcher"),
                ("files/boom.txt", b"new"),
            ],
        );
        let target = dir.join("install");
        std::fs::create_dir_all(&target).expect("创建目录失败");
        std::fs::write(target.join("Mofumofu.Launcher.exe"), b"old-launcher")
            .expect("写旧文件失败");
        std::fs::write(target.join("solo.json"), b"old-config").expect("写旧配置失败");
        // 用目录占住目标文件名，让解压这一步必然失败
        std::fs::create_dir_all(target.join("boom.txt")).expect("创建占位目录失败");

        let report = install(&options(&target, &package), &mut |_| {});
        assert!(!report.success, "解压失败时安装必须失败");
        assert_eq!(
            std::fs::read(target.join("Mofumofu.Launcher.exe")).expect("旧启动器应当被还原"),
            b"old-launcher"
        );
        assert_eq!(
            std::fs::read(target.join("solo.json")).expect("旧配置不应被改动"),
            b"old-config"
        );
        assert!(target.join("boom.txt").is_dir(), "占位目录不应被删");
        assert!(!target.join(STAGE_MARKER_NAME).exists());
        assert!(!target.join(STAGE_BACKUP_NAME).exists());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn prepare_recovers_from_a_crashed_install() {
        // 上次安装中途崩溃（阶段清单与备份都还在）：下一次安装开始时先还原旧文件
        let dir = temp_dir("crash-recover");
        let root = dir.join("install");
        std::fs::create_dir_all(&root).expect("创建目录失败");
        let existing = root.join("keep.txt");
        std::fs::write(&existing, b"old").expect("写入旧文件失败");

        let mut logs: Vec<String> = Vec::new();
        {
            let mut crashed = StageTracker::prepare(&root, &mut logs).expect("准备阶段清单失败");
            crashed.preserve(&existing);
            std::fs::write(&existing, b"half-written").expect("覆盖文件失败");
            // 模拟进程崩溃：不调用 finish/rollback，清单与备份原样留在磁盘上
            drop(crashed);
        }

        let mut next = StageTracker::prepare(&root, &mut logs).expect("恢复准备失败");
        assert_eq!(std::fs::read(&existing).expect("旧文件应当被还原"), b"old");
        assert!(!root.join(STAGE_BACKUP_NAME).exists());
        next.finish();
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn install_normalizes_forward_slash_target() {
        // 界面允许输入 C:/... 形式的目录，落盘前必须统一成反斜杠
        let dir = temp_dir("slash-target");
        let package = write_package(
            &dir,
            &[
                ("manifest.json", MANIFEST.as_bytes()),
                ("files/Mofumofu.Launcher.exe", b"launcher"),
            ],
        );
        let target = dir.join("install slash");
        let slash_target = PathBuf::from(target.to_string_lossy().replace('\\', "/"));
        let report = install(&options(&slash_target, &package), &mut |_| {});
        assert!(
            report.success,
            "正斜杠目标目录应当能安装：{}",
            report.message
        );
        assert!(target.join("Mofumofu.Launcher.exe").is_file());
        assert_eq!(report.install_dir, target.to_string_lossy());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
