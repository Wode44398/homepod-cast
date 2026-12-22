#!/usr/bin/env python
"""Repeat transient pair-setup N times to measure the padding-edge failure rate.

Each round records whether that session hit a rare "short" (leading-zero)
serialisation for A, B or S, and whether the server's M4 proof verified.
If Apple's server serialised S differently from us we would expect roughly
1/256 of rounds to come back with TLV Error 0x02.
"""

from __future__ import annotations

import argparse
import collections
import json
import os
import socket
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import hap  # noqa: E402
import rtsp as rtspmod  # noqa: E402
import srp as srpmod  # noqa: E402
import tlv8  # noqa: E402
from logbook import Logbook  # noqa: E402


def one_round(host, port, local_ip, a_hash, b_hash, hash_pad, wire_pad, pin_start):
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    s.bind((local_ip, 0))
    s.settimeout(8.0)
    out = {}
    try:
        s.connect((host, port))
        sess = hap.PlainSession(s)
        if pin_start:
            rtspmod.http_post(sess, "/pair-pin-start", b"")
        m1 = tlv8.encode([(tlv8.METHOD, b"\x00"), (tlv8.SEQ_NO, b"\x01"),
                          (tlv8.FLAGS, b"\x10")])
        r = rtspmod.http_post(sess, "/pair-setup", m1)
        if r.status != 200:
            return {"outcome": f"M2 http {r.status}"}
        m2 = tlv8.decode(r.body)
        if tlv8.ERROR in m2:
            return {"outcome": f"M2 tlv error {m2[tlv8.ERROR].hex()}"}
        salt, B = m2[tlv8.SALT], m2[tlv8.PUBLIC_KEY]
        c = srpmod.Srp6a(srpmod.PIN, a_hash=a_hash, b_hash=b_hash,
                         hash_pad=hash_pad, wire_pad=wire_pad)
        proof = c.process_challenge(salt, B)
        out.update(short_A=c.short_A, short_B=c.short_B, short_S=c.short_S,
                   wire_A_len=len(c.client_public_wire()), B_len=len(B),
                   salt_len=len(salt), salt_leading_zero=(salt[0] == 0))
        m3 = tlv8.encode([(tlv8.SEQ_NO, b"\x03"),
                          (tlv8.PUBLIC_KEY, c.client_public_wire()),
                          (tlv8.PROOF, proof)])
        r = rtspmod.http_post(sess, "/pair-setup", m3)
        if r.status != 200:
            out["outcome"] = f"M4 http {r.status}"
            return out
        m4 = tlv8.decode(r.body) if r.body else {}
        err = tlv8.error_of(m4)
        if err:
            out["outcome"] = f"TLV Error 0x{err[0]:02x} {err[1]}"
            return out
        sp = m4.get(tlv8.PROOF)
        if sp is None:
            out["outcome"] = "no proof in M4"
        elif c.verify_server_proof(sp):
            out["outcome"] = "OK"
        else:
            out["outcome"] = "proof MISMATCH"
        return out
    except Exception as exc:  # noqa: BLE001
        out["outcome"] = f"exception {type(exc).__name__}: {exc}"
        return out
    finally:
        try:
            s.close()
        except OSError:
            pass


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="192.168.1.120")
    ap.add_argument("--port", type=int, default=7000)
    ap.add_argument("--local-ip", default="192.168.1.110")
    ap.add_argument("--rounds", type=int, default=200)
    ap.add_argument("--gap", type=float, default=0.25)
    ap.add_argument("--a-hash", choices=["wire", "min", "pad"], default="wire")
    ap.add_argument("--b-hash", choices=["wire", "min", "pad"], default="wire")
    ap.add_argument("--hash-pad", choices=["min", "pad"], default="min")
    ap.add_argument("--wire-pad", choices=["min", "pad"], default="min")
    ap.add_argument("--pin-start", action="store_true", default=False)
    ap.add_argument("--label", default="srpsoak")
    cfg = ap.parse_args()

    log = Logbook(cfg.label)
    log.log(f"soak config: {json.dumps(vars(cfg))}")
    counts = collections.Counter()
    rare = []
    t0 = time.time()
    for i in range(cfg.rounds):
        r = one_round(cfg.host, cfg.port, cfg.local_ip, cfg.a_hash, cfg.b_hash,
                      cfg.hash_pad, cfg.wire_pad, cfg.pin_start)
        counts[r["outcome"]] += 1
        if r.get("short_A") or r.get("short_B") or r.get("short_S") \
                or r.get("salt_leading_zero") or r["outcome"] != "OK":
            rare.append({"round": i, **r})
            log.log(f"  round {i}: {r}")
        if (i + 1) % 25 == 0:
            log.log(f"  ... {i + 1}/{cfg.rounds}  {dict(counts)}  "
                    f"({time.time() - t0:.0f}s)")
        time.sleep(cfg.gap)
    log.log("")
    log.log(f"SOAK RESULT over {cfg.rounds} rounds in {time.time() - t0:.0f}s")
    for k, v in counts.most_common():
        log.log(f"   {v:5d}  {k}")
    log.log(f"rare/failing rounds: {len(rare)}")
    with open(os.path.join(log.dir, "soak.json"), "w", encoding="utf-8") as fh:
        json.dump({"counts": dict(counts), "rare": rare, "config": vars(cfg)},
                  fh, indent=2)
    log.close()
    print(json.dumps({"counts": dict(counts), "rare_count": len(rare),
                      "dir": log.dir}, indent=2))


if __name__ == "__main__":
    main()
