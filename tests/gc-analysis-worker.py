"""Run against the actual published GC worker, using synthetic logs only."""
import json
import struct
import subprocess
import sys
import tempfile
import time
import zipfile
from contextlib import contextmanager
from pathlib import Path

exe = Path(sys.argv[1]).resolve()
assert json.loads(subprocess.check_output([exe, "--describe"], timeout=10))["protocol"] == 1


@contextmanager
def worker():
    p = subprocess.Popen([exe, "--stdio-v1"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)

    def send(command, expect_error=False, **kwargs):
        data = json.dumps(dict(Command=command, **kwargs)).encode()
        p.stdin.write(struct.pack("<I", len(data)) + data)
        p.stdin.flush()
        size, = struct.unpack("<I", p.stdout.read(4))
        assert 0 < size <= 64 * 1024 * 1024
        result = json.loads(p.stdout.read(size))
        assert bool(result["Error"]) == expect_error, result["Error"]
        return result

    try:
        yield send
    finally:
        p.stdin.close()
        try:
            assert p.wait(timeout=8) == 0
        finally:
            if p.poll() is None:
                p.kill()
            p.stdout.close()


def event(i):
    return f"[2026.12.21-12.00.{i:02d}:000][{i:3d}]LogGarbage: {10+i}.00 ms for GC::CollectGarbageInternal\r\n"


with tempfile.TemporaryDirectory() as d:
    path = Path(d) / "测试日志"
    path.mkdir()
    log = path / "DeltaForce.log"
    log.write_bytes("".join(event(i) for i in range(15)).encode())
    other = path / "DeltaForce-backup.log"
    other.write_bytes(log.read_bytes())
    archive = Path(d) / "样本.zip"
    with zipfile.ZipFile(archive, "w") as z:
        z.write(log, log.name)
        z.write(other, other.name)

    with worker() as request:
        request("unknown", True)
        request("load", True, Path=str(path / "missing.log"))
        start = request("load", Path=str(log))
        assert start["Summary"] and len(start["Scenarios"]) > 1
        assert "15 次 GC" in start["Sessions"][0], start["Sessions"]
        request("view", True, Index=50)
        request("view", Tab=1)
        chart = request("view", Tab=2, Page=1)
        assert chart["Total"] == 15 and len(chart["Rows"]) == 5
        assert chart["Points"][0]["Value"] == 10
        for series in range(5):
            request("view", Tab=2, Series=series, Combat=True, Periodic=True)
        assert "自定义描述" in request("view", Tab=3, Extra="自定义描述")["Text"]
        assert len(request("csv")["Text"].splitlines()) == 16
        assert request("markdown")["Text"]
    for source in [path, archive]:
        with worker() as request:
            assert len(request("load", Path=str(source))["Sessions"]) == 2
            assert request("view", Tab=4, Index=1)["Total"] == 2
            assert request("markdown", Tab=4)["Text"]
    with worker() as request:
        request("live", Path=str(log))
        for count in [15, 16]:
            for attempt in range(30):
                time.sleep(0.15)
                update = request("poll", Tab=2)
                if update["Total"] == count:
                    break
            else:
                raise AssertionError((count, update["Total"], update["Status"]))
            with log.open("ab") as f:
                f.write(event(count).encode())
        request("stop")
        assert request("view", Tab=2)["Total"] == 16
        assert not request("poll")["Sessions"]
print("PASS: native GC worker, fixtures, tabs, filters, exports, live append, stop and EOF")
