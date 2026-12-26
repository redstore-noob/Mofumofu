#!/usr/bin/env python3
"""汇总 dotnet test 的 TRX 结果，生成可读摘要并拦截空跑或失败。

独立于 dotnet 测试退出码运行：编译失败时没有 TRX，也会把日志末尾写进注解。

默认在测试失败 / 空跑 / 无 TRX / 测试运行被中止时返回非零，用来拦住宿主已经绿了但结果异常的情况。
`--report-only` 用于「Run tests 已经失败」的场景：仍输出摘要与失败注解，
但退出码恒为 0，避免同一个失败在汇总步骤里再被判红一次。

测试宿主进程崩溃时，dotnet test 写出的 TRX 里已完成的用例全是 Passed（failed=0），
只有 ResultSummary/@outcome="Failed" 与 RunInfos 里的 RunInfo outcome="Error" 记录「测试运行已中止」。
只看 Counters 会把这种运行报告成绿色，所以这里同时检查运行级结果。
"""

from __future__ import annotations

import argparse
import os
import pathlib
import sys

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")
import xml.etree.ElementTree as ET


def escape_command(value: str) -> str:
    return (
        value.replace("%", "%25")
        .replace("\r", "%0D")
        .replace("\n", "%0A")
    )


def compact(text: str, limit: int) -> str:
    flattened = " ".join((text or "").split())
    return flattened if len(flattened) <= limit else flattened[: limit - 1] + "…"


def local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def child_text(element: ET.Element, name: str) -> str:
    for item in element.iter():
        if local_name(item.tag) == name:
            return item.text or ""
    return ""


def parse_trx(path: pathlib.Path) -> tuple[dict[str, int], list[tuple[str, str]], str, list[str]]:
    root = ET.parse(path).getroot()
    counters: dict[str, int] = {}
    results: list[tuple[str, str]] = []
    summary_outcome = ""
    run_errors: list[str] = []

    for element in root.iter():
        name = local_name(element.tag)
        if name == "Counters":
            for key, value in element.attrib.items():
                try:
                    counters[local_name(key)] = int(value)
                except ValueError:
                    pass
        elif name == "UnitTestResult":
            outcome = element.attrib.get("outcome", "Unknown")
            if outcome not in ("Passed", "NotExecuted"):
                test_name = element.attrib.get("testName", "<unknown>")
                message = child_text(element, "Message") or child_text(element, "StackTrace")
                results.append((test_name, compact(message, 600)))
        elif name == "ResultSummary":
            summary_outcome = element.attrib.get("outcome", "")
        elif name == "RunInfo":
            outcome = element.attrib.get("outcome", "")
            if outcome.lower() in ("error", "failed", "aborted", "timeout"):
                text = compact(child_text(element, "Text") or f"RunInfo outcome={outcome}", 600)
                if text not in run_errors:
                    run_errors.append(text)
    return counters, results, summary_outcome, run_errors


def write_summary(markdown: str) -> None:
    target = os.environ.get("GITHUB_STEP_SUMMARY")
    if not target:
        return
    with open(target, "a", encoding="utf-8", newline="\n") as handle:
        handle.write(markdown + "\n")


def fail_annotation(title: str, message: str) -> None:
    print(f"::error title={escape_command(title)}::{escape_command(message)}")
    write_summary(f"### ❌ {title}\n\n{compact(message, 1500)}\n")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dir", required=True, type=pathlib.Path, help="TRX 所在目录")
    parser.add_argument("--title", required=True, help="报告标题（通常是测试套件名）")
    parser.add_argument("--log", type=pathlib.Path, help="原始控制台日志，缺 TRX 时取末尾用于诊断")
    parser.add_argument(
        "--report-only",
        action="store_true",
        help="只输出摘要与注解，始终返回 0；用于 Run tests 已经失败的场景，避免汇总步骤重复判红",
    )
    args = parser.parse_args()
    exit_code = 0 if args.report_only else 1

    trx_files = sorted(args.dir.glob("*.trx"))
    if not trx_files:
        tail = ""
        if args.log and args.log.is_file():
            lines = args.log.read_text(encoding="utf-8", errors="replace").splitlines()
            tail = " | ".join(lines[-30:])
        fail_annotation(
            f"{args.title} 无测试结果",
            tail or f"未找到 TRX：{args.dir}（可能编译失败或筛选条件未匹配任何测试）",
        )
        return exit_code

    total = executed = passed = failed = skipped = 0
    failures: list[tuple[str, str]] = []
    aborted: list[str] = []
    for trx in trx_files:
        try:
            counters, current, summary_outcome, run_errors = parse_trx(trx)
        except (ET.ParseError, OSError) as error:
            fail_annotation(f"{args.title} 结果解析失败", f"{trx.name}: {error}")
            return exit_code
        total += counters.get("total", 0)
        executed += counters.get("executed", 0)
        passed += counters.get("passed", 0)
        failed += counters.get("failed", 0)
        skipped += counters.get("notExecuted", 0)
        failures.extend(current)
        # 运行级失败：ResultSummary 不是 Completed，但没有任何失败计数/失败用例。
        # 正常有失败用例的 TRX 也会写 outcome="Failed"，那种情况下面 failures 已经覆盖，不算「异常中止」。
        normal_outcome = summary_outcome.strip().lower() in ("", "completed", "passed")
        if not normal_outcome and counters.get("failed", 0) == 0 and not current:
            detail = run_errors[0] if run_errors else f"ResultSummary outcome={summary_outcome}"
            aborted.append(f"{trx.name}: {detail}" if len(trx_files) > 1 else detail)

    ok = failed == 0 and executed > 0 and not failures and not aborted
    icon = "✅" if ok else "❌"
    heading = f"{icon} {args.title}：{passed} 通过 / {failed} 失败 / {skipped} 跳过 / {total} 总计（执行 {executed}）"
    print(heading)
    lines = [f"### {heading}", ""]
    if executed == 0:
        lines.append("- 没有用例实际执行：检查测试筛选条件或编译产物。")
    for test_name, message in failures[:20]:
        lines.append(f"- {test_name}：{message}")
    if len(failures) > 20:
        lines.append(f"- …以及另外 {len(failures) - 20} 条失败，详见上传的 TRX 与测试日志。")
    for detail in aborted[:5]:
        lines.append(f"- 测试运行未正常结束（测试宿主进程可能崩溃或被中止）：{detail}")
    if len(aborted) > 5:
        lines.append(f"- …以及另外 {len(aborted) - 5} 个异常结束的 TRX 文件。")
    write_summary("\n".join(lines))

    if not ok:
        summary = "; ".join(f"{name}: {message}" for name, message in failures[:6])
        if executed == 0:
            summary = "没有用例实际执行" + (f"；{summary}" if summary else "")
        if aborted and not failures:
            detail = "; ".join(aborted[:3])
            summary = f"{summary}；{detail}" if summary else detail
        fail_annotation(f"{args.title} 测试失败", summary or f"failed={failed}, executed={executed}")
        return exit_code
    return 0


if __name__ == "__main__":
    sys.exit(main())
