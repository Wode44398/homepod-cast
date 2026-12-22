# Windows 系统声音捕获方案（WASAPI loopback，C#）

> 写给接手实现的工程师。结论 + 可直接抄的常量/字节布局/代码。
>
> **实测环境**：Windows 11 Pro 26200（25H2）/ .NET 10.0.400 / 默认渲染端点 = `Odyssey G95SC (NVIDIA High Definition Audio)`。
> 本文里凡是标 **[实测]** 的数字都是我在这台机器上跑出来的（探针源码见文末"复现"一节）；
> 标 **[官方文档]** 的是 learn.microsoft.com 逐条核对过的；标 **[推测]** 的没验证过，别当结论用。
>
> 交付代码（**已编译通过，0 warning，两条后端都跑通了**）：
> - `docs/research/code/WasapiInterop.cs` — 全部 COM 接口 / 结构体 / P-Invoke
> - `docs/research/code/LoopbackCapture.cs` — 采集类骨架（启动/停止/静音补零/格式协商/设备切换/自动重建）
>
> 直接丢进 `src/HomePodCast.Audio/`（TFM 已经是 `net10.0-windows`、`AllowUnsafeBlocks=true`），改一下 namespace 即可。

---

## 0. TL;DR — 最终建议

**主用「进程级 loopback」（`ActivateAudioInterfaceAsync` + `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK`，EXCLUDE 自己的进程树），不要用经典的端点 loopback。**

这不是"加分项"，是**本项目的最优解**，理由是三条实测出来的硬差异：

| | 端点 loopback（经典） | **进程 loopback（推荐）** |
|---|---|---|
| 系统没声音时 | **一个包都不发**（4 秒 0 包，事件 20 次超时）[实测] | **连续不断，一秒不差**（3 秒 300 包 = 3.000 s）[实测] |
| 是否被主音量削 | **被削**。主音量 −8.001 dB 时，0.5 幅度正弦被捕获成 0.1990 = 0.5×0.3981 [实测] | **完全不受影响**，0.5 进 0.5 出，比特级透明 [实测] |
| 会不会录到自己 | 会（AirPlay app 若自己出声就自激） | EXCLUDE 模式结构性地不可能 |
| `DevicePosition` | 可用，与交付帧数严格一致 [实测] | **不可用**，每个包都重置（1500 包里 1499 次不连续）[实测] |
| 最低 Windows | Vista | **Windows 11 / Server 2022（build 20348）** [官方文档] |
| 需要保活渲染流 | **需要**，否则没数据 | 不需要 |

进程 loopback 唯一的代价是 **Win10 客户端（≤19045）用不了**。所以 `LoopbackCapture` 里做了
`CaptureBackend.Auto`：build ≥ 20348 走进程 loopback，否则退回端点 loopback + 静音保活渲染流 + 墙钟补零。

**格式**：无论哪条后端，都带上 `AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY`，
然后直接把 **AirPlay 想要的格式**（44100 Hz / 2ch）填进 `Initialize`，WASAPI 会替你做重采样 + 声道下混 + 位深转换。
**我们这边一行 DSP 都不用写。** [实测：44100/16、44100/24 packed、44100/32、44100 float32、44100 单声道、96000/16 全部 `Initialize` 返回 S_OK]

**位深选 float32，不要选 16 位**：让 WASAPI 转 16 位会加抖动（dither），数字静音都会变成 ±1 LSB 噪声
（[实测] 176400 个样本里 22.9% 非零，`maxAbs = 1`）。这会让 ALAC 压不动、也拿不到真静音。
自己在 float→S16 那一步决定要不要抖动。

---

## 1. WASAPI loopback 采集：事件驱动到底能不能用

### 1.1 结论：能，Win10 1703 起就修好了

> "In versions of Windows prior to Windows 10 1703, pull-mode capture client does not receive any
> events when a stream is initialized with event-driven buffering and is loopback-enabled. …
> In Windows 10 versions 1703 and higher, event-driven loopback clients are supported, and no
> longer need the workaround involving the render stream." — [官方文档] *Loopback Recording*

`IAudioClient::Initialize` 页写得更死：*"As of Windows 10 the relevant event handles are now set for
loopback-enabled streams that are active."* [官方文档]

**[实测]** `LOOPBACK | EVENTCALLBACK`，4 秒里 401 个包、事件超时 0 次、每包精确 480 帧 = 10.000 ms。
**那个"额外开一个事件驱动渲染流来驱动 loopback 时钟"的老技巧，在 Win10 1703+ 已经完全不需要了。**

但注意——**保活渲染流仍然需要，只是理由变了**（见 §2）：老技巧是为了拿"事件"，
现在是为了让音频引擎**根本上跑起来**。这两件事经常被混为一谈。

### 1.2 调用序列（端点 loopback）

```
CoCreateInstance(CLSID_MMDeviceEnumerator, IID_IMMDeviceEnumerator)
  → GetDefaultAudioEndpoint(eRender, eConsole)        ← 注意是 eRender，不是 eCapture
  → IMMDevice::Activate(IID_IAudioClient)
  → GetMixFormat()                                    ← 只有端点 loopback 有效
  → Initialize(AUDCLNT_SHAREMODE_SHARED,
               AUDCLNT_STREAMFLAGS_LOOPBACK
             | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
             | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
             | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
               hnsBufferDuration=0, hnsPeriodicity=0,  ← 共享+事件模式两个都必须 0 [官方文档]
               pFormat, NULL)
  → SetEventHandle(hEvent)                            ← 必须在 Start 之前
  → GetService(IID_IAudioCaptureClient)
  → Start()
  → loop { WaitForSingleObject(hEvent); while(GetBuffer()==S_OK && frames) {…; ReleaseBuffer(frames);} }
```

硬性约束（全部 [官方文档] + [实测] 一致）：

- loopback **只能共享模式**。独占模式设 LOOPBACK 会 `E_INVALIDARG`。
- loopback 必须开在**渲染**端点上；开在采集端点会返回 `AUDCLNT_E_WRONG_ENDPOINT_TYPE`。
- 共享 + `EVENTCALLBACK` 时 `hnsBufferDuration` 和 `hnsPeriodicity` **都必须为 0**，
  否则 `AUDCLNT_E_BUFDURATION_PERIOD_NOT_EQUAL`。缓冲大小由引擎决定。
- `GetBuffer` / `ReleaseBuffer` 必须**同线程严格交替**，连着调两次同一个会 `AUDCLNT_E_OUT_OF_ORDER`。
- 一个 `GetBuffer` 拿到的包要么**整包读走**，要么一帧不读（`ReleaseBuffer(0)`，下次还给你同一个包）。

### 1.3 轮询周期怎么定（如果被迫轮询）

用不着轮询——事件驱动在所有目标系统上都能用。但如果你非要轮询（比如某个奇葩驱动）：

**[实测] loopback 缓冲区大小 vs 请求时长**（共享模式，`GetBufferSize` 返回值）：

| 请求 `hnsBufferDuration` | 实际缓冲 | |
|---|---|---|
| 0 / 5 / 10 / 20 ms | **1056 帧 = 22.00 ms** | 地板值，2×周期+96 帧，压不下去 |
| 50 ms | 2400 帧 = 50.00 ms | |
| 100 ms | 4800 帧 = 100.00 ms | ← NAudio 默认 |
| 500 ms | 24000 帧 = 500.00 ms | |

轮询周期取 `min(半个缓冲, 半个引擎周期)`，即本机 **≤5 ms**；再小纯烧 CPU（一个引擎周期内不会有第二个包）。
但即使这样，抖动比事件驱动差一个量级，**别走这条路**。

---

## 2. 静音问题 —— 本项目最大的坑

### 2.1 现象（实测，不是传说）

端点 loopback，`LOOPBACK|EVENTCALLBACK`，系统完全没在放声音：

```
===== TEST A event, buf=0, NO keepalive =====
packets=0 frames=0 (0.000 s of audio in 4 s wall)
  silentPackets=0 discontinuity=0 timestampErr=0 eventTimeouts=20
  max wake gap = 214.51 ms
```

**4 秒 0 包，事件根本不触发。** 不是"发了带 SILENT 标记的包"——是**什么都不发**。
微软的解释是"WASAPI 只在有活跃渲染流时才往端点推数据"。

### 2.2 更坑的：SILENT 标记根本不出现

很多代码（包括 NAudio）靠 `AUDCLNT_BUFFERFLAGS_SILENT` 判断静音。**[实测] 它从来不置位**：

```
===== H4: endpoint loopback + keepalive: is delivered data all-zero? =====
  packets=201 frames=96480; packetsWithNonZeroSamples=0; packetsWithSILENTflag=0
```

数据确实全是 0.0f，但 flag 是 0。**别写 `if (flags & SILENT) 就补零` 这种逻辑**，
要判静音就自己扫样本（或按阈值）。

### 2.3 解法 A（推荐）：换进程 loopback，问题自动消失

```
===== H1: process loopback INCLUDE own pid, NOTHING rendering =====
  buffer=480 fr; packets=300 frames=144000 = 3.000 s in 3 s wall; silentFlag=0; eventTimeouts=0

===== H2: process loopback EXCLUDE own pid (= rest of system), nothing rendering =====
  buffer=480 fr; packets=301 frames=144480 = 3.010 s in 3 s wall; silentFlag=0; eventTimeouts=0
```

**进程 loopback 是一个自带时钟的虚拟设备**：不管目标进程有没有在出声，它都按引擎周期匀速吐包，
包里是真零。**15 秒测试：1500 个包，每包精确 441 帧（@44.1k），事件超时 0 次，不连续 0 次。**

这条路径下你**完全不需要补零逻辑**。这是选它的第一理由。

### 2.4 解法 B（Win10 回退）：静音保活渲染流 + 墙钟补零

在同一个端点上开一个共享模式渲染流，持续用 `ReleaseBuffer(n, AUDCLNT_BUFFERFLAGS_SILENT)` 推静音。
**[实测] 立刻从 0 包变成完美的每 10 ms 一包**，`devicePosition` 与交付帧数严格一致（`devPos span == framesEmitted`）。

代码见 `LoopbackCapture.cs` 里的 `SilentRenderKeepAlive`。要点：
- 用 mix format 初始化，`hnsBufferDuration = 100 ms`，push 模式（不需要事件）。
- 先预填一整个缓冲的静音，再 `Start()`。
- 后台线程每 20 ms `GetCurrentPadding` → 补满剩余空间。
- 代价：会让音频设备一直保持唤醒（省电/HDMI 休眠会被抑制），并且会在音量合成器里出现你的 app。

### 2.5 补零应该用什么时钟：**QPC，不能用 DevicePosition**

这是最容易写错的地方。**[实测] 两条后端的 `pu64DevicePosition` 行为完全不同**：

| | `DevicePosition` | `QPCPosition` |
|---|---|---|
| 端点 loopback | 跨静音间隙**连续不跳**（我专门做了 ON/OFF/ON 时间线测试，7 秒里 devPos 一次都没跳跃，只交付了 4.33 秒音频）| 有效，且是**未来时间戳** |
| 进程 loopback | **每包重置**，1500 包里 1499 次不连续，`devPos span = 441` 而 `frames = 661500` | 有效，且是**过去时间戳** |

所以：

- **绝对不能用 `DevicePosition` 去测静音间隙的长度。** 端点 loopback 引擎空转期间它压根不前进，
  你会以为"没丢帧"，实际上墙钟已经过去好几秒。
- **只能用 QPC。**

`GetBuffer` 写回的 `pu64QPCPosition` **不是原始 QPC 计数**，而是已经换算成 100 ns 单位的：
`*pu64QPCPosition = 10,000,000 * t / f`（`t` = `QueryPerformanceCounter`，`f` = `QueryPerformanceFrequency`）[官方文档]。
所以可以直接和你自己 `QueryPerformanceCounter()*1e7/freq` 出来的值相减。

**[实测] 时间戳相位（这条文档里没有，很关键）**：

- 端点 loopback：`now − packetQPC = −10.9 ms` → 时间戳在**未来**约一个引擎周期。
  物理意义：loopback 抽头在扬声器**之前**，你拿到的这批采样大约 11 ms 后才会被 DAC 播出去。
- 进程 loopback：`now − packetQPC = +10.2 ms` → 时间戳在**过去**约一个周期（就是这批采样被混音的时刻）。

两个偏移都是常数，所以拿来当单调时钟锚点没问题，**但别把它当"现在"**。

### 2.6 补零算法（防累积漂移）

`LoopbackCapture.cs` 里的实现，要点是 **只在"确实卡住"时才补，绝不因为 ppm 漂移而补**：

```csharp
// 只在 Start() 时取一次锚点，之后永不重锚（重锚会把间隙吃掉）
long epoch = Qpc100ns();
long lastPacket = epoch;
long _framesEmitted = 0;   // 包含补进去的静音，单调递增

// 每次唤醒：
if (gotAnyPacket) lastPacket = now;

// 25 ms（> 2 个引擎周期）没有任何包 ⇒ 流真的停了
if (!gotAnyPacket && now - lastPacket > 25 * 10_000) {
    long target = (long)((now - epoch) * (double)sampleRate / 10_000_000.0)
                  - sampleRate / 100;      // 故意落后墙钟 10 ms，给迟到的包留位置
    long shortfall = target - _framesEmitted;
    while (shortfall > 0) { EmitSilence(min(shortfall, 4096)); shortfall -= …; }
}
```

为什么这样不漂：

1. `epoch` 只取一次，`_framesEmitted` 单调累加（真实帧 + 补的静音），所以时间轴永远对齐到同一个原点，
   **不会有"每次补零都重置一次误差"的累积**。
2. 只在**停流**（>2 个周期没包）时补。设备时钟和 QPC 之间那点 ppm 差异永远达不到这个阈值，
   所以正常播放时一帧静音都不会插进去 —— 不会有咔哒声。
3. **永远只补、不丢帧**。如果设备时钟比 QPC 快，`_framesEmitted` 会慢慢超过 `target`，
   `shortfall` 变负，什么都不做。真正的长期时钟纪律（ppm 级）应该交给 AirPlay 那一层
   （它有 RTP 时间戳 + 接收端的 `NTP/PTP` 同步），采集层只负责"每一个真实帧都不丢，墙钟空洞用零填上"。

**[实测] 验证**：把保活流关掉，端点 loopback 5 秒 —— 90 个补零块，共 216348 帧 = 4.906 s，墙钟 5.009 s。
差 0.1 s = 启动握手 + 25 ms 阈值 + 故意留的 10 ms 滞后，符合设计。

对外要暴露 `TotalFrames`（含补零）和每块的 `Qpc100ns`，让 AirPlay 层自己做时钟纪律。

---

## 3. 格式协商

### 3.1 混音格式长什么样

`IAudioClient::GetMixFormat` 返回一块 `CoTaskMemAlloc` 的 `WAVEFORMATEX`，**用完必须 `CoTaskMemFree`**。
共享模式下它几乎总是 `WAVEFORMATEXTENSIBLE`：

**[实测] 本机**：
```
tag=0xFFFE(EXTENSIBLE) ch=2 rate=48000 bits=32 block=8 avg=384000 cbSize=22
  | validBits=32 channelMask=0x3(FL|FR) subFormat=KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
```

字节布局（`#include <pshpack1.h>`，**Pack = 1**，别用默认对齐）：

```
WAVEFORMATEX            = 18 bytes
  +0  WORD  wFormatTag        1=PCM, 3=IEEE_FLOAT, 0xFFFE=EXTENSIBLE
  +2  WORD  nChannels
  +4  DWORD nSamplesPerSec
  +8  DWORD nAvgBytesPerSec
  +12 WORD  nBlockAlign       = nChannels * wBitsPerSample / 8
  +14 WORD  wBitsPerSample    容器位数（24-bit packed 时是 24）
  +16 WORD  cbSize            EXTENSIBLE 时 = 22

WAVEFORMATEXTENSIBLE    = 40 bytes  (18 + 22)
  +18 WORD  wValidBitsPerSample   (union: wSamplesPerBlock / wReserved)
  +20 DWORD dwChannelMask         SPEAKER_* 位掩码
  +24 GUID  SubFormat             16 bytes
```

关键 GUID（`ksmedia.h`，已核对）：
```
KSDATAFORMAT_SUBTYPE_PCM        = {00000001-0000-0010-8000-00AA00389B71}
KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = {00000003-0000-0010-8000-00AA00389B71}
```
规律是 `DEFINE_WAVEFORMATEX_GUID(x) = {0000000x-0000-0010-8000-00AA00389B71}`，
即前 4 字节就是 `wFormatTag`。所以判断 EXTENSIBLE 的实际类型：读 `SubFormat.Data1`。

### 3.2 别自己处理 >2 声道 / 24-bit packed —— 让 WASAPI 干

带上 `AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM`，直接把目标格式塞进 `Initialize`。

**[实测] 端点 loopback**：
```
Initialize(44100/16/2, 不带 AUTOCONVERTPCM)                    -> 0x88890008 AUDCLNT_E_UNSUPPORTED_FORMAT
Initialize(44100/16/2, AUTOCONVERTPCM|SRC_DEFAULT_QUALITY)     -> 0x00000000  ✓
    GetBufferSize=974 frames (22.09 ms @44.1k)
    packets=201 frames=88641 = 2.010 s in 2 s wall (每包精确 441 帧)
```

**[实测] 进程 loopback，全部 S_OK**：
```
PCM 44100/16/2             -> S_OK  buffer=441 frames
PCM 44100/24/2 (packed)    -> S_OK  buffer=441 frames
PCM 44100/32/2             -> S_OK  buffer=441 frames
FLOAT 44100/32/2           -> S_OK  buffer=441 frames
PCM 44100/16/1 (mono)      -> S_OK  buffer=441 frames   ← 声道下混也帮你做
PCM 96000/16/2             -> S_OK  buffer=960 frames
```

所以 5.1/7.1 输出、24-bit 设备、48k↔44.1k 全部一行代码解决：请求 `44100 / 2ch / float32`。
质量：`AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY` 打开更好的重采样器（不带的话用低质量档）[官方文档]。

**如果你还是想自己解析（比如要做上游 bit-perfect 检测），24-bit packed 的读法**：
每样本 3 字节小端有符号，`sample = (int)(b[0] | b[1]<<8 | b[2]<<16) << 8 >> 8`（算术右移做符号扩展）。
注意 `wBitsPerSample=32 && wValidBitsPerSample=24` 是**另一回事**（4 字节容器里放 24 位），别混。

### 3.3 dither 陷阱

**[实测]** 让 WASAPI 转 16 位时，纯数字静音出来是 ±1 LSB 的抖动噪声：

```
[16-bit silence amplitude] samples=176400 nonZero=40481 (22.9%) maxAbs=1
  |v| histogram: 0:135919  1:40481  2:0 …
```

后果：
- "是否静音"检测不能用 `== 0`，要用阈值。
- ALAC 压缩率大幅下降（随机 LSB 不可压）。静音时本来能压到接近 0，现在接近 1.4 Mbps。

**建议：采集用 float32，自己做 float→S16**（要不要 TPDF dither 自己定）。

---

## 4. IAudioClient3 低延迟引擎：**对 loopback 无效**

### 4.1 结论

**`IAudioClient3::InitializeSharedAudioStream` 不接受 `AUDCLNT_STREAMFLAGS_LOOPBACK`。**

[官方文档] 明确列出支持的 flag 只有一个：
> "The supported AUDCLNT_STREAMFLAGS_XXX Constants for this parameter when using this method are:
> - AUDCLNT_STREAMFLAGS_EVENTCALLBACK"

**[实测] 印证**：
```
InitializeSharedAudioStream(LOOPBACK|EVENTCALLBACK, period=480) -> 0x88890021
                                                   = AUDCLNT_E_INVALID_STREAM_FLAG
```
（用 `pMinPeriodInFrames` 和 `pDefaultPeriodInFrames` 各试一次，都是同一个错误码。）

**所以：低延迟音频引擎这条路对 loopback 完全走不通，不要在上面浪费时间。**

### 4.2 而且这台机器上它本来也没用

**[实测]**
```
GetDevicePeriod:            default=10.000 ms   minimum=3.000 ms
GetSharedModeEnginePeriod:  default=480 (10.000 ms)  fundamental=480 (10.000 ms)
                            min=480 (10.000 ms)      max=480 (10.000 ms)
GetCurrentSharedModeEnginePeriod: 480 frames = 10.000 ms
```

`min == default == max == fundamental == 480`，说明**驱动没有声明小缓冲支持**（NVIDIA HDMI 音频），
引擎周期被锁死在 10 ms。文档里那个 "min=48 frames (1.09 ms)" 的例子需要驱动在
`SupportsSmallBufferSizes` / `MinimumBufferSize` INF 属性里声明才成立 [推测：具体属性名我没核对，
只确认了"取决于驱动能力"这个方向]。

`GetSharedModeEnginePeriod` 仍然值得调 —— 它是**判断本机引擎周期的权威手段**，
比 `GetDevicePeriod` 的 `minimum`（3 ms，那是硬件理论最小，不代表引擎会用）靠谱。

### 4.3 API 签名（已逐条核对）

```cpp
// IAudioClient3 : IAudioClient2 : IAudioClient   IID = 7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42
HRESULT GetSharedModeEnginePeriod(const WAVEFORMATEX *pFormat,
                                  UINT32 *pDefaultPeriodInFrames,
                                  UINT32 *pFundamentalPeriodInFrames,
                                  UINT32 *pMinPeriodInFrames,
                                  UINT32 *pMaxPeriodInFrames);
HRESULT GetCurrentSharedModeEnginePeriod(WAVEFORMATEX **ppFormat,     // CoTaskMemFree
                                         UINT32 *pCurrentPeriodInFrames);
HRESULT InitializeSharedAudioStream(DWORD StreamFlags, UINT32 PeriodInFrames,
                                    const WAVEFORMATEX *pFormat, LPCGUID AudioSessionGuid);
```
`PeriodInFrames` 必须是 `pFundamentalPeriodInFrames` 的整数倍，且落在 `[pMin, pMax]`，
否则 `AUDCLNT_E_INVALID_DEVICE_PERIOD` [官方文档]。

---

## 5. 进程级 loopback（详解，因为它是我们的主路径）

### 5.1 常量与结构体（逐字节核对过 `audioclientactivationparams.h`）

来源：`microsoft/win32metadata` 里的 `RecompiledIdlHeaders/um/audioclientactivationparams.h`。

```cpp
// 门槛：#if (NTDDI_VERSION >= NTDDI_WIN10_FE)  ⇒ build 20348
#define VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK L"VAD\\Process_Loopback"
//                                    C# 写法： @"VAD\Process_Loopback"

typedef enum PROCESS_LOOPBACK_MODE {
    PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0,
    PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE = 1
} PROCESS_LOOPBACK_MODE;

typedef struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS {
    DWORD                 TargetProcessId;      // +0
    PROCESS_LOOPBACK_MODE ProcessLoopbackMode;  // +4
} AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS;          // 8 bytes

typedef enum AUDIOCLIENT_ACTIVATION_TYPE {
    AUDIOCLIENT_ACTIVATION_TYPE_DEFAULT          = 0,
    AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1
} AUDIOCLIENT_ACTIVATION_TYPE;

typedef struct AUDIOCLIENT_ACTIVATION_PARAMS {
    AUDIOCLIENT_ACTIVATION_TYPE ActivationType;                 // +0
    union { AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams; };  // +4
} AUDIOCLIENT_ACTIVATION_PARAMS;                 // 12 bytes  [实测 Marshal.SizeOf == 12]
```

```cpp
HRESULT WINAPI ActivateAudioInterfaceAsync(          // mmdevapi.dll
    LPCWSTR deviceInterfacePath,
    REFIID riid,
    PROPVARIANT *activationParams,                   // VT_BLOB 包住上面那 12 字节
    IActivateAudioInterfaceCompletionHandler *completionHandler,
    IActivateAudioInterfaceAsyncOperation **activationOperation);

// IActivateAudioInterfaceAsyncOperation   IID = 72A22D78-CDE4-431D-B8CC-843A71199B6D
HRESULT GetActivateResult(HRESULT *activateResult, IUnknown **activatedInterface);
// IActivateAudioInterfaceCompletionHandler IID = 41D949AB-9862-444A-80F6-C261334DA5EB
HRESULT ActivateCompleted(IActivateAudioInterfaceAsyncOperation *activateOperation);
```

**PROPVARIANT 的 VT_BLOB 布局（x64）** —— 这是 C# 里最容易翻车的一块，我实测通过的定义：

```csharp
[StructLayout(LayoutKind.Sequential)]
struct PROPVARIANT_BLOB {
    public ushort vt;            // +0   VT_BLOB = 65 (0x41)
    public ushort wReserved1;    // +2
    public ushort wReserved2;    // +4
    public ushort wReserved3;    // +6
    public uint   cbSize;        // +8   = 12
    public uint   _pad;          // +12  x64 下指针要 8 字节对齐
    public IntPtr pBlobData;     // +16  指向 AUDIOCLIENT_ACTIVATION_PARAMS
}
```
（x86 上没有 `_pad`，`pBlobData` 在 +12。项目是 x64/AnyCPU-64，按上面写就行。）

### 5.2 C# 调用流程（实测跑通）

```csharp
var ap = new AUDIOCLIENT_ACTIVATION_PARAMS {
    ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.PROCESS_LOOPBACK,
    ProcessLoopbackParams = new() {
        TargetProcessId    = (uint)Environment.ProcessId,
        ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.EXCLUDE_TARGET_PROCESS_TREE  // 抓全系统，除了自己
    }
};
// → 拷进非托管内存 → 包成 VT_BLOB PROPVARIANT
// → ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", IID_IAudioClient, pPv, handler, out op)
// → 等 handler.ActivateCompleted 触发（在 MTA 线程上回调）
// → op.GetActivateResult(out hr, out iface) → (IAudioClient)iface
```

**完整可用实现见 `LoopbackCapture.ActivateProcessLoopback()`。**

### 5.3 坑（全部实测）

1. **`GetMixFormat` 返回 `E_NOTIMPL (0x80004001)`。** 这个虚拟设备没有"原生格式"，
   你**必须**自己造一个 `WAVEFORMATEX` 传给 `Initialize`，并且**必须**带 `AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM`。
   （微软官方 `ApplicationLoopback` 示例也是硬编码一个 `WAVE_FORMAT_PCM 44100/16/2` 然后带 AUTOCONVERTPCM。）
2. **`TargetProcessId = 0` 会 `E_INVALIDARG (0x80070057)`。** 不能用"0 = 全部"这种偷懒写法。
   要抓全系统就用 `EXCLUDE` + 自己的 PID。
3. **`DevicePosition` 每包重置，不能用。** 自己数帧。
4. `Initialize` 的 flag 组合必须是 `LOOPBACK | EVENTCALLBACK | AUTOCONVERTPCM`（示例里还可选 `SRC_DEFAULT_QUALITY`）。
5. 缓冲区就是**一个引擎周期**（441 帧 @44.1k / 480 @48k / 960 @96k），比端点 loopback 的 1056 帧更紧，
   排空必须及时。
6. **Windows 版本门槛硬**：build 20348 = Windows Server 2022 / Windows 11。
   Windows 10 客户端最高 19045 < 20348，**Win10 一定用不了**。
   运行时判断：`Environment.OSVersion.Version.Build >= 20348`。

### 5.4 可行性与代价总评

**可行性：完全可行，我已经跑通。** 代价约 100 行 interop（一个 handler 类 + 一次 PROPVARIANT 打包），
换来的是：不用保活渲染流、不用补零、不受音量影响、不会自激。
**对这个项目来说它不是加分项，是主方案。**

---

## 6. 设备切换 / 默认设备变化 / 独占模式抢占

### 6.1 IMMNotificationClient（vtable 顺序已核对）

```cpp
// IID = 7991EEC9-7E89-4D85-8390-6C703CEC60C0，继承 IUnknown
HRESULT OnDeviceStateChanged(LPCWSTR pwstrDeviceId, DWORD dwNewState);   // 第 1 个
HRESULT OnDeviceAdded(LPCWSTR pwstrDeviceId);                            // 第 2 个
HRESULT OnDeviceRemoved(LPCWSTR pwstrDeviceId);                          // 第 3 个
HRESULT OnDefaultDeviceChanged(EDataFlow flow, ERole role, LPCWSTR pwstrDefaultDeviceId);
HRESULT OnPropertyValueChanged(LPCWSTR pwstrDeviceId, const PROPERTYKEY key);
```
> **C# 里方法声明顺序 = vtable 顺序**，写反了就是随机崩溃。上面这个顺序是从头文件抄的，
> 注意 `OnDefaultDeviceChanged` 排第 4 不是第 1（文档页的表格是按字母排的，别照抄）。

`DEVICE_STATE_*`：`ACTIVE=0x1  DISABLED=0x2  NOTPRESENT=0x4  UNPLUGGED=0x8  STATEMASK_ALL=0xF`
`EDataFlow`：`eRender=0  eCapture=1  eAll=2`；`ERole`：`eConsole=0  eMultimedia=1  eCommunications=2`

注册/注销：`IMMDeviceEnumerator::RegisterEndpointNotificationCallback / UnregisterEndpointNotificationCallback`。

### 6.2 回调里的三条铁律 [官方文档]

1. **不能阻塞**。回调里绝不能等任何同步对象。
2. **不能在回调里调 Register/Unregister**（死锁）。
3. **不能在回调里释放 MMDevice 对象的最后一个引用**。

所以回调实现只做一件事：`_rebuildRequested = true`（volatile bool）。
采集线程在每次唤醒时检查这个标志，跳出内层循环，走完整的 teardown → rebuild。
`LoopbackCapture.DeviceWatcher` 就是这么写的。

### 6.3 断流后如何无缝重建

要处理的三类事件：

| 触发 | 表现 | 处理 |
|---|---|---|
| 默认渲染设备切换 | `OnDefaultDeviceChanged(eRender, eConsole, …)`；老流可能还在跑但抓的是旧设备 | 置标志 → 重建 |
| 设备拔出 / 禁用 | `GetBuffer` 返回 `AUDCLNT_E_DEVICE_INVALIDATED (0x88890004)` | catch → 重建（带退避） |
| **别的 app 抢独占模式** | 共享流被踢掉，`AUDCLNT_E_DEVICE_INVALIDATED` 或 `AUDCLNT_E_RESOURCES_INVALIDATED (0x88890026)`；重新 `Initialize` 会 `AUDCLNT_E_DEVICE_IN_USE (0x8889000A)` | 重建循环 + 指数退避（100 ms → 2 s 封顶），独占方释放后自动恢复 |

`LoopbackCapture.ThreadMain` 就是这个结构：外层 `while(_running) { try CaptureSession(); catch → 退避 }`，
`CaptureSession()` 每次都从 `CoCreateInstance` 重新建整条链，`finally` 里严格逆序释放。

**"无缝"能做到什么程度**：切换设备期间会有一个几十到几百 ms 的空洞。
两个选择：(a) 用补零逻辑填上（AirPlay 那头听到一小段静音，不断连）；
(b) 走进程 loopback —— **它根本不绑定端点，默认设备切换时理论上不需要重建**
[推测：我没法脚本化地切默认设备来验证，见 §10 遗留问题]。

### 6.4 端点选择的一个细节

`GetDefaultAudioEndpoint(eRender, role)` 的 `role`：
- `eConsole` / `eMultimedia`：本机上两者返回同一个设备，但语义上 **loopback 抓"音乐/游戏"应该用 `eMultimedia`**
  （NAudio 的 `WasapiLoopbackCapture` 就用 `eMultimedia`）。
- `eCommunications` 是通话设备，别用。

建议跟随 `eConsole`（用户在托盘里选的那个"默认设备"），因为用户直觉上"我听到的声音"= console 设备。
如果两者不同（有人把默认通信设备设成耳机），要在 UI 里说清楚抓的是哪个。

---

## 7. NAudio 用不用？—— **不用**

### 7.1 NAudio 2.x `WasapiLoopbackCapture` 内部到底怎么跑的

源码：`NAudio.Wasapi/WasapiLoopbackCapture.cs` + `WasapiCapture.cs`（github.com/naudio/NAudio，main 分支）。

```csharp
public WasapiLoopbackCapture(MMDevice captureDevice) : base(captureDevice) { }
public WasapiCapture(MMDevice captureDevice) : this(captureDevice, false) { }
public WasapiCapture(MMDevice d, bool useEventSync) : this(d, useEventSync, 100) { }
```

**⇒ `WasapiLoopbackCapture` 只有 `(MMDevice)` 这一个构造，它写死了 `useEventSync = false`、
`audioBufferMillisecondsLength = 100`。** 也就是说：

- **它是轮询的，不是事件驱动的**（`WasapiLoopbackCapture` 根本没有暴露 `useEventSync` 的构造函数）。
- 轮询循环：
  ```csharp
  long actualDuration = ReftimesPerSec * bufferFrameCount / waveFormat.SampleRate;
  int sleepMilliseconds = (int)(actualDuration / ReftimesPerMillisec / 2);
  while (capturing) { Thread.Sleep(sleepMilliseconds); ReadNextPacket(capture); }
  ```
- **[实测] 请求 100 ms → `GetBufferSize` 真的给 4800 帧 = 100 ms → `sleepMilliseconds = 50`。**
  **NAudio 默认是 50 ms 一次的 `Thread.Sleep` 轮询，100 ms 缓冲。**
  对比我们的事件驱动：10 ms 周期，包一到就醒。**差 5 倍。**

### 7.2 更要命的：它没有墙钟补零

`ReadNextPacket` 的逻辑：
```csharp
int packetSize = capture.GetNextPacketSize();
while (packetSize != 0) { … 拷贝或清零 … packetSize = capture.GetNextPacketSize(); }
DataAvailable?.Invoke(this, new WaveInEventArgs(recordBuffer, recordBufferOffset));
```
系统没声音时 `packetSize` 恒为 0，于是每 50 ms 触发一次 **`bytesRecorded = 0` 的空事件**。
**NAudio 完全不知道墙钟走了多久，也不会补零。** 我们必须自己在上面套一层 —— 那 §2.6 那套逻辑一行都省不掉。

它对 `AUDCLNT_BUFFERFLAGS_SILENT` 的处理（`Array.Clear`）只在 WASAPI **真的交付了**一个 SILENT 包时生效，
而 §2.2 实测这个 flag 在 loopback 上**从不置位**，所以这段代码在我们的场景里是死代码。

### 7.3 其它硬伤

- `AudioCaptureClient.GetBuffer(out framesAvailable, out flags)` —— **它把 `DevicePosition` 和
  `QPCPosition` 直接丢了**，没暴露出来。没有时间戳就没法做时钟纪律，这对 AirPlay 是致命的。
- 没有进程级 loopback（naudio/NAudio#878 至今开着）。
- 没有 MMCSS。
- `WasapiLoopbackCapture` 用 `eMultimedia` 角色，且没有 `IMMNotificationClient` 重建逻辑。

### 7.4 代码量对比

| | 自己写 interop | 用 NAudio |
|---|---|---|
| 代码量 | interop 约 340 行（一次写完不再动）+ 采集类约 330 行 | 采集类仍然要写约 250 行（补零/时间戳/重建/进程 loopback 全得自己加） |
| 依赖 | 0 | NAudio 2.x（+ `NAudio.Wasapi`），跟着它的 COM 封装走 |
| 能拿到的 | 全部（时间戳、进程 loopback、IAudioClient3、MMCSS） | 阉割版，要么 fork 要么反射 |
| NativeAOT | ComImport 版不行，改 vtable 调用即可（见 §11） | 更麻烦 |

**结论：不用 NAudio。** 省不下多少代码，却把最关键的三样（时间戳、事件驱动、进程 loopback）都堵死了。
`WasapiInterop.cs` 已经写好并验证过，直接拿去用。

---

## 8. 线程与 MMCSS

### 8.1 结论：要提优先级，用 `"Pro Audio"`

**[实测] 本机 `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks`**
下有：`Audio` / `Capture` / `DisplayPostProcessing` / `Distribution` / `Games` / `Playback` / `Pro Audio` / `Window Manager`。

`Pro Audio` 的属性：`Scheduling Category = High`、`Priority = 1`、`Clock Rate = 10000`（1 ms）、`GPU Priority = 8`。
`Pro Audio` 的 Scheduling Category 是 High，比 `Audio`（通常是 Medium）更高，是音频线程的标准选择。

### 8.2 C# 调用（实测成功）

```csharp
[DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

[DllImport("avrt.dll", SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

[DllImport("avrt.dll", SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool AvSetMmThreadPriority(IntPtr avrtHandle, int priority);
// AVRT_PRIORITY: VERYLOW=-2 LOW=-1 NORMAL=0 HIGH=1 CRITICAL=2
```

用法（**必须在采集线程自己上面调**，MMCSS 是 per-thread 的）：
```csharp
uint taskIndex = 0;                                  // 第一次必须传 0 [官方文档]
IntPtr h = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
if (h != IntPtr.Zero) AvSetMmThreadPriority(h, 2);   // AVRT_PRIORITY_CRITICAL
try { …采集循环… }
finally { if (h != IntPtr.Zero) AvRevertMmThreadCharacteristics(h); }
```

**[实测]**
```
AvSetMmThreadCharacteristicsW("Pro Audio") -> handle=0x508 idx=1146 lastErr=0
AvSetMmThreadPriority(CRITICAL)            -> True lastErr=0
AvRevertMmThreadCharacteristics            -> True
```

失败返回 **0**（不是 `INVALID_HANDLE_VALUE`），`GetLastError` 可能是
`ERROR_INVALID_TASK_INDEX` / `ERROR_INVALID_TASK_NAME` / `ERROR_PRIVILEGE_NOT_HELD` [官方文档]。
失败不要 throw，降级继续跑就行。

### 8.3 其它线程注意事项

- 采集线程必须是 **MTA**（`thread.SetApartmentState(ApartmentState.MTA)`），
  `ActivateAudioInterfaceAsync` 的完成回调也是在 MTA 线程上来的。
  （文档里那句"Win8 下第一次用 IAudioClient 应该在 STA 线程"是历史遗留，实践中 MTA 全程没问题 [实测]。）
- 不要在采集线程里做 ALAC 编码 / 网络发送 —— 通过无锁环形缓冲交给另一个线程。
- `DataAvailable` 回调目前是在采集线程上同步触发的，回调里**不能阻塞**。
  生产版本请把 `Emit` 里那个 `new byte[bytes]` 换成池化环形缓冲（`ArrayPool<byte>` 或自己的 ring）。
- `Thread.Priority = Highest` 只是保险，真正起作用的是 MMCSS。

---

## 9. 延迟账本

### 9.1 分段（本机，引擎周期 10 ms）

| 段 | 延迟 | 来源 |
|---|---|---|
| ① app 写进自己的渲染缓冲 → 引擎混音 | 不计入我们 | loopback 抽头在混音输出，app 提前写多久无所谓 |
| ② 混音周期量化：一个采样最多等一个周期才被打包 | **0 – 10 ms（均值 5）** | [实测] 引擎周期 480 帧 = 10.000 ms，每包精确一个周期 |
| ③ 事件触发 → 我们的线程被调度醒 | **典型 0，抖动 −3.8 / +6.5 ms** | [实测] 唤醒间隔 min 6.217 / mean 10.000 / max 16.472 ms（已开 Pro Audio MMCSS） |
| ④ `GetBuffer` + memcpy 一个周期 | < 0.1 ms | 441 帧 × 8 B = 3.5 KB |
| **① → 字节到手 合计** | **典型 ~10 ms，最坏观测 ~17 ms** | |

缓冲区容量（不是延迟，是余量）：
- 端点 loopback：`GetBufferSize = 1056 帧 = 22.00 ms`（地板值，请求更小无效）[实测]
- 进程 loopback：`GetBufferSize = 441/480/960 帧 = 恰好一个引擎周期 = 10 ms` [实测]

进程 loopback 只有 10 ms 余量，而 ③ 的最坏唤醒间隔是 16.5 ms —— **理论上有溢出风险**。
实测 15 秒 1500 包里 `DATA_DISCONTINUITY = 0`、`eventTimeouts = 0`，说明实际没丢，
但生产版本务必把 `AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY` 计数上报，作为丢帧告警。

### 9.2 相对扬声器的相位（这条很有用）

`now − packetQPC`：
- **端点 loopback = −10.9 ms** → 我们拿到字节时，这批采样**还要 11 ms 才会从扬声器出来**。
  也就是说本地音箱和 AirPlay 的相位差里，我们**先赚了 11 ms**。
- **进程 loopback = +10.2 ms** → 抽头落后 app 一个周期；和扬声器没有确定关系（VAD 不是端点）。

### 9.3 到 HomePod 的总账（供参考，非本文实测）

采集 ~10 ms + ALAC 编码 ~1 帧(352 samples @44.1k = 8 ms) + RTP 打包/发送 + Wi-Fi + HomePod 抖动缓冲。
AirPlay 2 的接收端缓冲通常是 **2 秒**量级，所以采集这 10–17 ms 在总延迟里可以忽略；
**采集端真正重要的不是绝对延迟，而是"不丢帧 + 时间戳可信"**。这也是不用 NAudio 的核心理由。

---

## 10. 遗留问题 / 需要真机或后续验证

1. **默认设备切换时，进程 loopback 会怎样？** 我没法在脚本里安全地改用户的默认输出设备。
   假设（未验证）：VAD 不绑定端点，切换默认设备**不需要重建**。上真机时手动切一次验证。
2. **进程 loopback 会不会抓到"输出到非默认设备"的 app？** 按语义应该会（它按进程过滤，不按端点）。
   如果会，那么用户把某个 app 单独指到别的声卡时，AirPlay 里也会听到 —— 可能是 bug 也可能是 feature，需要产品决策。
3. **长时漂移（ppm 级）**。15 秒测出来 −159 / −105 / +13.7 ppm，全被"循环退出点落在包边界"的量化误差淹没了，
   不能当真实漂移。需要一次 ≥30 分钟的 soak：记录 `TotalFrames` vs QPC，算真实 ppm，
   决定 AirPlay 层要不要做重采样补偿。
4. **`AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM` 的重采样质量**。带 `SRC_DEFAULT_QUALITY` 之后具体是什么算法、
   THD+N 多少，微软没公开。要做客观测量的话，渲染一个扫频进去、从 loopback 抓出来做 FFT。
5. **进程 loopback 不带 `AUTOCONVERTPCM` 能不能 Initialize**？我没试（既然 `GetMixFormat` 是 `E_NOTIMPL`，
   理论上没有"原生格式"可匹配，应该必须带）。微软官方示例始终带着它。
6. **`IAudioClient3` 在支持小缓冲的驱动上（如 RealtekUAD / ASIO 类）会不会给出 <10 ms 的引擎周期**，
   以及那时端点 loopback 的包大小会不会跟着变小。本机驱动锁死 10 ms，测不了。
   **不影响结论**（§4 已证明 loopback 用不了 `InitializeSharedAudioStream`），只影响②段延迟的估计。
7. **多用户 / 服务场景**：文档说 loopback 默认包含所有终端服务会话的混音，session 0 里的服务也能抓到全部。
   我们是普通桌面 app，没验证过。
8. **DRM 保护内容**：文档明确说受信任驱动不允许 loopback 捕获受保护流。Netflix/Apple TV app 之类
   走 PlayReady 的内容可能抓不到（会是静音或直接不出声）。**需要真机验证**，这是产品级风险。
9. **进程 loopback 需不需要特殊权限/manifest**。[实测] 非管理员的普通控制台 app 直接成功。
   但 EXCLUDE 模式实际上等于"抓全系统"，杀软/EDR 会不会介入未知。

---

## 11. 关于 NativeAOT

交付的 `WasapiInterop.cs` 用的是 `[ComImport]` + 内置 COM 互操作。**这在 NativeAOT 下不可用**
（NativeAOT 禁用 built-in COM）。如果最终要 AOT 发布：

把每个接口换成"取 vtable 指针 + `delegate* unmanaged<...>` 调用"：
```csharp
// 例：IAudioCaptureClient::GetBuffer 是 vtable 第 4 项（QI/AddRef/Release 之后）
void** vtbl = *(void***)pThis;
var fn = (delegate* unmanaged[MemberFunction]<void*, byte**, uint*, uint*, ulong*, ulong*, int>)vtbl[3];
int hr = fn(pThis, &pData, &frames, &flags, &devPos, &qpc);
```
vtable 下标 = 3 + （本文各接口方法声明顺序中的位置）。本文里所有接口的方法顺序都是从
`mingw-w64` 头文件逐条抄的，**就是 vtable 顺序**，可以直接照着数。

`IActivateAudioInterfaceCompletionHandler` 是我们实现的（callee 侧），AOT 下需要手工造一个
带 vtable 的 native 结构 + `[UnmanagedCallersOnly]` 方法。这是唯一麻烦的一处。

**建议：先按 ComImport 版本落地（已验证可跑），AOT 作为后续优化项。**

---

## 12. Interop 速查表（全部逐条核对过）

### 12.1 GUID

来源：`mingw-w64` 头文件（`DEFINE_GUID` 行）+ `win32metadata` 重编译头，二者一致。

```
CLSID_MMDeviceEnumerator                  BCDE0395-E52F-467C-8E3D-C4579291692E
IID_IMMDeviceEnumerator                   A95664D2-9614-4F35-A746-DE8DB63617E6
IID_IMMDeviceCollection                   0BD7A1BE-7A1A-44DB-8397-CC5392387B5E
IID_IMMDevice                             D666063F-1587-4E43-81F1-B948E807363F
IID_IMMEndpoint                           1BE09788-6894-4089-8586-9A2A6C265AC5
IID_IMMNotificationClient                 7991EEC9-7E89-4D85-8390-6C703CEC60C0
IID_IPropertyStore                        886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99
IID_IAudioClient                          1CB9AD4C-DBFA-4C32-B178-C2F568A703B2
IID_IAudioClient2                         726778CD-F60A-4EDA-82DE-E47610CD78AA
IID_IAudioClient3                         7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42
IID_IAudioCaptureClient                   C8ADBD64-E71E-48A0-A4DE-185C395CD317
IID_IAudioRenderClient                    F294ACFC-3146-4483-A7BF-ADDCA7C260E2
IID_IAudioClock                           CD63314F-3FBA-4A1B-812C-EF96358728E7
IID_IAudioClock2                          6F49FF73-6727-49AC-A008-D98CF5E70048
IID_ISimpleAudioVolume                    87CE5498-68D6-44E5-9215-6DA47EF883D8
IID_IAudioEndpointVolume                  5CDF2C82-841E-4546-9722-0CF74078229A
IID_IActivateAudioInterfaceAsyncOperation 72A22D78-CDE4-431D-B8CC-843A71199B6D
IID_IActivateAudioInterfaceCompletionHandler 41D949AB-9862-444A-80F6-C261334DA5EB

PKEY_Device_FriendlyName        fmtid={A45C254E-DF1C-4EFD-8020-67D146A850E0} pid=14
PKEY_AudioEngine_DeviceFormat   fmtid={F19F064D-082C-4E27-BC73-6882A1BB8E4C} pid=0
```

### 12.2 常量

`audiosessiontypes.h`：
```
AUDCLNT_SHAREMODE_SHARED     = 0
AUDCLNT_SHAREMODE_EXCLUSIVE  = 1

AUDCLNT_STREAMFLAGS_CROSSPROCESS        0x00010000
AUDCLNT_STREAMFLAGS_LOOPBACK            0x00020000
AUDCLNT_STREAMFLAGS_EVENTCALLBACK       0x00040000
AUDCLNT_STREAMFLAGS_NOPERSIST           0x00080000
AUDCLNT_STREAMFLAGS_RATEADJUST          0x00100000
AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY 0x08000000
AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM      0x80000000
AUDCLNT_SESSIONFLAGS_EXPIREWHENUNOWNED  0x10000000
AUDCLNT_SESSIONFLAGS_DISPLAY_HIDE       0x20000000
AUDCLNT_SESSIONFLAGS_DISPLAY_HIDEWHENEXPIRED 0x40000000
```

`_AUDCLNT_BUFFERFLAGS`（`GetBuffer` 的 `pdwFlags`；也是 `IAudioRenderClient::ReleaseBuffer` 的 dwFlags）：
```
AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1
AUDCLNT_BUFFERFLAGS_SILENT             = 0x2
AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR    = 0x4
```

HRESULT：`FACILITY_AUDCLNT = 2185 (0x889)`，
`AUDCLNT_ERR(n) = 0x88890000|n`，`AUDCLNT_SUCCESS(n) = 0x08890000|n`。

```
AUDCLNT_S_BUFFER_EMPTY               0x08890001   ← 成功码！默认 [PreserveSig=false] 不会抛，会被吞掉
AUDCLNT_S_THREAD_ALREADY_REGISTERED  0x08890002
AUDCLNT_S_POSITION_STALLED           0x08890003
AUDCLNT_E_NOT_INITIALIZED            0x88890001
AUDCLNT_E_ALREADY_INITIALIZED        0x88890002
AUDCLNT_E_WRONG_ENDPOINT_TYPE        0x88890003
AUDCLNT_E_DEVICE_INVALIDATED         0x88890004
AUDCLNT_E_NOT_STOPPED                0x88890005
AUDCLNT_E_BUFFER_TOO_LARGE           0x88890006
AUDCLNT_E_OUT_OF_ORDER               0x88890007
AUDCLNT_E_UNSUPPORTED_FORMAT         0x88890008
AUDCLNT_E_INVALID_SIZE               0x88890009
AUDCLNT_E_DEVICE_IN_USE              0x8889000A
AUDCLNT_E_BUFFER_OPERATION_PENDING   0x8889000B
AUDCLNT_E_THREAD_NOT_REGISTERED      0x8889000C
AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED 0x8889000E
AUDCLNT_E_ENDPOINT_CREATE_FAILED     0x8889000F
AUDCLNT_E_SERVICE_NOT_RUNNING        0x88890010
AUDCLNT_E_EVENTHANDLE_NOT_EXPECTED   0x88890011
AUDCLNT_E_EXCLUSIVE_MODE_ONLY        0x88890012
AUDCLNT_E_BUFDURATION_PERIOD_NOT_EQUAL 0x88890013
AUDCLNT_E_EVENTHANDLE_NOT_SET        0x88890014
AUDCLNT_E_INCORRECT_BUFFER_SIZE      0x88890015
AUDCLNT_E_BUFFER_SIZE_ERROR          0x88890016
AUDCLNT_E_CPUUSAGE_EXCEEDED          0x88890017
AUDCLNT_E_BUFFER_ERROR               0x88890018
AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED    0x88890019
AUDCLNT_E_INVALID_DEVICE_PERIOD      0x88890020
AUDCLNT_E_INVALID_STREAM_FLAG        0x88890021   ← IAudioClient3 + LOOPBACK 会撞这个
AUDCLNT_E_RESOURCES_INVALIDATED      0x88890026
AUDCLNT_E_ENGINE_PERIODICITY_LOCKED  0x88890028
AUDCLNT_E_ENGINE_FORMAT_LOCKED       0x88890029
```

> **重要：`AUDCLNT_S_BUFFER_EMPTY` 是成功 HRESULT。**
> C# 里如果用默认的 `PreserveSig = false`，CLR 只在 `hr < 0` 时抛异常，
> 成功码会被**静默丢掉**，你就分不清"没数据"和"有 0 帧"。
> **所有方法都加 `[PreserveSig]` 手动查 HRESULT** —— `WasapiInterop.cs` 就是这么写的。

`AUDCLNT_STREAMOPTIONS`（`IAudioClient2::SetClientProperties`）：
`NONE=0x0  RAW=0x1  MATCH_FORMAT=0x2  AMBISONICS=0x4`

`AudioClientProperties`（16 字节）：`{UINT32 cbSize; BOOL bIsOffload; AUDIO_STREAM_CATEGORY eCategory; AUDCLNT_STREAMOPTIONS Options;}`
`cbSize` 必须 = `sizeof(AudioClientProperties)`。

### 12.3 关键方法签名（vtable 顺序）

```cpp
// IAudioClient (IUnknown 之后依次)
Initialize(AUDCLNT_SHAREMODE, DWORD StreamFlags, REFERENCE_TIME hnsBufferDuration,
           REFERENCE_TIME hnsPeriodicity, const WAVEFORMATEX*, LPCGUID AudioSessionGuid)
GetBufferSize(UINT32 *pNumBufferFrames)
GetStreamLatency(REFERENCE_TIME *phnsLatency)
GetCurrentPadding(UINT32 *pNumPaddingFrames)
IsFormatSupported(AUDCLNT_SHAREMODE, const WAVEFORMATEX*, WAVEFORMATEX **ppClosestMatch)
GetMixFormat(WAVEFORMATEX **ppDeviceFormat)          // CoTaskMemFree
GetDevicePeriod(REFERENCE_TIME *pDefault, REFERENCE_TIME *pMinimum)
Start()  Stop()  Reset()
SetEventHandle(HANDLE)
GetService(REFIID, void **ppv)

// IAudioClient2 追加
IsOffloadCapable(AUDIO_STREAM_CATEGORY, BOOL *pbOffloadCapable)
SetClientProperties(const AudioClientProperties*)
GetBufferSizeLimits(const WAVEFORMATEX*, BOOL bEventDriven, REFERENCE_TIME *pMin, REFERENCE_TIME *pMax)

// IAudioClient3 追加：见 §4.3

// IAudioCaptureClient
GetBuffer(BYTE **ppData, UINT32 *pNumFramesToRead, DWORD *pdwFlags,
          UINT64 *pu64DevicePosition, UINT64 *pu64QPCPosition)
ReleaseBuffer(UINT32 NumFramesRead)
GetNextPacketSize(UINT32 *pNumFramesInNextPacket)

// IAudioRenderClient
GetBuffer(UINT32 NumFramesRequested, BYTE **ppData)
ReleaseBuffer(UINT32 NumFramesWritten, DWORD dwFlags)   // dwFlags 可为 AUDCLNT_BUFFERFLAGS_SILENT(0x2)

// IAudioClock
GetFrequency(UINT64*)        // 共享模式下 = nAvgBytesPerSec，[实测] 384000 ⇒ GetPosition 的单位是【字节】
GetPosition(UINT64 *pu64Position, UINT64 *pu64QPCPosition)
GetCharacteristics(DWORD*)   // [实测] loopback 流上返回 0x1

// IMMDevice
Activate(REFIID, DWORD dwClsCtx, PROPVARIANT *pActivationParams, void **ppv)
OpenPropertyStore(DWORD stgmAccess, IPropertyStore**)    // STGM_READ = 0
GetId(LPWSTR*)   // CoTaskMemFree（C# 里 [MarshalAs(LPWStr)] out string 会自动放）
GetState(DWORD*)

// IMMDeviceEnumerator
EnumAudioEndpoints(EDataFlow, DWORD dwStateMask, IMMDeviceCollection**)
GetDefaultAudioEndpoint(EDataFlow, ERole, IMMDevice**)
GetDevice(LPCWSTR, IMMDevice**)
RegisterEndpointNotificationCallback(IMMNotificationClient*)
UnregisterEndpointNotificationCallback(IMMNotificationClient*)
```

---

## 13. 实测数据汇总（可复现）

探针源码在 `%TEMP%\claude\…\scratchpad\lbprobe`（临时目录，会被清理）。
关键代码已经沉淀进 `docs/research/code/`，重跑方法：把 `WasapiInterop.cs` + `LoopbackCapture.cs`
丢进一个 `net10.0-windows` 控制台工程，用
`%USERPROFILE%\.dotnet\dotnet.exe`（**PATH 上那个 6.0.417 编不了 net10.0**）编译。

```
--- 环境 ---
Windows 11 26200 (25H2) / QPC freq = 10,000,000 Hz
默认渲染端点：Odyssey G95SC (NVIDIA High Definition Audio)
MixFormat：WAVEFORMATEXTENSIBLE 48000 Hz / 2ch / 32-bit / IEEE_FLOAT / mask=0x3 / block=8

--- 引擎周期 ---
GetDevicePeriod              default 10.000 ms   minimum 3.000 ms
GetSharedModeEnginePeriod    default=fundamental=min=max = 480 frames = 10.000 ms（驱动无小缓冲支持）
GetCurrentSharedModeEnginePeriod  480 frames

--- 端点 loopback（LOOPBACK|EVENTCALLBACK, hnsBufferDuration=0）---
GetBufferSize      1056 frames = 22.00 ms（请求 0/5/10/20 ms 都给这个；50/100/200/500 ms 会照给）
GetStreamLatency   0.000 ms（loopback 流上这个值没意义）
无渲染流时          4 s → 0 包，事件超时 20 次
有静音保活渲染流    4 s → 401 包 / 192480 帧 = 4.010 s，每包 480 帧，超时 0 次
                   devicePosition span == framesEmitted（严格一致）
数据内容            全 0.0f，且 SILENT flag 从不置位
静音间隙            devPos 跨间隙连续不跳（7 s ON/OFF/ON 测试，仅交付 4.33 s 音频，devPos 0 次跳跃）
唤醒抖动（Pro Audio MMCSS）  min 6.217 / mean 10.000 / max 16.472 ms（n=501）
now − packetQPC    −10.9 ms（时间戳在未来）
IAudioClock        freq=384000（字节/秒）characteristics=0x1
主音量影响          主音量 −8.001 dB（scalar 0.59）时 0.5 幅正弦被捕获为 0.1990 = 0.5 × 0.3981 ⇒ 后置音量

--- IAudioClient3 ---
InitializeSharedAudioStream(LOOPBACK|EVENTCALLBACK, 480) -> 0x88890021 AUDCLNT_E_INVALID_STREAM_FLAG

--- 进程 loopback（VAD\Process_Loopback）---
sizeof(AUDIOCLIENT_ACTIVATION_PARAMS)          12
ActivateAudioInterfaceAsync                    S_OK（普通用户权限，非管理员）
GetMixFormat                                   0x80004001 E_NOTIMPL
Initialize(LOOPBACK|EVENT|AUTOCONVERT, 48k/16/2)  S_OK，GetBufferSize=480 frames = 10 ms
TargetProcessId = 0                            0x80070057 E_INVALIDARG
无任何渲染流，INCLUDE 自己 PID   3 s → 300 包 / 144000 帧 = 3.000 s，超时 0
无任何渲染流，EXCLUDE 自己 PID   3 s → 301 包 / 144480 帧 = 3.010 s，超时 0
15 s @44100/16/2                 1500 包，每包 441 帧，discontinuity 0，timestampErr 0，timeouts 0
devicePosition                   1500 包里 1499 次不连续，span=441 vs frames=661500  ⇒ 不可用
now − packetQPC                  +10.2 ms（时间戳在过去）
主音量影响                        0.5 幅正弦捕获为 0.5000  ⇒ 前置音量，比特透明
接受的格式（全部 S_OK）           44100/16/2、44100/24/2 packed、44100/32/2、44100 float32/2、
                                 44100/16/1、96000/16/2
16-bit 输出的"静音"               176400 样本里 40481 个（22.9%）为 ±1，maxAbs=1  ⇒ 有 dither

--- MMCSS ---
Tasks 子键：Audio / Capture / DisplayPostProcessing / Distribution / Games / Playback / Pro Audio / Window Manager
"Pro Audio"：Scheduling Category=High, Priority=1, Clock Rate=10000, GPU Priority=8
AvSetMmThreadCharacteristicsW("Pro Audio") -> handle 0x508, idx 1146
AvSetMmThreadPriority(CRITICAL) -> True

--- LoopbackCapture 类端到端（44100/float32/2，5 秒）---
ProcessLoopback      498 块 / 219618 帧 = 4.980 s（墙钟 5.005 s），补零 0
EndpointLoopback（保活开）  497 块 / 219146 帧 = 4.969 s（墙钟 5.011 s），补零 0
EndpointLoopback（保活关）  90 块 / 216348 帧 = 4.906 s（墙钟 5.009 s），全部为补零 ⇒ 补零逻辑生效
```

---

## 14. 参考

- [Loopback Recording — learn.microsoft.com](https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording)
- [IAudioClient::Initialize](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclient-initialize)
- [IAudioCaptureClient::GetBuffer](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudiocaptureclient-getbuffer)
- [IAudioClient3::InitializeSharedAudioStream](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclient3-initializesharedaudiostream)
- [IAudioClient3::GetSharedModeEnginePeriod](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclient3-getsharedmodeengineperiod)
- [AUDIOCLIENT_ACTIVATION_PARAMS](https://learn.microsoft.com/en-us/windows/win32/api/audioclientactivationparams/ns-audioclientactivationparams-audioclient_activation_params)
- [AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS](https://learn.microsoft.com/en-us/windows/win32/api/audioclientactivationparams/ns-audioclientactivationparams-audioclient_process_loopback_params)
- [IMMNotificationClient](https://learn.microsoft.com/en-us/windows/win32/api/mmdeviceapi/nn-mmdeviceapi-immnotificationclient)
- [AvSetMmThreadCharacteristicsW](https://learn.microsoft.com/en-us/windows/win32/api/avrt/nf-avrt-avsetmmthreadcharacteristicsw)
- [Application Loopback API Capture Sample](https://learn.microsoft.com/en-us/samples/microsoft/windows-classic-samples/applicationloopbackaudio-sample/)
  （源码：`microsoft/Windows-classic-samples` → `Samples/ApplicationLoopback/cpp/LoopbackCapture.cpp`）
- NAudio 源码：`naudio/NAudio` → `NAudio.Wasapi/WasapiCapture.cs`、`NAudio.Wasapi/WasapiLoopbackCapture.cs`
- 头文件核对来源：`mingw-w64/mingw-w64` → `mingw-w64-headers/include/{audioclient,mmdeviceapi,audiosessiontypes,avrt,ksmedia,mmreg,endpointvolume}.h`；
  `microsoft/win32metadata` → `generation/WinSDK/RecompiledIdlHeaders/um/audioclientactivationparams.h`
