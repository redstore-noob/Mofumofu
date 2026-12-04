#!/usr/bin/env python3
"""把许可文本同步成安装器前端可直接引用的 dist/license.js。

- 英文原文：仓库根目录 LICENSE（含第三方许可附录）
- 中文译文：Installer/licenses/LICENSE.zh-CN.txt（人工维护，仅供参考，以原文为准）

安装器「许可协议」页展示的就是这些内容，所以改了任一来源之后要重新跑一遍：

    python scripts/sync_license.py

前端通过 window.MOFUMOFU_LICENSE / window.MOFUMOFU_LICENSE_ZH 读取，
许可页再按需做 HTML 转义。
"""

from __future__ import annotations

import json
import pathlib
import sys

# Windows 控制台默认走 ANSI 代码页（cp1252/cp936 等），print 中文会抛
# UnicodeEncodeError 直接把 CI 步骤打挂（GitHub windows runner 同样如此），
# 所以统一把标准输出改成 UTF-8。
sys.stdout.reconfigure(encoding="utf-8", errors="replace")

# scripts/ -> Installer/ -> 仓库根目录
REPO_ROOT = pathlib.Path(__file__).resolve().parents[2]
INSTALLER_DIR = REPO_ROOT / "Installer"
LICENSE_PATH = REPO_ROOT / "LICENSE"
LICENSE_ZH_PATH = INSTALLER_DIR / "licenses" / "LICENSE.zh-CN.txt"
OUTPUT_PATH = INSTALLER_DIR / "dist" / "license.js"

HEADER = (
    "/* 由 Installer/scripts/sync_license.py 自动生成，请勿手改。\n"
    " * MOFUMOFU_LICENSE：仓库根目录 LICENSE 原文（含第三方许可附录）\n"
    " * MOFUMOFU_LICENSE_ZH：Installer/licenses/LICENSE.zh-CN.txt 中文译文（仅供参考）\n"
    " */\n"
)


def _js_string(path: pathlib.Path) -> str:
    text = path.read_text(encoding="utf-8")
    # 内联进 <script> 时，JSON 字符串里的 "</" 会被 HTML 解析器当成结束标签
    return json.dumps(text, ensure_ascii=False).replace("</", "<\\/")


def main() -> None:
    if not LICENSE_PATH.is_file():
        raise SystemExit(f"找不到 {LICENSE_PATH}")

    lines = [HEADER, "window.MOFUMOFU_LICENSE = " + _js_string(LICENSE_PATH) + ";\n"]

    if LICENSE_ZH_PATH.is_file():
        lines.append("window.MOFUMOFU_LICENSE_ZH = " + _js_string(LICENSE_ZH_PATH) + ";\n")
    else:
        print(f"警告：缺少中文译文 {LICENSE_ZH_PATH}，安装器将只显示英文原文")

    OUTPUT_PATH.parent.mkdir(parents=True, exist_ok=True)
    OUTPUT_PATH.write_text("".join(lines), encoding="utf-8", newline="\n")

    print(f"已写入 {OUTPUT_PATH}")
    print(f"  原文：{LICENSE_PATH}")
    if LICENSE_ZH_PATH.is_file():
        print(f"  译文：{LICENSE_ZH_PATH}")


if __name__ == "__main__":
    main()
