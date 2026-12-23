//! 离屏渲染自检：把界面的每一步画成 PNG，不开窗口。
//!
//! 只在开发时用（mofumofu-installer --snapshot <目录>），不进发布流程。
//! PNG 用最朴素的 stored deflate 手写，不给发布版安装器加编码器依赖。

use std::path::Path;

use cpui::{Color, Context, Offscreen, Snapshot, Theme};

use crate::app::{self, Shell};
use crate::cli::CliOptions;
use crate::solo;

const WIDTH: f32 = 980.0;
const HEIGHT: f32 = 660.0;

/// 每一步渲染几帧：滚动度量要等布局稳定后才有
const FRAMES: usize = 4;

pub fn run(out_dir: &str) -> Result<(), String> {
    let dir = Path::new(out_dir);
    std::fs::create_dir_all(dir).map_err(|e| format!("创建 {} 失败：{e}", dir.display()))?;

    // 关掉动效：离屏连跑几帧的间隔太短，过渡落不到位
    let mut theme = app::theme(true);
    theme.motion = 0.0;

    let mut shell = Shell::new(CliOptions::default());

    for step in 0..5usize {
        shell.prepare_snapshot(step);
        render(&mut shell, theme, dir, &format!("step{step}.png"))?;
    }

    // 整合包安装器的两页（位置 / 完成）：开发机上的 exe 没有载荷，只能强制摆出来看布局
    for step in [2usize, 4] {
        shell.prepare_pack_snapshot(step);
        render(&mut shell, theme, dir, &format!("step{step}-pack.png"))?;
    }

    // 清单开关生效后的两页：简单模式收起可改项，完成页多出更新入口
    let manifest =
        solo::SoloManifest::parse(SIMPLE_MANIFEST).map_err(|e| format!("演示清单解析失败：{e}"))?;
    shell.set_pack_manifest_for_snapshot(solo::SoloManifestSummary::from(&manifest));
    for step in [2usize, 4] {
        shell.prepare_pack_snapshot(step);
        render(
            &mut shell,
            theme,
            dir,
            &format!("step{step}-pack-simple.png"),
        )?;
    }
    Ok(())
}

/// 离屏自检用的演示清单：开着简单模式与更新链接
const SIMPLE_MANIFEST: &str = r#"{"format":2,"packId":"demo","packName":"示例整合包","packVersion":"1.0.0","author":"tester","description":"d","mcVersion":"1.21.1","loaderName":"Fabric","loaderVersion":"0.16.9","versionId":"demo-1.21.1","simpleMode":true,"hasJava":true,"iconPath":"icon.png","silent":false,"updateLink":"https://example.com/pack"}"#;

/// 渲染当前状态并写成 `dir/name`
fn render(shell: &mut Shell, theme: Theme, dir: &Path, name: &str) -> Result<(), String> {
    // 每步用新的 Context：上一步的滚动、动画状态不带过来
    let mut ctx = Context::new(theme);
    let mut target = Offscreen::new_transparent(WIDTH, HEIGHT, 1.0).map_err(|e| e.to_string())?;
    for _ in 0..FRAMES {
        ctx.frame(&mut target, shell);
    }
    let path = dir.join(name);
    write_png(&path, target.snapshot(), theme.background)?;
    println!("已写出 {}", path.display());
    Ok(())
}

/// 0xAARRGGBB（预乘 alpha）合成到背景色后写成 PNG
fn write_png(path: &Path, snapshot: &Snapshot, background: Color) -> Result<(), String> {
    let (width, height) = (snapshot.width as usize, snapshot.height as usize);
    let to_byte = |v: f32| (v.clamp(0.0, 1.0) * 255.0 + 0.5) as u32;
    let bg = [
        to_byte(background.r),
        to_byte(background.g),
        to_byte(background.b),
    ];

    // 每行前面加一个过滤器字节（0 = None）
    let mut raw = Vec::with_capacity(height * (1 + width * 4));
    for pixel in &snapshot.pixels {
        let alpha = (pixel >> 24) & 0xff;
        let channel = |shift: u32, back: u32| -> u8 {
            let front = (pixel >> shift) & 0xff;
            (front + ((255 - alpha) * back + 127) / 255).min(255) as u8
        };
        raw.extend_from_slice(&[
            channel(16, bg[0]),
            channel(8, bg[1]),
            channel(0, bg[2]),
            255,
        ]);
    }
    // 像素是连续的一行行数据，把过滤器字节插到每行开头
    let mut scanlines = Vec::with_capacity(height * (1 + width * 4));
    for row in 0..height {
        scanlines.push(0u8);
        let start = row * width * 4;
        scanlines.extend_from_slice(&raw[start..start + width * 4]);
    }

    let mut out = Vec::new();
    out.extend_from_slice(&[0x89, b'P', b'N', b'G', 0x0d, 0x0a, 0x1a, 0x0a]);
    let mut header = Vec::with_capacity(13);
    header.extend_from_slice(&(width as u32).to_be_bytes());
    header.extend_from_slice(&(height as u32).to_be_bytes());
    // 位深 8、颜色类型 6（RGBA）、压缩 0、过滤 0、不隔行
    header.extend_from_slice(&[8, 6, 0, 0, 0]);
    chunk(&mut out, b"IHDR", &header);
    chunk(&mut out, b"IDAT", &zlib_stored(&scanlines));
    chunk(&mut out, b"IEND", &[]);

    std::fs::write(path, out).map_err(|e| format!("{}：{e}", path.display()))
}

fn chunk(out: &mut Vec<u8>, kind: &[u8; 4], data: &[u8]) {
    out.extend_from_slice(&(data.len() as u32).to_be_bytes());
    out.extend_from_slice(kind);
    out.extend_from_slice(data);
    let mut crc = crc32fast::Hasher::new();
    crc.update(kind);
    crc.update(data);
    out.extend_from_slice(&crc.finalize().to_be_bytes());
}

/// zlib 流：只用 stored 块（不压缩），够自检看图用
fn zlib_stored(data: &[u8]) -> Vec<u8> {
    let mut out = vec![0x78, 0x01];
    let (mut a, mut b) = (1u32, 0u32);
    for byte in data {
        a = (a + u32::from(*byte)) % 65521;
        b = (b + a) % 65521;
    }

    let mut offset = 0usize;
    while offset < data.len() {
        let len = (data.len() - offset).min(0xffff);
        let last = offset + len == data.len();
        out.push(u8::from(last));
        out.extend_from_slice(&(len as u16).to_le_bytes());
        out.extend_from_slice(&(!(len as u16)).to_le_bytes());
        out.extend_from_slice(&data[offset..offset + len]);
        offset += len;
    }
    out.extend_from_slice(&((b << 16) | a).to_be_bytes());
    out
}
