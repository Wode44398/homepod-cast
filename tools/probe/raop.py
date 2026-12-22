"""RAOP wire objects: NTP timing, audio/sync/timing packets, UDP services."""

from __future__ import annotations

import math
import socket
import struct
import threading
import time

SAMPLE_RATE = 44100
FRAMES_PER_PACKET = 352
PCM_BYTES = FRAMES_PER_PACKET * 2 * 2  # 1408
PACKET_BYTES = 1444
NTP_EPOCH_OFFSET = 0x83AA7E80
RING_SIZE = 1000


# ------------------------------------------------------------------ timing


def micros_to_ntp(micros: int) -> int:
    sec = micros // 1_000_000 + NTP_EPOCH_OFFSET
    frac = (micros % 1_000_000) * (1 << 32) // 1_000_000
    return (sec << 32) | frac


def ntp_now() -> int:
    return micros_to_ntp(int(time.time() * 1_000_000))


def ntp2ts(ntp: int, rate: int = SAMPLE_RATE) -> int:
    return ((ntp >> 16) * rate) >> 16


def ts2ntp(ts: int, rate: int = SAMPLE_RATE) -> int:
    return ((ts << 16) // rate) << 16


class MonotonicNtp:
    """Anchors NTP once to the wall clock, then advances with perf_counter.

    Keeps the audio timeline immune to w32time slewing (audio-dsp report 3.4).
    """

    def __init__(self):
        self.qpc0 = time.perf_counter()
        self.ntp0 = ntp_now()

    def now(self) -> int:
        elapsed = time.perf_counter() - self.qpc0
        return self.ntp0 + int(elapsed * (1 << 32))


# ------------------------------------------------------------------ packets


def build_audio_packet(crypto, seq: int, rtptime: int, ssrc: int, counter: int,
                       pcm: bytes, first: bool) -> bytes:
    if len(pcm) != PCM_BYTES:
        raise ValueError(f"PCM block must be {PCM_BYTES} bytes, got {len(pcm)}")
    header = struct.pack(
        ">BBHII",
        0x80,
        0xE0 if first else 0x60,
        seq & 0xFFFF,
        rtptime & 0xFFFFFFFF,
        ssrc & 0xFFFFFFFF,
    )
    encrypted = crypto.encrypt(pcm, counter, header[4:12])  # ct(1408) || tag(16)
    return header + encrypted + counter.to_bytes(8, "little")


def build_sync_packet(first: bool, rtptime: int, ntp: int, latency: int) -> bytes:
    return struct.pack(
        ">BBHIIII",
        0x90 if first else 0x80,
        0xD4,
        0x0007,
        (rtptime - latency) & 0xFFFFFFFF,
        (ntp >> 32) & 0xFFFFFFFF,
        ntp & 0xFFFFFFFF,
        rtptime & 0xFFFFFFFF,
    )


def build_timing_reply(request: bytes, now_ntp: int) -> bytes:
    reply = bytearray(32)
    reply[0] = 0x80
    reply[1] = 0xD3
    reply[2] = 0x00
    reply[3] = 0x07
    reply[8:16] = request[24:32]              # reftime = client's sendtime
    reply[16:24] = now_ntp.to_bytes(8, "big")  # recvtime
    reply[24:32] = now_ntp.to_bytes(8, "big")  # sendtime
    return bytes(reply)


def parse_retransmit(data: bytes) -> dict:
    """Decodes both candidate layouts so the real one can be settled on-device."""
    out = {"raw": data.hex(), "len": len(data),
           "proto": data[0] if data else None,
           "type": data[1] & 0x7F if len(data) > 1 else None}
    if len(data) >= 6:
        out["spec_lost_seq"] = int.from_bytes(data[2:4], "big")   # spec 4 layout
        out["spec_lost_count"] = int.from_bytes(data[4:6], "big")
    if len(data) >= 8:
        out["own_seq"] = int.from_bytes(data[2:4], "big")          # pyatv layout
        out["pyatv_lost_seq"] = int.from_bytes(data[4:6], "big")
        out["pyatv_lost_count"] = int.from_bytes(data[6:8], "big")
    return out


def build_retransmit_reply(lost_seq: int, original: bytes) -> bytes:
    return struct.pack(">BBH", 0x80, 0xD6, lost_seq & 0xFFFF) + original


# ------------------------------------------------------------------ audio


def sine_pcm(seconds: float, freq: float = 440.0, dbfs: float = -12.0,
             rate: int = SAMPLE_RATE) -> bytes:
    """s16 big-endian stereo interleaved sine, ready for packetising."""
    amp = int(32767 * (10 ** (dbfs / 20.0)))
    n = int(seconds * rate)
    out = bytearray(n * 4)
    two_pi_f = 2.0 * math.pi * freq / rate
    for i in range(n):
        v = int(round(amp * math.sin(two_pi_f * i)))
        v = max(-32768, min(32767, v))
        b = v.to_bytes(2, "big", signed=True)
        out[4 * i : 4 * i + 2] = b
        out[4 * i + 2 : 4 * i + 4] = b
    return bytes(out)


def packetise(pcm: bytes):
    for off in range(0, len(pcm) - PCM_BYTES + 1, PCM_BYTES):
        yield pcm[off : off + PCM_BYTES]


# ---------------------------------------------------------------- services


class TimingServer(threading.Thread):
    """Replies to the receiver's NTP timing requests; never initiates."""

    def __init__(self, bind_ip: str, log=None, clock=None):
        super().__init__(daemon=True, name="timing-server")
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind((bind_ip, 0))
        self.port = self.sock.getsockname()[1]
        self.log = log
        self.clock = clock
        self.running = True
        self.requests = 0
        self.first_request_at = None
        self.samples = []

    def run(self):
        while self.running:
            try:
                data, addr = self.sock.recvfrom(2048)
            except OSError:
                return
            if not self.running:
                return
            self.requests += 1
            if self.first_request_at is None:
                self.first_request_at = time.perf_counter()
            now = self.clock.now() if self.clock else ntp_now()
            if len(data) >= 32:
                if self.log and self.requests <= 3:
                    self.log.log(
                        f"  timing req #{self.requests} from {addr}: "
                        f"proto=0x{data[0]:02x} type=0x{data[1]:02x} "
                        f"seq={int.from_bytes(data[2:4], 'big')} raw={data.hex()}"
                    )
                if len(self.samples) < 32:
                    self.samples.append(data.hex())
                try:
                    self.sock.sendto(build_timing_reply(data, now), addr)
                except OSError:
                    pass
            elif self.log:
                self.log.warn(f"short timing request {len(data)}B: {data.hex()}")

    def close(self):
        self.running = False
        try:
            self.sock.close()
        except OSError:
            pass


class ControlListener(threading.Thread):
    """Answers retransmit requests on our control socket and records them."""

    def __init__(self, sock, ring, log=None, layout="pyatv"):
        super().__init__(daemon=True, name="control-listener")
        self.sock = sock
        self.ring = ring
        self.log = log
        self.layout = layout
        self.running = True
        self.requests = []
        self.retransmitted = 0
        self.other_packets = []

    def run(self):
        while self.running:
            try:
                data, addr = self.sock.recvfrom(2048)
            except OSError:
                return
            if not self.running:
                return
            if len(data) >= 2 and (data[1] & 0x7F) == 0x55:
                info = parse_retransmit(data)
                self.requests.append(info)
                if self.log and len(self.requests) <= 20:
                    self.log.log(f"  RETRANSMIT REQ from {addr}: {info}")
                if self.layout == "pyatv" and "pyatv_lost_seq" in info:
                    lost, count = info["pyatv_lost_seq"], info["pyatv_lost_count"]
                elif "spec_lost_seq" in info:
                    lost, count = info["spec_lost_seq"], info["spec_lost_count"]
                else:
                    continue
                for i in range(min(count, 128)):
                    s = (lost + i) & 0xFFFF
                    pkt = self.ring.get(s)
                    if pkt is None:
                        continue
                    try:
                        self.sock.sendto(build_retransmit_reply(s, pkt), addr)
                        self.retransmitted += 1
                    except OSError:
                        pass
            else:
                self.other_packets.append((addr, data.hex()))
                if self.log and len(self.other_packets) <= 10:
                    self.log.log(
                        f"  control RX (not 0xD5) from {addr}: {len(data)}B {data.hex()[:96]}"
                    )

    def close(self):
        self.running = False


class PacketRing:
    def __init__(self, size=RING_SIZE):
        self.size = size
        self.slots = [None] * size

    def put(self, seq: int, packet: bytes):
        self.slots[seq % self.size] = (seq, packet)

    def get(self, seq: int):
        entry = self.slots[seq % self.size]
        if entry and entry[0] == seq:
            return entry[1]
        return None


class SyncSender(threading.Thread):
    """One 20-byte sync packet per second to the receiver's control port."""

    def __init__(self, sock, addr, provider, latency, log=None,
                 interval=1.0, ntp_mode="ts2ntp", clock=None):
        super().__init__(daemon=True, name="sync-sender")
        self.sock = sock
        self.addr = addr
        self.provider = provider  # -> (rtptime, head_ts)
        self.latency = latency
        self.log = log
        self.interval = interval
        self.ntp_mode = ntp_mode  # "ts2ntp" (pyatv) or "wallclock" (kotlin)
        self.clock = clock
        self.running = True
        self.sent = 0
        self.first_packet_hex = None

    def send_one(self, first: bool):
        rtptime, head_ts = self.provider()
        if self.ntp_mode == "ts2ntp":
            ntp = ts2ntp(head_ts, SAMPLE_RATE)
        else:
            ntp = self.clock.now() if self.clock else ntp_now()
        pkt = build_sync_packet(first, rtptime, ntp, self.latency)
        if self.first_packet_hex is None:
            self.first_packet_hex = pkt.hex()
            if self.log:
                self.log.log(f"  first sync packet: {pkt.hex()}")
        try:
            self.sock.sendto(pkt, self.addr)
            self.sent += 1
        except OSError as exc:
            if self.running and self.log:
                self.log.warn(f"sync send failed: {exc}")

    def run(self):
        first = True
        while self.running:
            self.send_one(first)
            first = False
            for _ in range(int(self.interval * 20)):
                if not self.running:
                    return
                time.sleep(0.05)

    def close(self):
        self.running = False
