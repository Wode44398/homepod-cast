#!/usr/bin/env python
"""端到端链路验收：频响 / THD+N / 混叠 / 直通 / 削幅 / 漂移环。只依赖 numpy。"""
import numpy as np
from gen_resampler_coeffs import build_bank, resample, FS_OUT

Q = 1.0 / 32768.0

def aweight_db(f):
    f = np.maximum(f, 1e-6)
    num = 12194.0**2 * f**4
    den = (f**2 + 20.6**2) * np.sqrt((f**2 + 107.7**2) * (f**2 + 737.9**2)) * (f**2 + 12194.0**2)
    return 20 * np.log10(num / den) + 2.00

def to_s16(x, dither="hptpdf", shaper=(), seed=1):
    """§2.5 的顺序：clip -> ×32768 -> 整形反馈 -> dither -> round -> clamp"""
    rng = np.random.default_rng(seed); n = len(x)
    c = np.asarray(shaper, float); hist = np.zeros(max(len(c), 1))
    if   dither == "none":  d = np.zeros(n)
    elif dither == "tpdf":  d = (rng.random(n) - 0.5) + (rng.random(n) - 0.5)
    else:                                     # hptpdf
        u = rng.random(n + 1) - 0.5; d = u[1:] - u[:-1]
    out = np.empty(n, np.int32); clipped = 0
    for i in range(n):
        s = x[i]
        if s > 1.0 or s < -1.0: clipped += 1
        s = min(1.0, max(-1.0, s))
        v = s * 32768.0 - (c @ hist[:len(c)] if len(c) else 0.0)
        q = np.floor(v + d[i] + 0.5)
        q = min(32767.0, max(-32768.0, q))
        if len(c):
            hist[1:] = hist[:-1]; hist[0] = min(2.0, max(-2.0, q - v))
        out[i] = int(q)
    return out, clipped

def spur(y, fs, skip=3000, Nw=1 << 15, guard=40):
    """低旁瓣 Kaiser(25) 分析。返回 (峰频, 总杂散 dBc, 谐波 dBc, 噪声 dBc)"""
    seg = y[skip:skip + Nw]; w = np.kaiser(Nw, 25.0)
    P = np.abs(np.fft.rfft(seg * w)) ** 2; fr = np.fft.rfftfreq(Nw, 1.0 / fs)
    k = int(np.argmax(P)); sig = P[k - guard:k + guard + 1].sum()
    m = np.ones(len(P), bool); m[k - guard:k + guard + 1] = False; m[:guard] = False
    harm = 0.0
    for hn in range(2, 12):
        kh = int(round(k * hn))
        if kh < len(P) - guard:
            harm += P[kh - 8:kh + 9].sum(); m[kh - 8:kh + 9] = False
    return (fr[k],
            10 * np.log10((P[m].sum() + harm) / sig),
            10 * np.log10(harm / sig + 1e-300),
            10 * np.log10(P[m].sum() / sig))

def main():
    tab, Kd = build_bank(48000)
    N = 1 << 18
    print("--- THD+N (48k -> 44.1k -> s16, HP-TPDF) ---")
    for ft, amp, lim in ((997.0, 0.9999, -92.5), (997.0, 0.5, -86.5), (9997.0, 0.5, -86.5)):
        n = int(N * 48000 / FS_OUT) + Kd + 8000
        x = (amp * np.sin(2 * np.pi * ft * np.arange(n) / 48000)).astype(np.float32).astype(float)
        y = resample(x, 48000, tab, Kd)
        s, clip = to_s16(y); s = s.astype(float) * Q
        f0, thdn, thd, noi = spur(s, FS_OUT, Nw=N)
        print(f"  {ft:7.1f}Hz @{20*np.log10(amp):+5.1f}dBFS THD+N {thdn:7.2f} THD {thd:8.2f} N {noi:7.2f} clip {clip}")
        assert thdn < lim, f"THD+N {thdn} worse than {lim}"
        assert thd  < -110.0
        assert clip == 0

    print("--- 频响 20 Hz .. 20 kHz (float 域) ---")
    Nw = 1 << 16; w = np.kaiser(Nw, 25.0); worst = 0.0
    for f0 in (20, 50, 100, 1000, 5000, 10000, 15000, 18000, 19000, 19500, 20000):
        n = int(Nw * 48000 / FS_OUT) + Kd + 8000
        y = resample(0.5 * np.sin(2 * np.pi * f0 * np.arange(n) / 48000), 48000, tab, Kd)[3000:3000 + Nw]
        r = 0.5 * np.sin(2 * np.pi * f0 * np.arange(Nw) / FS_OUT)
        P, R = np.abs(np.fft.rfft(y * w))**2, np.abs(np.fft.rfft(r * w))**2
        kp, kr = int(np.argmax(P)), int(np.argmax(R))
        g = 10 * np.log10(P[kp-6:kp+7].sum() / R[kr-6:kr+7].sum())
        worst = max(worst, abs(g)); print(f"  {f0:6d} Hz {g:+.5f} dB")
    assert worst < 0.01, worst

    print("--- 镜像/混叠 ---")
    for f0 in (22100, 22500, 23000, 23900):
        n = int(Nw * 48000 / FS_OUT) + Kd + 8000
        y = resample(np.sin(2*np.pi*f0*np.arange(n)/48000), 48000, tab, Kd)[3000:3000+Nw]
        r = np.sin(2 * np.pi * 10000 * np.arange(Nw) / FS_OUT)
        lvl = 10*np.log10(np.abs(np.fft.rfft(y*w)).max()**2 / np.abs(np.fft.rfft(r*w)).max()**2)
        print(f"  in {f0} Hz -> {lvl:7.2f} dBFS"); assert lvl < -110.0

    print("--- 44.1 kHz 直通逐位一致 ---")
    xin = (np.random.default_rng(3).standard_normal(10000) * 0.2).astype(np.float32).astype(float)
    a, _ = to_s16(resample(xin, 44100, tab, Kd), "none")
    b, _ = to_s16(xin, "none")
    assert np.array_equal(a, b); print("  identical: True")

    print("--- 底噪 / A 计权 ---")
    x = np.zeros(1 << 18)                            # 数字静音 + dither
    s, _ = to_s16(x); e = s.astype(float) * Q
    un = 20 * np.log10(np.sqrt((e**2).mean()))
    E = np.fft.rfft(e) * 10 ** (aweight_db(np.fft.rfftfreq(len(e), 1.0/FS_OUT)) / 20.0)
    aw = 20 * np.log10(np.sqrt((np.fft.irfft(E, len(e))**2).mean()))
    print(f"  unweighted {un:.2f} dBFS   A-weighted {aw:.2f} dB(A)")
    assert -97.0 < un < -95.5 and aw < -99.5

    print("--- 漂移环 1 小时仿真 ---")
    drift_sim()
    print("ALL PASS")

def drift_sim(dur=3600.0):
    FS = FS_OUT; T = 352.0 / FS
    wn = 2 * np.pi / 200.0; zeta = 1.0
    Ki, Kp = wn * wn / FS, 2 * zeta * wn / FS
    for eps_ppm in (-100.0, -50.0, 0.0, +50.0, +100.0):
        q = qs = 4410.0; I = 0.0; c = 0.0
        alpha = 1.0 - np.exp(-T / 2.0); mx = mn = q; ctrace = []
        for i in range(int(dur / T)):
            eps = eps_ppm * 1e-6 * (0.0 if i * T < 600 else 1.0)
            q += FS * T * (eps - c); qs += alpha * (q - qs)
            e = qs - 4410.0; Inew = I + e * T
            tgt = Kp * e + Ki * Inew
            if abs(tgt) < 500e-6: I = Inew
            else: tgt = np.clip(tgt, -500e-6, 500e-6)
            cn = np.clip(tgt, c - 20e-6 * T, c + 20e-6 * T)
            ctrace.append(abs(cn - c) / T); c = cn
            if i * T > 900: mx, mn = max(mx, q), min(mn, q)
        assert abs(q - 4410.0) < 100.0, (eps_ppm, q)
        assert abs(c * 1e6 - eps_ppm) < 1.0, (eps_ppm, c * 1e6)
        assert max(ctrace) <= 20e-6 * 1.001
        print(f"  eps {eps_ppm:+7.1f} ppm -> trim {c*1e6:+7.2f} ppm, q {mn:.1f}..{mx:.1f}")

if __name__ == "__main__":
    main()
