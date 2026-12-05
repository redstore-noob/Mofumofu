#!/usr/bin/env python3
"""把 payload 目录追加到安装器 exe 尾部，产出可以直接分发的单文件安装器。

tauri-build 只会把 `bundle > resources` 拷到 exe 同级目录，不会嵌进二进制，
所以 `tauri build` 出来的是「exe + payload 目录」两个东西。这里在构建后手动
把 payload 拼到 exe 尾部，运行时由 installer.rs 从自身 exe 里读出来：

    [安装器 exe][payload 数据块][索引 JSON][40 字节尾部]

尾部布局（小端）：

    magic          8 字节  b"MOFUPKG1"
    payload_offset u64     payload 数据块在文件中的起始偏移
    payload_len    u64     payload 数据块长度
    index_offset   u64     索引 JSON 起始偏移
    index_len      u64     索引 JSON 长度

索引 JSON：{"files":[{"path":"相对路径(/)","offset":"相对 payload 起点的偏移","size":字节数}]}

用法：

    python scripts/pack_payload.py \
        --exe src-tauri/target/release/mofumofu-installer.exe \
        --payload src-tauri/payload \
        --out ../dist/Mofumofu-Setup-win-x64.exe
"""

from __future__ import annotations

import argparse
import json
import pathlib
import struct
import sys

# Windows 控制台默认走 ANSI 代码页，print 中文会抛 UnicodeEncodeError，
# 统一把标准输出改成 UTF-8（与 sync_license.py 一致）。
sys.stdout.reconfigure(encoding="utf-8", errors="replace")

MAGIC = b"MOFUPKG1"
TRAILER_SIZE = 8 + 8 * 4
CHUNK = 1024 * 1024

# 安装器安装完成后会校验这个文件存在，缺了说明 payload 装错了内容
REQUIRED_FILE = "Mofumofu.Launcher.exe"


def _iter_files(root: pathlib.Path) -> list[pathlib.Path]:
    files = [p for p in root.rglob("*") if p.is_file()]
    # 排序保证同样的 payload 打出字节一致的包
    return sorted(files, key=lambda p: p.relative_to(root).as_posix())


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
    parser = argparse.ArgumentParser(description="把 payload 追加到安装器 exe 尾部")
    parser.add_argument("--exe", required=True, type=pathlib.Path, help="tauri build 产出的安装器 exe")
    parser.add_argument("--payload", required=True, type=pathlib.Path, help="待安装的程序文件目录")
    parser.add_argument("--out", required=True, type=pathlib.Path, help="输出的单文件安装器路径")
    args = parser.parse_args()

    exe: pathlib.Path = args.exe
    payload: pathlib.Path = args.payload
    out: pathlib.Path = args.out

    if not exe.is_file():
        raise SystemExit(f"找不到安装器 exe：{exe}")
    if not payload.is_dir():
        raise SystemExit(f"找不到 payload 目录：{payload}")

    files = _iter_files(payload)
    if not files:
        raise SystemExit(f"payload 目录是空的：{payload}")
    if not (payload / REQUIRED_FILE).is_file():
        raise SystemExit(f"payload 缺少 {REQUIRED_FILE}：{payload}")

    out.parent.mkdir(parents=True, exist_ok=True)
    index: list[dict[str, object]] = []
    payload_offset = exe.stat().st_size
    payload_len = 0

    with out.open("wb") as target:
        _append_file(exe, target)

        for path in files:
            relative = path.relative_to(payload).as_posix()
            size = _append_file(path, target)
            index.append({"path": relative, "offset": payload_len, "size": size})
            payload_len += size

        index_bytes = json.dumps({"files": index}, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        index_offset = payload_offset + payload_len
        target.write(index_bytes)
        target.write(
            struct.pack("<8sQQQQ", MAGIC, payload_offset, payload_len, index_offset, len(index_bytes))
        )

    total = out.stat().st_size
    print(f"已生成单文件安装器：{out}")
    print(f"  安装器本体：{payload_offset / 1024 / 1024:.1f} MB")
    print(f"  payload：{len(files)} 个文件，{payload_len / 1024 / 1024:.1f} MB")
    print(f"  合计：{total / 1024 / 1024:.1f} MB")


if __name__ == "__main__":
    main()
