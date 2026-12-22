#!/usr/bin/env python3
"""Measure the HomePod-vs-local-speaker delay from a single microphone recording.

Method
------
Record (phone voice memo, or the PC's own mic) while `probe.wav` plays through
the Windows mix engine AND the sender app streams that same mix to the HomePod.
The microphone therefore hears every chirp twice: once from the PC speakers
(early) and once from the HomePod (late by L).

We matched-filter the recording against the reference chirp, take the analytic
envelope of the correlation, and then

  1. pick peaks and report the delta inside each (early, late) pair, and
  2. autocorrelate the whole envelope and report the strongest lag,

which cross-check each other. Agreement to within a few ms means the number is
real.

L is the delay of the HomePod relative to the PC's own speakers. To get the
absolute app->HomePod latency add the PC's own render path (see
`--local-offset-ms`; typically 20-40 ms on shared-mode WASAPI, and you can
measure it once with a soundcard round-trip test).

IMPORTANT: put the microphone roughly equidistant from the PC speakers and the
HomePod. Sound travels ~34 cm/ms, so 1 m of path difference is 2.9 ms of error.

Input must be a WAV. Convert a phone recording first:
    ffmpeg -i memo.m4a -ac 1 -ar 48000 rec.wav

Usage:
    python latency_probe_measure.py rec.wav
    python latency_probe_measure.py rec.wav --max-lag 3.0 --local-offset-ms 30

Only numpy + the stdlib are required.
"""

import argparse
import wave

import numpy as np


def read_wav_mono(path: str):
    with wave.open(path, "rb") as w:
        rate = w.getframerate()
        ch = w.getnchannels()
        sw = w.getsampwidth()
        raw = w.readframes(w.getnframes())
    if sw == 2:
        a = np.frombuffer(raw, dtype="<i2").astype(np.float64) / 32768.0
    elif sw == 4:
        a = np.frombuffer(raw, dtype="<i4").astype(np.float64) / 2147483648.0
    elif sw == 1:
        a = (np.frombuffer(raw, dtype=np.uint8).astype(np.float64) - 128.0) / 128.0
    elif sw == 3:
        b = np.frombuffer(raw, dtype=np.uint8).reshape(-1, 3)
        a = ((b[:, 0].astype(np.int32)
              | (b[:, 1].astype(np.int32) << 8)
              | (b[:, 2].astype(np.int8).astype(np.int32) << 16)).astype(np.float64)
             / 8388608.0)
    else:
        raise SystemExit(f"unsupported sample width {sw}")
    if ch > 1:
        a = a.reshape(-1, ch).mean(axis=1)
    return rate, a


def chirp(rate: int, dur_s: float, f0: float, f1: float) -> np.ndarray:
    n = int(round(dur_s * rate))
    t = np.arange(n, dtype=np.float64) / rate
    phase = 2 * np.pi * (f0 * t + 0.5 * (f1 - f0) * t * t / dur_s)
    return np.sin(phase) * np.hanning(n)


def envelope(x: np.ndarray) -> np.ndarray:
    """Analytic-signal magnitude (Hilbert envelope) via FFT -- no scipy needed."""
    n = len(x)
    nfft = 1 << (n - 1).bit_length()
    X = np.fft.fft(x, nfft)
    h = np.zeros(nfft)
    h[0] = 1.0
    if nfft % 2 == 0:
        h[nfft // 2] = 1.0
        h[1:nfft // 2] = 2.0
    else:
        h[1:(nfft + 1) // 2] = 2.0
    return np.abs(np.fft.ifft(X * h))[:n]


def matched_filter(sig: np.ndarray, ref: np.ndarray) -> np.ndarray:
    n = len(sig) + len(ref) - 1
    nfft = 1 << (n - 1).bit_length()
    C = np.fft.rfft(sig, nfft) * np.conj(np.fft.rfft(ref, nfft))
    return np.fft.irfft(C, nfft)[:len(sig)]


def pick_peaks(env: np.ndarray, rate: int, min_gap_s: float, thresh_rel: float):
    thr = env.max() * thresh_rel
    gap = int(min_gap_s * rate)
    idx = []
    i = 0
    n = len(env)
    while i < n:
        if env[i] >= thr:
            j = min(n, i + gap)
            k = i + int(np.argmax(env[i:j]))
            idx.append(k)
            i = k + gap
        else:
            i += 1
    return np.array(idx, dtype=np.int64)


def parabolic_refine(env: np.ndarray, k: int) -> float:
    if k <= 0 or k >= len(env) - 1:
        return float(k)
    y0, y1, y2 = env[k - 1], env[k], env[k + 1]
    d = y0 - 2 * y1 + y2
    if d == 0:
        return float(k)
    return k + 0.5 * (y0 - y2) / d


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("recording")
    ap.add_argument("--dur", type=float, default=0.030)
    ap.add_argument("--f0", type=float, default=1500.0)
    ap.add_argument("--f1", type=float, default=7500.0)
    ap.add_argument("--min-lag", type=float, default=0.020,
                    help="ignore lags below this (direct sound / early reflections)")
    ap.add_argument("--max-lag", type=float, default=3.0)
    ap.add_argument("--peak-thresh", type=float, default=0.25,
                    help="peak threshold as a fraction of the global max")
    ap.add_argument("--local-offset-ms", type=float, default=0.0,
                    help="add this to report absolute app->HomePod latency; "
                         "it is the PC's own render+DAC+speaker delay")
    args = ap.parse_args()

    rate, x = read_wav_mono(args.recording)
    print(f"recording: {args.recording}  {rate} Hz  {len(x) / rate:.1f}s")

    ref = chirp(rate, args.dur, args.f0, args.f1)
    env = envelope(matched_filter(x, ref))
    env /= env.max() + 1e-12

    # --- method 1: peak pairs -------------------------------------------------
    peaks = pick_peaks(env, rate, min_gap_s=args.min_lag, thresh_rel=args.peak_thresh)
    deltas = []
    for a, b in zip(peaks[:-1], peaks[1:]):
        d = (parabolic_refine(env, b) - parabolic_refine(env, a)) / rate
        if args.min_lag <= d <= args.max_lag:
            deltas.append(d)
    deltas = np.array(deltas)

    print(f"\n[peak pairs] {len(peaks)} peaks, {len(deltas)} candidate gaps")
    if len(deltas):
        med = float(np.median(deltas))
        keep = deltas[np.abs(deltas - med) < 0.050]   # +/-50 ms around the median
        print(f"  all gaps (ms): "
              f"{np.array2string(deltas * 1000, precision=1, max_line_width=100)}")
        print(f"  median = {med * 1000:.1f} ms   "
              f"kept {len(keep)}/{len(deltas)}  "
              f"mean = {keep.mean() * 1000:.1f} ms  sd = {keep.std() * 1000:.1f} ms")

    # --- method 2: envelope autocorrelation -----------------------------------
    lo = int(args.min_lag * rate)
    hi = min(int(args.max_lag * rate), len(env) - 1)
    e = env - env.mean()
    nfft = 1 << (2 * len(e) - 1).bit_length()
    E = np.fft.rfft(e, nfft)
    ac = np.fft.irfft(E * np.conj(E), nfft)[:hi + 1]
    ac /= ac[0] + 1e-12
    band = ac[lo:hi + 1]
    # report the 5 strongest lags that are at least 20 ms apart, so one broad
    # correlation lobe does not fill the whole list
    order = np.argsort(band)[::-1]
    sep = int(0.020 * rate)
    top = []
    for t in order:
        if all(abs(int(t) - u) >= sep for u in top):
            top.append(int(t))
        if len(top) == 5:
            break
    print("\n[envelope autocorrelation] top lags:")
    for t in sorted(top):
        k = lo + t
        print(f"  {parabolic_refine(ac, k) / rate * 1000:8.1f} ms   score {ac[k]:.3f}")
    best = lo + int(np.argmax(band))
    l_ms = parabolic_refine(ac, best) / rate * 1000
    print(f"  -> strongest lag = {l_ms:.1f} ms")

    print("\n================ RESULT ================")
    print(f"HomePod delay relative to PC speakers : {l_ms:.0f} ms")
    if args.local_offset_ms:
        print(f"PC local render path (given)          : {args.local_offset_ms:.0f} ms")
        print(f"Absolute app -> HomePod latency       : "
              f"{l_ms + args.local_offset_ms:.0f} ms")
    print("Sanity: this should land within ~30 ms of the LATENCY constant you "
          "configured (frames / 44100 * 1000).")


if __name__ == "__main__":
    main()
