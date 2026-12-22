"""RTSP / HTTP client for RAOP, over either a plain socket or a HAP session."""

from __future__ import annotations

import plistlib
import secrets

BPLIST_CT = "application/x-apple-binary-plist"


class RtspError(Exception):
    def __init__(self, status: int, message: str, body: bytes = b"", headers=None):
        super().__init__(f"{status} {message}")
        self.status = status
        self.status_message = message
        self.body = body
        self.headers = headers or {}


class Response:
    def __init__(self, status, message, headers, body):
        self.status = status
        self.status_message = message
        self.headers = {k.lower(): v for k, v in headers.items()}
        self.headers_raw = headers
        self.body = body

    def plist(self):
        if not self.body:
            return {}
        try:
            return plistlib.loads(self.body)
        except Exception as exc:  # noqa: BLE001
            raise ValueError(f"body is not a plist ({exc}): {self.body[:64].hex()}") from exc

    def __repr__(self):
        return f"<Response {self.status} {self.status_message} {len(self.body)}B>"


class RtspClient:
    """One CSeq counter, one identity; the transport can be swapped mid-session.

    ``header_order`` picks between the two candidate header orderings:
      * "pyatv"  - request line, User-Agent, Content-Type, Content-Length, rest
      * "kotlin" - request line, CSeq, DACP-ID, Active-Remote, Client-Instance,
                   User-Agent, extra headers, Content-Type, Content-Length
    """

    def __init__(self, local_ip, transport=None, log=None, header_order="pyatv",
                 user_agent="AirPlay/550.10", bplist_wide=False):
        self.local_ip = local_ip
        self.transport = transport
        self.log = log
        self.header_order = header_order
        self.bplist_wide = bplist_wide
        self.user_agent = user_agent
        self.session_id = secrets.randbits(32)
        self.dacp_id = f"{secrets.randbits(64):016X}"
        self.active_remote = secrets.randbits(32)
        self.cseq = 0
        self.last_request_bytes = b""

    @property
    def uri_base(self) -> str:
        return f"rtsp://{self.local_ip}/{self.session_id}"

    def exchange(self, method, uri=None, headers=None, body=None, protocol="RTSP/1.0",
                 allow_error=False) -> Response:
        if self.transport is None:
            raise RuntimeError("no transport installed")
        uri = uri or self.uri_base
        seq = self.cseq
        self.cseq += 1

        content_type = None
        if body is None:
            body_bytes = b""
        elif isinstance(body, dict):
            if self.bplist_wide:
                import bpwide
                body_bytes = bpwide.dumps_wide_ints(body)
            else:
                body_bytes = plistlib.dumps(body, fmt=plistlib.FMT_BINARY,
                                            sort_keys=True)
            content_type = BPLIST_CT
        elif isinstance(body, str):
            body_bytes = body.encode("utf-8")
            content_type = "text/parameters"
        elif isinstance(body, (bytes, bytearray)):
            body_bytes = bytes(body)
            content_type = "application/octet-stream"
        else:
            raise TypeError(f"unsupported body type {type(body)}")

        identity = [
            ("CSeq", str(seq)),
            ("DACP-ID", self.dacp_id),
            ("Active-Remote", str(self.active_remote)),
            ("Client-Instance", self.dacp_id),
        ]
        extra = list((headers or {}).items())
        content_hdrs = []
        if body_bytes:
            content_hdrs = [("Content-Type", content_type),
                            ("Content-Length", str(len(body_bytes)))]

        if self.header_order == "pyatv":
            ordered = [("User-Agent", self.user_agent)] + content_hdrs + identity + extra
        else:
            ordered = identity + [("User-Agent", self.user_agent)] + extra + content_hdrs

        head = f"{method} {uri} {protocol}\r\n"
        for name, value in ordered:
            head += f"{name}: {value}\r\n"
        head += "\r\n"
        raw = head.encode("ascii") + body_bytes
        self.last_request_bytes = raw

        if self.log:
            self.log.log(f"  >>> {method} {uri} {protocol}  (CSeq {seq})")
            for name, value in ordered:
                self.log.log(f"        {name}: {value}")
            if body_bytes:
                self.log.log(f"        <body {len(body_bytes)}B>")
        self.transport.write(raw)

        resp = self.read_response()
        rcseq = resp.headers.get("cseq")
        if rcseq is not None and rcseq.strip() != str(seq):
            raise RtspError(resp.status, f"CSeq mismatch sent={seq} got={rcseq}",
                            resp.body, resp.headers_raw)
        if self.log:
            self.log.log(f"  <<< {resp.status} {resp.status_message}")
            for name, value in resp.headers_raw.items():
                self.log.log(f"        {name}: {value}")
        if not allow_error and not (200 <= resp.status < 300):
            raise RtspError(resp.status, resp.status_message, resp.body, resp.headers_raw)
        return resp

    def read_response(self) -> Response:
        line = self.transport.read_line()
        if not line:
            raise EOFError("empty status line")
        parts = line.split(" ", 2)
        try:
            status = int(parts[1])
        except (IndexError, ValueError) as exc:
            raise ValueError(f"malformed status line: {line!r}") from exc
        message = parts[2] if len(parts) > 2 else ""
        headers = {}
        while True:
            hline = self.transport.read_line()
            if not hline:
                break
            if ":" in hline:
                name, value = hline.split(":", 1)
                headers[name.strip()] = value.strip()
        length = 0
        for name, value in headers.items():
            if name.lower() == "content-length":
                length = int(value)
        body = self.transport.read_exactly(length) if length else b""
        return Response(status, message, headers, body)


def http_post(session, path, body: bytes, log=None, extra_headers=None) -> Response:
    """Plain HTTP/1.1 POST used by the pair-setup stage (pre-encryption)."""
    hdrs = [
        ("User-Agent", "AirPlay/320.20"),
        ("Connection", "keep-alive"),
        ("X-Apple-HKP", "4"),
        ("Content-Type", "application/octet-stream"),
        ("Content-Length", str(len(body))),
    ]
    if extra_headers:
        hdrs += list(extra_headers)
    head = f"POST {path} HTTP/1.1\r\n"
    for name, value in hdrs:
        head += f"{name}: {value}\r\n"
    head += "\r\n"
    if log:
        log.log(f"  >>> POST {path} HTTP/1.1 (body {len(body)}B)")
    session.write(head.encode("ascii") + body)

    line = session.read_line()
    parts = line.split(" ", 2)
    status = int(parts[1])
    message = parts[2] if len(parts) > 2 else ""
    headers = {}
    while True:
        hline = session.read_line()
        if not hline:
            break
        if ":" in hline:
            name, value = hline.split(":", 1)
            headers[name.strip()] = value.strip()
    length = 0
    for name, value in headers.items():
        if name.lower() == "content-length":
            length = int(value)
    payload = session.read_exactly(length) if length else b""
    if log:
        log.log(f"  <<< {status} {message}  headers={headers}  body={len(payload)}B")
    return Response(status, message, headers, payload)
