"""生成 Mofumofu 安装器图标。

源图直接用主程序的 Assets/appicon.png，保证安装器与启动器图标完全一致。
输出：
  src-tauri/icons/{32x32,128x128,128x128@2x,icon}.png + icon.ico   —— 应用 / 安装包图标
  dist/assets/appicon.png                                          —— 界面里的品牌图标
"""

import os
import sys

from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(HERE, ".."))
SOURCE = os.path.normpath(
    os.path.join(ROOT, "..", "Mofumofu.Launcher", "Assets", "appicon.png")
)
ICONS_OUT = os.path.join(ROOT, "src-tauri", "icons")
ASSETS_OUT = os.path.join(ROOT, "dist", "assets")


def main() -> int:
    if not os.path.exists(SOURCE):
        print(f"找不到主程序图标：{SOURCE}", file=sys.stderr)
        return 1

    os.makedirs(ICONS_OUT, exist_ok=True)
    os.makedirs(ASSETS_OUT, exist_ok=True)

    base = Image.open(SOURCE).convert("RGBA")

    app_sizes = {
        "32x32.png": 32,
        "128x128.png": 128,
        "128x128@2x.png": 256,
        "icon.png": 512,
    }
    for name, size in app_sizes.items():
        out = base.resize((size, size), Image.LANCZOS)
        out.save(os.path.join(ICONS_OUT, name))
        print("wrote", os.path.join("src-tauri", "icons", name), out.size)

    ico = base.resize((256, 256), Image.LANCZOS)
    ico.save(
        os.path.join(ICONS_OUT, "icon.ico"),
        sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
    )
    print("wrote", os.path.join("src-tauri", "icons", "icon.ico"))

    ui = base.resize((256, 256), Image.LANCZOS)
    ui.save(os.path.join(ASSETS_OUT, "appicon.png"))
    print("wrote", os.path.join("dist", "assets", "appicon.png"), ui.size)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
