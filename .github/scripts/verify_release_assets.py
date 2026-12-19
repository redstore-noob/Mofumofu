#!/usr/bin/env python3
"""发布前核对所有平台产物齐全、非空，且远端部署脚本的 SHA-256 与文件一致。"""

from __future__ import annotations

import argparse
import hashlib
import pathlib
import sys

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")


def digest(path: pathlib.Path) -> str:
    value = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            value.update(chunk)
    return value.hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", required=True, type=pathlib.Path)
    parser.add_argument("--version", required=True)
    parser.add_argument("--deb-version", required=True)
    parser.add_argument("--rpm-release", required=True)
    parser.add_argument("--pacman", required=True)
    args = parser.parse_args()
    if not args.root.is_dir():
        print(f"::error title=发布产物缺失::找不到目录 {args.root}")
        return 1
    actual = [path for path in args.root.rglob("*") if path.is_file()]
    by_name: dict[str, list[pathlib.Path]] = {}
    for path in actual:
        by_name.setdefault(path.name, []).append(path)
    expected = [
        "Mofumofu-win-x64.exe",
        "Mofumofu-Setup-win-x64.exe",
        "Mofumofu-macOS-x64.dmg",
        "Mofumofu-macOS-arm64.dmg",
        f"mofumofu_{args.deb_version}_amd64.deb",
        f"mofumofu-{args.version}-{args.rpm_release}.x86_64.rpm",
        f"mofumofu-{args.pacman}-1-x86_64.pkg.tar.zst",
        "NekoProbe.jar",
        "install.sh",
        "mofumofu-agent-linux-amd64",
        "mofumofu-agent-linux-arm64",
    ]
    remote = ["NekoProbe.jar", "install.sh", "mofumofu-agent-linux-amd64", "mofumofu-agent-linux-arm64"]
    errors = []
    for name in expected + [f"{item}.sha256" for item in remote]:
        matches = by_name.get(name, [])
        if len(matches) != 1:
            errors.append(f"{name}: 应有 1 份，实际 {len(matches)} 份")
            continue
        if matches[0].stat().st_size == 0:
            errors.append(f"{name}: 文件为空")
    for item in remote:
        matches = by_name.get(item, [])
        sums = by_name.get(f"{item}.sha256", [])
        if len(matches) != 1 or len(sums) != 1:
            continue
        recorded = sums[0].read_text(encoding="utf-8").strip().split()
        if len(recorded) < 2 or recorded[1].lstrip("*") != item:
            errors.append(f"{item}.sha256: 校验文件格式错误")
            continue
        if recorded[0].lower() != digest(matches[0]):
            errors.append(f"{item}: SHA-256 不匹配")
    for path in actual:
        if path.name in expected or path.name.endswith(".sha256"):
            continue
        if path.stat().st_size == 0:
            errors.append(f"发现空产物：{path}")
    if errors:
        print("::error title=发布产物校验失败::" + "; ".join(errors))
        return 1
    print(f"OK release assets: {len(expected)} 个主产物与 {len(remote)} 份校验文件齐全")
    for name in expected:
        path = by_name[name][0]
        print(f"  {path.relative_to(args.root)} ({path.stat().st_size} bytes)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
