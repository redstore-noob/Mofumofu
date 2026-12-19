#!/usr/bin/env python3
"""校验 Windows 便携版与 CPUI 单文件安装器的结构和内嵌索引。"""

from __future__ import annotations

import argparse
import json
import pathlib
import struct
import sys

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")

TRAILER = struct.Struct("<8sQQQQ")
MAGIC = b"MOFUPKG1"


def require_pe(path: pathlib.Path, label: str) -> int:
    if not path.is_file():
        raise AssertionError(f"缺少 {label}：{path}")
    size = path.stat().st_size
    if size < 1024 * 1024:
        raise AssertionError(f"{label} 过小（{size} 字节）：{path}")
    with path.open("rb") as handle:
        if handle.read(2) != b"MZ":
            raise AssertionError(f"{label} 不是 PE 可执行文件：{path}")
    return size


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dist", required=True, type=pathlib.Path)
    args = parser.parse_args()
    portable = args.dist / "Mofumofu-win-x64.exe"
    installer = args.dist / "Mofumofu-Setup-win-x64.exe"
    try:
        require_pe(portable, "便携版")
        total = require_pe(installer, "安装器")
        if total <= TRAILER.size:
            raise AssertionError("安装器缺少尾部索引")
        with installer.open("rb") as handle:
            handle.seek(total - TRAILER.size)
            magic, payload_offset, payload_len, index_offset, index_len = TRAILER.unpack(handle.read(TRAILER.size))
            if magic != MAGIC:
                raise AssertionError(f"安装器尾部魔数错误：{magic!r}")
            if payload_offset + payload_len != index_offset or index_offset + index_len + TRAILER.size != total:
                raise AssertionError("安装器内部偏移不一致")
            if payload_offset == 0 or payload_len == 0 or index_len == 0:
                raise AssertionError("安装器内嵌内核为空")
            handle.seek(payload_offset)
            kernel = handle.read(payload_len)
            if kernel[:2] != b"MZ":
                raise AssertionError("内嵌内核不是 PE 可执行文件")
            handle.seek(index_offset)
            index = json.loads(handle.read(index_len).decode("utf-8"))
        files = index.get("files", [])
        if len(files) != 1 or files[0].get("path") != "Mofumofu-Kernel.exe":
            raise AssertionError(f"安装器索引条目不符合约定：{files}")
        if files[0].get("offset") != 0 or files[0].get("size") != payload_len:
            raise AssertionError("安装器索引与内嵌内核尺寸不一致")
        if int(index.get("installed_size", 0)) <= 0:
            raise AssertionError("安装器索引缺少 installed_size")
    except (AssertionError, KeyError, ValueError, OSError) as error:
        print(f"::error title=Windows 产物校验失败::{error}")
        return 1
    print(f"OK portable: {portable.name} ({portable.stat().st_size} bytes)")
    print(f"OK installer: {installer.name} ({total} bytes, kernel {payload_len} bytes)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
