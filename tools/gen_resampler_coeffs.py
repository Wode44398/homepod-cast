#!/usr/bin/env python
"""AirPlay 重采样滤波器组：设计、验证、导出 golden vector。
只依赖 numpy。用法：
    python gen_resampler_coeffs.py --verify            # 跑设计指标断言
    python gen_resampler_coeffs.py --golden out.json   # 导出给 C# 单测
"""
import argparse, json
import numpy as np

FS_OUT = 44100.0

def kaiser_beta(A):
    if A > 50:   return 0.1102 * (A - 8.7)
    if A >= 21:  return 0.5842 * (A - 21) ** 0.4 + 0.07886 * (A - 21)
    return 0.0

def band_edges(fs_in):
    f_lim = min(fs_in, FS_OUT) / 2.0
    return min(20000.0, 0.91 * f_lim), f_lim        # (fp, fst)

def taps_per_output(A, fs_in, df):
    """K = (A-8)*fs_in / (14.357*df).  只依赖输入率与过渡带宽。"""
    return (A - 8.0) * fs_in / (14.357 * df)

def build_bank(fs_in, Pf=1176, K=192, A=120.0, dtype=np.float32):
    """返回 (tab, Kd)；tab.shape == (Pf+1, Kd)，相位主序，每行 DC 增益 = 1。
       tab[p][k] = h_c((k - Kd/2 + 1) - p/Pf)
       第 Pf 行 = 第 0 行右移一个样本，用作相位插值右端点。"""
    fp, fst = band_edges(fs_in)
    g   = min(1.0, FS_OUT / fs_in)                  # 降采样时把核拉宽
    fcN = 0.5 * (fp + fst) / fs_in                  # cycles / input-sample
    Kd  = int(np.ceil(K / g));  Kd += Kd % 2        # 凑偶
    beta = kaiser_beta(A)

    k   = np.arange(Kd)[None, :]
    p   = np.arange(Pf + 1)[:, None]                # <<< Pf+1 行
    tau = (k - Kd / 2 + 1) - p / Pf                 # 输入样本单位
    a   = g * tau                                   # 窗自变量
    hc  = np.sinc(2 * fcN * tau)
    r   = np.clip(np.abs(a) / (K / 2.0), 0.0, 1.0)
    win = np.i0(beta * np.sqrt(np.maximum(0.0, 1 - r * r))) / np.i0(beta)
    tab = hc * win
    tab[np.abs(a) > K / 2.0] = 0.0
    tab /= tab.sum(axis=1, keepdims=True)           # 每相位 DC 归一
    return tab.astype(dtype), Kd

def resample(x, fs_in, tab, Kd, Pf=1176, trim_ppm=0.0):
    """参考实现（慢，仅用于验证）。x 单声道 float64。"""
    if fs_in == FS_OUT and trim_ppm == 0.0:
        return x.copy()                             # 旁路
    step = (fs_in / FS_OUT) * (1.0 + trim_ppm * 1e-6)
    H    = Kd // 2
    nout = int((len(x) - 2 * H - 2) / step)
    y    = np.empty(nout); t = float(H)
    for m in range(nout):
        n0 = int(t); fq = (t - n0) * Pf; ip = int(fq); w = fq - ip
        c  = tab[ip] if w == 0.0 else tab[ip] * (1.0 - w) + tab[ip + 1] * w
        y[m] = c @ x[n0 - H + 1 : n0 + H + 1]
        t += step
    return y

def verify(fs_in=48000, Pf=1176, K=192, A=120.0):
    fp, fst = band_edges(fs_in)
    L = 147 if fs_in == 48000 else None
    # --- 原型响应（用等价的整数多相原型来量通带/阻带） ---
    if L:
        N = L * K; fsi = fs_in * L; n = np.arange(N); c = (N - 1) / 2.0
        xc = 2.0 * (0.5 * (fp + fst)) / fsi
        h = xc * np.sinc(xc * (n - c)) * np.kaiser(N, kaiser_beta(A)); h *= L / h.sum()
        NF = 1 << 21
        mag = 20 * np.log10(np.abs(np.fft.rfft(h, NF)) / L + 1e-300)
        f = np.fft.rfftfreq(NF, 1.0 / fsi)
        pb, sb = mag[f <= fp], mag[f >= fst]
        assert abs(pb).max() < 1e-4, f"passband ripple {abs(pb).max()} dB"
        assert sb.max() < -110.0,    f"stopband {sb.max()} dB"
        print(f"  prototype: ripple ±{abs(pb).max():.6f} dB, stopband {sb.max():.2f} dB")
    # --- 引擎杂散（带 trim，逼出相位插值误差） ---
    tab, Kd = build_bank(fs_in, Pf, K, A)
    Nw = 1 << 15; w = np.kaiser(Nw, 25.0)
    for ft, trim in ((997.0, 137.3), (15000.0, 137.3), (19000.0, 137.3), (15000.0, 0.0)):
        n = int(Nw * fs_in / FS_OUT) + 3 * Kd + 20000
        x = 0.5 * np.sin(2 * np.pi * ft * np.arange(n) / fs_in)
        y = resample(x, fs_in, tab, Kd, Pf, trim)[3000 : 3000 + Nw]
        P = np.abs(np.fft.rfft(y * w)) ** 2
        kk = int(np.argmax(P)); m = np.ones(len(P), bool)
        m[max(0, kk - 40) : kk + 41] = False; m[:40] = False
        tot = 10 * np.log10(P[m].sum() / P[max(0, kk - 40) : kk + 41].sum())
        assert tot < -115.0, f"{ft} Hz trim {trim}: spur {tot:.2f} dBc"
        print(f"  {ft:7.1f} Hz trim {trim:+6.1f} ppm : spur {tot:7.2f} dBc")
    print(f"  Kd={Kd}  table={(Pf+1)*Kd*4/1024:.0f} KiB")

def golden(path, fs_in=48000, Pf=1176, K=192, A=120.0):
    tab, Kd = build_bank(fs_in, Pf, K, A, dtype=np.float64)
    rng = np.random.default_rng(20260906)
    x = (rng.standard_normal(4096) * 0.25)
    y = resample(x, fs_in, tab.astype(np.float32).astype(np.float64), Kd, Pf, 0.0)
    json.dump({
        "fs_in": fs_in, "Pf": Pf, "K": K, "A": A, "Kd": Kd,
        "rows": {str(p): tab[p].tolist() for p in (0, 1, Pf // 3, Pf // 2, Pf - 1, Pf)},
        "input":  x.tolist(),
        "output": y.tolist(),
    }, open(path, "w"))
    print(f"golden vector -> {path}  ({len(y)} output samples)")

if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--verify", action="store_true")
    ap.add_argument("--golden")
    a = ap.parse_args()
    if a.verify:
        for fs in (32000, 44100, 48000, 88200, 96000, 192000):
            print(f"fs_in={fs}"); 
            if fs != 44100: verify(fs)
            else: print("  bypass")
    if a.golden: golden(a.golden)
