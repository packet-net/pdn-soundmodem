#!/usr/bin/env python3
"""Print every failed test from the TRX reports under a directory: full name, message, top of the stack.

Usage: report-test-failures.py [ROOT] [--stack-lines N]

The test runs write one TRX per test assembly (--report-xunit-trx) into its TestResults folder.
Output goes to the job log, and to $GITHUB_STEP_SUMMARY when that is set. Always exits 0: the
caller already knows the tests failed and keeps its own exit code.
"""
import argparse
import html
import os
import xml.etree.ElementTree as ET
from pathlib import Path

NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
MAX_ANNOTATIONS = 10  # GitHub shows at most 10 error annotations per step


def failures(trx):
    for result in ET.parse(trx).getroot().iter(NS + "UnitTestResult"):
        if result.get("outcome") != "Failed":
            continue
        err = result.find(f"{NS}Output/{NS}ErrorInfo")
        message = (err.findtext(NS + "Message") if err is not None else None) or "(no message)"
        stack = (err.findtext(NS + "StackTrace") if err is not None else None) or ""
        yield result.get("testName"), message.strip(), [l.strip() for l in stack.splitlines() if l.strip()]


def log_tail(log, n=40):
    raw = log.read_bytes()
    text = raw.decode("utf-16") if raw[:2] in (b"\xff\xfe", b"\xfe\xff") else raw.decode("utf-8", "replace")
    return [l for l in text.splitlines() if l.strip()][-n:]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("root", nargs="?", default="tests")
    ap.add_argument("--stack-lines", type=int, default=8)
    args = ap.parse_args()

    out, md, annotations, total = [], [], 0, 0
    for trx in sorted(Path(args.root).rglob("TestResults/*.trx")):
        for name, message, stack in failures(trx):
            total += 1
            top = stack[: args.stack_lines]
            indented = message.replace("\n", "\n  ")
            out.append(f"FAILED {name}\n  {indented}\n" + "".join(f"    {l}\n" for l in top))
            md.append(f"<details><summary><code>{html.escape(name)}</code></summary>\n\n```\n{message}\n\n" + "\n".join(top) + "\n```\n</details>\n")
            if annotations < MAX_ANNOTATIONS:
                annotations += 1
                first = message.splitlines()[0][:300]
                print(f"::error title=Test failed::{name}: {first}".replace("\r", ""))
    if total:
        print(f"\n{total} failed test(s):\n")
        print("\n".join(out))
    else:
        # A crash, hang or kill leaves no TRX. The platform's own log is then all there is.
        print("No failed tests in the TRX reports (the test host may have crashed). Log tails:")
        for log in sorted(Path(args.root).rglob("TestResults/*.log")):
            print(f"::group::{log.name}")
            print("\n".join(log_tail(log)))
            print("::endgroup::")

    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary and total:
        with open(summary, "a", encoding="utf-8") as f:
            f.write(f"### {total} failed test(s)\n\n" + "\n".join(md) + "\n")


if __name__ == "__main__":
    main()
