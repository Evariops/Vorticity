#!/usr/bin/env python3
"""Fails when a test case skipped is not named in the list of the skips allowed, by its class or by its method.

Reads every xunit report (*.xml) under the directory given, the cases skipped, and the list tests/skips-allowed.txt,
a class or a method a line, a reason after a '#'. A class allows every case of it, a method its own cases alone, so that
a class whose other cases must run names only the one that may skip. A test that skips where it should run is a yellow
line on a green run: CI holds every skip to a reason written down.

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


def allows(allow, name, case):
    """Whether the list names the case's class, or its method: the case itself, or one of a theory's cases."""
    return name in allow or any(case == entry or case.startswith(entry + "(") for entry in allow)


def main(reports, allowed_path):
    allow = allowed(allowed_path)
    found = skipped(reports)
    unexpected = {}
    for name, cases in sorted(found.items()):
        refused = [case for case in cases if not allows(allow, name, case)]
        print(f"{'NOT ALLOWED' if refused else 'allowed'}: {name}, {len(cases)} case(s) skipped")
        if refused:
            unexpected[name] = refused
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
