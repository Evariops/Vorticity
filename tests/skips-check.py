#!/usr/bin/env python3
"""Fails when a test class that skipped a case is not named in the list of the skips allowed.

Reads every xunit report (*.xml) under the directory given, the classes that skipped a case, and the list
tests/skips-allowed.txt, one class a line, a reason after a '#'. A test that skips where it should run is a
yellow line on a green run: CI holds every skip to a reason written down.

    python3 tests/skips-check.py "$RUNNER_TEMP/reports" tests/skips-allowed.txt
"""

import pathlib
import sys
import xml.etree.ElementTree as ElementTree


def allowed(path):
    classes = set()
    for line in pathlib.Path(path).read_text(encoding="utf-8").splitlines():
        name = line.split("#", 1)[0].strip()
        if name:
            classes.add(name)
    return classes


def skipped(reports):
    found = {}
    for report in sorted(pathlib.Path(reports).rglob("*.xml")):
        for test in ElementTree.parse(report).getroot().iter("test"):
            if test.get("result") == "Skip":
                found.setdefault(test.get("type", "?"), []).append(test.get("name", "?"))
    return found


def main(reports, allowed_path):
    allow = allowed(allowed_path)
    found = skipped(reports)
    unexpected = {name: cases for name, cases in found.items() if name not in allow}
    for name, cases in sorted(found.items()):
        print(f"{'allowed' if name in allow else 'NOT ALLOWED'}: {name}, {len(cases)} case(s) skipped")
    if unexpected:
        print(f"\n{len(unexpected)} class(es) skipped cases without a line in {allowed_path}:", file=sys.stderr)
        for name, cases in sorted(unexpected.items()):
            for case in cases:
                print(f"  {case}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    if len(sys.argv) != 3:
        print(__doc__, file=sys.stderr)
        sys.exit(2)
    sys.exit(main(sys.argv[1], sys.argv[2]))
