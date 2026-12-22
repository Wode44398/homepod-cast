#!/usr/bin/env python3
"""Generate the acoustic probe WAV used to measure Windows -> HomePod latency.

The probe is a train of short linear chirps (1.5 kHz -> 7.5 kHz, 30 ms,
Hann-windowed). A chirp is used instead of a click because matched filtering a
chirp gives a sharp correlation peak even after the HomePod's EQ, room reverb
and a phone microphone have mangled it -- typical peak accuracy is well under
1 ms.

Usage:
    python latency_probe_gen.py [-o probe.wav] [--rate 48000]
                                [--interval 4.0] [--count 20]

Play the resulting file on Windows with the *normal* shared-mode audio path
(double-click it, or `ffplay -nodisp probe.wav`) while the HomePod sender app is
streaming. Do NOT use exclusive/WASAPI-exclusive output: the probe has to go
through the same mix engine that the loopback capture taps.

Only numpy + the stdlib are required.
"""

import argparse
import wave

import numpy as np


def chirp(rate: int, dur_s: float, f0: float, f1: float) -> np.ndarray:
    n = int(round(dur_s * rate))
    t = np.arange(n, dtype=np.float64) / rate
    # linear sweep: instantaneous freq f0 + (f1-f0)*t/dur
    phase = 2 * np.pi * (f0 * t + 0.5 * (f1 - f0) * t * t / dur_s)
    return np.sin(phase) * np.hanning(n)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("-o", "--out", default="probe.wav")
    ap.add_argument("--rate", type=int, default=48000)
    ap.add_argument("--interval", type=float, default=4.0,
                    help="seconds between chirps; must exceed the latency you "
                         "expect to measure, otherwise pairs alias")
    ap.add_argument("--count", type=int, default=20)
    ap.add_argument("--dur", type=float, default=0.030)
    ap.add_argument("--f0", type=float, default=1500.0)
    ap.add_argument("--f1", type=float, default=7500.0)
    ap.add_argument("--amp", type=float, default=0.5)
    ap.add_argument("--lead", type=float, default=1.0, help="leading silence, s")
    args = ap.parse_args()

    c = chirp(args.rate, args.dur, args.f0, args.f1) * args.amp
    step = int(round(args.interval * args.rate))
    lead = int(round(args.lead * args.rate))
    total = lead + step * args.count
    buf = np.zeros(total, dtype=np.float64)
    for k in range(args.count):
        off = lead + k * step
        buf[off:off + len(c)] += c

    pcm = np.clip(buf, -1.0, 1.0)
    pcm16 = (pcm * 32767.0).astype("<i2")
    stereo = np.repeat(pcm16[:, None], 2, axis=1).reshape(-1)

    with wave.open(args.out, "wb") as w:
        w.setnchannels(2)
        w.setsampwidth(2)
        w.setframerate(args.rate)
        w.writeframes(stereo.tobytes())

    print(f"wrote {args.out}: {args.rate} Hz stereo, {args.count} chirps every "
          f"{args.interval}s, total {total / args.rate:.1f}s")
    print("reference chirp params (feed these to latency_probe_measure.py):")
    print(f"  --dur {args.dur} --f0 {args.f0} --f1 {args.f1}")


if __name__ == "__main__":
    main()
