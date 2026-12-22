# Windows → HomePod 延迟账本

> 面向接手实现的工程师。结论优先，能抄的常量/代码/字节布局直接给。
> 撰写日期 2026-09-06。本机实测数据（WASAPI + ping）在文中标注 **[实测]**，
> 外部实现的行为标注来源，没验证过的一律进 §10 待验证。

---

## 0. 一句话结论

**整条链路 97% 的延迟是一个我们自己选的常量 `LATENCY = 66150` 帧（1.5 s）。**
Windows 侧（loopback + 重采样 + 封包 + 发送）加起来只有 **~45 ms**，最优也就压到 **~30 ms**，
再怎么优化都是零头。所有工程精力应该花在：

1. 把 `LATENCY` 做成可配置档位，并把配套的 4 处相关代码一起改对（§4）；
2. 真机验证 HomePod 能接受多低（§9 实测脚本）；
3. 用**接收端发来的重传请求速率**做在线网络质量表，自动降档（§7）。

预期可达：**500 ms（22050 帧）作为推荐低延迟档**，**250 ms（11025 帧）作为实验档**。
（250 ms 之所以只能是实验档：三份独立实现都认为接收端自身固定管线就吃掉 ~250 ms，
owntone 甚至直接拒绝 ≤250 ms 的配置 —— 详见 §3.1。）
当前 1.5 s → 500 ms 是 **1 秒**的收益；Windows 侧全部优化加起来 15 ms。

> ### 实测修正（2026-09-08，写于本文之后）
>
> 上面"Windows 侧 ~45 ms"是**纸面估算，实测差了 300 ms**。用麦克风 × loopback 互相关
> 在真机上量出的端到端（`HomePodCast.exe --latency-test`）：
>
> | 声明缓冲 | 实测端到端 | 缓冲之外的固定开销 |
> |---|---|---|
> | 250 ms | 582 ms | 332 ms |
> | 500 ms | 828 ms | 328 ms |
> | 1000 ms | 1337 ms | 337 ms |
>
> 固定开销三档只差 9 ms，档位之间的实测差（246 / 509 ms）也精确对上声明值 ——
> 说明 §0 的核心论断（延迟主要由我们自己选的常量决定、旋钮名副其实）成立，
> 但常数项要用 **330 ms** 而不是 45 ms。这 330 里含接收端自报的 85 ms 管线
> （SETUP #2 的 `arrivalToRenderLatencyMs`，三档下恒定）、WASAPI 采集与我们的处理、
> 网络、声音传播，以及两路采集时间戳口径不同带来的一个常数偏移。
>
> 直接后果：**"97%"只在高档位成立**。250 ms 档下缓冲只占端到端的 43%，
> 想再往下压就必须动那 330 ms，而其中 85 ms 在接收端、我们改不了。
> 界面按这个实测值显示（`MainViewModel.MeasuredOverheadMs`）。
> 测量方法与踩的坑见 `docs/integration-checklist.md` §F。

---

## 1. 延迟账本（逐段）

单位 ms。"最优"= 在不换协议、不上专业设备的前提下能做到的下限。

| # | 段 | 典型 | 最优 | 压榨手段 | 代价 / 备注 |
|---|---|---|---|---|---|
| 1 | 源 App → Windows 混音引擎 | 10 | 10 | **无**（不是我们的代码） | 播放器自己往 endpoint buffer 写超前量。对"音画同步"来说这段被播放器自己的 A/V 调度抵消，净影响 ≈ 0 |
| 2 | 混音引擎 → loopback 缓冲可读 | 10 | 10 | 事件驱动 loopback | **硬下限 = engine period**。本机 **[实测]** engine period = 480 帧 @48 kHz = **10.00 ms**，且 `IAudioClient3::GetSharedModeEnginePeriod` 返回 default=fundamental=min=max=480 —— 本机默认端点**没有**低延迟档 |
| 3 | 我们线程唤醒 → 拿到数据 | 1–5 | 0.3 | MMCSS `AvSetMmThreadCharacteristicsW(L"Pro Audio")` + 事件驱动、绝不 `Sleep` | 需要 P/Invoke avrt.dll；不做的话 Windows 普通线程偶尔 10–15 ms 抖动 |
| 4 | 重采样 48000 → 44100 | 0.01（线性）/ 0.7–1.5（64–128 抽头 FIR） | 0.7 | 少抽头 | 现有 Kotlin `Resampler` 是线性插值，群延迟 ≈ 0.5 源采样 ≈ 10 µs，**延迟可忽略但混叠严重**。换 64 抽头 windowed-sinc 群延迟 (N−1)/2 = 32 样点 = **0.73 ms**；128 抽头 = 1.45 ms。**音质该换，延迟不是理由** |
| 5 | 封包 352 帧 | 8（首样本）/ 4（平均） | 8 | 无 | `spf=352` 是 RAOP 约定（1408 B PCM → 1444 B 包），SETUP #2 里声明。改小兼容性风险大，且 UDP 包头开销比例暴涨 |
| 6 | 发送队列 / 弹性缓冲 | 8–16（1–2 包） | 8 | 直发，不在发送侧做 wall-clock pacing | 见 §5：**live 源必须删掉 `AudioSender.pace()`** |
| 7 | 网络（有线 PC → AP → Wi-Fi HomePod）单向 | 2–3 | 1.5 | 有线接 PC、5 GHz、AP 离 HomePod 近 | **[实测]** 1444 B ICMP，60 次：min 3 / 中位 4–5 / p95 6 / max 12 ms RTT，**0% 丢包**。单向取一半。**但** Wi-Fi 扫描、DFS、微波炉等会造成 50–300 ms 的瞬时尖峰，这才是缓冲要吃掉的东西 |
| 8 | **接收端缓冲 = 我们在 RTP 时间轴里选的 `LATENCY`** | **1500** | **250** | **改常量**（§4） | **全部风险都在这一格**：重传窗口、抗抖动、抗发送端卡顿，全靠它 |
| 9 | HomePod 自身固定管线（解密 + 解码 + Beamforming DSP + DAC） | **未知**，估 0–250 | — | 无 | 见 §3 与 §10-Q1。AirPort Express 在 RECORD 响应里报 `Audio-Latency: 11025`（250 ms）；shairport-sync AP2 路径报 `0`。HomePod 报什么必须真机读 |

**小计（1–7）**：典型 **~45 ms**，最优 **~30 ms**。
**总计**：当前实现 ≈ **1.55 s + HomePod 固定量**；理论极限 ≈ **0.28 s + HomePod 固定量**。

**[实测] 本机 WASAPI 关键数字**（`%USERPROFILE%\.dotnet\dotnet.exe` 跑的 COM 探针，默认渲染端点）：

```
MixFormat        : 48000 Hz, 2ch, 32-bit float (WAVE_FORMAT_EXTENSIBLE), blockAlign=8
GetDevicePeriod  : default = 100000 hns = 10.000 ms (480 帧)
                   min     =  30000 hns =  3.000 ms (144 帧)   ← 这是【独占模式】下限
IAudioClient3::GetSharedModeEnginePeriod(mixFormat)
                 : default=480  fundamental=480  min=480  max=480   ← 共享模式锁死 10 ms
GetCurrentSharedModeEnginePeriod : 480 帧 (10.00 ms)
IAudioClient3::InitializeSharedAudioStream(LOOPBACK|EVENTCALLBACK, 480, ...)
                 : hr = 0x88890021  AUDCLNT_E_INVALID_STREAMFLAG
IAudioClient::Initialize(SHARED, LOOPBACK|EVENTCALLBACK, dur=0)
                 : OK, GetBufferSize = 1056 帧 = 22.00 ms, GetStreamLatency = 0
```

三个可以直接写进代码注释的硬结论：

* **loopback 拿不到 IAudioClient3 的低延迟通道**。`AUDCLNT_STREAMFLAGS_LOOPBACK` 不在
  `InitializeSharedAudioStream` 允许的 flag 里（只允许 EVENTCALLBACK / AUTOCONVERTPCM /
  SRC_DEFAULT_QUALITY），返回 `AUDCLNT_E_INVALID_STREAMFLAG (0x88890021)`
  （[MS Q&A](https://learn.microsoft.com/en-us/answers/questions/280278/is-it-possible-to-use-software-loopback-functional)）。
  必须走老的 `IAudioClient::Initialize`。
* 「共享模式低延迟 ~3 ms」在本机**不成立**：`GetDevicePeriod` 的 3 ms 是**独占模式**下限，
  而独占模式**不能** loopback（[MS 文档](https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording)：
  "A client can enable loopback mode only for a shared-mode stream"）。共享引擎周期 = 10 ms，写死。
  换别的输出设备（USB DAC 等）可能报更小的 min，值得在设备切换时重新查一次，但**不要指望**。
* loopback 缓冲 1056 帧 = 22 ms（≈2.2 个 engine period），`GetStreamLatency` 对共享流返回 0，别拿它算账。

---

## 2. `LATENCY` 到底是谁定的：**是我们定的**

这是本报告最重要的一条，先把机制讲清楚，后面所有档位设计都建立在它上面。

RAOP 的 NTP 定时模型（`timingProtocol: "NTP"`，就是我们用的）里，**播放时刻完全由发送端的时间轴定义**：

* sync 包（`§5.2`，每秒一个，20 B）里带一对锚点：
  `[4:8] = rtptime − latency`（"此刻正在出声的帧"），`[8:16] = NTP 时间`，`[16:20] = rtptime`（"我刚产到的帧"）。
* 每个音频包带自己的 `rtptime`。
* 接收端的规则：**时间戳 T 的帧，在 `anchor_ntp + (T − anchor_rtp)/44100` 这一刻出声**。

我们代码里的推导（`AudioSender.kt`）：

```kotlin
startTs   = ntp2ts(ntpNow(), 44100)     // 会话起点
headTs    = startTs                      // 每发一包 += 352
currentRtptime = headTs - (startTs - LATENCY)   // 首包 = LATENCY
```

所以首个音频包的 `rtptime = LATENCY = 66150`，而 sync 包告诉接收端 "`rtptime − LATENCY = 0` 正在出声"。
→ **首包在锚点之后 66150/44100 = 1.500 s 才播**。稳态下发送端按实时产帧，
所以这 1.5 s 就是稳态端到端延迟。**改 `LATENCY` 就是 1:1 改端到端延迟。**

旁证（三个独立实现都把它当作发送端参数）：

* **pyatv**：`pyatv/protocols/raop/protocols/__init__.py` 里 `self.latency = 22050 + self.sample_rate`
  → 66150，写死，纯发送端选择。
* **libraop / RAOP-Player**（philippe44）：`raopcl_create(..., int latency_frames, ...)`，
  调用方传参；`raopcl_latency()` 返回 `latency_frames + RAOP_LATENCY_MIN(11025)`，
  源码注释写着 "AirPlay devices seem to send everything with a latency of 11025 + the latency set in the sync packet"。
* **TuneBlade**（Windows 上的 AirPlay 发送端，商用）直接把它做成滑块：
  RealTime / Normal(2 s) / Buffered(3 s) / Custom，文档里写
  "Actual latency is approximately 200 milliseconds higher than the AirPlay buffer size"，
  `user.config` 的 `MinBufferSamples` 可取 250（5 ms）到 44100（1 s）。

**接收端能做的只有两件事**：
(a) 迟到的包直接丢（→ 断音）；
(b) 把算出来的 latency 往自己声明的 `[minimum_latency, maximum_latency]` 里夹。

shairport-sync 的 `rtp.c` 就是原样这么写的（AirPlay 1 路径，latency 来自 SDP 的 `min-latency`/`max-latency`）：

```c
uint32_t la = sync_rtp_timestamp - rtp_timestamp_less_latency;   // = 我们选的 LATENCY
if ((conn->maximum_latency) && (conn->maximum_latency < la)) la = conn->maximum_latency;
if ((conn->minimum_latency) && (conn->minimum_latency > la))  la = conn->minimum_latency;
```

→ **这就是 `latencyMin` / `latencyMax` 的作用**（在 **AirPlay 1** 路径上）：不是"请求"，是**给接收端的夹取区间**。

### ⚠️ AP2 上可能不是这么回事 —— owntone 的说法

owntone（forked-daapd）在 `rtp_common.c:318-326` 的注释里明确区分了两代：

> AirPlay 1/RAOP: These values are used by iTunes/Apple Music, and according to
> shairport-sync's rtp.c they tell the speaker to add a 11025 sample latency. …
> **AirPlay 2: Values don't seem to be used, instead the latency is communicated
> via `latencyMin` in the SETUP stream request.**

而它自己在 `airplay.c:2628-2629` 写 `latencyMax: 88200` 时的注释是
`// TODO how do these latencys work?` —— 也就是说**没人真正搞清楚**。

**对我们的意义**：改档位时 `latencyMin` **必须**跟着实际值一起改（两种解释下都是对的做法），
并且要在真机上做 A/B 把这件事钉死（§9.4 的 T5）。

### ⚠️ 直接后果（最容易踩的坑）

我们 SETUP #2 里现在写死 `latencyMin: 11025, latencyMax: 88200`。
如果把实际 `LATENCY` 降到 **低于 11025**，一个 shairport 式接收端会**把它夹回 11025**，
结果就是"你以为设了 100 ms，实际还是 250 ms"，而且发出去的包全部早到 150 ms
（早到不致命，会被缓存）。反过来，**如果保留 `latencyMin: 11025` 又想设 250 ms，正好卡在边界上**。

**规则：`latencyMin ≤ 实际 LATENCY ≤ latencyMax`，三个数一起改。**
建议 `latencyMin = 实际值`、`latencyMax = max(88200, 实际值)`。

---

## 3. 能压到多低：证据与判断

### 3.1 有据可查的数字

| 来源 | 数字 | 说明 |
|---|---|---|
| pyatv（我们移植的参考实现） | **66150 帧 = 1.500 s** | 硬编码，未做过低延迟尝试 |
| Apple 自家 AP2 realtime 发送端（iOS/tvOS/macOS） | 锚点里 **77175 帧 = 1.750 s**，shairport 再加 11025 → **88200 = 2.000 s** | shairport-sync `rtp.c` L1690-1700：`if (stream_specified_latency != 77175) debug("Normally it is 77175")`，`ap2_realttime_stream_latency_fudge_factor = 11025` |
| shairport-sync 文档 | Realtime 流 ≈ **2 s**；Buffered 流 ≈ **0.5 s 或更少** | [AIRPLAY2.md](https://github.com/mikebrady/shairport-sync/blob/master/AIRPLAY2.md)。注意这是**接收端**视角，Buffered 是点播模式（见 §8） |
| AirPort Express `RECORD` 响应 | `Audio-Latency: 11025`（0.25 s） | 接收端自报的**固定管线延迟**，shairport-sync AP1 路径照抄这个值 |
| shairport-sync AP2 `RECORD` 响应 | `Audio-Latency: 0` | `handle_record_2()` |
| **TuneBlade 实地数据（最有价值）** | Apple TV(最新) **5 ms**；AirPlay 音箱 / HiFi 功放 **92 ms**；AirPort Express(最新) **140 ms**；AirPort Express(老) **350 ms** | 这是 TuneBlade "RealTime 模式"对各类接收端探到的**最小可用缓冲**。另加 TuneBlade 自身管线 ~200 ms |
| **owntone（forked-daapd）的硬下限** | `#define AIRPLAY_AUDIO_LATENCY_MS 250`；`buffer_duration_ms <= 250` **直接报错拒绝** | `airplay.c:89-94, 1197-1207`。owntone 把 250 ms 当作**设备自身固定处理延迟**，用户配的 `start_buffer_ms` 里只有 `− 250` 的部分是可控缓冲。默认 `start_buffer_ms = 2250`（注释说 "due to old Airplay device hardcoding"），文档说 **"You may be able to reduce this to 500 ms, which most listeners will perceive as starting instantly"** |

### 3.2 判断

* **低延迟在 AirPlay 上是被实现验证过的**：TuneBlade 的 RealTime 模式在真设备上跑了十年，
  Apple TV 能到 5 ms 缓冲。所以"AirPlay 必须 2 秒"是**误解**——2 秒是 Apple 自家发送端为
  多房间同步选的保守值，不是协议下限。
* **HomePod 属于"AirPlay 音箱"这一类**，TuneBlade 给同类的经验值是 **92 ms 最小缓冲**。
  但 HomePod 有 beamforming / 房间校正 DSP，管线大概率比普通 AirPlay 音箱长。
* **250 ms（11025 帧）是"下限"而不是"目标"**。三份独立资料指向同一个数：
  AirPort Express 自报 `Audio-Latency: 11025`、shairport-sync 把 11025 当固定补偿、
  owntone 直接 `#define AIRPLAY_AUDIO_LATENCY_MS 250` 并**拒绝**任何 ≤ 250 ms 的配置。
  这个 250 ms 是**接收端自己吃掉的**，也就是说 `LATENCY = 11025` 时，
  留给网络抖动和发送端卡顿的余量**接近零**。
* **因此真正的低延迟目标应该是 500 ms（22050 帧）**：
  接收端 250 + 我们可用 250。owntone 文档也正好把 500 ms 称为
  "most listeners will perceive as starting instantly"。
* **250 ms 档做成"实验/极限"档**，明确标注"网络必须很好，可能偶发断音"。
* **200 ms 以下不要做**：接收端固定管线一旦超过我们给的缓冲，表现是**连上但没声音 / 严重断续**。
  注意这个症状和已知的"音频密钥必须截前 32 字节"故障**长得一模一样**，
  调试时先确认密钥那条已经对了，别把 latency 问题误诊成加密问题。

**结论**：按 250 / 500 / 1000 / 1500 / 2000 五档实现。
**500 ms 是验证通过后的推荐低延迟档，250 ms 标"实验"**，真机跑 §9 的脚本确认。

---

## 4. 代码要改的地方（照抄）

现有 Kotlin 参考实现里，`LATENCY` 相关的一共 **5 处**，其中 **3 处是必须一起改的**，
另外 **2 处是真 bug，降延迟后会变成致命 bug**。

### 4.1 三个必须同步改的常量

```
① AudioSender.LATENCY          = 66150L      // 决定 rtptime 起点 + drain 长度
② SyncSender.LATENCY           = 66150L      // 决定 sync 包 [4:8] 字段
③ SETUP #2 body: latencyMin / latencyMax     // 决定接收端的夹取区间
```

**① 和 ② 现在是两个独立的常量**（`AudioSender.kt` companion + `SyncSender.kt` companion），
一旦不一致，sync 包宣告的锚点和音频包的时间戳就对不上，接收端要么额外加缓冲要么直接丢包。
移植到 C# 时**必须收敛成一个 session 级配置**：

```csharp
sealed record LatencyProfile(string Name, uint Frames)
{
    public double Ms => Frames * 1000.0 / 44100.0;
    // SETUP #2 里声明的区间：必须把实际值包住
    public uint SetupMin => Frames;
    public uint SetupMax => Math.Max(88200u, Frames);
}

static readonly LatencyProfile[] Profiles =
{
    new("极低 / 视频", 11025),   // 250 ms
    new("低",          22050),   // 500 ms
    new("均衡",        44100),   // 1000 ms
    new("稳",          66150),   // 1500 ms  = pyatv 默认
    new("极稳",        88200),   // 2000 ms  = Apple 自家等效值
};
```

`AudioSender` / `SyncSender` / SETUP 构造都从这一个对象取值。

### 4.2 Bug A：`start_ts` 取得太早（低延迟下必炸）

`RaopSession.runConnect()` 里：

```kotlin
val sender = AudioSender(
    ...,
    startTs = Timing.ntp2ts(Timing.ntpNow(), AudioSender.SAMPLE_RATE),   // ← 会话建立时就取了
)
...
rtsp.record()
rtsp.flush(sender.initialSeq, sender.firstRtptime)
_state.value = State.Connected          // 用户此时才可能去点"播放"
```

然后 `startStreaming(source)` 可能在**几秒之后**才被调用。
时间轴锚点却停在 `startTs`，首包 `rtptime = LATENCY` 对应的播放时刻是 `startTs + LATENCY`。

* `LATENCY = 66150`（1.5 s）：只要用户在 1.5 s 内开始推流，勉强不炸（但缓冲已经被吃掉一部分）。
* `LATENCY = 11025`（0.25 s）：光是 RECORD + FLUSH 两个加密 RTSP 往返就可能吃掉 250 ms，
  **首包出生即过期，接收端全丢 → 没声音**。

**修法**：把 `startTs` / `headTs` 的初始化推迟到**真正要发第一个音频包的那一刻**，
并在同一刻立即发第一个 sync 包（`0x90` 首包标志），再发音频包。

```csharp
// 在推第一包之前：
_startTs = Ntp2Ts(NtpNow(), 44100);
_headTs  = _startTs;
SendSyncPacket(first: true);     // 锚点先到，音频后到
SendAudio(firstPacket);
```

同时 `FLUSH` 的 `RTP-Info: seq=<初始seq>;rtptime=<LATENCY>` 也要用同一套值——
现在它在 `runConnect()` 里发，用的是 `sender.firstRtptime`（= LATENCY，与 startTs 无关），
这一项本身是对的，不用动。

### 4.3 Bug B：sync 包的 NTP 用了墙钟而不是 `ts2ntp(head_ts)`

`SyncSender.loop()`：`buildSyncPacket(first, rtptimeProvider(), now(), latency)`，
`now()` = `Timing.ntpNow()`。

pyatv 的写法（`stream_client.py`）是：

```python
current_time = timing.ts2ntp(self.context.head_ts, self.context.sample_rate)
current_sec, current_frac = timing.ntp2parts(current_time)
packet = SyncPacket.encode(0x90 if first else 0x80, 0xD4, 0x0007,
                           self.context.rtptime - self.context.latency,
                           current_sec, current_frac, self.context.rtptime)
```

**NTP 字段是从 `head_ts` 换算的，不是墙钟。**
两者在完美 pacing 下相等，但实际上每秒的差值 = 累积的 pacing 误差，
于是接收端每秒看到一个**跳动的锚点**，只能靠加大自己的安全余量或者做重采样修正来吸收。
延迟越低，这个抖动占比越大。**照抄 pyatv：`ntp = ts2ntp(head_ts, 44100)`。**

> 更好的做法见 §5.2：live 源应该用 **capture 时间戳** 而不是 head_ts 推 NTP。

### 4.4 drain 长度自动跟随

`AudioSender.drain()` 用 `LATENCY` 算补零包数，改成配置值后自动跟随，不用额外动。
好处：250 ms 档下停止播放时的静音尾巴从 1.5 s 缩到 0.25 s，交互手感明显变好。

### 4.5 重传环够用，不用动

`RING_SIZE = 1000` 包 × 352 帧 = 352000 帧 = **7.98 s**，
任何档位下都远大于接收端可能请求重传的窗口。保留。

---

## 5. Windows 侧管线的实现要点

### 5.1 loopback 在系统静音时不出数据 —— 必须处理

WASAPI loopback 在**渲染端点没有任何流在跑**时，`GetNextPacketSize()` 返回 0、
事件不触发（[portaudio #935](https://github.com/PortAudio/portaudio/issues/935) 等一堆案例）。
如果我们跟着停发 UDP，HomePod 会 underrun，轻则爆音重则掉线。

**推荐方案（也是最省事的）：在同一个渲染端点上开一路播放全零的 render 流。**

* 引擎因此常驻运行，loopback 永远按 10 ms 节拍出数据，我们不需要自己造静音、也不需要另一套时钟；
* 副作用：音频设备不会进省电休眠（可接受，且对"随时能推流"是好事）。

备选方案：检测到间隔 > 1.5 个 engine period 就按单调时钟补静音帧。逻辑更脆，不推荐。

### 5.2 **删掉发送侧的 wall-clock pacing**

`AudioSender.pace()` 是为"从文件读 PCM"设计的：文件没有节奏，靠 sleep 造节奏。
**live loopback 源自带节奏（声卡就是时钟）**，再叠一层 sleep pacing 会造成：

* 两个时钟（声卡 48000 实际频率 vs 我们假定的 44100 名义频率）互相打架；
* 每包都 sleep，把 §1 第 6 段的延迟从 8 ms 抬到几十 ms；
* 落后时"每轮最多补 3 包"的追赶逻辑在 live 源上没有意义。

**改成**：loopback 事件到 → 重采样 → 攒够 352 帧 → 立即发。队列里最多留 1–2 包。

### 5.3 时钟漂移（做低延迟必须正视）

声卡的 48000 Hz 和 HomePod 的 44100 Hz 各有 ±20–100 ppm 误差。100 ppm 下**每分钟漂 6 ms**。
1.5 s 缓冲下要几十分钟才出问题；**250 ms 缓冲下几分钟就顶穿**。

两个正确做法（选一，别都不做）：

* **A（推荐，简单）：sync 包的 NTP 用真实采集时间戳。**
  `IAudioCaptureClient::GetBuffer` 的 `pu64QPCPosition` 给出该 buffer 第一帧的 QPC 时刻。
  维护 `frameIndex → QPC` 映射，sync 包里写
  `ntp = QpcToNtp(qpcOf(headTs))`、`rtptime = rtpOf(headTs) + LATENCY`。
  这样锚点忠实反映我们**真实**的产帧速度，接收端自己去追（它本来就会做插值/丢帧修正）。
  代价：什么都不用做，只是别把 NTP 从名义 44100 反推。
* **B：异步重采样（ASRC）+ 慢反馈环。**
  用一个很慢的 PI 控制器微调重采样比例（±100 ppm 量级），让产出的 44100 流长期对齐墙钟。
  代价：重采样器要支持任意分数比例，复杂度高一档。

**A 是低成本高收益的，先做 A。**

### 5.4 线程与调度

```
AvSetMmThreadCharacteristicsW(L"Pro Audio", &taskIndex)   // avrt.dll
```

对 loopback 采集线程 + 发包线程都做。**不要用 `timeBeginPeriod`**（全局副作用），
也不要用 `Thread.Sleep` 做节拍——全事件驱动。

.NET 侧注意 GC：250 ms 档下一次 200 ms 的 Gen2 阻塞就是一次可闻断音。
包缓冲用 `ArrayPool<byte>` / 预分配环形数组，热路径零分配；
考虑 `GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency`。

### 5.5 重采样器

现有线性插值在 48k→44.1k 上混叠明显（这是**音质**问题，不是延迟问题）。
建议换 64–128 抽头 windowed-sinc 多相滤波，群延迟 0.73–1.45 ms，可忽略。
不要为了省 1 ms 用更少抽头。

---

## 6. 丢包 / 重传与延迟的关系

### 6.1 重传是怎么工作的

我们已经实现了（`AudioSender.handleRetransmitRequest`）：

* 接收端往我们的 control UDP 端口发 `0x80, 0xD5, lost_seq u16, lost_count u16`
* 我们对每个丢包回 `0x80, 0xD6, seq u16 ‖ 原包 1444 B`
* 环形缓冲保 1000 包 = 7.98 s

**重传能不能救回来，唯一取决于"包重新送到"是否早于"该帧的播放时刻"。**
可用窗口 = `LATENCY − 已经流逝的部分`。

### 6.2 接收端要多少时间才发得出重传请求（shairport-sync 默认值，可作数量级参考）

```
resend_control_first_check_time    = 0.10 s   // 等 100 ms 才认定一个包丢了
resend_control_check_interval_time = 0.25 s   // 两次请求之间隔 250 ms
resend_control_last_check_time     = 0.10 s   // 最后一次请求必须早于播放时刻 100 ms
```

代入不同档位，**一个丢包能被重传补救的次数**：

| 档位 | LATENCY | 可用重传窗口 ≈ L − 0.10 − 0.10 | 最多尝试次数 | 结论 |
|---|---|---|---|---|
| 250 ms | 11025 | **0.05 s** | **0–1 次**（还得 RTT ≤ 5 ms） | 几乎等于关掉重传；一次丢包 = 一次可闻断音 |
| 500 ms | 22050 | 0.30 s | 1–2 次 | 单次丢包基本能救，连续丢会漏 |
| 1000 ms | 44100 | 0.80 s | 3–4 次 | 舒适 |
| 1500 ms | 66150 | 1.30 s | 5–6 次 | 当前行为，几乎不会听到问题 |
| 2000 ms | 88200 | 1.80 s | 7–8 次 | 多房间/差网 |

（HomePod 的具体常量未知，但结构一定是"检测延迟 + 请求间隔 + 提前量"，数量级同上。见 §10-Q3。）

### 6.3 Wi-Fi 上的真实风险

* **[实测]** 本环境 PC 有线 + HomePod Wi-Fi：1444 B ping 60 次 **0 丢包**，p95 6 ms。
  这是**很好**的链路，250 ms 档有希望。
* 但 ping 是 ICMP，由 HomePod CPU 直接回；真实 UDP 音频流在**别人也在用 Wi-Fi**时表现会差。
  典型杀手：客户端信道扫描（几十到几百 ms 静默）、2.4 GHz 干扰、AP 上有大流量下载。
* **如果 PC 也走 Wi-Fi，把上面所有预期减半**：两跳无线，丢包率与抖动都是叠加的。
  UI 上应该检测 PC 出口网卡类型，Wi-Fi 时默认档位提高一档并给出提示。
* **发送端自己卡顿同样致命**：Windows 上一次 Defender 扫描、显卡驱动 hitch、游戏加载都能
  让我们的线程停 50–200 ms。这段停顿也是从 `LATENCY` 里扣的。250 ms 档下几乎没有余量。

### 6.4 免费的在线网络质量表（强烈建议实现）

我们**已经在监听 control socket 上的 `0xD5` 重传请求了**。把它计数即可：

```csharp
// 每 5 秒统计一次
double lossPct = retransmitRequestedPackets / (double)packetsSent * 100;
// 0            : 完美
// < 0.05%      : 良好
// 0.05% – 0.5% : 一般（低延迟档会偶发断音）
// > 0.5%       : 差（强制建议升档）
```

* UI 上显示成 3 格信号强度；
* 连续两个统计窗口 > 0.5% 且当前档位 ≤ 500 ms 时，弹一次"网络不稳，建议升到 1 s"，
  或者按用户预先勾选的"自动"直接升档（升档需要重建时间轴，见 §7.3）。

这是**零成本**的：数据已经在手上了。

---

## 7. UI 档位设计

### 7.1 档位表

| 档位名 | frames | ms | 适用场景 | 风险 | 备注 |
|---|---|---|---|---|---|
| **极限（实验）** | 11025 | 250 | PC 上看视频 / 打游戏 / 视频通话 —— 唯一能勉强对上口型的档 | **接收端自己就吃 250 ms**（owntone 硬编码值），可用余量 ≈ 0；重传窗口≈0，一次 Wi-Fi 抖动 = 一次断音；发送端 GC/卡顿也会响 | UI 必须标"实验 · 网络要好"。owntone 在 ≤250 ms 时直接报错拒绝，说明这是边界 |
| **低（推荐低延迟）** | 22050 | 500 | 看视频；有线 PC + 好 AP 听歌 | 偶发爆音 | 接收端 250 + 我们可用 250。owntone 文档称 500 ms "most listeners will perceive as starting instantly"。**验证通过后的推荐档** |
| **均衡** | 44100 | 1000 | 一般听歌 + 轻度视频 | 基本无 | **验证通过前的出厂默认值** |
| **稳** | 66150 | 1500 | 纯听音乐、Wi-Fi 一般、PC 后台重负载 | 无 | = pyatv 默认，最保险 |
| **极稳** | 88200 | 2000 | 网络很差 / 未来多房间同步 | 无 | = `latencyMax`，再往上要同步改 SETUP 声明 |

### 7.2 默认值建议

* **出厂默认：均衡 1000 ms。** 理由：在真机验证 250/500 稳定之前，默认值不能让人觉得"这软件坏了"。
* **首次连接时做一次 5 秒链路探测**（ping + 网卡类型），有线 PC + RTT p95 < 10 ms + 0 丢包
  → 提示"你的网络很好，可以试试 500 ms"，一键切换。
* **UI 上永远显示当前档位的毫秒数**（"当前延迟 ≈ 1000 ms"），因为用户要拿这个数去
  播放器里填偏移（§8）。

### 7.3 切档的实现（别忘了）

改 `LATENCY` = 改 RTP 时间轴，**不能热改**。正确顺序：

1. 停止推音频；
2. `FLUSH`（`Range: npt=0-`、`Session: 0`、`RTP-Info: seq=<新初始seq>;rtptime=<新LATENCY>`）；
3. 重置 `startTs / headTs / seq / packetsSent`（`packetsSent` 归零会让 nonce 计数器归零——
   **注意 nonce 复用**：ChaCha20-Poly1305 同 key 同 nonce 是密码学灾难。切档时**顺便换一把新的
   `shk`** 意味着要重发 SETUP #2；更简单的做法是**计数器不清零，继续递增**，只重置时间轴。
   我们的 `nextPacket()` 用 `packetsSent` 当 nonce，务必让它单调不回退）；
4. 发首个 sync 包（`0x90`）；
5. 重新推流。

最省事、也最不容易出错的做法：**切档 = TEARDOWN + 重新完整建立会话**（1–2 秒中断，用户能接受）。
v1 就这么做，别为了省 1 秒去啃时间轴热重置。

---

## 8. 视频对口型

### 8.1 Windows 上没有系统级"延后画面"的开关

确认：Windows 没有暴露任何全局 A/V 补偿。所以对**浏览器视频、游戏、Zoom/腾讯会议**这类
实时内容，**唯一的手段就是把延迟压低**。这是"极低档"存在的全部理由。

### 8.2 但对本地播放器，可以完全补偿 —— 这个功能值得做

主流播放器都支持**负的音频延迟**（= 把画面往后压）：

| 播放器 | 设置项 | 方向 |
|---|---|---|
| VLC | 工具 → 轨道同步 → 音轨同步（秒），或 `--audio-desync=<ms>` | 正值延后音频；**音频迟到就填负值**（VLC 转而延后画面）。快捷键 `j` / `k` 每次 50 ms |
| mpv | `--audio-delay=<秒>`，快捷键 `Ctrl+-` / `Ctrl++`（每次 0.1 s） | 正值延后音频，负值延后画面（符号请用 `mpv --list-options` 复核） |
| MPC-HC / PotPlayer | 音频延迟 / 音画同步偏移，ms | 同上 |

**可行性：高。** App 里做一个"音画同步助手"：

```
当前延迟：1000 ms（均衡档）
─────────────────────────────
VLC   →  轨道同步 · 音轨同步   填  -1.000 s     [复制]
mpv   →  命令行加            --audio-delay=-1.000   [复制]
PotPlayer → 音频延迟          -1000 ms         [复制]
```

* 数字直接来自当前档位的 `LATENCY / 44100`，再加上一个用户可调的"实测微调"
  （§9 量出来的 HomePod 固定管线量，一次标定长期有效）。
* 一键复制，比让用户自己按 `j` 键试 20 次好太多。
* **必须写清楚**：这只对本地文件播放器有效，浏览器/游戏无解 → 引导去用极低档。

### 8.3 口型容忍度参考

ITU-R BT.1359 的广播标准：音频**滞后**画面 125 ms 以内、超前 45 ms 以内为"不可察觉"，
滞后 185 ms 以上为"不可接受"。所以：

* 250 ms 档：**仍然超标**，但已经接近"能看下去"，配合播放器补偿完美；
* 500 ms 及以上：不做补偿的话，看人说话一定会觉得不对。

→ 结论：**低延迟档解决的是"能不能看"，播放器补偿解决的是"完美"，两者都要有。**

---

## 9. 真机实测方案（±20 ms，不需要专业设备）

### 9.1 原理

放一段**啁啾（chirp）**脉冲串通过 Windows 正常混音路径播出。于是同一个脉冲会被听到两次：
PC 音箱（早）+ HomePod（晚 L）。用一个麦克风（手机录音就行）同时录，
对录音做**匹配滤波 + 包络自相关**，峰值滞后就是 L。

用 chirp 而不是 click，是因为匹配滤波后的相关峰在经过 HomePod 的 EQ、房间混响、
手机麦克风之后仍然很锐利，精度可到亚毫秒。

**得到的 L = HomePod 相对 PC 音箱的延迟**，这正是"音画同步偏移"要填的数
（因为屏幕上的画面和 PC 音箱是大致同步的）。要换算成绝对的"App → HomePod"，
再加上 PC 自己的渲染路径（共享模式典型 20–40 ms）。

### 9.2 脚本（已写好并自测通过）

* `tools\latency_probe_gen.py` —— 生成探针 WAV
* `tools\latency_probe_measure.py` —— 分析录音

只依赖 **numpy**（本机 1.26.4 已装）+ 标准库。**不需要 scipy / soundfile**
（Hilbert 包络和相关都用 `np.fft` 手写了）。转格式用 ffmpeg（本机已装）。

**自测结果**（合成 12 次 chirp + 反射 + 噪声，真值 250 / 500 / 1500 / 1750 ms）：
两种方法（峰对法、包络自相关）全部还原到 **±0.0 ms**。

### 9.3 操作步骤

```powershell
# 1. 生成探针（4 秒一次、12 次；测 1.5s / 2s 档时把 --interval 加到 6）
python tools\latency_probe_gen.py -o probe.wav --count 12 --interval 4.0

# 2. 起 App，连上 HomePod，设成要测的档位，确认 HomePod 在出声
#    确认 Windows 音量 ≠ 0，PC 音箱也在响（两个声源都要听得见）

# 3. 手机放在 PC 音箱和 HomePod 的【等距】位置（差 1 米 = 2.9 ms 误差），开录音

# 4. 双击播放 probe.wav（或 ffplay -nodisp -autoexit probe.wav）
#    ⚠️ 必须走共享模式默认输出，不要用任何 WASAPI 独占 / ASIO 播放器，
#       否则声音绕过混音引擎，我们的 loopback 根本抓不到

# 5. 停止录音，把手机录音拷回来转 WAV
ffmpeg -i memo.m4a -ac 1 -ar 48000 rec.wav

# 6. 分析
python tools\latency_probe_measure.py rec.wav
```

输出：

```
[peak pairs] 24 peaks, 12 candidate gaps
  median = 500.0 ms   kept 12/12  mean = 500.0 ms  sd = 0.2 ms
[envelope autocorrelation] top lags:
     500.0 ms   score 0.413
  -> strongest lag = 500.0 ms
================ RESULT ================
HomePod delay relative to PC speakers : 500 ms
```

**两个方法的数字要一致**（差几毫秒可以），不一致说明录音里有别的强反射或者
chirp 间隔太短产生了混叠 —— 加大 `--interval` 重录。
测 1.5 s / 2 s 档时以 **autocorrelation 那一行为准**（峰对法在 L 接近 interval/2 时会歧义）。

### 9.4 关键测试矩阵（一次跑完）

| 试验 | 档位 | 看什么 |
|---|---|---|
| T1 | 66150（现状） | 基线；测出的 L 应 ≈ 1500 + HomePod 固定量 − PC 渲染路径 |
| T2 | 44100 | L 应比 T1 少 **正好 500 ms**。若不是 → 接收端在夹取或另有固定量 |
| T3 | 22050 | 同上，再少 500 ms；开始听有没有断音 |
| T4 | 11025 | **关键**：还有声音吗？断音频率？L 是否 ≈ T3 − 250 ms |
| T5a | 实际 `LATENCY=22050`，`latencyMin` 分别写 **11025** 和 **22050** | 若两次实测 L 不同 → owntone 说的"AP2 靠 latencyMin 传达 latency"成立，`latencyMin` 才是真正的旋钮 |
| T5b | 实际 `LATENCY=66150`，`latencyMin` 写 **44100** | 若 L 变成 1000 ms 而不是 1500 ms → 接收端在按 `latencyMin` 走，sync 包的算术反而是次要的 |
| T6 | 5512（125 ms，探底） | 预期失败。记录失败模式（无声 / 断续 / 报错），写进 FAQ |

**T1→T2→T3 三点连线如果斜率正好是 1（差多少帧就差多少毫秒），
就实锤了"latency 完全由发送端决定"，后面所有档位设计都成立。**

### 9.5 顺便把 HomePod 的隐藏固定量挖出来

在 App 里加两行日志：

```
[probe] chirp captured at QPC=..., mapped to rtptime=R
[probe] that frame is scheduled to play at NTP=anchor + (R - anchorRtp)/44100
```

`chirp 采集 QPC` 已经是"PC 音箱即将出声的时刻 − 硬件缓冲"。
于是：`HomePod 固定管线量 ≈ 实测 L − LATENCY/44100 + PC 端点硬件延迟`。
PC 端点硬件延迟一次标定（用同一根麦克风录 PC 音箱、对比 chirp 的采集 QPC）即可。
这个数存下来，直接用于 §8.2 的"实测微调"。

### 9.6 还要顺手记的两个数

* **`RECORD` 响应的 `Audio-Latency` 头**（HomePod 报的自身固定延迟）。
  现在的 `Rtsp.record()` 大概率没解析它，加上，打日志。**这是最省事的一手情报。**
* **`GET /info` 返回的 plist 全文** dump 一份，里面可能有别的延迟相关字段。

---

## 10. 有没有更低延迟的通道：结论是**没有**

| 通道 | 结论 | 依据 |
|---|---|---|
| **AirPlay 2 "Buffered Audio" 流** | **不能用于降低延迟** | Buffered 是**点播**模式：发送端把 AAC 尽快灌进接收端的大缓冲，接收端自己决定何时播、并可以拉取。shairport 文档说的"半秒或更少"指的是**起播等待**，不是实时链路延迟。我们的源是 live 系统混音，根本没有"提前送"的内容可送；而且失去 sync 包锚点后我们对播放时刻的控制反而更弱。还要额外做 AAC 编码（+ 编码器算法延迟 ~20–40 ms）。**净亏** |
| **AirPlay 屏幕镜像 / 视频通道** | 不可用 | 需要 FairPlay，HomePod 不是显示设备，且镜像链路延迟更高 |
| **蓝牙 A2DP** | **不存在** | HomePod 的蓝牙只用于配网/Handoff，**不提供 A2DP sink**（Apple 官方立场，多方报道一致） |
| **PTP 而不是 NTP 定时** | 不降延迟 | PTP（`timingProtocol: "PTP"`）是 Apple 自家发送端用的，同步精度更高，但**缓冲深度仍是发送端在锚点里选的**（shairport 看到 Apple 发 77175）。而且 PTP 要实现 IEEE 1588 客户端，工作量大一个数量级，收益是同步精度不是延迟 |
| **降低 `spf`（每包帧数）** | 收益 ≤ 8 ms，风险大 | 352 是 RAOP 全生态的约定值，改了兼容性未知；节省的是 §1 第 5 段那 8 ms，零头 |

**→ 结论：RAOP realtime + 小 `LATENCY` 就是 HomePod 上能做到的最低延迟通道。不用再找了。**

---

## 11. 实现建议清单（按优先级）

**P0 —— 不做就没法降延迟**

1. 把 `LATENCY` 收敛成一个 session 级配置，`AudioSender` / `SyncSender` / SETUP 的
   `latencyMin`/`latencyMax` 全从它取（§4.1）。`latencyMin ≤ 实际值 ≤ latencyMax`。
2. 修 Bug A：`startTs` / `headTs` 推迟到**发第一个音频包的那一刻**再初始化，
   并在同一刻先发 `0x90` sync 包（§4.2）。
3. 修 Bug B：sync 包的 NTP 用 `ts2ntp(head_ts)`（或更好：capture QPC → NTP），
   不要用 `ntpNow()`（§4.3、§5.3-A）。
4. 删掉 `AudioSender.pace()` 在 live 源路径上的调用；改成事件驱动直发（§5.2）。
5. loopback 静音期：在同一端点开一路全零 render 流保活（§5.1）。

**P1 —— 稳定性与可用性**

6. 解析并记录 `RECORD` 响应的 `Audio-Latency` 头（§9.6）。
7. 统计 control socket 上的 `0xD5` 重传请求速率 → UI 网络质量指示 + 自动升档建议（§6.4）。
8. 采集线程 / 发送线程上 MMCSS `"Pro Audio"`；热路径零 GC 分配；
   `GCLatencyMode.SustainedLowLatency`（§5.4）。
9. 档位切换用 TEARDOWN + 重建会话（§7.3）。注意别让 ChaCha20 nonce 计数器回退。

**P2 —— 体验**

10. "音画同步助手"面板：按当前档位生成 VLC / mpv / PotPlayer 的偏移值，一键复制（§8.2）。
11. 首次连接做链路探测（网卡类型 + ping），据此推荐档位（§7.2）。
12. 重采样器换 64–128 抽头 windowed-sinc（音质，非延迟）（§5.5）。

**P3 —— 可选**

13. Windows 11 的**按进程 loopback**（`ActivateAudioInterfaceAsync` +
    `AUDIOCLIENT_ACTIVATION_PARAMS` / `PROCESS_LOOPBACK`）可以只抓某个播放器的音频，
    避免把系统提示音也推到 HomePod。**对延迟没有帮助**（仍受 engine period 约束），
    只是功能性改进，且我未验证它是否也被拒绝低延迟初始化。

---

## 12. 待验证 / 不确定的点

| # | 问题 | 为什么重要 | 怎么定 |
|---|---|---|---|
| Q1 | HomePod 自身固定管线延迟是多少？`RECORD` 响应里的 `Audio-Latency` 报什么？ | 决定 250 ms 档是"实际 250"还是"实际 450" | §9.6，读响应头 + §9.5 反算 |
| Q2 | **AP2 上到底是 sync 包算术定 latency，还是 SETUP #2 的 `latencyMin` 定 latency？** owntone 注释说 AP2 走 `latencyMin`，但同一文件里又写着 `// TODO how do these latencys work?` | 决定档位旋钮到底拧哪一个；拧错了会出现"改了没反应" | §9.4 的 T5a / T5b。**在结论出来之前，两个值一律同步改**（`latencyMin = 实际 LATENCY`） |
| Q3 | HomePod 的重传检测/请求节奏是多少？ | 决定 250 ms 档到底还有没有重传保护 | 抓 control socket 上 `0xD5` 的到达时刻分布，反推它的 first_check 时间 |
| Q4 | `LATENCY` 的下限在哪？125 ms 会怎样？ | 决定是否值得做比 250 更激进的档 | §9.4 的 T4/T6 |
| Q5 | 别的输出端点（USB DAC、蓝牙、HDMI）的 `GetSharedModeEnginePeriod` 是否更小？ | 影响 §1 第 2 段那 10 ms | 用同一个 COM 探针枚举所有 render 端点跑一遍 |
| Q6 | NAudio 的 `WasapiLoopbackCapture` 默认缓冲多大？能不能设到 1 个 engine period？ | 如果用 NAudio 而不是裸 COM，可能白白多 80 ms | 读 NAudio 源码 / 实测；**保守做法是直接裸 COM 写 loopback**，本报告的探针代码已经把接口声明写好了 |
| Q7 | mpv `--audio-delay` 负值的确切语义 | 影响 §8.2 提示文案 | `mpv --list-options \| findstr audio-delay` 一条命令 |
| Q8 | HomePod 上多房间/立体声对（两只 HomePod 配对）时，缓冲是否被强制拉到 2 s？ | 如果用户把 HomePod 组了立体声对，低延迟档可能直接失效 | 真机试（本环境只有单只 HomePod 2 代，无法验证） |

---

## 附录 A：本机环境快照（复现用）

```
PC        : 192.168.1.110, 有线 Realtek PCIe 5GbE (LinkSpeed 1 Gbps)
            另有 vEthernet (Default Switch) 172.19.64.1  ← 发多播/绑网卡时要避开
HomePod   : woshi.local = 192.168.1.120:7000, HomePod 2 代 (AudioAccessory6,1)
            _raop TXT: ft=0x4A7FCA00,0x3C354BD0  sf=0x80404  md=0,1,2  et=0,3,5
                       vs=960.13.1  ov=26.6
            _airplay TXT: acl=0（不限家庭成员，可连），无密码
ping 192.168.1.120 -l 1444 -n 60 :
            0% loss, min 3 / avg 4.7 / max 12 ms, 直方图 3ms×2 4ms×25 5ms×28 6ms×4 12ms×1
默认渲染端点: 48000 Hz / 2ch / 32-bit float, engine period 480 帧 = 10.00 ms（共享模式无低延迟档）
.NET      : %USERPROFILE%\.dotnet\dotnet.exe  (10.0.400)   ← PATH 上的是 6.0.417，编不动 net10.0
Python    : 3.12.6, numpy 1.26.4, 无 scipy / soundfile；ffmpeg 8.1.1 已装
```

## 附录 B：sync 包与音频包的字节布局（降延迟时唯一要动的两个字段）

```
sync 包 (20 B, 每秒一个 → receiver controlPort, 全 BE)
  [0]    0x90 (首包) / 0x80
  [1]    0xD4
  [2:4]  0x0007
  [4:8]  rtptime − LATENCY        ← ★ 随档位变
  [8:12] ntp_sec                  ← ★ 应由 ts2ntp(head_ts) 或 capture QPC 换算，不是 ntpNow()
  [12:16] ntp_frac                ← ★ 同上
  [16:20] rtptime

音频包 (1444 B → receiver dataPort)
  [0]      0x80
  [1]      0xE0 (首包) / 0x60
  [2:4]    seq u16
  [4:8]    rtptime u32            ← ★ 首包 = LATENCY，随档位变；之后每包 +352
  [8:12]   ssrc u32 = RTSP session_id
  [12:1420] ChaCha20-Poly1305(shk, nonce = 4×0 ‖ counter u64 LE, AAD = header[4:12]) 密文
  [1420:1436] 16 B tag
  [1436:1444] counter u64 LE      ← ★ 切档位时【不要】把它清零（nonce 复用）
```

---

## 参考来源

- [shairport-sync `rtp.c`](https://github.com/mikebrady/shairport-sync/blob/master/rtp.c) — latency 夹取逻辑、AP2 realtime 的 77175 + 11025
- [shairport-sync `rtsp.c`](https://github.com/mikebrady/shairport-sync/blob/master/rtsp.c) — `Audio-Latency: 11025` / `0`，SDP min/max latency 解析
- [shairport-sync `AIRPLAY2.md`](https://github.com/mikebrady/shairport-sync/blob/master/AIRPLAY2.md) — Realtime ≈2 s vs Buffered
- [shairport-sync 默认配置](https://github.com/mikebrady/shairport-sync/blob/master/scripts/shairport-sync.conf) — resend 三个时间常量
- [libraop `raop_client.c`](https://github.com/philippe44/libraop/blob/master/src/raop_client.c) — `RAOP_LATENCY_MIN = 11025`，latency 作为发送端参数
- owntone（forked-daapd）`airplay.c` / `rtp_common.c` — `AIRPLAY_AUDIO_LATENCY_MS 250`、`start_buffer_ms`、"AirPlay 2: latency is communicated via latencyMin"（原文引用见同目录 `pyatv-authoritative-corrections.md` §3）
- [pyatv `raop/protocols/__init__.py`](https://github.com/postlund/pyatv/blob/master/pyatv/protocols/raop/protocols/__init__.py) — `latency = 22050 + 44100`
- [pyatv `raop/stream_client.py`](https://github.com/postlund/pyatv/blob/master/pyatv/protocols/raop/stream_client.py) — sync 包用 `ts2ntp(head_ts)`
- [TuneBlade Streaming Modes 文档](http://www.tuneblade.com/support/documentation/3.html) — 各接收端最小缓冲实测表
- [MS Learn: Loopback Recording](https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording) — loopback 只能共享模式
- [MS Q&A: LOOPBACK + IAudioClient3](https://learn.microsoft.com/en-us/answers/questions/280278/is-it-possible-to-use-software-loopback-functional) — `0x88890021`
- [MS Learn: IAudioClient3::GetSharedModeEnginePeriod](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclient3-getsharedmodeengineperiod)
- [PortAudio #935: loopback 无播放时不出数据](https://github.com/PortAudio/portaudio/issues/935)
