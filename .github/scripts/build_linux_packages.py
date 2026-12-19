#!/usr/bin/env python3
"""使用 nFPM 构建 Linux 三种安装包，并按各平台规则注入版本、发布号和依赖。"""

from __future__ import annotations

import argparse
import pathlib
import shutil
import subprocess
import sys

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")

DEB_DEPENDS = ["libwebkit2gtk-4.1-0", "libayatana-appindicator3-1", "libgbm1", "libgtk-3-0", "openssl", "bubblewrap"]
RPM_DEPENDS = ["webkit2gtk4.1", "libayatana-appindicator-gtk3", "mesa-libgbm", "gtk3", "openssl-libs", "bubblewrap"]
ARCH_DEPENDS = ["webkit2gtk-4.1", "libayatana-appindicator", "mesa", "gtk3", "openssl", "bubblewrap"]


def render_config(template: str, version: str, release: str, depends: list[str]) -> str:
    rendered = (
        template.replace("@@VERSION@@", version)
        .replace("@@RELEASE@@", release)
        .replace("@@DEPENDS@@", "\n".join(f"  - {item}" for item in depends))
    )
    if "@@" in rendered:
        raise ValueError("nfpm 模板仍有未替换占位符")
    return rendered


def build(nfpm: str, config_text: str, packager: str, target: pathlib.Path, config_dir: pathlib.Path, repo: pathlib.Path) -> None:
    config_dir.mkdir(parents=True, exist_ok=True)
    target.parent.mkdir(parents=True, exist_ok=True)
    config_path = config_dir / f"nfpm-{packager}.yaml"
    config_path.write_text(config_text, encoding="utf-8", newline="\n")
    command = [nfpm, "package", "-f", str(config_path), "-p", packager, "-t", str(target)]
    result = subprocess.run(command, cwd=repo, check=False)
    if result.returncode != 0:
        raise RuntimeError(f"nFPM 构建 {packager} 失败（退出码 {result.returncode}）")
    if not target.is_file() or target.stat().st_size == 0:
        raise RuntimeError(f"nFPM 未生成非空产物：{target}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--nfpm", default="nfpm", help="nFPM 可执行文件")
    parser.add_argument("--template", required=True, type=pathlib.Path)
    parser.add_argument("--dist", required=True, type=pathlib.Path)
    parser.add_argument("--work-dir", required=True, type=pathlib.Path)
    parser.add_argument("--version", required=True)
    parser.add_argument("--deb-version", required=True)
    parser.add_argument("--rpm-release", required=True)
    parser.add_argument("--pacman", required=True)
    args = parser.parse_args()
    repo = pathlib.Path(__file__).resolve().parents[2]
    nfpm = shutil.which(args.nfpm) if not pathlib.Path(args.nfpm).exists() else args.nfpm
    if not nfpm:
        print(f"::error title=找不到 nFPM::{args.nfpm}")
        return 1
    template = args.template.read_text(encoding="utf-8")
    config_dir = args.work_dir if args.work_dir.is_absolute() else repo / args.work_dir
    config_dir.mkdir(parents=True, exist_ok=True)
    # 发布目录使用 type: tree 整体搬运；其余单文件路径相对仓库根目录解析。
    dist = args.dist if args.dist.is_absolute() else repo / args.dist
    targets = {
        "deb": (
            dist / f"mofumofu_{args.deb_version}_amd64.deb",
            render_config(template, args.deb_version, "", DEB_DEPENDS),
        ),
        "rpm": (
            dist / f"mofumofu-{args.version}-{args.rpm_release}.x86_64.rpm",
            render_config(template, args.version, args.rpm_release, RPM_DEPENDS),
        ),
        "archlinux": (
            dist / f"mofumofu-{args.pacman}-1-x86_64.pkg.tar.zst",
            render_config(template, args.pacman, "1", ARCH_DEPENDS),
        ),
    }
    try:
        for packager, (target, config_text) in targets.items():
            build(nfpm, config_text, packager, target, config_dir, repo)
            print(f"已生成 {packager}: {target}")
    except (OSError, RuntimeError, ValueError) as error:
        print(f"::error title=Linux 打包失败::{error}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
