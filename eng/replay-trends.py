"""Summarize BenchmarkDotNet JSON from the offline replay job."""
import gzip
import json
from pathlib import Path
import re
from statistics import median
import struct
import sys


def fixture_info(path):
    # NzReplayFixture v2 stores a BinaryWriter string, then row/column counts
    # and length-prefixed responses. Only the last response is timed.
    with gzip.open(path, "rb") as stream:
        if struct.unpack("<II", stream.read(8)) != (0x4E5A5250, 2):
            raise ValueError(f"Unknown fixture format in {path}")
        size = shift = 0
        while True:
            byte = stream.read(1)[0]
            size |= (byte & 127) << shift
            if byte < 128:
                break
            shift += 7
        stream.read(size)
        rows, columns, count = struct.unpack("<iii", stream.read(12))
        for _ in range(count):
            length, = struct.unpack("<i", stream.read(4))
            stream.seek(length, 1)
        return f"{rows}x{columns}", (rows, length)


def read_reports(results):
    values = {}
    hosts = set()
    for path in results.glob("*-report-full-compressed.json"):
        report = json.loads(path.read_text(encoding="utf-8-sig"))
        host = report["HostEnvironmentInfo"]
        hosts.add(tuple(host[k] for k in (
            "ProcessorName", "Architecture", "OsVersion", "RuntimeVersion",
            "LogicalCoreCount", "BenchmarkDotNetVersion")))
        for case in report["Benchmarks"]:
            key = " ".join((case["Method"], case["Parameters"] or "")).strip()
            values[key] = [case["Statistics"]["Median"],
                           case["Memory"]["BytesAllocatedPerOperation"]]
    if len(hosts) != 1 or len(values) != 14:
        raise ValueError(
            "Expected nine replay, one pool and four streaming measurements on one host")
    return {"host": list(hosts.pop()), "values": values}


def stream_rows(key):
    # Streaming scenarios are named <shape>_<rows>x<columns>[_<block>], for
    # example "Stream_WriteAsync Scenario=Escaped_100000x2_1M".
    scenario = key.split("Scenario=", 1)[1]
    match = re.search(r"_(\d+)x(\d+)", scenario)
    if not match:
        raise ValueError(f"Streaming scenario has no row count in {key}")
    return int(match.group(1))


def compare(current, previous):
    if not previous:
        return "baseline"
    base = median(previous)
    if base == 0:
        return "increased from zero" if current else "unchanged"
    change = current / base - 1
    return ("**review** " if current > base * 1.05 else "") + f"{change:+.1%}"


def main(results, history):
    data = read_reports(results)
    prior = []
    for path in history.glob("*/replay-metrics.json"):
        run = json.loads(path.read_text())
        if run["host"] == data["host"]:
            prior.append(run["values"])
    fixtures = Path(__file__).resolve().parents[1] / "src/JustyBase.NetezzaDriver.TestSupport/Fixtures"
    sizes = dict(fixture_info(p) for p in fixtures.glob("*.nzreplay.gz"))
    print(f"## Replay performance ({len(prior)} matching previous runs)")
    print("| Case | Median (us) | Time change | Rows/s | MB/s | B/row | Allocation change |")
    print("|---|---:|---:|---:|---:|---:|---:|")
    for key, (ns, allocated) in sorted(data["values"].items()):
        past = [run[key] for run in prior if key in run]
        time_delta = compare(ns, [pair[0] for pair in past])
        allocation_delta = compare(allocated, [pair[1] for pair in past])
        rates = "- | - | -"
        if key.startswith(("Sync_GetValue ", "Async_GetValue ")):
            rows, size = sizes[key.rsplit("_", 1)[-1]]
            rates = f"{rows * 1e9 / ns:,.0f} | {size * 1000 / ns:.2f} | {allocated / rows:.2f}"
        elif key.startswith("Stream_WriteAsync "):
            rows = stream_rows(key)
            rates = f"{rows * 1e9 / ns:,.0f} | - | {allocated / rows:.2f}"
        print(f"| {key} | {ns / 1000:,.3f} | {time_delta} | {rates} | {allocation_delta} |")
    (results.parent / "replay-metrics.json").write_text(json.dumps(data, indent=2))


if __name__ == "__main__":
    main(Path(sys.argv[1]), Path(sys.argv[2]))
