# 音频 DSP 链路规格：WASAPI float32/48k/stereo → AirPlay s16BE/44.1k/stereo

> 写给接手实现的工程师。所有数值都是我在本机用 numpy 实测出来的（脚本在 §9，可复跑），
> 不是从教科书抄的经验值。凡是我没实测/没查证的地方都标了 **[未验证]**。
>
> 目标链路：`WASAPI loopback (float32 48kHz 2ch)` → 下混 → 重采样 44100 → 限幅 → dither →
> 量化 s16 → 大端字节序 → `PacketFramer` 352 帧/包 → RTP。
>
> 参考：`reference/android-hp/docs/airplay2-porting-spec.md` §4（1408 B/包 = 352 帧 × 2ch × 2B，**大端**）。

---

## 0. 结论速查表（先看这个）

| 项 | 结论 | 实测依据 |
|---|---|---|
| 重采样结构 | 相位主序（phase-major）可变比率多相滤波器组，`Pf+1` 个相位 × `Kd` 抽头，相位间线性插值 | §1 |
| 原型滤波器 | Kaiser 窗 sinc，`K=192`（等效抽头数/输入样本），`A=120 dB`，`β=12.265`，`fp=20000 fst=22050 fc=21025` | 通带纹波 ±0.000008 dB，阻带 −120.5 dB |
| 相位数 | `Pf = 1176 = 147×8`（默认）或 `Pf = 512`（省内存） | 1176→ 杂散 −135 dBc；512→ −121 dBc；256→ −109 dBc |
| 运行时精度 | 系数 `float[]`，累加器 `double` | float32 系数比 float64 只差 0.4 dB（−138.65 vs −139.01 dBc） |
| 端到端频响 | 20 Hz–20 kHz **±0.00001 dB** | §8 实测 |
| 镜像/混叠抑制 | **< −124 dBFS** | §8 实测 |
| THD（仅谐波） | **−117 … −125 dBc** | §8 实测 |
| THD+N | **−93.3 dBc @0 dBFS / −87.3 dBc @−6 dBFS**，被 16 bit dither 底噪限死 | §8 实测 |
| 44100 输入 | **完全旁路**，逐比特一致（关 dither 时 `identical: True`） | §8 实测 |
| dither | **HP-TPDF（高通 TPDF）默认开，噪声整形默认关** | §2，实测整形在 44.1k 下 A 计权反而更差 |
| 时钟漂移 | WASAPI `pu64DevicePosition/pu64QPCPosition` 前馈 + 队列水位 PI 反馈，ωn=2π/200 s, ζ=1 | §3，80 ppm 阶跃下队列只动 43 帧（1 ms） |
| ALAC | **不做**。裸 PCM 就是无损，1.475 Mbit/s 在 Wi-Fi 上不是瓶颈 | §7 |

**三个最容易踩的坑（详见 §10）**：
1. 相位表必须建 `Pf+1` 行（第 `Pf` 行 = 第 0 行整体右移一个样本）。少建这一行会在 `frac→1` 时回绕到 0 相位，产生**整整一个样本**的错位，实测把杂散从 −138 dBc 打到 **−19 dBc**（谱线正好落在 44100/147 = 300 Hz 的整数倍上）。
2. `THD+N < −95 dB` 在 16 bit 输出上**物理不可能**。TPDF dither 的底噪就是 −96.3 dBFS（相对满幅 1.0）= −93.3 dB（相对满幅正弦 RMS）。要验证链路本身，必须在 **float 域**（量化之前）测。
3. AirPlay 的 NTP 时间戳**必须用 QPC 单调时钟推**，不能每次读系统墙钟。w32time 会 slew 墙钟（最大可达 ±500 ppm），那会直接调制我们发给 HomePod 的时间线。

---

## 1. 重采样 48000 → 44100

### 1.1 比值与结构选择

`gcd(48000, 44100) = 300` → **L = 147, M = 160**。输出率 = 输入率 × 147/160。

**不要**用「固定 147/160 的精确有理多相」。理由：漂移校正需要把比值做成可连续微调的分数
（§3），而离散地切换 L/M 会造成相位跳变（咔哒声）。

**推荐结构**：一个统一的**可变比率相位主序滤波器组**（libresample / SoX / libsamplerate 同族）。
它一套代码同时覆盖：
- 48000 → 44100（步进 `160/147`）
- 96000/192000/32000/88200 → 44100（步进 = `fs_in/44100`，换一张表）
- 44100 → 44100（**旁路**，一条 `if` 短路掉）
- ±ppm 漂移微调（只改步进，表不动）

### 1.2 连续核与表结构

定义连续时间核（自变量 `τ` 的单位是**输入样本**）：

```
g     = min(1, fs_out / fs_in)            # 降采样时 g<1，用于把核在时间上拉宽
fcN   = fc / fs_in                        # 截止频率，单位 cycles/input-sample
Kd    = ceil(K / g)  （凑成偶数）          # 实际抽头数
h_c(τ) = sinc(2·fcN·τ) · kaiser_win(g·τ)  # kaiser_win 支撑区间 |g·τ| ≤ K/2
```

`np.sinc` 是归一化 sinc（`sin(πx)/(πx)`），直接用。

表（**相位主序**，第一维相位、第二维抽头，一行连续存放）：

```
tab[p][k] = h_c( (k − Kd/2 + 1) − p/Pf ),   p = 0 … Pf   (共 Pf+1 行!)
            然后每行归一化：tab[p] /= sum(tab[p])        # DC 增益恒为 1
```

**`Pf+1` 行不是笔误**：第 `Pf` 行对应 `p/Pf = 1.0`，它等于第 0 行整体平移一个样本，
在 `frac` 落到 `[(Pf−1)/Pf, 1)` 时做插值的右端点用。见 §10 坑 1。

### 1.3 运行时卷积

维护一个**整数 + 小数**的位置累加器（不要用单个 double，跑几小时会掉精度、且 `frac` 会在
0 附近抖到 0.9999999 触发坑 1）：

```
posInt  : long     输入流上的绝对整数索引
posFrac : double   ∈ [0,1)
step    = (fs_in / fs_out) * (1 + trim)      # trim 是 §3 的 ppm 微调，量级 1e-4
stepInt = (long)step ;  stepFrac = step − stepInt
```

每产生一个输出样本：

```
H  = Kd / 2
fp = posFrac * Pf ;  ip = (int)fp ;  w = fp − ip          # ip ∈ [0, Pf−1], w ∈ [0,1)
row0 = tab[ip] ; row1 = tab[ip+1]                          # 需要 Pf+1 行
coef[k] = row0[k] + w*(row1[k] − row0[k])                  # w==0 时直接用 row0，省一遍
b = (posInt − H + 1)                                        # 输入起始绝对索引
accL = Σ_{k=0..Kd−1} coef[k] * xL[b+k]                      # double 累加
accR = Σ_{k=0..Kd−1} coef[k] * xR[b+k]
posFrac += stepFrac ; posInt += stepInt ;
if (posFrac >= 1) { posFrac -= 1 ; posInt += 1 ; }
```

**内存布局**：`tab` 摊平成一维 `float[(Pf+1)*Kd]`，行首 `p*Kd`。这样一次输出只碰**两行连续内存**
（2 × 210 × 4 B = 1.7 KB）。名义比率下 147 个输出为一个周期，只循环碰 147 行 ≈ 124 KB
工作集，L2 常驻。整表 966 KiB 只是冷容量，不是每样本的访存量。

### 1.4 参数怎么定（可直接抄的公式）

```
f_lim = min(fs_in, fs_out) / 2            # 绑定的 Nyquist
fst   = f_lim                              # 阻带起点
fp    = min(20000, 0.91 * f_lim)           # 通带边界（保证 20 kHz 内平坦）
fc    = (fp + fst) / 2
Δf    = fst − fp
```

Kaiser β（Kaiser 经验公式，A = 阻带衰减 dB）：

```
A > 50      : β = 0.1102 * (A − 8.7)
21 ≤ A ≤ 50 : β = 0.5842*(A−21)^0.4 + 0.07886*(A−21)
A < 21      : β = 0
```

每输出样本的抽头数（**只跟输入率和过渡带宽有关，跟 L 无关**）：

```
K = (A − 8) * fs_in / (14.357 * Δf)
```

代入 48000 / Δf=2050：`A=100 → K=150.0`，`A=120 → K=182.7`，`A=140 → K=215.3`。

**取 K = 192，A = 120 dB，β = 12.26526**。实测结果（`design2.py`）：

```
taps 28224 (= 147×192)   sum = 147
passband 0..20000 Hz ripple : +0.000008 / -0.000008 dB
stopband >= 22050 Hz  peak  : -120.45 dB
|H| @22050 = -122.5 dB   @24000 = -131.0 dB
每相位 DC 和：min 0.9999999694  max 1.0000000568（散布 8.7e-8，即 0.0000 dB）
```

**群延迟** = `K / (2·fs_in)` = 192/96000 = **2.0 ms**（相位组版本 `≈ (Kd/2−1)/fs_in = 2.17 ms`）。
在 AirPlay 1.5 s 的固有 latency 面前可以忽略，不要为了省这 2 ms 去砍抽头。

**为什么 −120 dB 就够**：输出是 16 bit，dither 底噪 −96.3 dBFS。阻带 −120 dB 已经在底噪
下面 24 dB，再往下花 CPU 是纯浪费。`A=100 / K=160`（−100 dB）其实也听不出来，但 K=192
的开销本来就微不足道，没必要省。

### 1.5 相位数 Pf 怎么定（实测曲线）

只有在 `trim ≠ 0`（漂移校正生效）时相位插值误差才会显形——名义比率下 `frac` 恒为 `j/147`，
若 `Pf` 是 147 的倍数则 `w ≡ 0`，插值根本不执行。所以必须**带 trim 测**。

实测（`trim = +137.3 ppm`，让 `w` 均匀分布；杂散能量 / 信号能量，dBc）：

| Pf | 表大小(float32) | 997 Hz | 15 kHz | 19 kHz |
|---:|---:|---:|---:|---:|
| 64 | 53 KiB | −135.2 | −89.1 | −85.0 |
| 128 | 106 KiB | −141.1 | −101.1 | −97.0 |
| 256 | 211 KiB | −141.8 | −113.2 | −109.1 |
| 512 | 421 KiB | −142.0 | −125.0 | −121.1 |
| 1024 | 841 KiB | −141.9 | −134.6 | −132.7 |
| **1176** | **966 KiB** | **−141.9** | **−135.8** | **−134.9** |
| 2048 | 1681 KiB | −141.8 | −137.8 | −140.8 |

规律是干净的 **12 dB/倍频程**（误差 ∝ 1/Pf²）。

**推荐 `Pf = 1176 = 147 × 8`**。理由不只是够好，而是它带来一个强测试性质：名义 48→44.1
比率下 `frac·Pf` 恒为整数 → `w = 0` → 变比率引擎与「精确 147/160 有理多相」参考实现**逐位
可比**。这是一个免费的、非常强的单元测试。内存吃紧时降到 `Pf = 512`（−121 dBc 仍比
dither 底噪低 28 dB）。

### 1.6 定点 vs 浮点

- **系数**：`float32` 就够。实测 float32 表 −138.65 dBc vs float64 表 −139.01 dBc，差 0.36 dB。
  float32 表省一半内存（966 KiB vs 1.9 MiB），更容易 L2 常驻，还能直接喂 `Vector<float>`。
- **累加器**：用 `double`。210 个乘加，float32 累加的相对误差 ~`sqrt(210)·2^-24 ≈ 8.6e-7`
  （−121 dB），刚好压在我们的指标线上，没有余量。`double` 累加零成本（x64 标量 FMA 一样快），
  别省。
- **样本**：输入本来就是 float32（WASAPI 给的），保持 float32 存历史缓冲即可。
- **定点（Q31 等）不要碰**。这是 PC，不是 DSP 芯片；定点只会引入一堆舍入分析工作换来负收益。

**算力**：44100 out/s × (210 插值 + 2×210 MAC) ≈ **27.8 Mflop/s**。标量 C# 也就 <1% 单核。
不需要 SIMD；真要优化，把内层写成 `Vector<float>` 点积即可（系数行和样本都是连续 float）。

### 1.7 其它输入率

| fs_in | 处理 | Kd | 表(float32, Pf=1176) | 实测 15 kHz 杂散 |
|---|---|---:|---:|---|
| **44100** | **旁路**（连滤波器都不过） | — | — | 逐位一致 |
| 48000 | 直接一级，step=160/147 | 210 | 966 KiB | −138.7 dBc |
| 88200 | 直接一级，step=2（**frac 恒 0**） | 384 | 1766 KiB | −214.6 dBc |
| 96000 | 直接一级，step=96000/44100 | 418 | 1922 KiB | −146.2 dBc |
| 192000 | 直接一级 | 836 | 3844 KiB | 同族 |
| 32000 | 上采样，`fp=14560 fst=16000` | 192 | 883 KiB | −130.7 dBc |

**44100 必须真旁路**，不能"过一次比率为 1 的滤波器"：那会白白吃掉 2 ms 延迟 + CPU + 一层
数值噪声，而且会破坏「无损直通」这个卖点。实测旁路路径量化后与直接量化**逐字节相同**。

**88200 / 176400 的 step 是整数**，`frac ≡ 0`，等价于纯整数抽取，实测 −214 dBc（数值噪声底）。

**96k / 192k 的两级方案（可选优化）**：先用半带 FIR 抽取 2 倍（半数系数为 0，成本约为普通
FIR 的 1/4）到 48000/96000，再进主级。收益是把 Kd 从 418 降到 ~210 + 半带的几十抽头，
CPU 减半，表小一半。**但直接一级的 37 Mflop/s 本来也不算什么**，v1 建议先做单级，
把两级留作后续优化。

**开机时按实际 `fs_in` 现场生成表**（sinc × Kaiser + 一个 `I0` 贝塞尔，`Pf×Kd ≈ 25 万`次求值，
C# 里 ~30–80 ms **[未实测，按经验估]**）。不要把 1 MB 系数硬编进源文件。

---

## 2. 位深转换 float32 → s16

### 2.1 为什么必须 dither

不加 dither 时，量化误差 `e = round(x/q)·q − x` 与信号**相关**：
- 稳态正弦上表现为**谐波失真**（不是白噪声）；
- 低电平/淡出时表现为**噪声调制（granulation）**——底噪随信号起伏，人耳对这个极其敏感，
  比高 4.8 dB 的平稳底噪难听得多。

TPDF（三角概率密度，2 LSB 峰峰 = 两个独立 ±0.5 LSB 均匀分布之和）是使
**总误差的一阶和二阶矩都与信号独立**的最低阶 dither（Lipshitz/Vanderkooy 定理）。
RPDF（1 LSB 均匀）只能去掉一阶（失真），去不掉噪声调制。

**代价**：总误差方差从 `q²/12` 升到 `q²/4`，即 **+4.77 dB**。

实测（997 Hz @−6 dBFS，256 k 样本，dBFS 相对满幅 1.0）：

```
无 dither    底噪 -101.11 dBFS | A 计权 -103.55 dB(A) | 2..9 次谐波 -124.72 dBc
RPDF 1LSB    底噪  -98.08 dBFS | A 计权 -100.46 dB(A) | 谐波 -122.30 dBc
TPDF 2LSB    底噪  -96.35 dBFS | A 计权  -98.76 dB(A) | 谐波 -119.85 dBc
HP-TPDF      底噪  -96.34 dBFS | A 计权 -100.37 dB(A) | 谐波 -124.79 dBc  ← 最优
```

理论对照：`q/√12 = 8.816e-6 → −101.09 dBFS`（无 dither，✓）；`q/2 = 1.526e-5 → −96.32 dBFS`
（TPDF，✓）。实测与理论逐位吻合，说明测量方法本身没问题。

### 2.2 TPDF vs 高通 TPDF

**高通 TPDF（HP-TPDF）= 免费的 1.6 dB**。生成方式：

```
u[n] ~ Uniform(-0.5, +0.5)  (LSB 单位)
d[n] = u[n] − u[n−1]
```

`d` 的边缘分布仍是三角（两个独立均匀之差），所以 Lipshitz 条件仍满足；但它的功率谱是
`|2 sin(πf/fs)|²`——总功率不变，能量从人耳敏感的中低频挪到高频。
实测 A 计权 **−100.37 dB(A)**，比平坦 TPDF 的 −98.76 好 1.6 dB，代价是**一行代码 + 一个变量**。

**结论：默认用 HP-TPDF。** 两个声道必须用**独立的随机序列**（共用会让 dither 变成相关的
单声道分量，在中央成像里可闻）。

### 2.3 噪声整形：**默认关掉**（这是本节最重要的结论）

我按 Gerzon–Craven 的正统做法自己设计并实测了一族整形器：以听觉绝对阈（Terhardt 近似
`ATH(f) = 3.64 f^-0.8 − 6.5·exp(−0.6(f−3.3)²) + 1e-3·f⁴`，f 单位 kHz）取倒数作为加权谱 `S(f)`，
对 `S` 的自相关跑 Levinson-Durbin 得到阶数 `p` 的**首一最小相位** NTF `A(z)`，
误差反馈系数 `c_i = −a_i`。`span` = 允许使用的 ATH 动态范围（dB）。

实测（HP-TPDF + 整形，997 Hz @−6 dBFS）：

| 整形器 | 不计权底噪 | **A 计权** | NTF 最大提升 | NTF @1k | NTF @4k |
|---|---:|---:|---:|---:|---:|
| 无（HP-TPDF） | −96.34 | **−100.37** | 0 | 0 | 0 |
| o2 span12 | −94.24 | −99.98 | +3.59 | −6.42 | −4.05 |
| o3 span18 | −92.27 | −98.43 | +5.64 | −6.91 | −11.22 |
| o3 span24 | −89.57 | −96.86 | +9.60 | −9.57 | −14.01 |
| o5 span30 | −86.85 | −94.20 | +12.13 | −9.94 | −17.35 |
| (1−z⁻¹)² | −88.53 | −95.06 | +12.0 | −33.9 | −22.0 |

**每一个整形器的 A 计权底噪都比不整形更差。** 原因是物理的：44.1 kHz 只有 20–22.05 kHz
这 2 kHz 的"垃圾桶"，而 A 计权在 20 kHz 处只衰减约 −9 dB，往那儿倒噪声几乎白倒。
（若改用 ATH 加权评价，9 阶整形能做到 −128 vs −105，看起来赢 23 dB——但那等于假设
16–22 kHz 完全听不见。选哪个加权就得到哪个结论，这正是整形争议的根源。）

**工程判断**：目标设备是 HomePod（智能音箱，常规室内声压级）。−96 dBFS 的平坦底噪在任何
现实听音条件下都低于房间本底 30 dB 以上。噪声整形在这里是**纯风险无收益**：
它抬高总噪声功率、把能量堆到 18–22 kHz（可能与 HomePod 内部 DSP/DAC 产生互调）、
反馈环还需要防饱和逻辑。

**所以：默认 `NoiseShaping = Off`（只用 HP-TPDF）。** 保留一个可选的 2/3 阶开关给想折腾的用户，
系数就用下面这组（我实测出来的，不是抄的）：

```
order 2, span 18 :  NTF a = 1, −1.0054528188, +0.3755397710
                    c     =    +1.0054528188, −0.3755397710
order 3, span 18 :  NTF a = 1, −0.9034856487, +0.1025375847, +0.2715216281
                    c     =    +0.9034856487, −0.1025375847, −0.2715216281
order 3, span 24 :  NTF a = 1, −1.3277479633, +0.6835433180, −0.0103242001
                    c     =    +1.3277479633, −0.6835433180, +0.0103242001
最简 2 阶 (1−z⁻¹)² : c = +2, −1        （极简、绝对稳定，但 A 计权 −95.06，比不整形差）
```

（**不要**从记忆里默写 Lipshitz E-weighted 或 SoX `shibata` 的系数——那类表我没法在这里核对，
写进去就是编造。要用就去 SoX 源码 `src/dither.c` 抄，并**用 §9 的脚本实测一遍**再采信。）

### 2.4 削幅保护（clipping）

**float32 可以 > 1.0**，两个来源：
1. WASAPI 共享模式的混音在 float 域进行，多路流相加 + APO 效果可以超过 ±1.0；
2. **重采样本身会产生过冲**。理论上界 = 各相位系数的 L1 范数最大值，实测 **2.6015 = +8.30 dB**。

实测真实信号的过冲：

```
0 dBFS 997 Hz 正弦   → 峰值 1.000000  (+0.000 dBFS)
0 dBFS 19 kHz 正弦   → 峰值 0.999996  (−0.000 dBFS)
0 dBFS 1 kHz 方波    → 峰值 1.276257  (+2.119 dBFS)
满幅白噪声           → 峰值 1.635812  (+4.275 dBFS)
```

也就是说：**正常音乐没问题，但"响度战争"母带（削平成准方波）过完重采样会真的超 +2…+3 dBFS。**

策略（按推荐度）：
- **默认**：在 float 域硬限幅到 ±1.0，并**统计削幅样本数**暴露到 UI/日志（`ClippedSamples`）。
  对绝大多数内容削幅数恒为 0。
- **可选 `TruePeakSafe`**：整条链路前置 −3 dB 增益（或 §2.6 的前瞻限幅器）。
- 千万**不要**用 `x * 32767` 来"避免削幅"——那是把整个信号衰减 0.00026 dB 换一个心理安慰，
  同时把 −1.0 映射成 −32767 破坏了对称满刻度。正确做法见下。

### 2.5 正确的顺序（不要搞错）

```
①  多声道下混（float，§5）
②  重采样（float64 累加 → float32/double 输出）      ← 必须在量化前
③  可选 音量/增益
④  硬限幅到 [−1.0, +1.0]（float 域）                  ← 必须在 dither 前
⑤  × 32768                                            ← 转到 LSB 单位
⑥  减去噪声整形反馈（如启用）
⑦  加 dither（HP-TPDF，LSB 单位）
⑧  round-half-away-from-zero → 整数
⑨  clamp 到 [−32768, +32767]                          ← 整形/dither 可能再顶出去
⑩  更新整形误差历史（把 ⑨ 后的实际误差喂回去，并夹到 ±2 LSB 防止发散）
⑪  byteswap → 大端 s16，交错 L,R
```

**为什么 ④ 在 ⑦ 前**：dither 加在削幅之后，保证削幅本身也被 dither 覆盖，且不会因为
dither 把一个刚好 1.0 的样本推到 32768.4 而在 ⑨ 处产生一个未被 dither 的硬截断。
**为什么 ⑨ 之后还要 ⑩ 的夹紧**：整形环把"削幅误差"（可能上千 LSB）反馈回去会瞬间发散成
啸叫。夹到 ±2 LSB 是标准做法。

**为什么 ×32768 而不是 ×32767**：`−1.0 → −32768`（精确满刻度），`+1.0 → 32768 → clamp 32767`。
这是 libsndfile / 绝大多数专业工具的约定，正负满刻度只差 1 LSB（−90 dB 的直流非对称，无关紧要），
但换来了 −1.0 的精确表示和一个乘法常数就是 2^15 的好处。

---

## 3. 时钟漂移

### 3.1 先把问题定义对（很多人这里想错）

在 AirPlay/RAOP 的 NTP 模式里，**我们是时间主**：我们跑 timing server（spec §5.1）应答
receiver 的时间请求，并每秒发 sync 包声明 `rtptime ↔ NTP` 的映射（spec §5.2）。
HomePod 自己会做自适应重采样来跟随我们的时间线。

**所以我们不需要知道 HomePod 的晶振有多少 ppm。** 真正要解决的漂移是**本机内部的两个时钟**：

| 时钟 | 谁在用 | 典型误差 |
|---|---|---|
| **声卡采样时钟**（驱动 WASAPI 捕获） | 决定我们**收到**多少帧 | 消费级 ±20…±100 ppm |
| **QPC 单调时钟**（驱动 pacing 与 NTP 时间戳） | 决定我们**发出**多少帧 | 通常 <±10 ppm（TSC 校准后） |

两者之差 `ε` 让「重采样输出」和「pacer 消费」之间的队列单调涨/落：

```
ε =  10 ppm → 1 小时漂  1587 帧 =  36 ms
ε =  50 ppm → 1 小时漂  7938 帧 = 180 ms
ε = 100 ppm → 1 小时漂 15876 帧 = 360 ms
```

不管的话：队列见底 → 只能补静音/重复包（爆音）；队列涨爆 → 延迟越来越大直到 OOM 或强制丢弃。

### 3.2 怎么测漂移（两路，都要）

**A. 前馈（快、准、首选）——WASAPI 自己告诉你**

`IAudioCaptureClient::GetBuffer` 的后两个出参（**已在 MS Learn 上核对过**）：

```cpp
HRESULT GetBuffer(BYTE **ppData, UINT32 *pNumFramesToRead, DWORD *pdwFlags,
                  UINT64 *pu64DevicePosition,   // 该包第一帧的流内位置，单位：帧
                  UINT64 *pu64QPCPosition);     // 设备记录该帧时的性能计数器，
                                                // 单位：100 ns（= 10^7 · t / QPF，已换算好）
```

对滑动窗口内的 `(qpc_100ns, devicePos)` 点对做**最小二乘直线拟合**，斜率就是设备真实采样率：

```
R̂ [frames/s] = slope(devicePos vs qpc_seconds)
ε̂ = R̂ / fs_in_nominal − 1
```

精度：60 s 窗、48 kHz，devicePosition 的 1 帧量化 → `1/(48000·60) = 0.35 ppm`；QPC 100 ns
量化可忽略。**30–60 秒就能拿到 <1 ppm 的估计**，比反馈环快一个量级。

必须处理的失效：
- `pdwFlags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR` → 该点对无效，丢弃。
- `pdwFlags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY` → 发生了 glitch，`devicePosition` 会跳。
  **清空回归窗口重新开始**，并且不要把这次跳变算进队列误差里。
- `AUDCLNT_S_BUFFER_EMPTY` / 长时间无包（loopback 在完全无音频播放时可能根本不投递包，
  **[未验证：具体 Windows 版本行为]**）→ 冻结 PI 积分器，见 §3.5。

**B. 反馈（慢、兜底）——队列水位长期趋势**

在 packetizer 输入侧测队列帧数 `q`（定速 pacer 架构），或测时间线误差 `d`（推送直发架构，见 §3.4a）。它是漂移的**积分**，任何前馈没覆盖的误差
（pacer 抖动、QPC 本身的误差、重采样步进的舍入）最终都会体现在 `q` 的长期斜率上。

### 3.3 异步重采样：把比值做成可微调分数

§1 的引擎已经天然支持——**只改 `step`，表一个字节都不用动**：

```
step = (fs_in / fs_out) * (1 + trim)          # trim 无量纲，量级 1e-4
```

`trim > 0` → 每个输出样本多消耗输入 → 输出率降低 → 队列上升被抑制。
输出率 ≈ `fs_out · (1 + ε − trim)`，所以**稳态时 `trim = ε`**。

**不需要 Farrow 结构**。Farrow（多项式插值多相）是为"相位表放不下"的嵌入式场景准备的；
在 PC 上一张 966 KiB 的表 + 线性相位插值已经做到 −135 dBc，比 3 阶 Farrow 更好且更简单。
实测 trim 对音质的影响（15 kHz 音调，Pf=1176 float32 表）：

```
trim    +0 ppm → 杂散 −138.65 dBc
trim   +50 ppm → 杂散 −135.77 dBc
trim   −50 ppm → 杂散 −135.79 dBc
trim  +200 ppm → 杂散 −135.79 dBc
trim +2000 ppm → 杂散 −135.79 dBc
```

即：**只要相位插值真的在跑，杂散就稳定在 −135.8 dBc，与 trim 大小无关。**

**音高可闻性**（这是很多人担心的点，实际不用担心）：

```
trim = 100 ppm → 0.173 音分
trim = 500 ppm → 0.865 音分
```

稳态音高辨别阈（JND）大约 5–10 音分，我们比它低一个数量级。真正需要限制的是
**变化率**（快速变化会产生 FM 边带），所以加一个 `20 ppm/s` 的斜率限制即可。

**限幅**：`|trim| ≤ 500 ppm`（`TrimMaxPpm`）。同时对积分器做 anti-windup：只有当未饱和时
才累加积分。

### 3.4 PI 控制环（含实测参数）

状态方程（`q` 帧，`e = q − q_target`）：

```
dq/dt = fs_out · (ε − trim)
trim  = ε̂_ff + Kp·e + Ki·∫e dt
```

线性化后是标准二阶：`ωn = sqrt(fs_out · Ki)`，`ζ = fs_out · Kp / (2 ωn)`。

**推荐参数**：`ωn = 2π / 200 s = 0.0314159 rad/s`，`ζ = 1.0`（临界阻尼）

```
Ki = ωn² / fs_out = 2.23801e-8      // 每帧每秒
Kp = 2ζωn / fs_out = 1.42476e-6     // 每帧   （≈ 62.8 ppm 每 ms 队列误差）
q_target = 4410 帧 (100 ms)
队列测量先过 EWMA，τ = 2 s
trim 限幅 ±500 ppm，斜率限 ±20 ppm/s
控制周期 T = 一个包 = 352/44100 = 7.98 ms
```

**实测仿真结果**（1 小时，`drift.py`）：

| 场景 | 队列极值(帧) | 300 s 后波动 | 收敛 trim |
|---|---|---|---|
| ε=+80 ppm 阶跃，Tn=100 s | 4410 … 4433 | 0.00 ms p-p | +80.00 ppm |
| ε=+80 ppm 阶跃，**Tn=200 s** | 4410 … **4453**（+43 帧 = 1 ms） | 0.00 ms p-p | +80.00 ppm |
| ε=+80 ppm 阶跃，Tn=400 s | 4410 … 4495 | 0.21 ms p-p | +80.00 ppm |
| ε=−120 ppm | 4345 … 4410 | 0.00 ms | −120.00 ppm |
| ε 从 0 线性升到 +150 ppm（1 h） | 4410 … 4412 | 0.00 ms | +150.00 ppm |
| ε 在 t=600 s 阶跃到 +90 ppm | 4410 … 4459 | 1.11 ms | +90.00 ppm |
| ε=+80 ppm + 队列 3 ms RMS 抖动 | 4403 … 4458 | 0.32 ms | +86.1 ppm |
| ε=+80 ppm + 前馈（30 s 后生效） | 4394 … 4453 | 0.00 ms | +80.00 ppm |

`ζ = 0.7 / 1.0 / 1.5` 都能工作（峰值 4464 / 4453 / 4442），**取 1.0**，不要欠阻尼。

**关键架构点：PI 环不负责初始填充。** 500 ppm 限幅下补 4410 帧要 200 s。正确做法是
**在 RECORD 之前把缓冲预填到 `q_target`**（我们完全控制流启动时机）。同理，任何 glitch 后的
再居中用 §3.5 的拼接一次性完成，而不是让 PI 慢慢爬。

### 3.4a 两种发送端架构下，环路是同一个（重要）

`docs/research/latency-budget.md` 主张 live 源**删掉发送端的 wall-clock pacing**，
改成「loopback 事件到 → 重采样 → 攒够 352 帧立即发」，队列里只留 1–2 包。
这和 §3.4 假设的「pacer 按 QPC 定速 + 100 ms 弹性队列」是两种架构。
**好消息：漂移环完全不用改，只换一个被测量。**

| 架构 | 谁定发包节奏 | 漂移的可观测量 | 目标值 |
|---|---|---|---|
| **A 定速 pacer** | QPC（每 7.98 ms 一包） | 队列帧数 `q` | `q_target = 4410`（100 ms） |
| **B 推送直发** | 声卡时钟（攒够就发） | **时间线误差** `d` | `d_target = 0`（或一个小常数） |

架构 B 的 `d` 定义（单位：帧，全部用 spec §5 的量）：

```
d = head_ts − ( ntp2ts(qpcNow(), 44100) − startTs + latency )
    ^^^^^^^                                          ^^^^^^^ = 66150
    我们已经发出去的时间戳走到哪了     按 QPC 算「现在应该发到哪」
```

`d > 0` = 发得比日程快（声卡偏快，HomePod 缓冲会涨）→ 需要 `trim` 变大（多消耗输入、少产出）。
`d < 0` = 发得慢，HomePod 缓冲会见底。

**两者的被控对象完全相同**：`dq/dt = fs_out·(ε − trim)` 和 `dd/dt = fs_out·(ε − trim)`，
都是同一个纯积分器。所以 §3.4 的 `Kp = 1.42476e-6`、`Ki = 2.23801e-8`、
`ωn = 2π/200 s`、`ζ = 1`、±500 ppm 限幅、20 ppm/s 斜率限、EWMA τ=2 s、
以及 §4.3 的 1 小时仿真断言，**一字不用改**，只是把 `Update()` 的第一个参数
从「队列帧数」换成「`d + d_target`」。

因此把 `DriftController.Update(queueFrames, dt)` 的第一个参数理解为
**「产出进度误差（帧）」** 更准确：架构 A 传队列水位，架构 B 传 `d`。
`TargetFrames` 架构 A 设 4410，架构 B 设 0。

架构 B 下的两个附加注意点：
1. **`d` 的量化噪声更大**：它只在整包边界更新（步进 352 帧），且受线程调度抖动影响。
   EWMA 的 τ 建议从 2 s 提到 **4 s**（环路带宽本来就 200 s，不敏感）。
2. **预填的含义变了**：架构 A 是「填满 100 ms 队列」；架构 B 是「让第一包的 `head_ts`
   与 `ntp2ts(now)` 精确对齐」，即 spec §5 的 `第 1 包 rtptime = 66150`，之后
   `head_ts += 352`——本来就是对的，不需要额外动作。

### 3.5 兜底：丢帧/补帧的可听代价

只在硬性欠载/溢出时使用（`q < 0.25·q_target` 或 `q > 4·q_target`）：

- **丢/补 1 帧**（22.7 µs）：单次几乎不可闻，但 100 ppm 需要 **4.41 帧/秒**，即每秒 4 次
  微不连续 → 在纯音/弦乐上会听到轻微"沙沙"。**不能当常态手段用**。
- **丢/补 1 个包**（352 帧 = 8 ms）：100 ppm 下每 **80 s** 一次。8 ms 的硬跳变是**明确可闻的
  咔哒声**，必须做交叉淡化。
- **推荐兜底实现**：
  1. 优先在**静音处**做：整包 `max|x| < −60 dBFS` 时直接丢弃/插入零包，完全不可闻。
  2. 否则做 **5 ms 等功率交叉淡化拼接**（`cos/sin` 或线性均可；5 ms = 220 帧）：
     从当前位置向后/向前找一个 ±2 ms 内的最佳匹配点（归一化互相关最大），
     在那里做淡化。这是 WSOLA 的极简版，单次事件基本不可闻。
  3. 无论哪种，**计数并上报** `SpliceEvents`。稳态下这个计数**必须恒为 0**——
     它不为 0 就说明 §3.4 的环没工作，去查日志，不要用兜底掩盖 bug。

**捕获停摆时的处理**（loopback 无音频播放）：
`q` 会一路掉到 0。此时必须：**冻结 PI 积分器**、**冻结前馈回归窗口**、向 pacer 喂数字静音包
（AirPlay 要求连续流，spec §4 结尾也是这么补零的）。恢复投递后重新预填并解冻。
否则积分器会 windup 到 −500 ppm，恢复瞬间产生一次可闻的音高滑移。

### 3.6 NTP 时间戳必须用 QPC 推

spec §5 的 NTP 时间戳如果每次都从系统墙钟算，w32time 的 slew（Windows 的时间同步会以
最多几百 ppm 的速率慢慢纠偏，也可能直接 step）会直接注入我们的 AirPlay 时间线，
表现为随机的、PI 环追不上的漂移。

**做法**：流启动时读一次系统时间得到 `unixEpoch0` 和当时的 `qpc0`，之后

```
ntpNow = toNtp(unixEpoch0 + (qpcNow − qpc0) / QPF)
```

这样 pacer、sync 包、timing 应答全部锚在同一个单调时钟上，与 §3.2 的 `pu64QPCPosition`
同源，漂移模型才自洽。

---

## 4. 端到端音质核对（可跑的验收方案）

### 4.1 期望指标（修正版）

> 任务书里给的 "THD+N < −95 dB" **在 16 bit 输出上做不到**，必须拆成两组指标。

**A 组：重采样器本身（float 进 float 出，量化前）** — 这才是衡量"链路有没有劣化"的地方

| 指标 | 门限 | 实测 |
|---|---|---|
| 频响 20 Hz–20 kHz | ±0.01 dB | **±0.00001 dB** |
| 通带纹波（原型） | ±0.001 dB | ±0.000008 dB |
| 阻带衰减 | < −110 dB | **−120.5 dB** |
| 单音杂散（总） | < −120 dBc | −136 … −146 dBc |
| 单音杂散（最大单根） | < −120 dBc | −141 … −153 dBc |
| 镜像/混叠（输入 >22.05 kHz） | < −110 dBFS | **−124 … −134 dBFS** |
| 44.1 kHz 直通 | 逐位一致 | ✓ `identical: True` |

**B 组：整条链路到 s16** — 被 16 bit 底噪限死，这是物理上限不是缺陷

| 指标 | 门限 | 实测（HP-TPDF，无整形） |
|---|---|---|
| THD（仅 2–11 次谐波） | < −110 dBc | **−117 … −125 dBc** |
| 底噪（不计权，20 Hz–22.05 kHz） | −96.3 ± 0.5 dBFS | −96.34 dBFS |
| 底噪（A 计权） | ≤ −100 dB(A) | −100.37 dB(A) |
| THD+N @ 0 dBFS 997 Hz | −93 ± 0.5 dBc | **−93.34 dBc** |
| THD+N @ −6 dBFS 997 Hz | −87 ± 0.5 dBc | **−87.32 dBc** |
| 削幅计数（正常音乐） | 0 | 0 |

### 4.2 测量方法上的坑

- **分析窗必须用超低旁瓣窗**。我一开始用 Hann 窗，主瓣泄漏把杂散测成 −61 dBc（假的）；
  换成 `np.kaiser(N, 25.0)` 并排除主峰 ±40 bin 后，同一份数据是 −147 dBc（真的）。
  Kaiser β=25 的旁瓣在 −280 dB 量级，测 −140 dB 的东西绰绰有余。
- **不要用整数 bin 对齐的技巧**：48000 → 44100 之后频率不可能同时落在两边的整数 bin 上。
  用低旁瓣窗 + 排除主瓣，简单可靠。
- 谐波要单独统计（在 `k·h` 附近 ±8 bin 求和），否则会被底噪淹没，看不出失真是否变差。
- **跳过启动瞬态**：至少丢掉前 `Kd + 2000` 个输出样本。

### 4.3 长跑测试（漂移）

在 CI 里跑纯仿真（不需要真机）：

```
给定 ε ∈ {−100, −50, 0, +50, +100} ppm（含 t=600 s 的阶跃），模拟 1 小时：
  断言 A: 稳态（>300 s）队列偏差 |q − q_target| < 100 帧
  断言 B: SpliceEvents == 0
  断言 C: |trim − ε| < 1 ppm（收敛正确性）
  断言 D: |d trim/dt| ≤ 20 ppm/s（斜率限生效）
```

真机侧的验收：连续播 2 小时，日志里 `SpliceEvents == 0`、`ClippedSamples == 0`（音乐源）、
`trim` 稳定在一个常数附近 ±3 ppm 内。

---

## 5. 多声道 / 单声道输入

WASAPI 共享模式给的是**设备混音格式**。若默认设备被配成 5.1/7.1，loopback 就会给 6/8 声道。
声道顺序由 `WAVEFORMATEXTENSIBLE.dwChannelMask` 决定，**按掩码 bit 从低到高交错**
（已在 MS Learn "Channel Mask" 页核对）：

| bit | 常量 | 值 | | bit | 常量 | 值 |
|---:|---|---|---|---:|---|---|
| 0 | `SPEAKER_FRONT_LEFT` (FL) | 0x1 | | 6 | `SPEAKER_FRONT_LEFT_OF_CENTER` (FLC) | 0x40 |
| 1 | `SPEAKER_FRONT_RIGHT` (FR) | 0x2 | | 7 | `SPEAKER_FRONT_RIGHT_OF_CENTER` (FRC) | 0x80 |
| 2 | `SPEAKER_FRONT_CENTER` (FC) | 0x4 | | 8 | `SPEAKER_BACK_CENTER` (BC) | 0x100 |
| 3 | `SPEAKER_LOW_FREQUENCY` (LFE) | 0x8 | | 9 | `SPEAKER_SIDE_LEFT` (SL) | 0x200 |
| 4 | `SPEAKER_BACK_LEFT` (BL) | 0x10 | | 10 | `SPEAKER_SIDE_RIGHT` (SR) | 0x400 |
| 5 | `SPEAKER_BACK_RIGHT` (BR) | 0x20 | | | | |

例：7.1 家庭影院 = `0x63F` → FL, FR, FC, LFE, BL, BR, SL, SR（8 声道，就是这个顺序）。

**下混矩阵（ITU-R BS.775，已查证：中置 −3 dB、环绕 −3 dB、LFE 丢弃）**：

```
c = 0.70710678  (−3 dB)

Lo = FL + c·FC + c·BL + c·SL + c·FLC + 0.5·BC
Ro = FR + c·FC + c·BR + c·SR + c·FRC + 0.5·BC
LFE : 丢弃（BS.775 里 LFE 是可选增强，立体声下混不含它）
```

（`FLC/FRC/BC` 在消费内容里基本不出现；`BC` 用 0.5 分给两边是常见做法，**[未查证到权威条款]**，
遇到再说。）

**单声道 → 立体声**：`L = R = x`，**增益 1.0，不衰减**。虽然功率上 +3 dB，
但所有主流播放器都是直接复制；衰减 3 dB 会让用户觉得"单声道文件音量小了"。

**>2 声道的削幅头空间**：`Lo` 的系数绝对值之和最坏是 `1 + 0.7071 + 0.7071 = 2.4142`（+7.66 dB）。
- 严格不削幅要整体乘 `0.4142`（−7.66 dB）——衰减太狠，不推荐。
- **推荐**：系数不缩放，直接进 §2.4 的硬限幅 + 削幅计数。
- 若 `ClippedSamples` 明显非零，再给多声道路径挂 **−3 dB**（`0.70795`）的固定头空间。
- 2 声道路径（99% 的情况）**不加任何头空间**，保持无损。

---

## 6. 为什么不需要 ALAC

1. **AirPlay 2 原生收裸 PCM**。spec §1 SETUP #2 的 `audioFormat = 0x800`（PCM 44100/16/2）、
   `ct = 1`（裸 PCM），HomePod 直接吃。ALAC 是 AirPlay 1 时代的默认，不是必需。
2. **裸 PCM 本身就是无损**，ALAC 也是无损。用 ALAC 唯一的收益是**码率**，音质**完全相同**
   （逐位相同）。既然带宽不是问题（§7），引入一个几百行、易出错的编码器是纯负收益。
3. ALAC **不减少包数**，只减少每包字节数：仍然是 `44100/352 = 125.28 包/秒`。
   丢包的主要成因是 Wi-Fi 干扰/竞争造成的**整包丢失**，与包长的关系是次要的。
4. 真正的丢包对策 spec 里已经有了：**保留最近 1000 个完整已发包，响应 `0x80,0xD5` 重传请求**
   （spec §4）。1000 包 = 8 秒历史 = 1.44 MB 内存，先把这个做扎实。

**ALAC 编码复杂度评估**（如果将来真要做）：自适应 FIR 预测器（每块自选阶数与系数）+
Rice/Golomb 熵编码 + 块头。参考实现 `alac` (Apple 开源)、`ffmpeg/libavcodec/alacenc.c`。
纯 C# 重写约 600–900 行，编码开销对 44.1k 立体声约几个百分点单核。**[编码器行数与 CPU 为估计值，未实测]**
典型压缩率 50–70%。**结论：v1 不做；只有在真机上确认丢包与包长相关时才考虑。**

---

## 7. 带宽与 MTU（实测算术）

```
音频净荷        44100 × 2ch × 16bit         = 1.411200 Mbit/s
包速率          44100 / 352                 = 125.2841 包/s
UDP 净荷        1444 B (12 RTP + 1408 密文 + 16 tag + 8 nonce)  → 1.4473 Mbit/s
+ UDP 头 8B     1452 B                                          → 1.4553 Mbit/s
+ IPv4 头 20B   1472 B                                          → 1.4753 Mbit/s
+ IPv6 头 40B   1492 B                                          → 1.4954 Mbit/s
+ 以太网 14B    1486 B                                          → 1.4894 Mbit/s
```

1.48 Mbit/s：即使 802.11n 2.4 GHz 单流也是 20+ Mbit/s 实效，**吞吐不是瓶颈**。
风险是突发干扰与信道竞争造成的整包丢失，靠重传机制而不是靠降码率解决。

**⚠️ MTU 卡边**：IPv4 数据报总长 **1472 B**，而标准 MTU 1500 → **只剩 28 B 余量，一分不多**。
任何降低路径 MTU 的东西（VPN、PPPoE、某些虚拟交换机、隧道）都会让每个音频包**分片**，
而分片会把丢包率**放大**（丢任一片 = 整包丢）。

实现要求：
- 音频 socket 上设置 **DF（Don't Fragment）** 并处理 `EMSGSIZE`/`WSAEMSGSIZE`；
  发不出去就提示用户"网络路径 MTU 过小"，比静默分片好得多。
- 优先走 IPv4；IPv6 的 1492 B 仍然在 1500 内但余量更小。
- 若确实遇到小 MTU 环境，**降 `spf`（每包帧数）** 比上 ALAC 更直接有效
  ——但 `spf=352` 是 spec 声明值，改它要在 SETUP #2 里同步改，**[未在真机验证过非 352 的 spf]**。

---

## 8. 实测结果原始输出（复现用）

```
=== 原型滤波器 (L=147, K=192, A=120, fp=20000, fst=22050) ===
taps 28224   sum 147.0
passband 0..20000 Hz ripple : +0.000008 / -0.000008 dB
stopband >= 22050 Hz  peak  : -120.45 dB
|H| @20000 = +0.000007 dB  @22050 = -122.535 dB  @24000 = -131.01 dB
每相位 DC 和 : min 0.9999999694  max 1.0000000568

=== 端到端 48k float32 -> 44.1k s16 (HP-TPDF, 无整形) ===
  997.0Hz @ -6.0 dBFS: THD+N  -87.32 dBc | THD only -117.46 dBc | noise -87.33 dBc
  997.0Hz @ -0.0 dBFS: THD+N  -93.34 dBc | THD only -124.47 dBc | noise -93.35 dBc
 9997.0Hz @ -6.0 dBFS: THD+N  -87.31 dBc | THD only -125.17 dBc | noise -87.31 dBc

=== 频响（重采样器，float 域）===
   20 Hz -0.00000 | 50 -0.00000 | 100 -0.00000 | 1000 -0.00000 | 5000 -0.00000
 10000 -0.00000 | 15000 -0.00000 | 18000 +0.00000 | 19000 -0.00000 | 19500 +0.00000
 20000 -0.00001 dB      worst 20Hz-20kHz: 0.00001 dB

=== 镜像/混叠（输入音调高于 22.05 kHz）===
  in 22100 Hz -> peak out 22000.2 Hz at -133.79 dBFS
  in 22500 Hz -> peak out 21599.8 Hz at -124.14 dBFS
  in 23000 Hz -> peak out 19100.0 Hz at -132.89 dBFS
  in 23900 Hz -> peak out 20200.2 Hz at -130.35 dBFS

=== 44.1 kHz 直通逐位一致（关 dither）===
  identical: True   maxdiff: 0

=== 重采样过冲（±1.0 有界输入）===
  理论上界 = max L1 范数 = 2.601466 = +8.304 dB
  0dBFS 997Hz 正弦  1.000000 (+0.000 dBFS)
  0dBFS 19k  正弦  0.999996 (-0.000 dBFS)
  0dBFS 1kHz 方波  1.276257 (+2.119 dBFS)
  满幅白噪声       1.635812 (+4.275 dBFS)
```

---

## 9. 脚本

### 9.1 `tools/gen_resampler_coeffs.py` — 系数生成 + 金标向量

同一份代码既是**离线验证器**，也是**给 C# 单测生成 golden vector 的工具**。
C# 运行时自己建表（§1.7），这个脚本只负责证明 C# 建的表是对的。

```python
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
```

### 9.2 `tools/audio_chain_acceptance.py` — 验收测试

```python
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
```

---

### 9.3 两个脚本都已落盘并跑通

```
	ools\gen_resampler_coeffs.py
	oolsudio_chain_acceptance.py
```

```
> python tools/gen_resampler_coeffs.py --verify
fs_in=32000  ... spur -132.4 dBc   Kd=192  table= 883 KiB
fs_in=44100  bypass
fs_in=48000  prototype ripple ±0.000008 dB, stopband -120.45 dB
             997Hz -141.9 / 15k -135.8 / 19k -134.9 dBc (trim +137.3 ppm)
             Kd=210  table= 966 KiB
fs_in=88200  ... -146.9 dBc   Kd=384  table=1766 KiB
fs_in=96000  ... -145.0 dBc   Kd=418  table=1922 KiB
fs_in=192000 ... -149.5 dBc   Kd=836  table=3844 KiB

> python tools/audio_chain_acceptance.py
... (见 §8 的数字)
ALL PASS
```

只依赖 numpy（本机 1.26.4），**不需要 scipy**（Kaiser 窗用 `np.kaiser`，贝塞尔用 `np.i0`）。
Windows 控制台跑的话中文提示可能显示成乱码（GBK 代码页），断言不受影响；
要看清就 `chcp 65001` 或 `PYTHONIOENCODING=utf-8`。

---

## 10. 三个必踩的坑（血泪版）

### 坑 1：相位表少建一行 → 杂散从 −138 dBc 变成 −19 dBc

我在实现相位主序表时按直觉写了 `p = 0 … Pf−1`，插值右端点用 `tab[(ip+1) % Pf]`。
看起来天经地义：相位是周期的嘛。**错了。**

`tab[Pf]`（相位 = 1.0）不等于 `tab[0]`（相位 = 0），它等于 **`tab[0]` 整体右移一个样本**。
用 `% Pf` 回绕就是把整整一个输入样本的延迟丢了。

发生频率：名义 48→44.1 下，`frac` 每 147 个输出回到 0 一次，而 double 累加会让它偶尔变成
`0.99999999999` → `ip = Pf−1`、`w ≈ 1` → 触发回绕 → **约 1/147 的输出样本错位整整一个样本**。

症状特征很好认：**杂散谱线全部落在 `44100/147 = 300 Hz` 的整数倍上**（我实测到的最强几根：
3300 / 6900 / 10200 / 13500 / 17100 / 20400 Hz，全部 −42.5 dBc）。

修法：表建 `Pf+1` 行，`tab[Pf][k] = h_c((k − Kd/2 + 1) − 1.0)`（就是同一个公式把 `p` 取到 `Pf`），
插值直接 `tab[ip+1]`，不取模。另外**位置累加器用 `(long posInt, double posFrac ∈ [0,1))` 两段式**，
不要用单个 double，从源头避免 `frac` 在 0/1 边界抖动。

### 坑 2：`THD+N < −95 dB` 在 16 bit 上不存在

TPDF dither 的总误差方差是 `q²/4`，`q = 1/32768`：

```
噪声 RMS = q/2 = 1.526e-5  →  −96.32 dBFS（相对满幅 1.0）
                          →  −93.30 dB （相对满幅正弦 RMS 0.7071）
```

实测：0 dBFS 音调 THD+N = **−93.34 dBc**，−6 dBFS 音调 = **−87.32 dBc**。
这不是链路劣化，这是 16 bit 的定义。写 CI 门限时**必须**按 §4.1 拆成
「A 组 float 域测链路 / B 组 s16 域测底噪」，否则你会去优化一个不存在的问题。

顺带：**分析窗用 Hann 会骗你**。同一份数据 Hann 窗测出 −61 dBc，Kaiser(β=25) 测出 −147 dBc。
差的 86 dB 全是主瓣泄漏。

### 坑 3：噪声整形在 44.1 kHz 下（按 A 计权）是负收益

我测了 20 个整形器（2–9 阶 × 4 档激进度 + 经典 `(1−z⁻¹)²`）：
**没有一个的 A 计权底噪好过什么都不整形的 HP-TPDF（−100.37 dB(A)）。**
最好的整形器（2 阶 span12）是 −99.98 dB(A)，还差 0.4 dB；激进的是 −94.2 dB(A)，差 6 dB。

物理原因：44.1 kHz 只有 20–22.05 kHz 这 2 kHz 可以倒噪声，而 A 计权在那里只衰减 −9 dB。
（换 ATH 加权评价会得出相反结论，因为 ATH 认为 18 kHz 以上完全听不见——**选哪把尺子就得到
哪个结论**，这正是这个话题吵了 30 年的原因。）

对一台智能音箱来说，稳妥选择是**不整形**：底噪更低、代码更少、没有反馈环发散风险。
真要给用户一个开关，用 §2.3 里我实测过的那几组系数，别默写记忆里的 Lipshitz/shibata 表。

---

## 11. C# 类设计（可直接抄）

放在 `src/HomePodCast.Audio/`。全部纯 .NET，无第三方依赖（NAudio 只在捕获层用，DSP 层不用）。

### 11.1 `ResamplerBank` — 系数表（启动时构建一次）

```csharp
namespace HomePodCast.Audio;

/// <summary>
/// 相位主序重采样滤波器组。表在构造时按 (fs_in, Pf, K, A) 现场生成，
/// 摊平成一维 float[(Pf+1)*Kd]，第 p 行起点 p*Kd。
/// 第 Pf 行 == 第 0 行右移一个样本（相位插值右端点），少了这行会有整样本错位。
/// 线程安全：构造后只读。
/// </summary>
public sealed class ResamplerBank
{
    public const double FsOut = 44100.0;

    public int    SampleRateIn { get; }
    public int    PhaseCount   { get; }   // Pf
    public int    TapCount     { get; }   // Kd
    public float[] Table       { get; }   // 长度 (Pf+1)*Kd
    public double PassbandHz   { get; }
    public double StopbandHz   { get; }

    public ResamplerBank(int sampleRateIn, int phaseCount = 1176,
                         int tapsPerOutput = 192, double stopbandDb = 120.0)
    {
        if (sampleRateIn <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRateIn));
        SampleRateIn = sampleRateIn;
        PhaseCount   = phaseCount;

        double fLim = Math.Min(sampleRateIn, FsOut) / 2.0;
        PassbandHz  = Math.Min(20000.0, 0.91 * fLim);
        StopbandHz  = fLim;

        double g    = Math.Min(1.0, FsOut / sampleRateIn);
        double fcN  = 0.5 * (PassbandHz + StopbandHz) / sampleRateIn;   // cycles/input-sample
        int    Kd   = (int)Math.Ceiling(tapsPerOutput / g);
        if ((Kd & 1) != 0) Kd++;
        TapCount    = Kd;

        double beta = KaiserBeta(stopbandDb);
        double i0b  = BesselI0(beta);
        double halfK = tapsPerOutput / 2.0;

        var tab = new float[(phaseCount + 1) * Kd];
        var row = new double[Kd];
        for (int p = 0; p <= phaseCount; p++)              // <<< 注意是 <= 
        {
            double sum = 0.0;
            for (int k = 0; k < Kd; k++)
            {
                double tau = (k - Kd / 2.0 + 1.0) - (double)p / phaseCount;
                double a   = g * tau;
                double v;
                if (Math.Abs(a) > halfK) v = 0.0;
                else
                {
                    double r  = Math.Min(1.0, Math.Abs(a) / halfK);
                    double w  = BesselI0(beta * Math.Sqrt(Math.Max(0.0, 1.0 - r * r))) / i0b;
                    v = Sinc(2.0 * fcN * tau) * w;
                }
                row[k] = v; sum += v;
            }
            double inv = 1.0 / sum;                        // 每相位 DC 增益归一为 1
            int off = p * Kd;
            for (int k = 0; k < Kd; k++) tab[off + k] = (float)(row[k] * inv);
        }
        Table = tab;
    }

    /// <summary>归一化 sinc：sin(pi x)/(pi x)。</summary>
    private static double Sinc(double x)
    {
        if (x == 0.0) return 1.0;
        double px = Math.PI * x;
        return Math.Sin(px) / px;
    }

    /// <summary>Kaiser 经验公式，A = 阻带衰减 dB。</summary>
    public static double KaiserBeta(double a) =>
        a > 50.0  ? 0.1102 * (a - 8.7)
      : a >= 21.0 ? 0.5842 * Math.Pow(a - 21.0, 0.4) + 0.07886 * (a - 21.0)
      :             0.0;

    /// <summary>第一类零阶修正贝塞尔函数（级数展开，double 精度下 ~30 项收敛）。</summary>
    public static double BesselI0(double x)
    {
        double sum = 1.0, term = 1.0, half = x * 0.5;
        for (int k = 1; k < 64; k++)
        {
            term *= (half / k) * (half / k);
            sum  += term;
            if (term < sum * 1e-17) break;
        }
        return sum;
    }
}
```

### 11.2 `PolyphaseResampler` — 流式、可变比率、立体声

```csharp
using System.Numerics;

namespace HomePodCast.Audio;

/// <summary>
/// 立体声流式重采样器：任意 fs_in -> 44100，比率可在运行时用 ppm 微调（漂移校正）。
/// 内部保存交错的 float 历史缓冲；位置用 (long posInt, double posFrac) 两段式累加，
/// 避免长时间运行的精度损失和 frac 在 0/1 边界抖动（见坑 1）。
/// 单线程：只能从一个线程调用。
/// </summary>
public sealed class PolyphaseResampler
{
    private readonly ResamplerBank _bank;
    private readonly int  _kd, _half, _pf;
    private readonly bool _bypass;
    private readonly double _nominalStep;

    private float[] _buf;          // 交错 L,R
    private long    _bufBase;      // _buf[0] 对应的绝对输入帧索引
    private int     _count;        // _buf 中有效帧数
    private long    _posInt;
    private double  _posFrac;
    private double  _step;
    private readonly float[] _coef;

    public double TrimPpm { get; private set; }

    public PolyphaseResampler(ResamplerBank bank)
    {
        _bank   = bank;
        _kd     = bank.TapCount;
        _half   = _kd / 2;
        _pf     = bank.PhaseCount;
        _bypass = bank.SampleRateIn == 44100;
        _nominalStep = bank.SampleRateIn / ResamplerBank.FsOut;
        _step   = _nominalStep;
        _coef   = new float[_kd];
        _buf    = new float[Math.Max(_kd * 4, 8192) * 2];
        _bufBase = 0; _count = 0;
        _posInt = _half; _posFrac = 0.0;   // 第一个输出需要 [posInt-half+1, posInt+half]
    }

    /// <summary>设置漂移微调（ppm）。正值 = 消耗更多输入 = 输出率降低 = 队列上升被抑制。</summary>
    public void SetTrimPpm(double ppm)
    {
        TrimPpm = Math.Clamp(ppm, -500.0, 500.0);
        _step   = _nominalStep * (1.0 + TrimPpm * 1e-6);
    }

    /// <summary>剩余可产生的输出帧数（不追加输入的前提下）。</summary>
    public int Available =>
        _bypass ? _count
                : (int)Math.Max(0, ((_bufBase + _count - 1 - _half) - PosDouble) / _step + 1);

    private double PosDouble => _posInt + _posFrac;

    /// <summary>
    /// 追加输入（交错 float32 立体声，长度 = frames*2），把能产生的输出写进 dst。
    /// 返回写入 dst 的帧数。dst 长度必须 >= 预估输出帧数*2（用 Available 预判或给足容量）。
    /// </summary>
    public int Process(ReadOnlySpan<float> src, int frames, Span<float> dst)
    {
        Append(src, frames);
        if (_bypass)
        {
            int n = Math.Min(_count, dst.Length / 2);
            _buf.AsSpan(0, n * 2).CopyTo(dst);
            Consume(n);
            return n;
        }

        var tab = _bank.Table;
        int outFrames = 0, cap = dst.Length / 2;
        long lastUsable = _bufBase + _count - 1 - _half;   // posInt 最大可取值

        while (outFrames < cap && _posInt <= lastUsable)
        {
            double fq = _posFrac * _pf;
            int    ip = (int)fq;
            float  w  = (float)(fq - ip);
            int    o0 = ip * _kd;

            if (w == 0f)
            {
                tab.AsSpan(o0, _kd).CopyTo(_coef);
            }
            else
            {
                int o1 = o0 + _kd;                          // 合法：表有 Pf+1 行
                for (int k = 0; k < _kd; k++)
                    _coef[k] = tab[o0 + k] + w * (tab[o1 + k] - tab[o0 + k]);
            }

            int b = (int)(_posInt - _half + 1 - _bufBase) * 2;
            double accL = 0.0, accR = 0.0;
            for (int k = 0; k < _kd; k++, b += 2)
            {
                double c = _coef[k];
                accL += c * _buf[b];
                accR += c * _buf[b + 1];
            }
            dst[outFrames * 2]     = (float)accL;
            dst[outFrames * 2 + 1] = (float)accR;
            outFrames++;

            _posFrac += _step - Math.Floor(_step);
            _posInt  += (long)Math.Floor(_step);
            if (_posFrac >= 1.0) { _posFrac -= 1.0; _posInt++; }
        }

        // 丢掉不会再用到的历史
        long keepFrom = _posInt - _half + 1;
        Consume((int)Math.Max(0, Math.Min(_count, keepFrom - _bufBase)));
        return outFrames;
    }

    private void Append(ReadOnlySpan<float> src, int frames)
    {
        if (frames == 0) return;
        if ((_count + frames) * 2 > _buf.Length)
            Array.Resize(ref _buf, Math.Max((_count + frames) * 2, _buf.Length * 2));
        src[..(frames * 2)].CopyTo(_buf.AsSpan(_count * 2));
        _count += frames;
    }

    private void Consume(int frames)
    {
        if (frames <= 0) return;
        int rem = _count - frames;
        if (rem > 0) Array.Copy(_buf, frames * 2, _buf, 0, rem * 2);
        _count = rem; _bufBase += frames;
    }
}
```

> **SIMD 提示**：把内层两个点积换成 `Vector<float>` 累加即可（`_coef` 和 `_buf` 都是连续 float）。
> 但先别做——27.8 Mflop/s 标量都跑得动，先把正确性和测试立住。
> 若要 SIMD，注意 double 累加要拆成 `Vector<float>` 部分和 + 最后一次 double 归约，或者
> 直接用 `Vector<double>` 展开，别为了 SIMD 把累加降成 float32（会丢 §1.6 的余量）。

### 11.3 `Dither` — HP-TPDF + 可选整形 + 量化 + 大端输出

```csharp
using System.Buffers.Binary;

namespace HomePodCast.Audio;

public enum DitherMode { None, Tpdf, HighPassTpdf }

/// <summary>
/// float -> s16 大端。顺序严格按规格 §2.5：clip -> ×32768 -> 整形反馈 -> dither
/// -> round -> clamp -> 反馈误差(夹紧) -> byteswap。
/// 两个声道使用独立的随机流（共用会让 dither 变成可闻的中央相关分量）。
/// 单线程。
/// </summary>
public sealed class Dither
{
    // §2.3 实测系数；默认不启用整形（Shaper = null）。
    public static readonly double[] Shaper2ndOrder = {  1.0054528188, -0.3755397710 };
    public static readonly double[] Shaper3rdOrder = {  0.9034856487, -0.1025375847, -0.2715216281 };
    public static readonly double[] ShaperSimple   = {  2.0,          -1.0 };   // (1-z^-1)^2

    private readonly DitherMode _mode;
    private readonly double[]?  _c;
    private readonly Random     _rngL, _rngR;
    private readonly double[]   _histL, _histR;
    private double _prevUL, _prevUR;              // HP-TPDF 的 u[n-1]

    public long ClippedSamples { get; private set; }

    public Dither(DitherMode mode = DitherMode.HighPassTpdf, double[]? shaper = null, int seed = 0)
    {
        _mode = mode; _c = shaper;
        int n = shaper?.Length ?? 0;
        _histL = new double[Math.Max(n, 1)];
        _histR = new double[Math.Max(n, 1)];
        _rngL = seed == 0 ? new Random() : new Random(seed);
        _rngR = seed == 0 ? new Random() : new Random(seed ^ 0x5DEECE66);
        _prevUL = _rngL.NextDouble() - 0.5;
        _prevUR = _rngR.NextDouble() - 0.5;
    }

    /// <summary>
    /// src: 交错立体声 float（±1.0 名义），frames 帧。
    /// dst: frames*4 字节，s16 **大端** 交错 L,R —— 直接可喂 PacketFramer。
    /// </summary>
    public void Convert(ReadOnlySpan<float> src, int frames, Span<byte> dst)
    {
        for (int i = 0, o = 0; i < frames; i++)
        {
            short l = One(src[i * 2],     _rngL, ref _prevUL, _histL);
            short r = One(src[i * 2 + 1], _rngR, ref _prevUR, _histR);
            BinaryPrimitives.WriteInt16BigEndian(dst[o..], l); o += 2;
            BinaryPrimitives.WriteInt16BigEndian(dst[o..], r); o += 2;
        }
    }

    private short One(float x, Random rng, ref double prevU, double[] hist)
    {
        // ④ float 域硬限幅
        double s = x;
        if (s > 1.0)  { s = 1.0;  ClippedSamples++; }
        else if (s < -1.0) { s = -1.0; ClippedSamples++; }

        // ⑤ 转 LSB 单位
        double v = s * 32768.0;

        // ⑥ 噪声整形反馈
        if (_c is not null)
            for (int k = 0; k < _c.Length; k++) v -= _c[k] * hist[k];

        // ⑦ dither
        double d = 0.0;
        switch (_mode)
        {
            case DitherMode.Tpdf:
                d = (rng.NextDouble() - 0.5) + (rng.NextDouble() - 0.5);
                break;
            case DitherMode.HighPassTpdf:
                double u = rng.NextDouble() - 0.5;
                d = u - prevU; prevU = u;
                break;
        }

        // ⑧ round-half-away-from-zero  ⑨ clamp
        double q = Math.Floor(v + d + 0.5);
        if (q > 32767.0) q = 32767.0; else if (q < -32768.0) q = -32768.0;

        // ⑩ 反馈实际误差，夹到 ±2 LSB 防发散
        if (_c is not null)
        {
            double e = q - v;
            if (e > 2.0) e = 2.0; else if (e < -2.0) e = -2.0;
            for (int k = hist.Length - 1; k > 0; k--) hist[k] = hist[k - 1];
            hist[0] = e;
        }
        return (short)q;
    }
}
```

### 11.4 `DriftController` — 前馈 + PI

```csharp
namespace HomePodCast.Audio;

/// <summary>
/// 时钟漂移控制器。前馈来自 WASAPI (devicePosition, qpcPosition) 的最小二乘率估计，
/// 反馈是队列水位 PI。输出 trim(ppm) 喂给 PolyphaseResampler.SetTrimPpm。
/// 全部实测参数见规格 §3.4。
/// </summary>
public sealed class DriftController
{
    public const double FsOut = 44100.0;

    // 环路整定：wn = 2*pi/200 s, zeta = 1.0
    private const double Wn   = 2.0 * Math.PI / 200.0;      // 0.0314159 rad/s
    private const double Zeta = 1.0;
    private static readonly double Ki = Wn * Wn / FsOut;    // 2.23801e-8  每帧每秒
    private static readonly double Kp = 2.0 * Zeta * Wn / FsOut; // 1.42476e-6 每帧

    public double TargetFrames { get; init; } = 4410.0;     // 100 ms
    public double MaxTrimPpm   { get; init; } = 500.0;
    public double SlewPpmPerSec{ get; init; } = 20.0;
    public double SmoothTauSec { get; init; } = 2.0;

    private double _smoothed = double.NaN;
    private double _integral;
    private double _trimPpm;
    private bool   _frozen;

    // --- 前馈：设备速率最小二乘 ---
    private readonly int _nomRateIn;
    private readonly double _windowSec;
    private readonly Queue<(double t, double pos)> _pts = new();
    private double _sT, _sP, _sTT, _sTP;
    public double? FeedForwardPpm { get; private set; }

    public double TrimPpm => _trimPpm;
    public long   SpliceEvents { get; private set; }

    public DriftController(int nominalInputRate, double regressionWindowSec = 60.0)
    { _nomRateIn = nominalInputRate; _windowSec = regressionWindowSec; }

    /// <summary>
    /// 喂一组 WASAPI 时间戳。qpc100ns 来自 GetBuffer 的 pu64QPCPosition（100 ns 单位），
    /// devicePosition 来自 pu64DevicePosition（帧）。
    /// timestampError / dataDiscontinuity 时必须调 ResetClockEstimate()。
    /// </summary>
    public void PushClockSample(ulong qpc100ns, ulong devicePosition)
    {
        double t = qpc100ns * 1e-7, p = devicePosition;
        _pts.Enqueue((t, p)); _sT += t; _sP += p; _sTT += t * t; _sTP += t * p;
        while (_pts.Count > 2 && t - _pts.Peek().t > _windowSec)
        {
            var (ot, op) = _pts.Dequeue();
            _sT -= ot; _sP -= op; _sTT -= ot * ot; _sTP -= ot * op;
        }
        int n = _pts.Count;
        if (n >= 8 && t - _pts.Peek().t >= _windowSec * 0.5)
        {
            double den = n * _sTT - _sT * _sT;
            if (den > 0)
            {
                double slope = (n * _sTP - _sT * _sP) / den;      // frames / s
                FeedForwardPpm = (slope / _nomRateIn - 1.0) * 1e6;
            }
        }
    }

    public void ResetClockEstimate()
    { _pts.Clear(); _sT = _sP = _sTT = _sTP = 0.0; FeedForwardPpm = null; }

    /// <summary>捕获停摆（loopback 无包）时冻结环路，避免积分器 windup。</summary>
    public void Freeze(bool frozen) => _frozen = frozen;

    /// <summary>预填后调用：把状态对齐到当前队列，避免启动瞬态。</summary>
    public void Prime(double queueFrames)
    { _smoothed = queueFrames; _integral = 0.0; _trimPpm = FeedForwardPpm ?? 0.0; }

    /// <summary>每个包（dt = 352/44100 ≈ 7.98 ms）调用一次，返回新的 trim(ppm)。</summary>
    public double Update(double queueFrames, double dtSec)
    {
        if (_frozen) return _trimPpm;

        double a = 1.0 - Math.Exp(-dtSec / SmoothTauSec);
        _smoothed = double.IsNaN(_smoothed) ? queueFrames : _smoothed + a * (queueFrames - _smoothed);

        double e = _smoothed - TargetFrames;                 // 队列高于目标 => 该放慢产出 => trim 变大
        double iNew = _integral + e * dtSec;
        double ff   = FeedForwardPpm ?? 0.0;
        double tgt  = ff + (Kp * e + Ki * iNew) * 1e6;        // 转 ppm

        if (Math.Abs(tgt) < MaxTrimPpm) _integral = iNew;     // anti-windup
        else tgt = Math.Clamp(tgt, -MaxTrimPpm, MaxTrimPpm);

        double maxStep = SlewPpmPerSec * dtSec;               // 斜率限，避免 FM 边带
        _trimPpm = Math.Clamp(tgt, _trimPpm - maxStep, _trimPpm + maxStep);
        return _trimPpm;
    }

    /// <summary>硬性欠载/溢出时由上层调用记账（拼接实现见规格 §3.5）。</summary>
    public void NoteSplice() => SpliceEvents++;
}
```

### 11.5 `ChannelMixer` — 下混（§5）

```csharp
namespace HomePodCast.Audio;

/// <summary>按 WAVEFORMATEXTENSIBLE.dwChannelMask 把任意声道数下混到立体声（ITU-R BS.775）。</summary>
public sealed class ChannelMixer
{
    private const float C = 0.70710678f;                     // -3 dB

    // ksmedia.h：掩码 bit 从低到高就是交错顺序
    private const uint FL=0x1, FR=0x2, FC=0x4, LFE=0x8, BL=0x10, BR=0x20,
                       FLC=0x40, FRC=0x80, BC=0x100, SL=0x200, SR=0x400;

    private readonly int _srcCh;
    private readonly float[] _wl, _wr;                        // 长度 = _srcCh

    public ChannelMixer(int sourceChannels, uint channelMask)
    {
        _srcCh = sourceChannels;
        _wl = new float[sourceChannels];
        _wr = new float[sourceChannels];

        if (sourceChannels == 1) { _wl[0] = 1f; _wr[0] = 1f; return; }   // 单声道复制，不衰减
        if (sourceChannels == 2 || channelMask == 0)
        { _wl[0] = 1f; _wr[Math.Min(1, sourceChannels - 1)] = 1f; return; }

        int idx = 0;
        for (int bit = 0; bit < 18 && idx < sourceChannels; bit++)
        {
            uint m = 1u << bit;
            if ((channelMask & m) == 0) continue;
            switch (m)
            {
                case FL:  _wl[idx] = 1f;              break;
                case FR:  _wr[idx] = 1f;              break;
                case FC:  _wl[idx] = C; _wr[idx] = C; break;
                case LFE:                             break;   // 丢弃
                case BL:  _wl[idx] = C;               break;
                case BR:  _wr[idx] = C;               break;
                case SL:  _wl[idx] = C;               break;
                case SR:  _wr[idx] = C;               break;
                case FLC: _wl[idx] = C;               break;
                case FRC: _wr[idx] = C;               break;
                case BC:  _wl[idx] = 0.5f; _wr[idx] = 0.5f; break;
            }
            idx++;
        }
    }

    /// <summary>src: 交错 float，frames 帧 × _srcCh 声道；dst: 交错立体声 float。</summary>
    public void Downmix(ReadOnlySpan<float> src, int frames, Span<float> dst)
    {
        if (_srcCh == 2) { src[..(frames * 2)].CopyTo(dst); return; }
        for (int i = 0; i < frames; i++)
        {
            int b = i * _srcCh; float l = 0f, r = 0f;
            for (int c = 0; c < _srcCh; c++) { float v = src[b + c]; l += _wl[c] * v; r += _wr[c] * v; }
            dst[i * 2] = l; dst[i * 2 + 1] = r;
        }
    }
}
```

### 11.6 装配（把它们串起来）

```csharp
// 启动一次
var bank     = new ResamplerBank(mixFormat.SampleRate);              // 48000 常见
var mixer    = new ChannelMixer(mixFormat.Channels, mixFormat.ChannelMask);
var resamp   = new PolyphaseResampler(bank);
var dither   = new Dither(DitherMode.HighPassTpdf, shaper: null);    // 整形默认关（§2.3）
var drift    = new DriftController(mixFormat.SampleRate);
var framer   = new PacketFramer();                                    // 352 帧/1408 B（已是大端）

// 捕获线程：每个 WASAPI 包
drift.PushClockSample(qpcPosition, devicePosition);                   // 前馈
mixer.Downmix(captured, frames, stereo);
int n = resamp.Process(stereo, frames, resampled);
dither.Convert(resampled, n, s16be);                                  // 直接产出大端
queue.Write(s16be, n * 4);

// pacer 线程：每 352 帧一包（7.98 ms）
double trim = drift.Update(queue.FramesAvailable, 352.0 / 44100.0);
resamp.SetTrimPpm(trim);
```

> 注意 `PacketFramer`（reference 里那份 Kotlin）做的是 LE→BE 转换。这里 `Dither.Convert`
> **已经直接产出大端**，所以 C# 版的 framer 只需要切包，不要再 byteswap 一次。

---

## 12. 单元测试清单

| # | 测试 | 断言 |
|---|---|---|
| 1 | `ResamplerBank` vs Python golden | 抽查 6 行（0,1,Pf/3,Pf/2,Pf−1,**Pf**）逐系数 `|Δ| < 1e-6` |
| 2 | 表的第 Pf 行 | `tab[Pf][k] ≈ tab[0][k−1]`（移位关系），**专门防坑 1** |
| 3 | 每相位 DC 增益 | 每行和 = 1.0 ± 1e-6 |
| 4 | 直流增益 | 输入恒 0.5 → 输出恒 0.5 ± 1e-6 |
| 5 | 44100 旁路 | 输入 == 输出（逐 float 相同），dither=None 时 s16 逐字节相同 |
| 6 | 88200 输入 | `frac ≡ 0`，等价整数抽取，与手写 2 抽 1 逐样本一致 |
| 7 | 流式分块一致性 | 同一段音频按 {1, 7, 353, 4096} 帧分块喂，输出逐样本相同 |
| 8 | 单音杂散 | 997/15k/19k Hz，trim ∈ {0, ±137 ppm}，杂散 < −115 dBc |
| 9 | 频响 | 20 Hz–20 kHz 11 点，偏差 < 0.01 dB |
| 10 | 混叠 | 输入 22.1/22.5/23/23.9 kHz，带内输出 < −110 dBFS |
| 11 | Dither 底噪 | 数字静音输入，不计权 −96.3 ± 0.5 dBFS，A 计权 < −99.5 dB(A) |
| 12 | Dither 无失真 | −60 dBFS 正弦，2–9 次谐波 < −110 dBc（**关 dither 会失败**，这正是要证明的） |
| 13 | 削幅 | 输入 ±1.5 → 输出恰好 ±32767/−32768，`ClippedSamples` 计数正确 |
| 14 | 大端 | 已知 s16 值 → 已知字节序列（如 `0x1234` → `12 34`） |
| 15 | 整形稳定性 | 输入满幅方波 60 s，启用 3 阶整形，`|q| ≤ 32767` 且无发散 |
| 16 | 声道映射 | mask `0x63F` 8ch → 按 FL,FR,FC,LFE,BL,BR,SL,SR 加权；LFE 权重 0 |
| 17 | 单声道 | 1ch 输入 → L == R == 输入（增益 1.0） |
| 18 | 漂移环收敛 | ε ∈ {−100…+100} ppm，1 h 仿真，`|trim − ε| < 1 ppm`，`|q − target| < 100` 帧 |
| 19 | 漂移斜率限 | `|Δtrim/Δt| ≤ 20 ppm/s` 恒成立 |
| 20 | anti-windup | 强制 ε = 5000 ppm（超限幅），trim 饱和在 500，恢复后 10 s 内回到正确值 |
| 21 | 冻结 | `Freeze(true)` 期间 trim 不变、积分器不动 |

---

## 13. 未决问题（需要真机/后续验证）

1. **WASAPI loopback 在"完全无音频播放"时是否停止投递包**（而不是投递静音）。这是 Win7/8 时代
   的著名行为，Win10/11 上是否仍然如此我没有实测。如果确实停摆，需要并行渲染一路静音流
   来保活。这直接影响 §3.5 的冻结逻辑。
2. **`GetMixFormat` 是否可能返回非 float32 的格式**（如某些独占/低延迟驱动下的 16/24 bit int）。
   代码应按 `wFormatTag`/`SubFormat` 分支，但我没有能返回非 float 的设备可测。
3. **HomePod 对 `spf ≠ 352` 的容忍度**（§7 的小 MTU 备选方案）。spec 只验证过 352。
4. **表构建耗时**（`Pf×Kd ≈ 25 万` 次 sinc+Bessel）在 C# 里的实际毫秒数，我只是估算 30–80 ms。
   若超过 200 ms 需要移到后台线程或缓存到磁盘。
5. **HomePod 侧是否真的做自适应重采样跟随我们的时间线**。我的漂移模型建立在
   "我们是 NTP 时间主 → 接收端跟随" 这个推断上（来自 spec §5 的 sync/timing 设计）。
   真机上如果观察到长时间播放后音画不同步或缓冲告警，说明这个前提要修正。
6. **`ClippedSamples` 在真实"响度战争"母带上的实际发生率**。我实测的 +2.1/+4.3 dBFS 过冲是
   合成信号；需要用真实的削平母带跑一遍决定是否默认开 `TruePeakSafe`。
7. **BC（后中置）的 0.5 下混系数**没找到权威条款出处，凭经验写的。7.1 家庭影院掩码 `0x63F`
   里不含 BC，实际很少遇到。
8. **QPC 本身的稳定性**：我假设 QPC ≈ 理想单调时钟。在某些虚拟化/省电场景下 QPC 也会有
   ppm 级误差甚至跳变。若真机上 PI 环的稳态 trim 明显漂移，需要考虑用 WASAPI 渲染端
   （或独立参考）交叉验证 QPC。
