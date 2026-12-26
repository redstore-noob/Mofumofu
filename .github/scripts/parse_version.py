#!/usr/bin/env python3
"""从 CI tag 智能识别版本号形态，并按各打包平台的格式要求输出。

规则与启动器的 Mofumofu.Launcher.Services.UpdateVersion 完全一致：

    v1.2.3 / 1.2.3              -> 正式版（stable）
    v1.2.3-preview.1            -> 预览版（preview）
    v1.2.3preview.1             -> 预览版（preview，tag 里不带分隔符也认）
    v1.2.3-beta.1 / 其它形态     -> 不识别（recognized=false），各平台沿用仓库内默认版本

各平台版本格式约束不同，所以一次解析出多种写法：

    number     纯数字三段（1.2.3），macOS CFBundleVersion / rpm Version 用
    semver     1.2.3 或 1.2.3-preview.1，安装器版本与 DisplayVersion 用（必须是合法 semver）
    deb        1.2.3 或 1.2.3~preview.1（dpkg 里 ~ 排在空之前，预览版才不会盖过正式版）
    rpm_release 1 或 0.preview.1（rpm 的 Version 不允许带 -，预览版用更小的 Release）
    pacman     1.2.3 或 1.2.3preview.1（pkgver 不允许 - 与 ~）
    display    去掉 v 前缀的原始版本，写进 Go agent 的 ldflags

用法：

    python .github/scripts/parse_version.py --tag v1.2.3-preview.1 --github-output "$GITHUB_OUTPUT"
"""

from __future__ import annotations

import argparse
import os
import pathlib
import re
import sys

# Windows 控制台默认走 ANSI 代码页，print 中文会抛 UnicodeEncodeError
sys.stdout.reconfigure(encoding="utf-8", errors="replace")

# 与 UpdateVersion.Pattern 保持一致：数字段 1~4 段，可选 v 前缀，可选 preview.N 后缀
TAG_PATTERN = re.compile(
    r"^v?(?P<number>\d+(?:\.\d+)*)(?:[-+]?preview\.(?P<preview>\d+))?$",
    re.IGNORECASE,
)

DEFAULT_NUMBER = "0.0.0"


def parse(tag: str) -> dict[str, str]:
    """把 tag 解析成各平台需要的版本字段；无法识别时 recognized=false。"""
    result = {
        "recognized": "false",
        "channel": "stable",
        "number": DEFAULT_NUMBER,
        "preview": "",
        # 布尔输出保持 "true"/"false" 字符串：release.yml 用 `steps.version.outputs.prerelease == 'true'` 判断预发布。
        "prerelease": "false",
        "semver": "",
        "deb": DEFAULT_NUMBER,
        "rpm_release": "1",
        "pacman": DEFAULT_NUMBER,
        "display": "",
    }

    text = (tag or "").strip()
    match = TAG_PATTERN.match(text)
    if match is None:
        return result

    parts = [int(part) for part in match.group("number").split(".")]
    if len(parts) > 4:
        # 超过 4 段数字时 UpdateVersion 同样拒绝，保持两侧判定一致
        return result

    preview = match.group("preview")
    preview_number = int(preview) if preview is not None else None

    # 补齐到三段：semver 只接受 x.y.z
    padded = (parts + [0, 0, 0])[:3]
    number = ".".join(str(value) for value in padded)
    # 第 4 段（若存在且非 0）放进 semver 的 build metadata，semver 允许且不参与排序
    build = f"+{parts[3]}" if len(parts) == 4 and parts[3] != 0 else ""

    result["recognized"] = "true"
    result["number"] = number
    result["display"] = text[1:] if text[:1].lower() == "v" else text

    if preview_number is None:
        result["semver"] = number + build
        result["deb"] = number
        result["pacman"] = number
        return result

    suffix = f"preview.{preview_number}"
    result["channel"] = "preview"
    result["prerelease"] = "true"
    result["preview"] = str(preview_number)
    result["semver"] = f"{number}-{suffix}{build}"
    result["deb"] = f"{number}~{suffix}"
    result["rpm_release"] = f"0.{suffix}"
    result["pacman"] = f"{number}{suffix}"
    return result


def main() -> None:
    parser = argparse.ArgumentParser(description="从 CI tag 识别版本号形态")
    parser.add_argument(
        "--tag",
        default=None,
        help="GitHub ref_name（tag 或分支名）；省略时读环境变量 MOFU_BUILD_TAG",
    )
    parser.add_argument(
        "--strict",
        action="store_true",
        help="非空 tag 无法识别时直接失败，避免发版退回到 0.0.0 默认版本",
    )
    parser.add_argument(
        "--github-output",
        type=pathlib.Path,
        default=None,
        help="追加写入的 GitHub Actions 输出文件（通常是 $GITHUB_OUTPUT）",
    )
    args = parser.parse_args()

    # PowerShell 会把空的 --tag "" 直接吞掉，所以 CI 里统一走环境变量
    tag = args.tag if args.tag is not None else os.environ.get("MOFU_BUILD_TAG", "")
    result = parse(tag)
    if tag and result["recognized"] != "true":
        message = f"tag {tag} 不是纯数字版本号或 preview.N 形态，各平台会沿用默认版本。"
        if args.strict:
            print(f"::error title=版本号未识别::{message}")
            raise SystemExit(1)
        print(f"::warning title=版本号未识别::{message}")

    lines = [f"{key}={value}" for key, value in result.items()]

    for line in lines:
        print(line)

    if args.github_output is not None:
        with args.github_output.open("a", encoding="utf-8", newline="\n") as handle:
            handle.write("\n".join(lines) + "\n")


if __name__ == "__main__":
    main()
