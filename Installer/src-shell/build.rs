//! 版本号注入：与启动器的 Directory.Build.props 是同一套规则。
//!
//! 优先级：MOFUMOFU_VERSION（构建脚本显式指定） > CI 的 MOFU_BUILD_TAG > 默认 1.0.0。
//! 壳界面、NSIS 内核的卸载注册项与安装标记都用这一个版本号。

use std::env;

const DEFAULT_VERSION: &str = "1.0.0";

fn resolve() -> String {
    if let Ok(explicit) = env::var("MOFUMOFU_VERSION") {
        let explicit = explicit.trim();
        if !explicit.is_empty() {
            return explicit.to_string();
        }
    }

    // 只在 GitHub Actions 里认 tag：分支构建与本地构建一律显示快照版本
    let in_ci = env::var("GITHUB_ACTIONS").is_ok_and(|value| value == "true");
    let tag = env::var("MOFU_BUILD_TAG").unwrap_or_default();
    let tag = tag.trim();
    if in_ci && !tag.is_empty() {
        return tag.to_string();
    }

    DEFAULT_VERSION.to_string()
}

fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-env-changed=MOFUMOFU_VERSION");
    println!("cargo:rerun-if-env-changed=GITHUB_ACTIONS");
    println!("cargo:rerun-if-env-changed=MOFU_BUILD_TAG");
    println!("cargo:rustc-env=MOFUMOFU_VERSION={}", resolve());
}
