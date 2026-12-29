#!/usr/bin/env python3
"""Mofumofu 多插件镜像源一站式工具（仅依赖 Python 3.9+ 标准库 + git + dotnet CLI）。

子命令（不填子命令时默认按 build 执行，兼容旧用法）：
  1) 初始化一个全新的镜像源仓库目录：
     python3 build_source.py init my-mirror-repo
  2) 在已有镜像源仓库里新建一个插件工程：
     python3 scripts/build_source.py new my-clock --id MyClock --name "我的时钟"
  3) 编译全部插件、打包 .nekoex 并生成 mofumofu-plugins.json：
     python3 scripts/build_source.py build --repo owner/repo --release-tag plugins-latest
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile
import xml.etree.ElementTree as ET
import zlib

PLUGIN_ID_RE = re.compile(r"^[A-Za-z0-9._-]+$")
HOST_PROVIDED_DLLS = {
    "mofumofu.extensionapi.dll",
    "mofumofu.pluginprotocol.dll",
    "mofumofu.launcher.dll",
    "mofucore.dll",
}
DEFAULT_EXTAPI_REPO = "https://github.com/redstore-noob/Mofumofu.git"

DIRECTORY_BUILD_PROPS = """<Project>
  <PropertyGroup>
    <!-- build_source.py build 会自动拉取契约库到 .extapi/ 并传入 -p:ExtensionApiPath=... 覆盖这里 -->
    <ExtensionApiPath Condition="'$(ExtensionApiPath)' == ''">$(MSBuildThisFileDirectory).extapi/Mofumofu.ExtensionAPI.dll</ExtensionApiPath>
  </PropertyGroup>
</Project>
"""

GITIGNORE_TEXT = """bin/
obj/
dist/
.extapi/
"""

WORKFLOW_TEXT = """name: Build Plugin Source

on:
  push:
    branches: [main, master]
    tags: ['v*']
    paths:
      - 'plugins/**'
      - 'scripts/**'
      - 'Directory.Build.props'
      - '.github/workflows/build-source.yml'
  workflow_dispatch:
    inputs:
      release_tag:
        description: '发布到的 Release tag（留空则使用 plugins-latest）'
        required: false
        default: ''

permissions:
  contents: write

concurrency:
  group: build-plugin-source-${{ github.ref }}
  cancel-in-progress: true

jobs:
  build-and-publish:
    runs-on: ubuntu-latest
    timeout-minutes: 20
    steps:
      - uses: actions/checkout@v4
        with:
          fetch-depth: 0
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
      - name: Resolve release tag
        id: release
        shell: bash
        run: |
          if [ -n "${{ inputs.release_tag }}" ]; then
            TAG="${{ inputs.release_tag }}"
          elif [ "${GITHUB_REF_TYPE}" = "tag" ]; then
            TAG="${GITHUB_REF_NAME}"
          else
            TAG="plugins-latest"
          fi
          BRANCH="${GITHUB_HEAD_REF:-$(git rev-parse --abbrev-ref HEAD)}"
          if [ "$BRANCH" = "HEAD" ]; then BRANCH="main"; fi
          echo "tag=$TAG" >> "$GITHUB_OUTPUT"
          echo "branch=$BRANCH" >> "$GITHUB_OUTPUT"
      - name: Build plugins and generate index
        run: >-
          python3 scripts/build_source.py build
          --repo "${{ github.repository }}"
          --release-tag "${{ steps.release.outputs.tag }}"
          --branch "${{ steps.release.outputs.branch }}"
          --title "${{ github.event.repository.name }}"
      - name: Publish packages and index to GitHub Release
        env:
          GH_TOKEN: ${{ github.token }}
        shell: bash
        run: |
          set -euo pipefail
          TAG="${{ steps.release.outputs.tag }}"
          gh release view "$TAG" >/dev/null 2>&1 || gh release create "$TAG" --title "$TAG" --notes "Auto-built Mofumofu plugin packages." --target "${{ github.sha }}"
          gh release upload "$TAG" dist/packages/*.nekoex mofumofu-plugins.json --clobber
      - name: Commit index to default branch (for raw discovery)
        if: github.ref_type == 'branch'
        shell: bash
        run: |
          git config user.name "github-actions[bot]"
          git config user.email "github-actions[bot]@users.noreply.github.com"
          git add mofumofu-plugins.json
          if git diff --cached --quiet; then
            echo "Index unchanged, skip commit."
          else
            git commit -m "chore: update plugin source index [skip ci]"
            git push origin "HEAD:${{ github.ref_name }}"
          fi
"""


# ── 纯标准库 PNG 渐变图标生成（无需 Pillow）────────────────────────────────


def _png_chunk(tag: bytes, data: bytes) -> bytes:
    crc = zlib.crc32(tag + data) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)


def make_gradient_png(seed_text: str, size: int = 128) -> bytes:
    palette = [
        ((47, 136, 255), (126, 87, 255)),
        ((46, 196, 166), (30, 130, 200)),
        ((255, 146, 69), (236, 74, 120)),
        ((155, 96, 255), (75, 60, 210)),
        ((36, 180, 90), (20, 120, 120)),
        ((240, 110, 170), (140, 80, 230)),
    ]
    seed = sum(ord(c) for c in seed_text)
    (r1, g1, b1), (r2, g2, b2) = palette[seed % len(palette)]
    rows = bytearray()
    for y in range(size):
        rows.append(0)
        for x in range(size):
            t = (x + y) / (2 * (size - 1))
            r = int(r1 + (r2 - r1) * t)
            g = int(g1 + (g2 - g1) * t)
            b = int(b1 + (b2 - b1) * t)
            # 中央画一个白色圆角小方块，让图标更有辨识度。
            margin = size * 0.30
            if margin < x < size - margin and margin < y < size - margin:
                cx, cy = (x - size / 2) / (size * 0.20), (y - size / 2) / (size * 0.20)
                if cx * cx + cy * cy <= 1.0:
                    r = int(r * 0.25 + 255 * 0.75)
                    g = int(g * 0.25 + 255 * 0.75)
                    b = int(b * 0.25 + 255 * 0.75)
            rows.extend((r, g, b))
    header = struct.pack(">IIBBBBB", size, size, 8, 2, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + _png_chunk(b"IHDR", header)
        + _png_chunk(b"IDAT", zlib.compress(bytes(rows), 9))
        + _png_chunk(b"IEND", b"")
    )


# ── 契约库自动准备（sparse clone Mofumofu.ExtensionAPI，构建一次后缓存）──────


def ensure_extension_api(
    root: Path,
    explicit_path: str | None = None,
    extapi_repo: str = DEFAULT_EXTAPI_REPO,
    extapi_ref: str = "main",
    force_refresh: bool = False,
) -> Path:
    explicit = explicit_path or os.environ.get("EXTENSION_API_PATH") or ""
    if explicit:
        path = Path(explicit).expanduser().resolve()
        if not path.is_file():
            raise RuntimeError(f"指定的 Mofumofu.ExtensionAPI.dll 不存在：{path}")
        return path

    out_dir = root / ".extapi"
    dll = out_dir / "Mofumofu.ExtensionAPI.dll"
    marker = out_dir / ".source"
    cache_tag = f"{extapi_repo}#{extapi_ref}"
    if dll.is_file() and not force_refresh:
        return dll

    tmp_root = Path(tempfile.mkdtemp(prefix="mofu-extapi-"))
    try:
        print(f"==> 获取 Mofumofu.ExtensionAPI 契约源码（{extapi_ref}）…", flush=True)
        subprocess.run(
            ["git", "clone", "--depth", "1", "--filter=blob:none", "--sparse",
             "--branch", extapi_ref, extapi_repo, str(tmp_root)],
            check=True,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
        )
        subprocess.run(
            ["git", "-C", str(tmp_root), "sparse-checkout", "set", "Mofumofu.ExtensionAPI"],
            check=True,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
        )
        csproj = tmp_root / "Mofumofu.ExtensionAPI" / "Mofumofu.ExtensionAPI.csproj"
        out_dir.mkdir(parents=True, exist_ok=True)
        subprocess.run(
            ["dotnet", "build", str(csproj), "-c", "Release", "-o", str(out_dir), "--nologo"],
            check=True,
        )
        marker.write_text(cache_tag + "\n", encoding="utf-8")
    except FileNotFoundError as exc:
        raise RuntimeError(f"缺少外部工具（git 或 dotnet）：{exc}；也可手动指定 --extension-api 路径。") from exc
    except subprocess.CalledProcessError as exc:
        raise RuntimeError(
            "自动获取/编译 Mofumofu.ExtensionAPI.dll 失败（可能网络无法访问 GitHub）；"
            "可改用 --extension-api <本地路径> 或环境变量 EXTENSION_API_PATH。"
        ) from exc
    finally:
        shutil.rmtree(tmp_root, ignore_errors=True)

    if not dll.is_file():
        raise RuntimeError("契约库编译后未找到 Mofumofu.ExtensionAPI.dll")
    return dll


# ── 工程与清单脚手架 ────────────────────────────────────────────────────────


def sanitize_identifier(text: str) -> str:
    cleaned = re.sub(r"[^A-Za-z0-9_]", "", text)
    if not cleaned:
        cleaned = "MyPlugin"
    if cleaned[0].isdigit():
        cleaned = "P" + cleaned
    return cleaned


def scaffold_plugin(
    parent_dir: Path,
    folder_name: str,
    plugin_id: str | None = None,
    name: str | None = None,
    author: str = "",
    description: str = "一个新插件",
) -> Path:
    plugin_id = plugin_id or folder_name
    if not PLUGIN_ID_RE.match(plugin_id) or plugin_id in (".", ".."):
        raise RuntimeError(f"非法插件 id：{plugin_id!r}（仅限字母、数字、.、_、-）")
    name = name or plugin_id
    asm = sanitize_identifier(plugin_id)
    plugin_dir = parent_dir / folder_name
    if plugin_dir.exists() and any(plugin_dir.iterdir()):
        raise RuntimeError(f"目标目录非空，拒绝覆盖：{plugin_dir}")
    plugin_dir.mkdir(parents=True, exist_ok=True)

    (plugin_dir / f"{asm}.csproj").write_text(
        f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>{asm}</AssemblyName>
    <RootNamespace>{asm}</RootNamespace>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Mofumofu.ExtensionAPI">
      <HintPath>$(ExtensionApiPath)</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
""",
        encoding="utf-8",
    )
    (plugin_dir / "plugin.yaml").write_text(
        f"id: {plugin_id}\n"
        f"name: {name}\n"
        "version: 0.1.0\n"
        f"author: {author}\n"
        f"description: {description}\n"
        "apiVersion: 1.0.0\n"
        "permissions: widget, storage, notify\n",
        encoding="utf-8",
    )
    (plugin_dir / "description.md").write_text(f"# {name}\n\n{description}\n", encoding="utf-8")
    (plugin_dir / "icon.png").write_bytes(make_gradient_png(plugin_id))
    (plugin_dir / f"{asm}Plugin.cs").write_text(
        f"""using Mofumofu.ExtensionAPI;

namespace {asm};

public sealed class {asm}Plugin : IMofuPlugin
{{
    private IPluginContext _context = null!;

    public string Name => "{name}";
    public Version Version => new(0, 1, 0);
    public PluginType Kind => PluginType.Tool;
    public string Description => "{description}";

    public bool Init(IPluginContext context)
    {{
        _context = context;
        context.UI.Widgets.Add("main", BuildWidget());
        return true;
    }}

    private UiNode BuildWidget()
    {{
        string count = _context.Config.Get("clicks") ?? "0";
        return Ui.Stack(
            Ui.Title("{name}"),
            Ui.Muted("已点击次数：" + count),
            Ui.Button("点我一下", () =>
            {{
                int next = int.TryParse(_context.Config.Get("clicks"), out int n) ? n + 1 : 1;
                _context.Config.Set("clicks", next.ToString());
                _context.UI.Widgets.Edit("main", BuildWidget());
            }}));
    }}
}}
""",
        encoding="utf-8",
    )
    print(f"==> 已创建插件工程：{plugin_dir} (id={plugin_id})")
    return plugin_dir


def init_mirror_repo(target_dir: Path, with_sample: bool = True) -> None:
    target_dir = target_dir.resolve()
    target_dir.mkdir(parents=True, exist_ok=True)
    protected = [target_dir / "mofumofu-plugins.json", target_dir / "plugins"]
    if any(p.exists() for p in protected):
        raise RuntimeError(f"目标目录已经像是一个插件源仓库，拒绝覆盖：{target_dir}")

    (target_dir / "scripts").mkdir(parents=True, exist_ok=True)
    (target_dir / ".github" / "workflows").mkdir(parents=True, exist_ok=True)
    shutil.copy2(Path(__file__).resolve(), target_dir / "scripts" / "build_source.py")
    (target_dir / ".github" / "workflows" / "build-source.yml").write_text(WORKFLOW_TEXT, encoding="utf-8")
    (target_dir / "Directory.Build.props").write_text(DIRECTORY_BUILD_PROPS, encoding="utf-8")
    (target_dir / ".gitignore").write_text(GITIGNORE_TEXT, encoding="utf-8")
    (target_dir / "README.md").write_text(
        "# Mofumofu 插件源仓库\n\n"
        "本仓库是一个 Mofumofu 插件源（插件镜像源），支持在 `plugins/` 下同时存放多个插件并由 GitHub Actions 自动构建发布。\n\n"
        "## 常用命令\n\n"
        "```bash\n"
        "# 新增一个插件工程\n"
        "python3 scripts/build_source.py new my-plugin --id MyPlugin --name \"我的插件\"\n\n"
        "# 本地构建全部插件并生成 mofumofu-plugins.json（自动拉取契约库到 .extapi/）\n"
        "python3 scripts/build_source.py build\n"
        "```\n\n"
        "把仓库推上 GitHub 后，在启动器 **下载 → 插件 → 插件镜像源** 粘贴仓库地址即可搜索并安装本仓库的全部插件。\n",
        encoding="utf-8",
    )
    (target_dir / "icon.png").write_bytes(make_gradient_png(target_dir.name))
    if with_sample:
        scaffold_plugin(
            target_dir / "plugins", "hello-clock", plugin_id="HelloClock",
            name="示例问候插件", description="镜像源模板自带的示例插件，可直接改名修改。",
        )
    print(f"\n镜像源仓库骨架已就绪：{target_dir}")
    print("下一步：cd 进去执行 git init / 提交并推送到 GitHub，即可在启动器里添加这个仓库地址。")


# ── 读取清单、编译与打包索引 ────────────────────────────────────────────────


def read_manifest_fields(path: Path) -> dict[str, str]:
    values: dict[str, str] = {}
    for raw_line in path.read_text(encoding="utf-8").splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#") or ":" not in line:
            continue
        key, value = line.split(":", 1)
        value = value.strip().strip('"').strip("'")
        if key.strip() and value:
            values[key.strip().lower()] = value
    return values


def find_manifest(plugin_dir: Path) -> tuple[Path, dict[str, str]] | None:
    for name in ("plugin.yaml", "plugin.yml", "info.yaml", "info.yml"):
        candidate = plugin_dir / name
        if candidate.is_file():
            return candidate, read_manifest_fields(candidate)
    return None


def find_project(plugin_dir: Path) -> Path:
    projects = sorted(plugin_dir.glob("*.csproj"))
    if not projects:
        raise RuntimeError(f"{plugin_dir} 下找不到 .csproj 文件")
    return projects[0]


def find_main_dll(build_dir: Path, project: Path) -> Path:
    # csproj 文件名可能带 Plugin. 等标记前缀，与程序集名不一致时优先以 <AssemblyName> 为准
    assembly_name = project.stem
    try:
        for elem in ET.parse(project).getroot().iter():
            if elem.tag.rsplit("}", 1)[-1] == "AssemblyName" and (elem.text or "").strip():
                assembly_name = elem.text.strip()
                break
    except ET.ParseError:
        pass
    expected = build_dir / f"{assembly_name}.dll"
    if expected.is_file():
        return expected
    candidates = [
        p for p in sorted(build_dir.glob("*.dll"))
        if p.name.lower() not in HOST_PROVIDED_DLLS
        and not p.name.startswith(("System.", "Microsoft."))
    ]
    if not candidates:
        raise RuntimeError(f"编译产物里找不到主 DLL：{assembly_name}.dll")
    return candidates[0]


def build_plugin(
    plugin_dir: Path,
    out_dir: Path,
    configuration: str,
    extension_api_path: Path | None,
    packages_dir: Path | None = None,
) -> tuple[dict, Path]:
    found = find_manifest(plugin_dir)
    if found is None:
        raise RuntimeError(f"{plugin_dir} 缺少 plugin.yaml / info.yaml")
    manifest_path, fields = found

    plugin_id = fields.get("id", "")
    if not plugin_id or not PLUGIN_ID_RE.match(plugin_id) or plugin_id in (".", ".."):
        raise RuntimeError(f"{manifest_path} 的插件 id 非法：{plugin_id!r}")
    version = fields.get("version", "0.0.0")
    name = fields.get("name", plugin_id)
    description = fields.get("description", "")
    author = fields.get("author", "")
    api_version = fields.get("apiversion", "1.0.0")

    project = find_project(plugin_dir)
    build_dir = out_dir / "_build" / plugin_id
    if build_dir.exists():
        shutil.rmtree(build_dir)
    build_dir.mkdir(parents=True, exist_ok=True)

    print(f"==> dotnet build {project} ({plugin_id} {version})", flush=True)
    cmd = ["dotnet", "build", str(project), "-c", configuration, "-o", str(build_dir), "--nologo"]
    if extension_api_path is not None:
        cmd.append(f"-p:ExtensionApiPath={extension_api_path}")
    subprocess.run(cmd, check=True)
    main_dll = find_main_dll(build_dir, project)

    info_yaml = manifest_path.read_text(encoding="utf-8")
    description_md_path = plugin_dir / "description.md"
    description_md = (
        description_md_path.read_text(encoding="utf-8")
        if description_md_path.is_file()
        else f"# {name}\n\n{description}\n"
    )
    icon_path = plugin_dir / "icon.png"
    icon_bytes = icon_path.read_bytes() if icon_path.is_file() else make_gradient_png(plugin_id)

    if packages_dir is None:
        packages_dir = out_dir / "packages"
    packages_dir.mkdir(parents=True, exist_ok=True)
    package_name = f"{plugin_id}-{version}.nekoex"
    package_path = packages_dir / package_name
    with zipfile.ZipFile(package_path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("info.yaml", info_yaml)
        archive.writestr("description.md", description_md)
        archive.write(main_dll, "extension.dll")
        archive.writestr("icon.png", icon_bytes)
        for extra in sorted(build_dir.glob("*.dll")):
            lower = extra.name.lower()
            if extra.resolve() == main_dll.resolve() or lower in HOST_PROVIDED_DLLS:
                continue
            archive.write(extra, extra.name)

    with zipfile.ZipFile(package_path, "r") as verify:
        names = set(verify.namelist())
        if not {"info.yaml", "extension.dll"}.issubset(names):
            raise RuntimeError(f"{package_name} 打包校验失败")

    size = package_path.stat().st_size
    sha256 = hashlib.sha256(package_path.read_bytes()).hexdigest()
    tags_raw = fields.get("tags", "")
    tags = [t.strip() for t in re.split(r"[，,;；\s]+", tags_raw) if t.strip()]

    item = {
        "id": plugin_id,
        "name": name,
        "version": version,
        "author": author,
        "description": description,
        "apiVersion": api_version,
        "icon": f"plugins/{plugin_dir.name}/icon.png",
        "assetName": package_name,
        "size": size,
        "sha256": sha256,
        "tags": tags,
    }
    if not icon_path.is_file():
        item.pop("icon", None)
    return item, package_path


def discover_plugin_dirs(plugins_root: Path) -> list[Path]:
    if not plugins_root.is_dir():
        raise RuntimeError(f"插件目录不存在：{plugins_root}")
    dirs = []
    for child in sorted(plugins_root.iterdir()):
        if child.is_dir() and find_manifest(child) is not None:
            dirs.append(child)
    if not dirs:
        raise RuntimeError(f"{plugins_root} 下没有发现任何带 plugin.yaml 的插件目录")
    return dirs


def run_build(args: argparse.Namespace) -> int:
    root = Path(args.root).resolve()
    out_dir = root / args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)

    explicit_api = Path(args.extension_api).resolve() if args.extension_api else None
    api_dll = ensure_extension_api(
        root,
        str(explicit_api) if explicit_api else None,
        args.extapi_repo,
        args.extapi_ref,
        args.refresh_extapi,
    ) if not args.skip_extapi else (Path(args.extension_api).resolve() if args.extension_api else None)

    plugin_dirs = discover_plugin_dirs(root / args.plugins_dir)
    if args.only:
        wanted = {x.strip().lower() for x in args.only.split(",") if x.strip()}
        filtered = []
        for d in plugin_dirs:
            found = find_manifest(d)
            pid = found[1].get("id", "") if found else ""
            if d.name.lower() in wanted or pid.lower() in wanted:
                filtered.append(d)
        plugin_dirs = filtered
        if not plugin_dirs:
            raise RuntimeError(f"--only 没有匹配到任何插件：{args.only}")

    packages_dir = (root / args.packages_dir).resolve() if args.packages_dir else None
    items = []
    packages = []
    for plugin_dir in plugin_dirs:
        item, package_path = build_plugin(plugin_dir, out_dir, args.configuration, api_dll, packages_dir)
        if args.repo and args.release_tag:
            base = f"https://github.com/{args.repo}/releases/download/{args.release_tag}"
            item["downloadUrl"] = f"{base}/{item['assetName']}"
            item["icon"] = f"https://raw.githubusercontent.com/{args.repo}/{args.branch}/{item['icon']}"
        else:
            rel = package_path.relative_to(root).as_posix()
            item["downloadUrl"] = rel
        items.append(item)
        packages.append(package_path)

    ids = [item["id"] for item in items]
    if len(ids) != len(set(ids)):
        raise RuntimeError("发现重复的插件 id，请确保每个插件的 info.yaml id 唯一")

    index = {
        "schemaVersion": 1,
        "name": args.title or (args.repo.split("/")[-1] if args.repo else "Mofumofu 插件源"),
        "description": args.description or "由 CI 自动构建并更新的多插件源仓库。",
        "plugins": items,
    }
    root_icon = root / "icon.png"
    if root_icon.is_file():
        if args.repo and args.release_tag:
            index["icon"] = f"https://raw.githubusercontent.com/{args.repo}/{args.branch}/icon.png"
        else:
            index["icon"] = "icon.png"

    index_path = root / args.index_out
    index_path.write_text(json.dumps(index, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"\n完成：{len(items)} 个插件，索引已写入 {index_path}")
    for package_path in packages:
        print(f"  - {package_path.name} ({package_path.stat().st_size} bytes)")
    return 0


def main(argv: list[str] | None = None) -> int:
    argv = list(sys.argv[1:] if argv is None else argv)
    known_commands = {"build", "init", "new", "-h", "--help"}
    if not argv or argv[0] not in known_commands:
        argv.insert(0, "build")

    parser = argparse.ArgumentParser(description="Mofumofu 插件镜像源一站式工具")
    sub = parser.add_subparsers(dest="command", required=True)

    p_build = sub.add_parser("build", help="编译打包全部插件并生成索引（默认命令）")
    p_build.add_argument("--root", default=".", help="仓库根目录（默认当前目录）")
    p_build.add_argument("--plugins-dir", default="plugins", help="插件子目录（默认 plugins）")
    p_build.add_argument("--out-dir", default="dist", help="构建与产物目录（默认 dist）")
    p_build.add_argument("--packages-dir", default="", help="把 .nekoex 单独输出到仓库内指定目录（如 packages，便于直接提交仓库而不传 Release）")
    p_build.add_argument("--index-out", default="mofumofu-plugins.json", help="索引输出路径")
    p_build.add_argument("--configuration", default="Release", help="dotnet 构建配置（默认 Release）")
    p_build.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY", ""), help="owner/repo，用于拼 Release 下载地址与图标地址")
    p_build.add_argument("--release-tag", default="", help="Release tag（提供后 downloadUrl 指向该 Release 附件）")
    p_build.add_argument("--branch", default=os.environ.get("GITHUB_REF_NAME", "main"), help="默认分支名（用于拼图标 raw 地址）")
    p_build.add_argument("--title", default="", help="插件源展示名称")
    p_build.add_argument("--description", default="", help="插件源简介")
    p_build.add_argument("--only", default="", help="只构建指定插件（按目录名或 id，逗号分隔）")
    p_build.add_argument("--extension-api", default="", help="手动指定 Mofumofu.ExtensionAPI.dll 路径（也可用环境变量 EXTENSION_API_PATH）")
    p_build.add_argument("--skip-extapi", action="store_true", help="不自动拉取契约库（要求工程已通过 Directory.Build.props 或 ExtensionApiPath 找到契约）")
    p_build.add_argument("--extapi-repo", default=DEFAULT_EXTAPI_REPO, help="ExtensionAPI 源码仓库 git 地址")
    p_build.add_argument("--extapi-ref", default="main", help="ExtensionAPI 分支/tag（默认 main）")
    p_build.add_argument("--refresh-extapi", action="store_true", help="强制重新拉取契约库")

    p_init = sub.add_parser("init", help="初始化一个全新的镜像源仓库目录")
    p_init.add_argument("target", help="目标目录路径（不存在会自动创建）")
    p_init.add_argument("--no-sample", action="store_true", help="不生成示例插件")

    p_new = sub.add_parser("new", help="在 plugins/ 下新建一个插件工程")
    p_new.add_argument("folder", help="插件文件夹名（在 plugins/ 下创建）")
    p_new.add_argument("--root", default=".", help="仓库根目录（默认当前目录）")
    p_new.add_argument("--plugins-dir", default="plugins", help="插件目录名（默认 plugins）")
    p_new.add_argument("--id", dest="plugin_id", default="", help="插件 id（默认用文件夹名）")
    p_new.add_argument("--name", default="", help="插件显示名称（默认同 id）")
    p_new.add_argument("--author", default="", help="作者")
    p_new.add_argument("--description", default="一个新插件", help="一句话简介")

    args = parser.parse_args(argv)
    if args.command == "init":
        init_mirror_repo(Path(args.target), with_sample=not args.no_sample)
        return 0
    if args.command == "new":
        scaffold_plugin(
            Path(args.root).resolve() / args.plugins_dir,
            args.folder,
            plugin_id=args.plugin_id or None,
            name=args.name or None,
            author=args.author,
            description=args.description,
        )
        return 0
    return run_build(args)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except subprocess.CalledProcessError as exc:
        sys.exit(exc.returncode or 1)
    except Exception as exc:
        print(f"错误：{exc}", file=sys.stderr)
        sys.exit(1)
