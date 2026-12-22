#!/usr/bin/env python
"""AirPlay 2 sender probe - drives the whole protocol chain against a real device.

    python probe.py --until info
    python probe.py --until pair --ikm raw
    python probe.py --until stream --seconds 10 --volume -30

Every run writes tools/probe/captures/<stamp>-<name>/{session.log,wire.log}.
The session always ends with TEARDOWN and closed sockets, even on failure.
"""

from __future__ import annotations

import argparse
import json
import os
import plistlib
import secrets
import socket
import sys
import threading
import time
import uuid

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import hap  # noqa: E402
import raop  # noqa: E402
import rtsp as rtspmod  # noqa: E402
import srp as srpmod  # noqa: E402
import tlv8  # noqa: E402
from eventchan import EventChannel  # noqa: E402
from logbook import Logbook, hexdump  # noqa: E402

STAGES = ["info", "pair", "keys", "setup1", "event", "setup2", "record",
          "stream", "volume", "teardown"]


class Probe:
    def __init__(self, cfg, log):
        self.cfg = cfg
        self.log = log
        self.sock = None
        self.plain = None
        self.hapsess = None
        self.rtsp = None
        self.event = None
        self.timing = None
        self.data_sock = None
        self.control_sock = None
        self.control_listener = None
        self.sync = None
        self.feedback_thread = None
        self.feedback_running = False
        self.rtsp_lock = threading.RLock()
        self.result = {
            "config": {k: (v if isinstance(v, (int, float, str, bool, type(None))) else str(v))
                       for k, v in vars(cfg).items()},
            "reached": "none",
            "facts": {},
            "errors": [],
        }
        self.head_ts = 0
        self.start_ts = 0
        self.packets_sent = 0
        self.initial_seq = secrets.randbits(16)
        self.ring = raop.PacketRing()

    # ------------------------------------------------------------- helpers

    def note(self, key, value):
        self.result["facts"][key] = value

    def reached(self, stage):
        self.result["reached"] = stage
        self.log.ok(f"stage complete: {stage}")

    # ------------------------------------------------------------- stage 0

    def connect_tcp(self):
        self.log.stage(f"TCP connect {self.cfg.host}:{self.cfg.port}")
        s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        s.bind((self.cfg.local_ip, 0))
        s.settimeout(self.cfg.timeout)
        t0 = time.perf_counter()
        s.connect((self.cfg.host, self.cfg.port))
        s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.sock = s
        self.plain = hap.PlainSession(s, log=self.log, label="rtsp-plain")
        self.log.ok(f"connected in {(time.perf_counter() - t0) * 1000:.1f} ms "
                    f"local={s.getsockname()}")
        self.rtsp = rtspmod.RtspClient(self.cfg.local_ip, self.plain, self.log,
                                       header_order=self.cfg.header_order,
                                       bplist_wide=self.cfg.bplist_wide)
        self.note("rtsp_session_id", self.rtsp.session_id)

    # ------------------------------------------------------------ stage a

    def stage_info(self, encrypted=False):
        label = "encrypted" if encrypted else "plaintext"
        self.log.stage(f"GET /info ({label})")
        try:
            resp = self.rtsp.exchange("GET", uri="/info", allow_error=True)
        except Exception as exc:  # noqa: BLE001
            self.log.fail(f"GET /info raised {exc!r}")
            self.result["errors"].append(f"GET /info ({label}): {exc!r}")
            return None
        self.note(f"info_status_{label}", f"{resp.status} {resp.status_message}")
        self.note(f"info_headers_{label}", resp.headers_raw)
        if resp.body:
            self.log.blob(f"info-{label}.bin", resp.body)
            try:
                info = plistlib.loads(resp.body)
            except Exception as exc:  # noqa: BLE001
                self.log.fail(f"/info body is not a plist: {exc!r}")
                self.log.log(hexdump(resp.body, limit=512))
                return None
            self.log.ok(f"/info parsed, {len(info)} keys")
            flat = {}
            for k in sorted(info):
                v = info[k]
                if isinstance(v, bytes):
                    shown = f"<{len(v)}B {v[:16].hex()}>"
                elif isinstance(v, (list, dict)):
                    shown = json.dumps(v, default=str)[:400]
                else:
                    shown = v
                flat[k] = shown if not isinstance(shown, (int, float, bool)) else shown
                self.log.log(f"      {k} = {shown}")
            self.note(f"info_{label}", flat)
            self.log.blob(f"info-{label}.json", json.dumps(flat, default=str,
                                                           indent=2).encode())
            return info
        self.log.warn("/info returned an empty body")
        return None

    # ------------------------------------------------------------ stage b

    def stage_pair(self):
        self.log.stage(f"transient pair-setup (hash_pad={self.cfg.hash_pad}, "
                       f"wire_pad={self.cfg.wire_pad}, pin_start={self.cfg.pin_start})")
        if self.cfg.pin_start:
            r = rtspmod.http_post(self.plain, "/pair-pin-start", b"", log=self.log)
            self.note("pair_pin_start_status", f"{r.status} {r.status_message}")
            if r.status != 200:
                self.log.warn(f"/pair-pin-start -> {r.status}; continuing anyway")

        fixed = bytes.fromhex(self.cfg.fixed_a) if self.cfg.fixed_a else None
        self.srp = srpmod.Srp6a(srpmod.PIN, a_bytes=fixed,
                                hash_pad=self.cfg.hash_pad,
                                wire_pad=self.cfg.wire_pad)
        m1 = tlv8.encode([
            (tlv8.METHOD, b"\x00"),
            (tlv8.SEQ_NO, b"\x01"),
            (tlv8.FLAGS, b"\x10"),
        ])
        self.log.log(f"  M1 TLV: {m1.hex()}")
        r = rtspmod.http_post(self.plain, "/pair-setup", m1, log=self.log)
        self.note("pair_m2_status", f"{r.status} {r.status_message}")
        self.note("pair_m2_headers", r.headers_raw)
        if r.status != 200:
            self.log.fail(f"M1 -> {r.status} {r.status_message}; body {r.body.hex()}")
            raise RuntimeError(f"pair-setup M1 rejected: {r.status}")
        m2 = tlv8.decode(r.body)
        self.log.ok(f"M2: {tlv8.describe(m2)}")
        err = tlv8.error_of(m2)
        if err:
            raise RuntimeError(f"M2 carries TLV Error 0x{err[0]:02x}: {err[1]}")
        salt = m2.get(tlv8.SALT)
        server_pub = m2.get(tlv8.PUBLIC_KEY)
        if not salt or not server_pub:
            raise RuntimeError(f"M2 missing Salt/PublicKey: {tlv8.describe(m2)}")
        self.note("m2_salt_len", len(salt))
        self.note("m2_publickey_len", len(server_pub))
        self.note("m2_salt_hex", salt.hex())
        self.note("m2_publickey_first16", server_pub[:16].hex())
        self.log.log(f"  salt({len(salt)}B)={salt.hex()}  B({len(server_pub)}B) "
                     f"first16={server_pub[:16].hex()}")

        proof = self.srp.process_challenge(salt, server_pub)
        wire_a = self.srp.client_public_wire()
        self.log.log(f"  A on wire: {len(wire_a)} bytes, first16={wire_a[:16].hex()}")
        self.log.log(f"  K = {self.srp.K.hex()}")
        self.log.log(f"  M1 proof = {proof.hex()}")
        self.note("wire_a_len", len(wire_a))

        m3 = tlv8.encode([
            (tlv8.SEQ_NO, b"\x03"),
            (tlv8.PUBLIC_KEY, wire_a),
            (tlv8.PROOF, proof),
        ])
        r = rtspmod.http_post(self.plain, "/pair-setup", m3, log=self.log)
        self.note("pair_m4_status", f"{r.status} {r.status_message}")
        if r.status != 200:
            body_tlv = {}
            try:
                body_tlv = tlv8.decode(r.body)
            except Exception:  # noqa: BLE001
                pass
            desc = tlv8.describe(body_tlv) if body_tlv else r.body.hex()
            self.log.fail(f"M3 -> {r.status} {r.status_message}: {desc}")
            err = tlv8.error_of(body_tlv)
            if err:
                self.note("m4_tlv_error", f"0x{err[0]:02x} {err[1]}")
            raise RuntimeError(f"pair-setup M3 rejected: {r.status} ({desc})")
        m4 = tlv8.decode(r.body) if r.body else {}
        self.log.ok(f"M4: {tlv8.describe(m4) if m4 else '<empty body>'}")
        self.note("m4_tlv", {tlv8.TYPE_NAMES.get(k, hex(k)): v.hex() for k, v in m4.items()})
        err = tlv8.error_of(m4)
        if err:
            raise RuntimeError(f"M4 carries TLV Error 0x{err[0]:02x}: {err[1]}")
        server_proof = m4.get(tlv8.PROOF)
        if server_proof:
            ok = self.srp.verify_server_proof(server_proof)
            self.note("m4_server_proof_present", True)
            self.note("m4_server_proof_verifies", bool(ok))
            (self.log.ok if ok else self.log.fail)(
                f"server proof M2 {'VERIFIES' if ok else 'MISMATCH'} "
                f"(got {server_proof.hex()[:32]}..., expected "
                f"{self.srp.expected_M2.hex()[:32]}...)")
        else:
            self.note("m4_server_proof_present", False)
            self.log.warn("M4 carries no Proof TLV (pyatv does not send/parse one either)")
        self.reached("pair")

    # ------------------------------------------------------------ stage c

    def stage_keys(self):
        self.log.stage(f"HKDF key derivation (IKM = {self.cfg.ikm})")
        ikm = self.srp.ikm(self.cfg.ikm)
        self.ikm = ikm
        self.log.log(f"  IKM {len(ikm)} bytes: {ikm[:32].hex()}...")
        self.keys = hap.derive_keys(ikm)
        for name, key in self.keys.items():
            self.log.log(f"    {name:14s} = {key.hex()}")
        self.note("ikm_len", len(ikm))
        self.note("control_write_key", self.keys["control_write"].hex())
        self.hapsess = hap.HapSession(self.sock, self.keys["control_write"],
                                      self.keys["control_read"], log=self.log,
                                      label="rtsp")
        self.rtsp.transport = self.hapsess
        self.reached("keys")

    # ------------------------------------------------------------ stage d

    def stage_setup1(self):
        self.log.stage("SETUP #1 (session)")
        self.timing = raop.TimingServer(self.cfg.local_ip, log=self.log)
        self.timing.start()
        self.log.ok(f"timing UDP server on {self.cfg.local_ip}:{self.timing.port}")
        body = {
            "deviceID": self.cfg.device_id,
            "sessionUUID": str(uuid.uuid4()).upper(),
            "timingPort": self.timing.port,
            "timingProtocol": "NTP",
            "isMultiSelectAirPlay": True,
            "groupContainsGroupLeader": False,
            "macAddress": self.cfg.device_id,
            "model": "iPhone14,3",
            "name": self.cfg.name,
            "osBuildVersion": "20F66",
            "osName": "iPhone OS",
            "osVersion": "16.5",
            "senderSupportsRelay": False,
            "sourceVersion": "690.7.1",
            "statsCollectionEnabled": False,
        }
        raw = plistlib.dumps(body, fmt=plistlib.FMT_BINARY, sort_keys=True)
        self.log.blob("setup1-request.bplist", raw)
        self.log.log(f"  SETUP#1 bplist {len(raw)}B")
        resp = self.rtsp.exchange("SETUP", body=body)
        self.log.blob("setup1-response.bin", resp.body)
        parsed = resp.plist()
        self.log.ok(f"SETUP#1 response keys: {sorted(parsed)}")
        self.log.log(f"    {json.dumps(parsed, default=str)[:1200]}")
        self.note("setup1_response", json.dumps(parsed, default=str)[:2000])
        self.event_port = int(parsed["eventPort"])
        self.note("event_port", self.event_port)
        self.log.ok(f"eventPort = {self.event_port}")
        self.reached("setup1")

    # ------------------------------------------------------------ stage e

    def stage_event(self):
        self.log.stage(f"event channel -> {self.cfg.host}:{self.event_port}")
        self.event = EventChannel(
            self.cfg.host, self.event_port,
            out_key=self.keys["events_read"],   # deliberately swapped
            in_key=self.keys["events_write"],
            log=self.log,
            send_content_length=self.cfg.event_content_length,
            reply=self.cfg.event_reply,
            bind_ip=self.cfg.local_ip,
        )
        self.event.connect()
        self.reached("event")

    # ------------------------------------------------------------ stage f

    def stage_setup2(self):
        self.log.stage(f"SETUP #2 (streams), shk source = {self.cfg.shk}")
        if self.cfg.shk == "random":
            shk = secrets.token_bytes(32)
        elif self.cfg.shk == "events-write":
            shk = self.keys["events_write"][:32]
        elif self.cfg.shk == "events-read":
            shk = self.keys["events_read"][:32]
        elif self.cfg.shk == "session32":
            shk = self.srp.K[:32]
        elif self.cfg.shk == "events-write64":
            shk = hap.hkdf(self.ikm, hap.EVENTS_SALT, hap.EVENTS_WRITE_INFO, 64)
        else:
            raise ValueError(self.cfg.shk)
        self.shk = shk
        self.shk_declared = shk
        if self.cfg.shk_mismatch:
            self.shk = secrets.token_bytes(32)
            self.log.warn("SHK MISMATCH TEST: declaring one key in SETUP, "
                          "encrypting audio with a different one")
            self.note("shk_encrypt_hex", self.shk.hex())
        self.log.log(f"  shk declared = {shk.hex()} ({len(shk)}B)")
        self.note("shk_source", self.cfg.shk)
        self.note("shk_hex", shk.hex())

        self.data_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.data_sock.bind((self.cfg.local_ip, 0))
        self.control_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.control_sock.bind((self.cfg.local_ip, 0))
        local_control = self.control_sock.getsockname()[1]
        self.log.ok(f"local data UDP {self.data_sock.getsockname()}, "
                    f"control UDP {self.control_sock.getsockname()}")

        stream = {
            "audioFormat": 0x800,
            "audioMode": "default",
            "controlPort": local_control,
            "ct": 1,
            "isMedia": True,
            "latencyMax": self.cfg.latency_max,
            "latencyMin": self.cfg.latency_min,
            "shk": self.shk_declared,
            "spf": raop.FRAMES_PER_PACKET,
            "sr": raop.SAMPLE_RATE,
            "type": 0x60,
            "supportsDynamicStreamID": False,
            "streamConnectionID": self.rtsp.session_id,
        }
        body = {"streams": [stream]}
        raw = plistlib.dumps(body, fmt=plistlib.FMT_BINARY, sort_keys=True)
        self.log.blob("setup2-request.bplist", raw)
        self.log.log(f"  SETUP#2 bplist {len(raw)}B:\n{hexdump(raw, limit=512)}")
        resp = self.rtsp.exchange("SETUP", body=body)
        self.log.blob("setup2-response.bin", resp.body)
        parsed = resp.plist()
        self.log.ok(f"SETUP#2 response: {json.dumps(parsed, default=str)[:1200]}")
        self.note("setup2_response", json.dumps(parsed, default=str)[:2000])
        info = parsed["streams"][0]
        self.data_port = int(info["dataPort"])
        self.recv_control_port = int(info["controlPort"])
        self.note("receiver_data_port", self.data_port)
        self.note("receiver_control_port", self.recv_control_port)
        self.note("setup2_stream_keys", sorted(info))
        self.log.ok(f"dataPort={self.data_port} controlPort={self.recv_control_port}")
        self.reached("setup2")

    # ------------------------------------------------------------ stage g

    def start_background(self):
        self.log.stage("timeline anchor + sync/feedback loops")
        self.clock = raop.MonotonicNtp()
        self.start_ts = raop.ntp2ts(self.clock.now(), raop.SAMPLE_RATE)
        if self.cfg.start_ts_skew:
            self.start_ts -= int(self.cfg.start_ts_skew * raop.SAMPLE_RATE)
            self.log.warn(f"start_ts skewed by {self.cfg.start_ts_skew}s "
                          f"(simulating a stale timeline)")
        self.head_ts = self.start_ts
        self.log.log(f"  start_ts = {self.start_ts}  (latency = {self.cfg.latency})")
        self.note("latency_frames", self.cfg.latency)

        self.crypto = hap.Crypto(self.shk)
        self.control_listener = raop.ControlListener(
            self.control_sock, self.ring, log=self.log,
            layout=self.cfg.retransmit_layout)
        self.control_listener.start()

        self.sync = raop.SyncSender(
            self.control_sock, (self.cfg.host, self.recv_control_port),
            provider=lambda: (self.current_rtptime(), self.head_ts),
            latency=self.cfg.latency, log=self.log,
            ntp_mode=self.cfg.sync_ntp, clock=self.clock)
        if self.cfg.sync:
            self.sync.start()
        else:
            self.log.warn("SYNC DISABLED for this run")

        self.feedback_running = True
        self.feedback_thread = threading.Thread(target=self._feedback_loop,
                                                daemon=True, name="feedback")
        self.feedback_thread.start()

    def current_rtptime(self):
        return self.head_ts - (self.start_ts - self.cfg.latency)

    def _feedback_loop(self):
        n = 0
        while self.feedback_running:
            for _ in range(40):
                if not self.feedback_running:
                    return
                time.sleep(0.05)
            if not self.feedback_running:
                return
            try:
                with self.rtsp_lock:
                    r = self.rtsp.exchange("POST", uri="/feedback", allow_error=True)
                n += 1
                self.note("feedback_count", n)
                self.note("feedback_last_status", f"{r.status} {r.status_message}")
                if r.body:
                    self.note("feedback_body_len", len(r.body))
            except Exception as exc:  # noqa: BLE001
                self.log.warn(f"feedback #{n + 1} failed: {exc!r}")
                self.note("feedback_error", repr(exc))
                return

    # ------------------------------------------------------------ stage h

    def stage_record(self):
        self.log.stage("RECORD + FLUSH")
        with self.rtsp_lock:
            resp = self.rtsp.exchange("RECORD")
        self.note("record_headers", resp.headers_raw)
        self.log.ok(f"RECORD -> {resp.status}; headers {resp.headers_raw}")
        if "audio-latency" in resp.headers:
            self.log.ok(f"*** RECORD reports Audio-Latency: "
                        f"{resp.headers['audio-latency']}")
            self.note("record_audio_latency", resp.headers["audio-latency"])
        first_rtptime = self.cfg.latency
        with self.rtsp_lock:
            resp = self.rtsp.exchange("FLUSH", headers={
                "Range": "npt=0-",
                "Session": "0",
                "RTP-Info": f"seq={self.initial_seq};rtptime={first_rtptime}",
            })
        self.note("flush_headers", resp.headers_raw)
        self.log.ok(f"FLUSH -> {resp.status}; headers {resp.headers_raw}")
        self.reached("record")

    def stage_volume(self, db):
        self.log.stage(f"SET_PARAMETER volume: {db}")
        body = f"volume: {db:.6f}".rstrip("0")
        body = f"volume: {db}"
        with self.rtsp_lock:
            resp = self.rtsp.exchange("SET_PARAMETER", body=body, allow_error=True)
        self.log.ok(f"SET_PARAMETER volume -> {resp.status} {resp.status_message}")
        self.note(f"setparameter_volume_{db}", f"{resp.status} {resp.status_message}")

    def stage_stream(self, seconds):
        self.log.stage(f"streaming {seconds}s of {self.cfg.tone} Hz "
                       f"@ {self.cfg.dbfs} dBFS")
        pcm = raop.sine_pcm(seconds, self.cfg.tone, self.cfg.dbfs)
        blocks = list(raop.packetise(pcm))
        self.log.log(f"  {len(blocks)} packets of {raop.PCM_BYTES}B "
                     f"({len(blocks) * raop.FRAMES_PER_PACKET / raop.SAMPLE_RATE:.3f}s)")
        addr = (self.cfg.host, self.data_port)
        seq = self.initial_seq
        t0 = time.perf_counter()
        late_events = 0
        max_late = 0.0
        first_packet_logged = False
        dropped: list[int] = []
        for i, block in enumerate(blocks):
            due = t0 + i * raop.FRAMES_PER_PACKET / raop.SAMPLE_RATE
            delay = due - time.perf_counter()
            if delay > 0:
                time.sleep(delay)
            else:
                late_events += 1
                max_late = max(max_late, -delay)
            pkt = raop.build_audio_packet(
                self.crypto, seq, self.current_rtptime(), self.rtsp.session_id,
                self.packets_sent, block, first=(self.packets_sent == 0))
            if not first_packet_logged:
                self.log.log(f"  first audio packet ({len(pkt)}B):\n"
                             f"{hexdump(pkt[:32])}\n  ...tail: {pkt[-24:].hex()}")
                self.note("first_audio_packet_head", pkt[:16].hex())
                self.note("first_audio_packet_tail", pkt[-24:].hex())
                first_packet_logged = True
            self.ring.put(seq, pkt)
            drop = (self.cfg.drop_every and i > 0 and i % self.cfg.drop_every == 0)
            if drop:
                dropped.append(seq)
                if len(dropped) <= 12:
                    self.log.log(f"  DELIBERATELY DROPPING packet i={i} seq={seq} "
                                 f"rtptime={self.current_rtptime()}")
            else:
                try:
                    self.data_sock.sendto(pkt, addr)
                except OSError as exc:
                    self.log.fail(f"audio send failed at packet {i}: {exc!r}")
                    self.note("audio_send_error", repr(exc))
                    break
            seq = (seq + 1) & 0xFFFF
            self.packets_sent += 1
            self.head_ts += raop.FRAMES_PER_PACKET
            if self.cfg.info_mid and self.packets_sent == int(len(blocks) * 0.6):
                try:
                    with self.rtsp_lock:
                        r = self.rtsp.exchange("GET", uri="/info", allow_error=True)
                    mid = plistlib.loads(r.body) if r.body else {}
                    mid.pop("senderAddress", None)
                    self.note("info_mid_stream", {k: str(v) for k, v in sorted(mid.items())})
                    self.log.ok(f"mid-stream /info statusFlags="
                                f"{mid.get('statusFlags')} initialVolume="
                                f"{mid.get('initialVolume')}")
                    self.log.blob("info-midstream.json",
                                  json.dumps({k: str(v) for k, v in sorted(mid.items())},
                                             indent=2).encode())
                except Exception as exc:  # noqa: BLE001
                    self.log.warn(f"mid-stream /info failed: {exc!r}")
            if self.packets_sent % 125 == 0:
                self.log.log(
                    f"  t={time.perf_counter() - t0:6.2f}s  pkts={self.packets_sent}"
                    f"  rtptime={self.current_rtptime()}"
                    f"  timing_reqs={self.timing.requests}"
                    f"  retrans_reqs={len(self.control_listener.requests)}"
                    f"  sync_sent={self.sync.sent}"
                    f"  event_alive={self.event.died_at is None}")
            if self.event is not None and self.event.died_at is not None:
                self.log.fail(f"event channel died mid-stream at "
                              f"t={time.perf_counter() - t0:.2f}s: "
                              f"{self.event.death_reason}")
                self.note("event_died_during_stream_at_s",
                          round(time.perf_counter() - t0, 2))
                break
        wall = time.perf_counter() - t0
        self.log.ok(f"sent {self.packets_sent} packets in {wall:.3f}s "
                    f"(audio {self.packets_sent * raop.FRAMES_PER_PACKET / raop.SAMPLE_RATE:.3f}s)")
        self.log.log(f"  pacing: {late_events} late wakeups, worst {max_late * 1000:.2f} ms")
        self.note("packets_sent", self.packets_sent)
        self.note("deliberately_dropped_seqs", dropped)
        if dropped:
            asked_pyatv = {r.get("pyatv_lost_seq") for r in self.control_listener.requests}
            asked_spec = {r.get("spec_lost_seq") for r in self.control_listener.requests}
            hit_pyatv = len(asked_pyatv & set(dropped))
            hit_spec = len(asked_spec & set(dropped))
            self.log.ok(f"dropped {len(dropped)} packets; retransmit requests "
                        f"{len(self.control_listener.requests)}; "
                        f"offset-4 (pyatv) matches {hit_pyatv}, "
                        f"offset-2 (spec) matches {hit_spec}")
            self.note("retransmit_layout_matches_pyatv_offset4", hit_pyatv)
            self.note("retransmit_layout_matches_spec_offset2", hit_spec)
        self.note("stream_wall_seconds", round(wall, 3))
        self.note("pacing_late_events", late_events)
        self.note("pacing_worst_late_ms", round(max_late * 1000, 2))
        self.note("timing_requests", self.timing.requests)
        self.note("timing_request_samples", self.timing.samples[:4])
        self.note("retransmit_requests", len(self.control_listener.requests))
        self.note("retransmit_request_samples", self.control_listener.requests[:8])
        self.note("retransmit_replies_sent", self.control_listener.retransmitted)
        self.note("control_other_packets", self.control_listener.other_packets[:8])
        self.note("sync_packets_sent", self.sync.sent)
        self.note("first_sync_packet", self.sync.first_packet_hex)
        self.note("event_requests",
                  [(r[0], r[1]) for r in (self.event.requests if self.event else [])][:10])
        self.note("event_alive_after_stream",
                  self.event.died_at is None if self.event else None)
        self.reached("stream")

    def drain(self):
        """Zero-fill to latency frames so the receiver flushes cleanly."""
        n = (self.cfg.latency + raop.FRAMES_PER_PACKET - 1) // raop.FRAMES_PER_PACKET
        self.log.log(f"  draining {n} zero packets ({self.cfg.latency} frames)")
        zero = b"\x00" * raop.PCM_BYTES
        addr = (self.cfg.host, self.data_port)
        seq = (self.initial_seq + self.packets_sent) & 0xFFFF
        t0 = time.perf_counter()
        for i in range(n):
            due = t0 + i * raop.FRAMES_PER_PACKET / raop.SAMPLE_RATE
            d = due - time.perf_counter()
            if d > 0:
                time.sleep(d)
            pkt = raop.build_audio_packet(self.crypto, seq, self.current_rtptime(),
                                          self.rtsp.session_id, self.packets_sent,
                                          zero, first=False)
            self.ring.put(seq, pkt)
            try:
                self.data_sock.sendto(pkt, addr)
            except OSError:
                break
            seq = (seq + 1) & 0xFFFF
            self.packets_sent += 1
            self.head_ts += raop.FRAMES_PER_PACKET

    # ------------------------------------------------------------ teardown

    def teardown(self):
        self.log.stage("TEARDOWN + cleanup")
        self.feedback_running = False
        if self.sync:
            self.sync.close()
        if self.control_listener:
            self.control_listener.close()
        try:
            if self.rtsp and self.hapsess is not None:
                with self.rtsp_lock:
                    resp = self.rtsp.exchange("TEARDOWN", headers={"Session": "0"},
                                              allow_error=True)
                self.log.ok(f"TEARDOWN -> {resp.status} {resp.status_message}")
                self.note("teardown_status", f"{resp.status} {resp.status_message}")
        except Exception as exc:  # noqa: BLE001
            self.log.warn(f"TEARDOWN failed: {exc!r}")
            self.note("teardown_error", repr(exc))
        for closer in (
            lambda: self.event and self.event.close(),
            lambda: self.timing and self.timing.close(),
            lambda: self.data_sock and self.data_sock.close(),
            lambda: self.control_sock and self.control_sock.close(),
            lambda: self.sock and self.sock.close(),
        ):
            try:
                closer()
            except Exception:  # noqa: BLE001
                pass
        self.log.ok("all sockets closed")


def run(cfg, log):
    p = Probe(cfg, log)
    try:
        p.connect_tcp()
        if cfg.info_when in ("before", "both"):
            p.stage_info(encrypted=False)
            p.reached("info")
        if STAGES.index(cfg.until) < STAGES.index("pair"):
            return p.result
        p.stage_pair()
        p.stage_keys()
        if cfg.info_when in ("after", "both"):
            p.stage_info(encrypted=True)
        if STAGES.index(cfg.until) < STAGES.index("setup1"):
            return p.result
        p.stage_setup1()
        if STAGES.index(cfg.until) < STAGES.index("event"):
            return p.result
        p.stage_event()
        if STAGES.index(cfg.until) < STAGES.index("setup2"):
            return p.result
        p.stage_setup2()
        if STAGES.index(cfg.until) < STAGES.index("record"):
            return p.result
        p.start_background()
        p.stage_record()
        if cfg.volume is not None:
            p.stage_volume(cfg.volume)
        if STAGES.index(cfg.until) < STAGES.index("stream"):
            time.sleep(cfg.hold)
            p.note("held_seconds_after_record", cfg.hold)
            p.note("event_alive_after_hold", p.event.died_at is None if p.event else None)
            p.note("timing_requests_after_hold", p.timing.requests if p.timing else 0)
            return p.result
        p.stage_stream(cfg.seconds)
        if cfg.drain:
            p.drain()
        if cfg.volume2 is not None:
            p.stage_volume(cfg.volume2)
        p.note("timing_requests_final", p.timing.requests if p.timing else 0)
        p.note("event_alive_final", p.event.died_at is None if p.event else None)
    except Exception as exc:  # noqa: BLE001
        import traceback
        log.fail(f"{type(exc).__name__}: {exc}")
        log.log(traceback.format_exc(), echo=False)
        p.result["errors"].append(f"{type(exc).__name__}: {exc}")
        p.result["traceback"] = traceback.format_exc()
    finally:
        try:
            p.teardown()
        except Exception as exc:  # noqa: BLE001
            log.warn(f"teardown raised {exc!r}")
    return p.result


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="192.168.1.120")
    ap.add_argument("--port", type=int, default=7000)
    ap.add_argument("--local-ip", default="192.168.1.110")
    ap.add_argument("--timeout", type=float, default=8.0)
    ap.add_argument("--name", default="Probe")
    ap.add_argument("--device-id", default="AA:BB:CC:DD:EE:FF")
    ap.add_argument("--until", choices=STAGES, default="teardown")
    ap.add_argument("--label", default="run")
    # protocol switches under test
    ap.add_argument("--ikm", choices=["raw", "hex"], default="raw")
    ap.add_argument("--hash-pad", choices=["min", "pad"], default="min")
    ap.add_argument("--wire-pad", choices=["min", "pad"], default="min")
    ap.add_argument("--pin-start", action="store_true", default=True)
    ap.add_argument("--no-pin-start", dest="pin_start", action="store_false")
    ap.add_argument("--shk", choices=["random", "events-write", "events-read",
                                      "session32", "events-write64"],
                    default="events-write")
    ap.add_argument("--event-content-length", action="store_true", default=False)
    ap.add_argument("--no-event-reply", dest="event_reply",
                    action="store_false", default=True)
    ap.add_argument("--header-order", choices=["pyatv", "kotlin"], default="pyatv")
    ap.add_argument("--info-when", choices=["before", "after", "both", "never"],
                    default="both")
    ap.add_argument("--sync-ntp", choices=["ts2ntp", "wallclock"], default="ts2ntp")
    ap.add_argument("--retransmit-layout", choices=["pyatv", "spec"], default="pyatv")
    ap.add_argument("--latency", type=int, default=66150)
    ap.add_argument("--latency-min", type=int, default=11025)
    ap.add_argument("--latency-max", type=int, default=88200)
    # audio
    ap.add_argument("--seconds", type=float, default=10.0)
    ap.add_argument("--tone", type=float, default=440.0)
    ap.add_argument("--dbfs", type=float, default=-12.0)
    ap.add_argument("--volume", type=float, default=-30.0)
    ap.add_argument("--volume2", type=float, default=None)
    ap.add_argument("--drain", action="store_true", default=False)
    ap.add_argument("--start-ts-skew", type=float, default=0.0,
                    help="move start_ts back N seconds -> packets born expired")
    ap.add_argument("--no-sync", dest="sync", action="store_false", default=True)
    ap.add_argument("--bplist-wide", action="store_true", default=False,
                    help="encode every plist integer as the 8-byte form")
    ap.add_argument("--fixed-a", default=None,
                    help="hex client ephemeral a (for deterministic SRP tests)")
    ap.add_argument("--info-mid", action="store_true", default=False,
                    help="GET /info at 60%% through the stream")
    ap.add_argument("--shk-mismatch", action="store_true", default=False,
                    help="declare one shk in SETUP but encrypt with another")
    ap.add_argument("--drop-every", type=int, default=0,
                    help="deliberately skip sending every Nth packet")
    ap.add_argument("--hold", type=float, default=5.0)
    cfg = ap.parse_args()

    log = Logbook(cfg.label)
    log.log(f"probe config: {json.dumps(vars(cfg), default=str)}")
    result = run(cfg, log)
    out = os.path.join(log.dir, "result.json")
    with open(out, "w", encoding="utf-8") as fh:
        json.dump(result, fh, indent=2, default=str)
    log.log("")
    log.log(f"RESULT reached={result['reached']} errors={result['errors']}")
    log.log(f"capture dir: {log.dir}")
    log.close()
    print(json.dumps({"reached": result["reached"], "errors": result["errors"],
                      "dir": log.dir}, indent=2))
    return 0 if not result["errors"] else 1


if __name__ == "__main__":
    sys.exit(main())
