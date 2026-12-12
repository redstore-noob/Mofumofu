"""生成 Mofumofu 安装器图标。

源图直接用主程序的 Assets/appicon.png，保证安装器与启动器图标完全一致。
输出：
  dist/assets/appicon.png —— 外壳窗口与界面里的品牌图标（src-shell/src/app.rs 用 include_bytes! 编译进去）
"""

import os
import sys

from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(HERE, ".."))
SOURCE = os.path.normpath(
    os.path.join(ROOT, "..", "Mofumofu.Launcher", "Assets", "appicon.png")
)
ASSETS_OUT = os.path.join(ROOT, "dist", "assets")


def main() -> int:
    if not os.path.exists(SOURCE):
        print(f"找不到主程序图标：{SOURCE}", file=sys.stderr)
        return 1

    os.makedirs(ASSETS_OUT, exist_ok=True)

    base = Image.open(SOURCE).convert("RGBA")
    icon = base.resize((256, 256), Image.LANCZOS)
    icon.save(os.path.join(ASSETS_OUT, "appicon.png"))
    print("wrote", os.path.join("dist", "assets", "appicon.png"), icon.size)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
