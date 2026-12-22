"""Capture logging for the AirPlay 2 probe.

Every stage writes both a human-readable line to `session.log` and, for
anything that touched the wire, a hexdump into `wire.log`.  Raw bodies larger
than 512 bytes are additionally dumped as `.bin` files so they can be diffed
byte-for-byte between runs.
"""

from __future__ import annotations

import datetime as _dt
import os
import sys
import threading

CAPTURE_ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "captures")


def hexdump(data: bytes, width: int = 16, limit: int | None = 4096) -> str:
    if data is None:
        return "<none>"
    out = []
    shown = data if limit is None or len(data) <= limit else data[:limit]
    for off in range(0, len(shown), width):
        chunk = shown[off : off + width]
        hexpart = " ".join(f"{b:02x}" for b in chunk)
        asciipart = "".join(chr(b) if 32 <= b < 127 else "." for b in chunk)
        out.append(f"{off:08x}  {hexpart:<{width * 3 - 1}}  |{asciipart}|")
    if limit is not None and len(data) > limit:
        out.append(f"... ({len(data) - limit} more bytes of {len(data)} total)")
    return "\n".join(out)


class Logbook:
    def __init__(self, name: str, root: str = CAPTURE_ROOT):
        stamp = _dt.datetime.now().strftime("%Y%m%d-%H%M%S")
        self.dir = os.path.join(root, f"{stamp}-{name}")
        os.makedirs(self.dir, exist_ok=True)
        self._lock = threading.Lock()
        self._session = open(os.path.join(self.dir, "session.log"), "w", encoding="utf-8")
        self._wire = open(os.path.join(self.dir, "wire.log"), "w", encoding="utf-8")
        self._t0 = _dt.datetime.now()
        self.errors: list[str] = []

    # ---------------------------------------------------------------- text

    def _stamp(self) -> str:
        return f"[{(_dt.datetime.now() - self._t0).total_seconds():8.3f}]"

    def log(self, msg: str, echo: bool = True) -> None:
        line = f"{self._stamp()} {msg}"
        with self._lock:
            self._session.write(line + "\n")
            self._session.flush()
        if echo:
            print(line, flush=True)

    def stage(self, title: str) -> None:
        bar = "=" * 78
        self.log("")
        self.log(bar)
        self.log(f"== {title}")
        self.log(bar)

    def ok(self, msg: str) -> None:
        self.log(f"  [OK]   {msg}")

    def warn(self, msg: str) -> None:
        self.log(f"  [WARN] {msg}")

    def fail(self, msg: str) -> None:
        self.errors.append(msg)
        self.log(f"  [FAIL] {msg}")

    # ---------------------------------------------------------------- wire

    def wire(self, direction: str, label: str, data: bytes, limit: int | None = 2048) -> None:
        """direction is '-->' (we sent) or '<--' (we received)."""
        header = f"{self._stamp()} {direction} {label} ({len(data)} bytes)"
        body = hexdump(data, limit=limit)
        with self._lock:
            self._wire.write(header + "\n" + body + "\n\n")
            self._wire.flush()
        self.log(f"  {direction} {label} ({len(data)} B)", echo=True)

    def blob(self, name: str, data: bytes) -> str:
        path = os.path.join(self.dir, name)
        with open(path, "wb") as fh:
            fh.write(data)
        return path

    def close(self) -> None:
        with self._lock:
            self._session.close()
            self._wire.close()


class NullLog(Logbook):  # pragma: no cover - used by unit-style self tests
    def __init__(self):
        self.dir = ""
        self._lock = threading.Lock()
        self._t0 = _dt.datetime.now()
        self.errors = []

    def log(self, msg, echo=True):
        if echo:
            print(msg, file=sys.stderr)

    def wire(self, *a, **k):
        pass

    def blob(self, name, data):
        return ""

    def close(self):
        pass
