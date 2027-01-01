#!/usr/bin/env python3
"""生成当前 tag 的发布说明：优先使用手写日志，否则列出上个 tag 以来的提交。"""

import argparse
import re
import subprocess
from pathlib import Path


def changelog_section(text: str, tag: str) -> str | None:
    version = tag.removeprefix("v")
    heading = re.compile(r"^##\s+(.+?)\s*$", re.MULTILINE)
    matches = list(heading.finditer(text))
    for index, match in enumerate(matches):
        title = match.group(1).strip()
        # 支持「## 1.0.0」「## [1.0.0] - 日期」，预览版必须精确匹配。
        version_title = re.match(r"^\[?(v?\d+\.\d+\.\d+(?:-?preview\.\d+)?)\]?(?:\s|$)", title, re.IGNORECASE)
        if version_title and version_title.group(1).removeprefix("v").lower() == version.lower():
            end = matches[index + 1].start() if index + 1 < len(matches) else len(text)
            section = text[match.start():end].strip()
            if text[match.end():end].strip():
                return section + "\n"
    return None


def git(*args: str, check: bool = True) -> str:
    result = subprocess.run(["git", *args], check=check, capture_output=True, text=True, encoding="utf-8")
    return result.stdout.strip()


def commit_notes(tag: str) -> str:
    # 只取当前 tag 所在历史里的前一个 tag；不会把其他分支的新 tag 当作起点。
    previous = git("describe", "--tags", "--abbrev=0", "--match", "v[0-9]*", f"{tag}^", check=False)
    revision = f"{previous}..{tag}" if previous else tag
    lines = git("log", "--no-merges", "--format=%h%x09%s", revision).splitlines()
    result = ["## 本次更新", "", "以下内容根据提交记录自动生成。", ""]
    for line in lines:
        sha, _, subject = line.partition("\t")
        result.append(f"- {subject} (`{sha}`)")
    if not lines:
        result.append("- 此版本没有新增的非合并提交。")
    return "\n".join(result) + "\n"


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--tag", required=True)
    parser.add_argument("--changelog", type=Path, default=Path("CHANGELOG.md"))
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    text = args.changelog.read_text(encoding="utf-8") if args.changelog.exists() else ""
    notes = changelog_section(text, args.tag) or commit_notes(args.tag)
    args.output.write_text(notes, encoding="utf-8")


if __name__ == "__main__":
    main()
