#!/usr/bin/env python3
"""Converts the .trx files dotnet test writes (--logger trx) into one JUnit XML file.

Repowise's runtime evidence reads JUnit XML, not TRX: repowise.yml uploads the result as the test timings.
Usage: trx-to-junit.py <output.xml> <file.trx>...
"""
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def seconds(duration):
    """TRX durations are hh:mm:ss.fffffff."""
    if not duration:
        return 0.0
    hours, minutes, rest = duration.split(":")
    return int(hours) * 3600 + int(minutes) * 60 + float(rest)


def main(out, trx_files):
    suites = defaultdict(list)
    for path in trx_files:
        root = ET.parse(path).getroot()
        classes = {}
        for test in root.iterfind(".//t:TestDefinitions/t:UnitTest", NS):
            method = test.find("t:TestMethod", NS)
            classes[test.get("id")] = method.get("className") if method is not None else ""
        for result in root.iterfind(".//t:Results/t:UnitTestResult", NS):
            classname = classes.get(result.get("testId"), "")
            # className can carry the assembly after a comma.
            classname = classname.split(",")[0].strip()
            message = result.findtext("t:Output/t:ErrorInfo/t:Message", default="", namespaces=NS)
            trace = result.findtext("t:Output/t:ErrorInfo/t:StackTrace", default="", namespaces=NS)
            suites[classname].append({
                "name": result.get("testName", ""),
                "time": seconds(result.get("duration")),
                "outcome": result.get("outcome", ""),
                "message": message,
                "trace": trace,
            })

    testsuites = ET.Element("testsuites")
    for classname, cases in sorted(suites.items()):
        suite = ET.SubElement(testsuites, "testsuite", {
            "name": classname,
            "tests": str(len(cases)),
            "failures": str(sum(c["outcome"] == "Failed" for c in cases)),
            "skipped": str(sum(c["outcome"] == "NotExecuted" for c in cases)),
            "time": f"{sum(c['time'] for c in cases):.3f}",
        })
        for c in cases:
            case = ET.SubElement(suite, "testcase", {"classname": classname, "name": c["name"], "time": f"{c['time']:.3f}"})
            if c["outcome"] == "Failed":
                failure = ET.SubElement(case, "failure", {"message": c["message"][:1000]})
                failure.text = c["trace"]
            elif c["outcome"] == "NotExecuted":
                ET.SubElement(case, "skipped")
    ET.ElementTree(testsuites).write(out, encoding="utf-8", xml_declaration=True)
    print(f"{sum(len(c) for c in suites.values())} tests in {len(suites)} classes -> {out}")


if __name__ == "__main__":
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2:])
