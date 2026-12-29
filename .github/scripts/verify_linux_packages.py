#!/usr/bin/env python3
"""校验 nFPM 产出的 Linux 包：元数据、版本、依赖、安装路径与启动脚本权限。"""

from __future__ import annotations

import argparse
import pathlib
import re
import subprocess
import sys

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")

DEB_DEPENDS = ["libayatana-appindicator3-1", "libgbm1", "libgtk-3-0", "openssl", "bubblewrap", "libsecret-tools", "xdg-utils"]
RPM_DEPENDS = ["libayatana-appindicator-gtk3", "mesa-libgbm", "gtk3", "openssl-libs", "bubblewrap", "libsecret", "xdg-utils"]
ARCH_DEPENDS = ["libayatana-appindicator", "mesa", "gtk3", "openssl", "bubblewrap", "libsecret", "xdg-utils"]
# 版本字段会拼进包文件名：只允许各包格式实际用到的版本字符，彻底排除路径分隔符与 ".."。
VERSION_FIELD = re.compile(r"^[0-9A-Za-z][0-9A-Za-z.+~_-]*$")
REQUIRED_FILES = [
    "usr/bin/mofumofu",
    "usr/lib/mofumofu/Mofumofu.Launcher",
    "usr/lib/mofumofu/librzero_seedmap.so",
    "usr/lib/mofumofu/PluginHost/Mofumofu.PluginHost",
    "usr/lib/mofumofu/PluginHost/Mofumofu.PluginHost.dll",
    "usr/lib/mofumofu/PluginHost/Mofumofu.PluginHost.runtimeconfig.json",
    "usr/lib/mofumofu/PluginHost/Mofumofu.ExtensionAPI.dll",
    "usr/lib/mofumofu/PluginHost/Mofumofu.PluginProtocol.dll",
    "usr/share/applications/mofumofu.desktop",
    "usr/share/icons/hicolor/512x512/apps/mofumofu.png",
    "usr/share/doc/mofumofu/LICENSE",
]


def run(args: list[str], *, input_text: str | None = None) -> str:
    done = subprocess.run(args, input=input_text, capture_output=True, text=True, check=False)
    if done.returncode != 0:
        raise AssertionError(f"命令失败（{done.returncode}）：{' '.join(args)}\n{done.stderr.strip()}")
    return done.stdout


def normalize(path: str) -> str:
    return path.strip().removeprefix("./").lstrip("/")


def require_file(package: pathlib.Path) -> None:
    if not package.is_file() or package.stat().st_size == 0:
        raise AssertionError(f"缺少或为空：{package}")


def parse_mode_listing(text: str) -> dict[str, str]:
    listing: dict[str, str] = {}
    for line in text.splitlines():
        parts = line.split(None, 5)
        if len(parts) in (2, 6) and len(parts[0]) >= 10 and parts[0][0] in "-l":
            listing[normalize(parts[-1])] = parts[0]
    return listing


def require_files(label: str, listing: dict[str, str], *, require_exec: bool = True) -> None:
    missing = [path for path in REQUIRED_FILES if path not in listing]
    if missing:
        raise AssertionError(f"{label} 缺少文件：{', '.join(missing)}")
    nested = [path for path in listing if path.startswith("mofumofu/")]
    if nested:
        raise AssertionError(f"{label} 安装树多套了一层：{nested[:3]}")
    if not require_exec:
        return
    for path in ("usr/bin/mofumofu", "usr/lib/mofumofu/Mofumofu.Launcher", "usr/lib/mofumofu/PluginHost/Mofumofu.PluginHost"):
        mode = listing[path]
        if (
            not mode.startswith("-")
            or "x" not in mode[1:4]
            or "x" not in mode[4:7]
            or "x" not in mode[7:10]
        ):
            raise AssertionError(f"{label} 的 /{path} 不可执行：{mode}")


def check_deb(path: pathlib.Path, version: str) -> None:
    fields = {}
    for field in ("Package", "Version", "Architecture", "Depends", "Maintainer"):
        fields[field] = run(["dpkg-deb", "-f", str(path), field]).strip()
    expected = {"Package": "mofumofu", "Version": version, "Architecture": "amd64"}
    for field, value in expected.items():
        if fields[field] != value:
            raise AssertionError(f"deb {field}={fields[field]!r}，应为 {value!r}")
    if not fields["Maintainer"]:
        raise AssertionError("deb 缺少 Maintainer")
    depends = {item.strip().split(" ")[0].split("(")[0] for item in fields["Depends"].split(",")}
    missing_depends = [item for item in DEB_DEPENDS if item not in depends]
    if missing_depends:
        raise AssertionError(f"deb 缺少依赖：{missing_depends}；实际：{fields['Depends']}")
    listing = parse_mode_listing(run(["dpkg-deb", "-c", str(path)]))
    require_files("deb", listing)


def check_rpm(path: pathlib.Path, version: str, release: str) -> None:
    query = run(["rpm", "-qp", "--queryformat", "%{NAME}|%{VERSION}|%{RELEASE}|%{ARCH}", str(path)]).strip()
    if query != f"mofumofu|{version}|{release}|x86_64":
        raise AssertionError(f"rpm 元数据为 {query!r}，应为 mofumofu|{version}|{release}|x86_64")
    requires = set(run(["rpm", "-qp", "--requires", str(path)]).splitlines())
    missing_depends = [item for item in RPM_DEPENDS if item not in requires]
    if missing_depends:
        raise AssertionError(f"rpm 缺少依赖：{missing_depends}")
    modes = run(["rpm", "-qp", "--qf", "[%{FILEMODES:perms} %{FILENAMES}\n]", str(path)])
    listing = parse_mode_listing(modes)
    if not listing:
        # rpm 旧版 queryformat 可能不支持 FILEMODES:perms，退回只检查文件清单（没有权限位，不能断言可执行位）。
        files = run(["rpm", "-qlp", str(path)]).splitlines()
        listing = {normalize(line): "-" for line in files if line.strip()}
        require_files("rpm", listing, require_exec=False)
        return
    require_files("rpm", listing)


def arch_output(path: pathlib.Path, tar_args: list[str]) -> str:
    decompressor = subprocess.Popen(["zstd", "-dc", str(path)], stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    assert decompressor.stdout is not None
    try:
        extracted = subprocess.run(
            ["tar", *tar_args], stdin=decompressor.stdout, capture_output=True, text=True, check=False
        )
    finally:
        decompressor.stdout.close()
        stderr = decompressor.stderr.read().decode("utf-8", "replace") if decompressor.stderr else ""
        rc = decompressor.wait()
    if rc != 0:
        raise AssertionError(f"zstd 解压失败（{rc}）：{stderr.strip()}")
    if extracted.returncode != 0:
        raise AssertionError(f"tar 失败（{extracted.returncode}）：{extracted.stderr.strip()}")
    return extracted.stdout


def check_arch(path: pathlib.Path, pacman_version: str) -> None:
    names = arch_output(path, ["-tf", "-"])
    verbose = arch_output(path, ["-tvf", "-"])
    modes = parse_mode_listing(verbose)
    listing = {}
    for raw in names.splitlines():
        name = normalize(raw)
        if name:
            listing[name] = modes.get(name, "-")
    require_files("Arch 包", listing)
    info_text = arch_output(path, ["-xOf", "-", ".PKGINFO"])
    info: dict[str, list[str]] = {}
    for line in info_text.splitlines():
        if " = " in line:
            key, value = line.split(" = ", 1)
            info.setdefault(key.strip(), []).append(value.strip())
    def single(key: str) -> str:
        values = info.get(key, [])
        return values[0] if len(values) == 1 else ""
    if single("pkgname") != "mofumofu":
        raise AssertionError(f"Arch pkgname={info.get('pkgname')}")
    expected_pkgver = f"{pacman_version}-1"
    if single("pkgver") != expected_pkgver:
        raise AssertionError(f"Arch pkgver={info.get('pkgver')}，应为 {expected_pkgver}")
    if single("arch") != "x86_64":
        raise AssertionError(f"Arch arch={info.get('arch')}")
    missing_depends = [item for item in ARCH_DEPENDS if item not in info.get("depend", [])]
    if missing_depends:
        raise AssertionError(f"Arch 缺少依赖：{missing_depends}；实际：{info.get('depend')}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dist", required=True, type=pathlib.Path)
    parser.add_argument("--version", required=True, help="纯数字版本，如 0.5.2")
    parser.add_argument("--deb-version", required=True)
    parser.add_argument("--rpm-release", required=True)
    parser.add_argument("--pacman", required=True)
    args = parser.parse_args()
    try:
        for name, value in (
            ("--version", args.version),
            ("--deb-version", args.deb_version),
            ("--rpm-release", args.rpm_release),
            ("--pacman", args.pacman),
        ):
            if not VERSION_FIELD.match(value):
                raise AssertionError(f"{name} 含非法版本字符：{value!r}")
        packages = {
            "deb": args.dist / f"mofumofu_{args.deb_version}_amd64.deb",
            "rpm": args.dist / f"mofumofu-{args.version}-{args.rpm_release}.x86_64.rpm",
            "arch": args.dist / f"mofumofu-{args.pacman}-1-x86_64.pkg.tar.zst",
        }
        for package in packages.values():
            require_file(package)
        check_deb(packages["deb"], args.deb_version)
        check_rpm(packages["rpm"], args.version, args.rpm_release)
        check_arch(packages["arch"], args.pacman)
    except (AssertionError, OSError) as error:
        print(f"::error title=Linux 包校验失败::{error}")
        return 1
    for kind, package in packages.items():
        print(f"OK {kind}: {package.name} ({package.stat().st_size} bytes)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
