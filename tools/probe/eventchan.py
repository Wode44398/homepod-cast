"""AirPlay 2 event channel: an outbound TCP connection to `eventPort`,
HAP-framed with the Events keys (read/write deliberately swapped)."""

from __future__ import annotations

import socket
import threading
import time

from hap import HapSession


class EventChannel(threading.Thread):
    def __init__(self, host, port, out_key, in_key, log=None,
                 send_content_length=False, extra_headers=(), bind_ip=None,
                 reply=True):
        super().__init__(daemon=True, name="event-channel")
        self.host = host
        self.port = port
        self.out_key = out_key
        self.in_key = in_key
        self.log = log
        self.send_content_length = send_content_length
        self.reply_enabled = reply
        self.extra_headers = list(extra_headers)
        self.bind_ip = bind_ip
        self.sock = None
        self.session = None
        self.running = False
        self.requests = []
        self.died_at = None
        self.death_reason = None
        self.connected_at = None

    def connect(self, attempts=5, delay=1.0):
        last = None
        for i in range(attempts):
            try:
                s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
                if self.bind_ip:
                    s.bind((self.bind_ip, 0))
                s.settimeout(5.0)
                s.connect((self.host, self.port))
                s.settimeout(None)
                s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                self.sock = s
                self.session = HapSession(s, self.out_key, self.in_key,
                                          log=self.log, label="event")
                self.connected_at = time.perf_counter()
                self.running = True
                self.start()
                if self.log:
                    self.log.ok(f"event channel connected on attempt {i + 1} "
                                f"(local {s.getsockname()})")
                return
            except Exception as exc:  # noqa: BLE001
                last = exc
                if self.log:
                    self.log.warn(f"event connect attempt {i + 1} failed: {exc!r}")
                time.sleep(delay)
        raise OSError(f"event channel connect failed after {attempts} attempts: {last!r}")

    def run(self):
        try:
            while self.running:
                line = self.session.read_line()
                if not line:
                    continue
                headers = {}
                while True:
                    h = self.session.read_line()
                    if not h:
                        break
                    if ":" in h:
                        k, v = h.split(":", 1)
                        headers[k.strip()] = v.strip()
                length = 0
                for k, v in headers.items():
                    if k.lower() == "content-length":
                        length = int(v)
                body = self.session.read_exactly(length) if length else b""
                self.requests.append((line, headers, body))
                if self.log:
                    self.log.log(f"  EVENT REQ: {line}  headers={headers} body={len(body)}B")
                    if body[:8] == b"bplist00":
                        try:
                            import plistlib
                            self.log.log(f"    body plist: {plistlib.loads(body)!r}")
                        except Exception:  # noqa: BLE001
                            self.log.log(f"    body hex: {body[:128].hex()}")
                self._reply(headers)
        except Exception as exc:  # noqa: BLE001
            self.died_at = time.perf_counter()
            self.death_reason = repr(exc)
            if self.running and self.log:
                self.log.warn(f"event channel reader ended: {exc!r}")

    def _reply(self, headers):
        if not self.reply_enabled:
            if self.log:
                self.log.warn('EVENT REPLY SUPPRESSED (test)')
            return
        reply = "RTSP/1.0 200 OK\r\n"
        for k, v in headers.items():
            if k.lower() == "cseq":
                reply += f"CSeq: {v}\r\n"
        for k, v in headers.items():
            if k.lower() == "server":
                reply += f"Server: {v}\r\n"
        reply += "Audio-Latency: 0\r\n"
        for name, value in self.extra_headers:
            reply += f"{name}: {value}\r\n"
        if self.send_content_length:
            reply += "Content-Length: 0\r\n"
        reply += "\r\n"
        self.session.write(reply.encode("ascii"))
        if self.log:
            self.log.log(f"  EVENT REPLY: {reply!r}")

    def close(self):
        self.running = False
        try:
            if self.sock:
                self.sock.close()
        except OSError:
            pass
