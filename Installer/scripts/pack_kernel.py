#!/usr/bin/env python3
"""把 NSIS 内核 exe 追加到 CPUI 壳 exe 尾部，产出可以直接分发的单文件安装器。

外壳（Installer/src-shell）仍然是外层入口：自动更新下载的就是它，
内核只在安装时被释放到临时目录静默运行。

    [壳 exe][内核 exe][索引 JSON][40 字节尾部]

尾部布局与 pack_payload.py 相同（小端）：

    magic          8 字节  b"MOFUPKG1"
    payload_offset u64     内核数据块在文件中的起始偏移
    payload_len    u64     内核数据块长度
    index_offset   u64     索引 JSON 起始偏移
    index_len      u64     索引 JSON 长度

索引 JSON：{"files":[{"path":"Mofumofu-Kernel.exe","offset":0,"size":字节数}],
            "installed_size":装完后占用的字节数}

installed_size 来自构建时的 payload 目录：壳用它做磁盘空间检查和界面展示。

用法：

    python Installer/scripts/pack_kernel.py \
        --exe Installer/src-shell/target/release/mofumofu-installer.exe \
        --kernel Installer/nsis/Mofumofu-Kernel.exe \
        --installed-size 260000000 \
        --out dist/Mofumofu-Setup-win-x64.exe
"""

from __future__ import annotations

import argparse
import json
import pathlib
import struct
import sys

sys.stdout.reconfigure(encoding="utf-8", errors="replace")

MAGIC = b"MOFUPKG1"
TRAILER_SIZE = 8 + 8 * 4
CHUNK = 1024 * 1024
KERNEL_NAME = "Mofumofu-Kernel.exe"


def _append_file(source: pathlib.Path, target) -> int:
    written = 0
    with source.open("rb") as handle:
        while True:
            chunk = handle.read(CHUNK)
            if not chunk:
                break
            target.write(chunk)
            written += len(chunk)
    return written


def main() -> None:
    parser = argparse.ArgumentParser(description="把 NSIS 内核追加到壳 exe 尾部")
    parser.add_argument("--exe", required=True, type=pathlib.Path, help="cargo build --release 产出的壳 exe")
    parser.add_argument("--kernel", required=True, type=pathlib.Path, help="makensis 产出的内核 exe")
    parser.add_argument(
        "--installed-size",
        required=True,
        type=int,
        help="装完后占用的字节数（payload 目录总大小）",
    )
    parser.add_argument("--out", required=True, type=pathlib.Path, help="输出的单文件安装器路径")
    args = parser.parse_args()

    exe: pathlib.Path = args.exe
    kernel: pathlib.Path = args.kernel
    out: pathlib.Path = args.out

    for path in (exe, kernel):
        if not path.is_file():
            raise SystemExit("找不到文件：" + str(path))

    out.parent.mkdir(parents=True, exist_ok=True)
    payload_offset = exe.stat().st_size

    with out.open("wb") as target:
        _append_file(exe, target)
        kernel_len = _append_file(kernel, target)

        index = {
            "files": [{"path": KERNEL_NAME, "offset": 0, "size": kernel_len}],
            "installed_size": args.installed_size,
        }
        index_bytes = json.dumps(index, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        index_offset = payload_offset + kernel_len
        target.write(index_bytes)
        target.write(
            struct.pack("<8sQQQQ", MAGIC, payload_offset, kernel_len, index_offset, len(index_bytes))
        )

    total = out.stat().st_size
    print("已生成单文件安装器：" + str(out))
    print("  壳本体：{:.1f} MB".format(payload_offset / 1024 / 1024))
    print("  NSIS 内核：{:.1f} MB".format(kernel_len / 1024 / 1024))
    print("  合计：{:.1f} MB".format(total / 1024 / 1024))


if __name__ == "__main__":
    main()
