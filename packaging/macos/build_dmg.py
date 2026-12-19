#!/usr/bin/env python3
"""把 dotnet publish 输出组装成最小 .app，再用 dmgbuild 生成 DMG。

未签名构建，与仓库原有发布方式一致；只支持在 macOS 上执行最终 DMG 打包。
"""

from __future__ import annotations

import argparse
import json
import pathlib
import plistlib
import shutil
import subprocess
import sys

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")
import time

APP_NAME = "Mofumofu.Launcher.app"
EXECUTABLE_NAME = "Mofumofu.Launcher"


def escape_command(value: str) -> str:
    return value.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")


def create_app_bundle(publish_dir: pathlib.Path, rid: str, version: str, staging: pathlib.Path) -> pathlib.Path:
    if rid not in ("osx-x64", "osx-arm64"):
        raise ValueError(f"不支持的 RID：{rid}")
    if not publish_dir.is_dir():
        raise FileNotFoundError(f"找不到 publish 目录：{publish_dir}")
    if staging.exists():
        shutil.rmtree(staging)
    app = staging / "dmgroot" / APP_NAME
    contents = app / "Contents"
    (contents / "Resources").mkdir(parents=True)
    # 直接把发布目录搬到 .app 内，避免在磁盘紧张的 runner 上再整份复制一次。
    shutil.move(str(publish_dir), str(contents / "MacOS"))
    executable = contents / "MacOS" / EXECUTABLE_NAME
    if not executable.is_file():
        raise FileNotFoundError(f"发布产物缺少可执行文件：{executable}")
    executable.chmod(0o755)

    info = {
        "CFBundleName": "Mofumofu",
        "CFBundleDisplayName": "Mofumofu Launcher",
        "CFBundleIdentifier": "dev.mofumofu.launcher",
        "CFBundleVersion": version,
        "CFBundleShortVersionString": version,
        "CFBundleExecutable": EXECUTABLE_NAME,
        "CFBundlePackageType": "APPL",
        "LSHighResolutionCapable": True,
        "NSHighResolutionCapable": True,
    }
    with (contents / "Info.plist").open("wb") as handle:
        plistlib.dump(info, handle, fmt=plistlib.FMT_XML, sort_keys=False)
    return app


def build_disk_image(app: pathlib.Path, output: pathlib.Path, volume_name: str) -> None:
    from dmgbuild import build_dmg  # 仅在 macOS 打包时导入，其它平台可单独测试 .app 组装。

    output.parent.mkdir(parents=True, exist_ok=True)
    settings = {
        "format": "UDZO",
        "filesystem": "HFS+",
        "files": [str(app)],
        "symlinks": {"Applications": "/Applications"},
    }
    errors = []
    for attempt in (1, 2):
        if output.exists():
            output.unlink()
        try:
            build_dmg(str(output), volume_name, settings=settings)
            if output.is_file() and output.stat().st_size > 0:
                print(f"DMG 已生成：{output}（{output.stat().st_size} bytes）")
                return
            errors.append("dmgbuild 返回后未找到非空 DMG")
        except Exception as error:  # noqa: BLE001 - 需要保留 hdiutil 的实际输出用于诊断
            errors.append(f"第 {attempt} 次：{error}")
        print(f"dmgbuild 第 {attempt} 次失败：{errors[-1]}", file=sys.stderr)
        if attempt == 1:
            time.sleep(3)
    df = subprocess.run(["df", "-h", "."], capture_output=True, text=True, check=False).stdout.strip()
    detail = " | ".join(errors)
    if df:
        detail += " | " + df
    raise RuntimeError(detail)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--publish", required=True, type=pathlib.Path)
    parser.add_argument("--rid", required=True, choices=["osx-x64", "osx-arm64"])
    parser.add_argument("--version", required=True, help="CFBundleVersion 使用的纯数字版本")
    parser.add_argument("--output", required=True, type=pathlib.Path)
    parser.add_argument("--staging", required=True, type=pathlib.Path)
    parser.add_argument("--volume-name", default="Mofumofu Launcher")
    args = parser.parse_args()
    try:
        app = create_app_bundle(args.publish, args.rid, args.version, args.staging)
        print(f"已组装 {app}")
        build_disk_image(app, args.output, args.volume_name)
        return 0
    except Exception as error:  # noqa: BLE001
        detail = escape_command(" ".join(str(error).split()))
        print(f"::error title=macOS dmg failed::{detail}")
        return 1
    finally:
        shutil.rmtree(args.staging, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
