# AirPlay 2 发送端 —— 真机验证的协议事实表

> **本文件取代 `reference/android-hp/docs/airplay2-porting-spec.md`，成为 C# 实现的唯一依据。**
>
> 全部结论来自 2026-09-06 对真实设备的实际握手与推流：
> HomePod 2 代 `woshi.local` / `192.168.1.120:7000`，
> `model=AudioAccessory6,1`、`sourceVersion=960.13.1`(AirTunes)、`osBuildVersion=23L773`、`osvers=26.6`。
> 发送端：Windows 11 26200，`192.168.1.110`（有线），Python 3.12.6 + cryptography 49.0.0。
>
> 探针源码：`tools/probe/`（`probe.py` / `srp.py` / `hap.py` /
> `rtsp.py` / `raop.py` / `tlv8.py` / `eventchan.py` / `bpwide.py` / `srpsoak.py`）
> 全部原始抓包：`tools/probe/captures/<时间戳>-<标签>/`
> （`session.log` 人读日志、`wire.log` 收发 hexdump、`result.json` 结构化事实、
> `setup1-request.bplist` / `setup2-request.bplist` / `info-*.bin` 原始字节）。
>
> 本次共完成 **29 个真机会话**，包括 300 轮配对压力测试和 8 组 A/B 对照实验。
> 测试结束时已把设备音量恢复到进入前的 `-15.0 dB`，`statusFlags` 回到空闲值 `0x80404`。
>
> **规范参考抓包（推荐拿来对照 C# 实现的字节）：**
> `captures/20260906-231900-REFERENCE/` —— 用本文全部结论的最终配置跑的一次完整会话
> （明文 /info → 配对 → 加密 /info → SETUP#1 → 事件通道 → SETUP#2 → RECORD/FLUSH →
> 音量 → 推 8 s 440 Hz 并故意丢包触发重传 → 补零 drain → 恢复音量 → TEARDOWN），零错误。
> 其中 `dropped 10 / retransmit requests 9` 是正常的：最后一个被丢的包落在流末尾，
> 设备的请求到达时已进入 drain 阶段。

---

## 0. 给赶时间的人：五条必须先看的结论

| # | 结论 | 影响 |
|---|---|---|
| 1 | **整条链路已在真机上完整跑通**：配对 → 加密 RTSP → SETUP×2 → 事件通道 → RECORD/FLUSH → 推 50 s 音频 → 调音量 → TEARDOWN，零错误。 | 协议栈设计是对的，C# 照抄本文即可。 |
| 2 | **HKDF 的 IKM 必须是 K 的原始 64 字节**。用 128 字节 hex-ASCII 会让 HomePod 在收到第一个加密 RTSP 帧时**立刻关掉 TCP 连接**。 | 规格文档 §2 步骤 7 **错**；pyatv 核对报告**对**。删掉那个开关。 |
| 3 | **SRP 的 A 必须"上线什么字节、哈希就用什么字节"**。混用会得到 `TLV Error 0x02 Authentication`。Kotlin 参考实现上线发 384B 补零、哈希却用最小长度 —— **自相矛盾，约 1/256 会话必失败**。 | 两份既有报告都没说对。见 §4.3。 |
| 4 | **"连上 30 秒被掐"的真正原因是事件通道没应答**，跟 `shk` 毫无关系。不回复事件通道请求 → 设备在 **30.1 s** 后同时关掉事件通道和 RTSP 连接。 | 推翻旧项目的 `shk` 归因。事件通道应答是**强制**的。 |
| 5 | **HomePod 对"音频能不能解密"零反馈**。用错的 shk 加密推 50 s，设备照样保持会话、照样发 timing 请求、`/info` 与 `statusFlags` 一字不差、丢包照样请求重传。 | **不存在"没声音"的协议侧自检手段**。C# 版必须靠耳朵或参考实现验收。 |

---

## 1. 图例与本报告的证据强度

- **【真机已验】** —— 本次在 192.168.1.120 上实际发生过，有 hexdump 佐证。
- **【真机已验·A/B】** —— 做了对照实验，正反两个方向都观测到了。
- **【未走到】** —— 探针没有触及。
- **【推测】** —— 从观测结果外推，未直接验证。

> 一条重要的方法论警告：**本次能确认的只有"设备接受/拒绝"这一类可观测事实。**
> 由于本机没有物理麦克风（只有 Steam / 网易虚拟音频设备，见 §8.1），
> 无法客观确认扬声器是否真的发出了 440 Hz。所有"音频成功"的表述都是**协议层面**的。

---

## 2. 一次完整会话的真机时序

下面的时间戳取自 `captures/20260906-230642-ctl-healthy/session.log`（14 s 推流 + 故意丢包）。

```
t=0.000  TCP connect 192.168.1.110:* -> 192.168.1.120:7000   (~20 ms 首次, 之后 <5 ms)
t=0.03   POST /pair-setup  M1                 (HTTP/1.1, 明文)
t=0.10   <- M2  Salt(16) PublicKey(384)       (设备耗时 ~60 ms)
t=0.12   POST /pair-setup  M3  A + Proof
t=0.18   <- M4  SeqNo=04 Proof(64)            (设备耗时 ~55 ms)
         >>> 此后同一条 TCP 立即切 HAP 加密封帧 <<<
t=0.18   SETUP #1 (session)   -> eventPort
t=0.22   设备开始往我们的 timing UDP 端口打请求（3 个连发，间隔 <10 ms）
t=0.24   事件通道 TCP 连接 eventPort —— 第 1 次尝试即成功
t=0.24   SETUP #2 (streams)   -> dataPort / controlPort     (设备耗时 400~620 ms ← 最慢的一步)
t=0.46   起 sync 线程(1 s 一包) + feedback 线程(2 s 一次)
t=0.47   RECORD               -> 200, Audio-Latency: 2554
t=0.48   事件通道收到 POST /command (updateInfo, 1899B)，我们回 200 OK
t=0.48   FLUSH                -> 200, RTP-Info: rtptime=0
t=0.49   SET_PARAMETER volume -> 200
t=0.51   开始推 UDP 音频（352 帧/包，8 ms 一包）
...
t=14.8   TEARDOWN             -> 200；设备随即关闭事件通道 TCP
```

**顺序上的两点真机确认：**

- 【真机已验】`GET /info` 在**配对前用明文 RTSP/1.0** 完全可行（规格 §0 步骤 3 是对的），
  在**配对后走加密通道**也完全可行。两者都试过，都返回同一份 200 OK。
  CSeq 计数器在明文→加密切换时**必须连续不重置**（本次 0 → 1 → 2 全程递增，正常）。
- 【真机已验】SETUP #2 是整条链路最慢的一步（400–620 ms）。RTSP 读超时**不能设成 4 s 以下**，
  但 4 s 是够的。其余请求设备侧处理时间见 `X-Apple-ProcessingTime` 头，通常 0–20 ms。

---

## 3. 逐阶段协议事实

### 3.1 `GET /info`（明文，配对前）【真机已验】

请求（147 字节，无 body 时**不发** `Content-Type` / `Content-Length`）：

```
GET /info RTSP/1.0\r\n
User-Agent: AirPlay/550.10\r\n
CSeq: 0\r\n
DACP-ID: B00FCF58E5549139\r\n
Active-Remote: 1469276360\r\n
Client-Instance: B00FCF58E5549139\r\n
\r\n
```

响应 `200 OK`，`Content-Type: application/x-apple-binary-plist`，body 1440 B。
设备附带的两个响应头每次都在，可用于时延监控：
`X-Apple-ProcessingTime`（毫秒）、`X-Apple-RequestReceivedTimestamp`（设备单调时钟）。

**注意：请求行用 `RTSP/1.0`，不是 `HTTP/1.1`。**【真机已验】

### 3.2 瞬态配对 pair-setup【真机已验】

三个 POST 全部走**同一条尚未加密的 TCP**，请求行是 `HTTP/1.1`（不是 RTSP/1.0）：

```
POST /pair-setup HTTP/1.1\r\n
User-Agent: AirPlay/320.20\r\n
Connection: keep-alive\r\n
X-Apple-HKP: 4\r\n
Content-Type: application/octet-stream\r\n
Content-Length: 9\r\n
\r\n
<TLV8>
```

**M1**（9 字节，逐字节抄）：

```
00 01 00     Method(0x00) len=1 value=0x00
06 01 01     SeqNo(0x06)  len=1 value=0x01
13 01 10     Flags(0x13)  len=1 value=0x10   (kPairingFlag_Transient)
```
→ `000100060101130110`

**M2** 响应 200 OK，body 409 字节 TLV8：
`SeqNo=0x02`、`Salt`(**16 字节**)、`PublicKey`(**384 字节**，因 >255 被拆成 255+129 两条同类型条目)。
→ 【真机已验】**TLV8 的 >255 字节分片是必需的，且解码端必须把相邻同类型条目拼接**。
   409 = 3(SeqNo) + 18(Salt) + (2+255) + (2+129)。

**M3**（body 457 字节）：`SeqNo=0x03`、`PublicKey=A`、`Proof=M1(64B)`。
457 = 3 + (2+255)+(2+129) + (2+64)。

**M4** 响应 200 OK，body **69 字节**：`SeqNo=0x04`、`Proof=<64 字节服务器证明>`。
69 = 3 + 66。

> 【真机已验】**M4 里确实有服务器证明，而且我们算的期望值逐字节命中。**
> 这是第一次有人真正校验过它（pyatv 的校验是自己跟自己比，恒真）。
> 强烈建议 C# 版**真的校验** `M2 = SHA512(A_wire ‖ M1 ‖ K)` —— 它是把
> "密钥算错"从"神秘的后续失败"提前暴露成"配对当场失败"的唯一手段，
> 本次所有 SRP 变体实验都是靠它判定的。

**`POST /pair-pin-start` 是可选的。**【真机已验·A/B】发与不发都能配对成功。
建议 **不发**（少一次往返，且避免在别的机型上触发 PIN 显示）。

**没有 M5/M6。** M4 之后立刻装 HAP 加密。

#### SRP-6a 参数（真机确认）

```
群       RFC 5054 3072-bit N，g = 5，SHA-512
N_BYTES  384
I        "Pair-Setup"
P        "3939"
a        随机 256 bit
A        g^a mod N
k        SHA512( minb(N) ‖ pad384(g) )                     ← g 补齐到 384，必须
u        SHA512( pad384(A) ‖ pad384(B) )                   ← A、B 都补齐 384，必须
x        SHA512( salt ‖ SHA512("Pair-Setup:3939") )        ← salt 用收到的 16 字节原样
S        (B − k·g^x)^(a + u·x) mod N
K        SHA512( minb(S) )                                 ← S 最小长度，丢前导零【真机已验】
M1       SHA512( minb(H(N) XOR H(g)) ‖ SHA512("Pair-Setup") ‖ salt ‖ A_wire ‖ B_wire ‖ K )
M2       SHA512( A_wire ‖ M1 ‖ K )
```

**`A_wire` / `B_wire` 的定义是本报告最重要的新发现（§4.3）：**

> **哈希里用的 A、B 字节串，必须与线上那串字节完全一致。**
> - `A_wire` = 你放进 `PublicKey` TLV 的那个字节数组本身（383 或 384 字节都行，但两处必须同一个）。
> - `B_wire` = 从 M2 的 `PublicKey` TLV 里收到的原始字节（本机每次都是 384 字节）。
>
> C# 里的正确写法是**只构造一次**，然后同一个 `byte[]` 既发上线、又喂哈希：
> ```csharp
> byte[] aWire = ToMinimalBigEndian(A);   // 或 ToPadded384(A)，二选一都行
> tlv.Add(Tlv8.PublicKey, aWire);         // 上线
> m1 = Sha512(hnXorHg, hI, salt, aWire, serverPublicRaw, K);   // 同一个数组
> ```
> 只要这样写，就不可能出现自相矛盾。

`salt` 用**收到的 16 字节原样**，不做 bignum 去前导零。【真机已验】
（300 轮压测里有 1 轮 salt 首字节为 0x00，用原样 16 字节仍然成功。
 这直接否掉了 pair_ap / owntone 的 bignum 口径，也关闭了 pyatv 核对报告的第一条未决项。）

### 3.3 HKDF 密钥派生【真机已验·A/B】

```
IKM  = K 的原始 64 字节            ← 不做 hex 编码
HKDF = HKDF-SHA512，输出长度一律 32

control_write = HKDF(IKM, salt="Control-Salt", info="Control-Write-Encryption-Key")
control_read  = HKDF(IKM, salt="Control-Salt", info="Control-Read-Encryption-Key")
events_write  = HKDF(IKM, salt="Events-Salt",  info="Events-Write-Encryption-Key")
events_read   = HKDF(IKM, salt="Events-Salt",  info="Events-Read-Encryption-Key")
```

RTSP 连接：发送用 `control_write`，接收用 `control_read`。
事件通道：**方向故意相反** —— 发送用 `events_read`，接收用 `events_write`。【真机已验】

**IKM = hex ASCII（128 字节）的确切失败现象**（`captures/20260906-230129-ikm-hex/`）：

- pair-setup 三步全部 200 OK，**M4 服务器证明照样验证通过**（SRP 不受 IKM 影响）；
- 我们装上 HAP 加密，发出第一个加密的 `GET /info`；
- **HomePod 立刻关闭 TCP**，我们侧看到 `EOFError: peer closed after 0/2 bytes`，
  0 字节响应，没有任何错误码。

这个失败**很干净、很即时**，不会伪装成"连上了没声音"。C# 版遇到
"配对成功但第一个加密请求就 EOF"，第一嫌疑人就是 IKM。

### 3.4 HAP 加密封帧【真机已验】

```
帧 = 明文长度 u16 小端 (2B) ‖ ciphertext ‖ Poly1305 tag (16B)
AAD  = 那 2 个长度字节
nonce = 00 00 00 00 ‖ 帧计数器 u64 小端      (12 字节)
计数器 每方向独立，从 0 起，每帧 +1，跨请求连续（不按请求重置）
单帧明文上限 1024 字节，超出拆帧
```

真机佐证：148 字节明文 → 166 字节密文（2 + 148 + 16 ✓）；
1675 字节的 `/info` 响应被设备拆成 **1024 + 651** 两帧 ✓。

> 读取端必须先凑够 2 字节再解长度。别照抄 pyatv `hap_session.py` 里
> "缓冲区只有 1 字节也去 `int.from_bytes`" 的健壮性坑。

### 3.5 SETUP #1（session）【真机已验】

body 是 bplist dict，字段与规格一致，**原样可用**：

```
deviceID "AA:BB:CC:DD:EE:FF"   sessionUUID <大写 UUID4>   timingPort <本机 UDP>
timingProtocol "NTP"           isMultiSelectAirPlay true  groupContainsGroupLeader false
macAddress "AA:BB:CC:DD:EE:FF" model "iPhone14,3"         name "<发送端名字>"
osBuildVersion "20F66"         osName "iPhone OS"         osVersion "16.5"
senderSupportsRelay false      sourceVersion "690.7.1"    statsCollectionEnabled false
```

**响应 body 只有一个键：**

```json
{"eventPort": 49175}
```

【真机已验】没有 `timingPort`、没有 `streams`。别去解析不存在的字段。

> 【真机已验】设备在 SETUP #1 响应发出后 **~40 ms** 就开始往 `timingPort` 打请求 ——
> **timing UDP 服务必须在发 SETUP #1 之前就已经 bind 并开始收包**，
> 而且 `timingPort` 必须填实际 bind 到的端口。

### 3.6 事件通道 ★ 全链路最容易致命的一步

【真机已验】新开一条 TCP 连到 `eventPort`，用 Events 密钥做 HAP 封帧。
本机 **第 1 次尝试就连上**（不需要规格里说的"重试 5 次"，但保留重试无害）。

设备会主动往这条通道发请求，本次观测到的唯一一种是：

```
POST /command RTSP/1.0
CSeq: 1
Content-Length: 1899
Content-Type: application/x-apple-binary-plist

{ "type": "updateInfo",
  "value": { …… 和 GET /info 几乎相同的 27 个字段，外加 txtAirPlay(mDNS TXT 原始字节) …… } }
```

一次会话里通常收到 2 条（RECORD 后一条、SET_PARAMETER volume 后一条），
`statusFlags` 与 `initialVolume` 会反映最新状态。**这是我们能拿到设备状态变化的唯一推送通道**，
UI 上的"音量被别人改了 / 设备被别人占用"应该从这里读。

**我们的应答（真机接受的最小形式）：**

```
RTSP/1.0 200 OK\r\n
CSeq: <回显>\r\n
Audio-Latency: 0\r\n
\r\n
```

【真机已验·A/B】三件事已经用对照实验定死：

| 应答方式 | 结果 |
|---|---|
| 上面这个最小形式（不带 `Content-Length`） | ✅ 会话正常，推流 50 s 无事 |
| 额外加一行 `Content-Length: 0` | ✅ **同样正常**，推流 30 s 无事 |
| **完全不应答** | ❌ **30.1 s 后设备同时关闭事件通道 TCP 和 RTSP 连接** |

> **这就是"连上但 30 秒被掐"的真实机制。**
> 旧项目把它归因到 `shk`、规格文档把它归因到多发的 `Content-Length`，**两个都错**。
> `Content-Length: 0` 完全无害，Kotlin 参考实现在这一点上是对的，不用改。
> 真正强制的是：**事件通道必须有一个活着的读线程，收到请求就回 200 OK。**
>
> 精确数字（`captures/20260906-230822-evt-noreply/session.log`）：
> 未应答的请求在 t=0.494 到达，设备在 t=30.596 关闭连接 → **30.10 s 超时**。

`Server` 头的回显：设备发来的 `POST /command` **不带** `Server` 头，所以实际上没回显任何东西。
保留"有就回显"的逻辑无害。

### 3.7 SETUP #2（streams）【真机已验】

body：

```
{ "streams": [ {
    audioFormat 0x800(2048)   audioMode "default"   controlPort <本机 UDP>
    ct 1                      isMedia true          latencyMax 88200
    latencyMin 11025          shk <32 字节>          spf 352
    sr 44100                  type 0x60(96)         supportsDynamicStreamID false
    streamConnectionID <= RTSP session_id>
} ] }
```

真机 314 字节（plistlib 最小宽度整数编码）的完整 hexdump 见
`captures/20260906-230642-ctl-healthy/setup2-request.bplist`。

**响应：**

```json
{"streams": [{"arrivalToRenderLatencyMs": 85, "type": 96,
              "controlPort": 61787, "dataPort": 65267}]}
```

【真机已验】**多了一个规格里没有的字段 `arrivalToRenderLatencyMs: 85`** ——
这是 HomePod 自报的"包到达 → 出声"固定管线延迟，**85 ms**。
它是常数：把 `latencyMin` 从 11025 扫到 22050 / 44100 / 88200，这个值和 `Audio-Latency`
**一个字节都没变**（§4.5）。

**bplist 整数宽度不敏感。**【真机已验·A/B】用自写的 `bpwide.py` 把每一个整数都强行编成
8 字节形式（SETUP#1 从 455 B 涨到 545 B、SETUP#2 从 314 B 涨到 417 B），设备照常接受、
照常返回 `eventPort` 与 `streams`。→ **plist-cil 在 C# 里编出什么宽度都无所谓，这条开放问题关闭。**

字典键序：本次一律用 `sort_keys=True`（字母序）发送，全部被接受。

### 3.8 Timing UDP 服务【真机已验 —— 规格这里写错了】

设备发来的 **32 字节**请求（真实抓包）：

```
80 d2 0007 00000000 0000000000000000 0000000000000000 83aa7e80ff7cbbef
^^ ^^ ^^^^ ^^^^^^^^ ^^^^^^^^^^^^^^^^ ^^^^^^^^^^^^^^^^ ^^^^^^^^^^^^^^^^
|  |  |    4B 零     reftime = 0       recvtime = 0     sendtime(originate)
|  |  +- 固定 0x0007（不是 seq，一直是 7）
|  +---- 0xD2   ← 规格写的是 0x52，真机是 0xD2（= 0x80 | 0x52，marker bit 置位）
+------- 0x80
```

**规格 §5.1 把 `[1]` 写成 `0x52` 是错的，真机是 `0xD2`。**
（判定时用 `data[1] & 0x7F == 0x52` 最稳妥。）

第一个请求的 `sendtime` 是 `83aa7e80ff7cbbef`（秒 = NTP 纪元偏移本身，等于 unix 时间 0，
显然是未初始化的探针值）；之后的都是真实 NTP 时间戳（如 `ee48a8c2…`）。

**我们的回复（32 字节，真机接受）：**

```
80 d3 0007 00000000 <请求的 sendtime 8B> <ntp_now 8B> <ntp_now 8B>
                     reftime               recvtime      sendtime
```

**节奏**【真机已验】：SETUP #1 响应后约 40 ms **连发 3 个**（间隔 <10 ms），
之后稳定在 **约每 2.57 秒一个**（50 s 会话里 19 个请求）。
整个会话期间从不停止 —— 它是设备侧持续拟合我们时钟的手段，**我们是时间主**这个前提成立。

我们**从不主动**发 timing 请求。【真机已验】

### 3.9 Sync 包（→ 设备 controlPort，每秒一个）【真机已验】

20 字节，全大端。真实首包：

```
90 d4 0007 00000000 ee48a8c2 d9e30000 00010266
^^ ^^ ^^^^ ^^^^^^^^ ^^^^^^^^ ^^^^^^^^ ^^^^^^^^
|  |  |    rtptime  ntp_sec  ntp_frac rtptime
|  |  |    −latency                   = 66150 = 0x00010266
|  |  +- 0x0007
|  +---- 0xD4
+------- 0x90 首包，之后 0x80
```

NTP 两个字段用 **`ts2ntp(head_ts, 44100)`**（pyatv 口径），不是 `ntpNow()`。
【推测·未 A/B】本次两种都没做对照（缺乏可观测差异），但 pyatv 口径已在真机上跑通 50 s，
且它在数学上才是自洽的（见 latency-budget 报告 Bug B）。

**Sync 包不是会话存活的必要条件。**【真机已验·A/B】
完全不发 sync 推流 30 s，设备没有任何反应，会话照常存活。
（这只说明设备不"警察"它；不代表没有 sync 音频也能正常播 —— 无法观测。）

### 3.10 Feedback 保活【真机已验】

`POST /feedback`（uri 就是 `/feedback`，不是 `rtsp://…`），每 2.0 s 一次，走加密 RTSP。
响应 `200 OK`，**带一个 55 字节的 bplist body**：

```json
{"streams": []}
```

【真机已验】即使正在正常推流，这个数组也**一直是空的**。
`/info` 里的 `keepAliveSendStatsAsBody: true` 会让人以为这里有播放统计 —— **没有**。
不要把它当作"音频是否在播"的判据（见 §5 的教训）。

feedback 与主流程共用同一条加密 RTSP 连接和同一个 CSeq 计数器，
C# 里必须给 `Rtsp.Exchange` 加锁（本探针用 `threading.RLock`）。

### 3.11 RECORD / FLUSH【真机已验】

`RECORD`：无 body、无额外头。响应：

```
RTSP/1.0 200 OK
Audio-Latency: 2554          ← 规格没写、pyatv 完全忽略的头，真机确实返回
Content-Length: 0
```

【真机已验】`Audio-Latency: 2554` 是**常数**，`latencyMin` 怎么改都不动（§4.5）。
若单位是采样帧，2554 / 44100 = **57.9 ms**。它与 `arrivalToRenderLatencyMs: 85` 并不相等，
两者的确切语义未知（§8.3）。

`FLUSH`：头 `Range: npt=0-`、`Session: 0`、`RTP-Info: seq=<初始seq>;rtptime=66150`。响应：

```
RTSP/1.0 200 OK
RTP-Info: rtptime=0          ← 设备回显，值恒为 0
Content-Length: 0
```

`Session: 0` 这个死值被接受。【真机已验】

### 3.12 音频包与重传

#### 音频包（1444 字节 → 设备 dataPort）【真机已验（结构）】

真实首包前 16 字节与末 24 字节：

```
80 e0 ff fc 00 01 02 66 ea d2 df b5 | 77 35 f0 60 …
^^ ^^ ^^^^^ ^^^^^^^^^^^ ^^^^^^^^^^^   密文起点
|  |  |     rtptime      ssrc
|  |  |     = 66150      = RTSP session_id = streamConnectionID
|  |  +- seq = 0xFFFC (随机起点)
|  +---- 0xE0 首包 / 0x60 之后
+------- 0x80

… 42 61 92 6b 5c 8a bb 0b 54 0f d9 04 fc f2 c5 5f  00 00 00 00 00 00 00 00
  ^^^^^^^^^^^^^^ Poly1305 tag (16B) ^^^^^^^^^^^^^  ^^ 计数器 u64 小端 (=0) ^^
```

```
[0]        0x80
[1]        0xE0（整条流只有第一个包）/ 0x60
[2..3]     seq u16 BE，随机起点，逐包 +1，u16 回绕
[4..7]     rtptime u32 BE = 66150 + 352·k
[8..11]    ssrc u32 BE = RTSP session_id
[12..1419] ChaCha20-Poly1305 密文（1408 B = 352 帧 × 2ch × s16 大端）
[1420..1435] Poly1305 tag
[1436..1443] 包计数器 u64 **小端**
key   = shk
nonce = 00 00 00 00 ‖ 包计数器 u64 小端
AAD   = RTP 头的 [4:12] 八字节（rtptime ‖ ssrc），**不是整个 12 字节头**
```

【真机已验】seq 的 **u16 回绕**在真机上工作正常：`ctl-healthy` 那次初始 seq = 0xFFFC，
流跑过 65535→0，设备的重传请求跟着回绕后的 seq 走（请求 56 / 116 / 176…），一次都没错。

#### 重传请求 ★ 规格的字节偏移写错了【真机已验·A/B】

真实请求（**8 字节**，本机 25/25 全是这个形状）：

```
80 d5 00 01 00 38 00 01
^^ ^^ ^^^^^ ^^^^^ ^^^^^
|  |  |     |     lost_count = 1
|  |  |     +- lost_seq = 0x0038 = 56      ← 偏移 4
|  |  +------- 请求方自己的 seqno，HomePod **恒为 0x0001，从不递增**
|  +---------- 0xD5
+------------- 0x80
```

**判定方法：`data[1] & 0x7F == 0x55`。**

> **偏移之争已经用真机数据定案。** 故意每 60 个包丢 1 个，丢了 25 个，
> 设备发来 25 个请求；按 pyatv 布局（lost_seq 在偏移 4）解出的 seq **25/25 全部命中**
> 我们丢掉的那些 seq；按规格布局（偏移 2）解出的 **0/25 命中**。
> → **规格 §4 把 lost_seq 放在偏移 2 是错的；pyatv 核对报告是对的。**

**回复格式**（我们发出去的，被设备接受）：

```
80 d6 <lost_seq u16 BE> ‖ 原包全部 1444 字节     = 1448 字节
```

证据：25 次重传回复之后，设备**没有对同一个 seq 再问第二次**。若格式错，它会持续追问。

**重传检测速度**【真机已验】：请求在丢失包的发送时刻之后 **10–12 ms** 就到达。
这比 shairport-sync 的 `first_check = 0.10 s` 快一个数量级，
意味着**即使把 latency 压到 250 ms，重传窗口依然是可用的**（约 240 ms 余量）。

**重传请求不是"音频被采用"的证据。** 见 §5.2 —— 把 `start_ts` 人为拨早 10 秒
（首包出生即过期 8.5 秒），设备的重传行为**完全一样**（29/29 命中）。
它只是纯粹的 RTP 序号簿记。

#### 环形缓冲

保留最近 1000 个已发包，按 `seq % 1000` 存放，取出时必须校验槽里那个包的 seq
确实等于要找的 seq（防止读到被覆盖的旧包）。本探针 `raop.PacketRing` 就是这样做的。

### 3.13 `SET_PARAMETER volume`【真机已验】

`Content-Type: text/parameters`，body `volume: -30.0`。响应 200 OK。

【真机已验】设备立即在事件通道推一条 `updateInfo`，其中 `initialVolume` 变成新值；
再 `GET /info` 也是新值。**AirPlay 音量就是设备音量**，会话结束后保留 ——
所以负责任的做法是：进入会话时记下 `/info` 的 `initialVolume`，退出前恢复。
（本次测试即如此，结束时设备回到 `-15.0`。）

`volumeControlType: 3`、`/info` 的 `initialVolume` 是 **dBFS 浮点**（本机 −15.0），
**不是百分比**。pyatv 核对报告这条正确，规格 §6 的"缺省 33%"是另一回事，别混。

C# 格式化必须固定一位小数、用 `InvariantCulture`：`db.ToString("0.0###", CultureInfo.InvariantCulture)`。

### 3.14 `TEARDOWN`【真机已验】

头 `Session: 0`，无 body。响应 200 OK（设备处理耗时 97–120 ms，是所有请求里最慢的之一）。
设备随即**主动关闭事件通道 TCP**（我们侧看到 EOF），但 **RTSP 连接自己不关**，由我们关。

【真机已验】即便没走过 SETUP（只配对完就 TEARDOWN），也返回 200 OK。

**崩溃恢复**【真机已验】：不发 TEARDOWN、直接硬关所有 socket，
**0.5 秒后立刻重连**即可完整重建会话（重新配对 → SETUP → RECORD → 推流全部成功）。
设备在 TCP 断开时就释放了会话，不需要等待。

---

## 4. A/B 对照实验总表

全部实验都是在真机上跑的，两个方向都观测到了结果。

### 4.1 HKDF IKM 口径

| 配置 | 结果 |
|---|---|
| IKM = K 原始 64 字节 | ✅ 加密 RTSP 全程正常 |
| IKM = K 的 128 字节小写 hex ASCII | ❌ 首个加密请求发出后设备立即关 TCP，0 字节响应 |

→ **用原始 64 字节。删掉规格里那个"两种都实现"的开关。**

### 4.2 `/pair-pin-start` 与 RTSP 头顺序

| 配置 | 结果 |
|---|---|
| 发 `/pair-pin-start` | ✅ |
| 不发 | ✅（推荐，少一次往返） |
| 头序 pyatv（User-Agent → Content-* → CSeq…） | ✅ |
| 头序 Kotlin（CSeq → … → Content-*） | ✅ |

→ **HomePod 不依赖 RTSP 头顺序。** 开放问题关闭。

### 4.3 ★ SRP 的 A 补零口径（决定性实验）

构造一个使 `A` 首字节为 `0x00` 的固定 `a`（`minb(A)` = 383 字节），
于是"线上形式"与"哈希形式"第一次真正分开。四种组合全跑：

| 线上 A | 哈希里的 A | 真机结果 |
|---|---|---|
| 383 字节（最小长度） | 383 字节 | ✅ M4 证明验证通过，会话正常 |
| 384 字节（补零） | 383 字节 | ❌ **TLV Error 0x02 Authentication** |
| 383 字节 | 384 字节（补零） | ❌ **TLV Error 0x02 Authentication** |
| 384 字节（补零） | 384 字节 | ✅ M4 证明验证通过，会话正常 |

> **结论：Apple 的 HAP 服务器直接用收到的 A 字节串参与 M1 计算，不做规范化。**
> 两种自洽写法都行；混用必挂。
>
> 这同时说明：
> - **pyatv 是自洽的**（发最小长度、哈希最小长度）→ 一直能用。
> - **Kotlin 参考实现是自相矛盾的**：`clientPublic()` 返回 `pad(384)` 上线，
>   但 `processChallenge` 里的 M1 用 `toBytes(publicA)`（最小长度）。
>   **约 1/256 的会话会以 `TLV Error 0x02` 失败。** 这是移植时必须修的真实 bug。
> - 既有两份报告都没有描述这条规则：规格说"A 按 384B 大端"，
>   pyatv 核对报告说"A 全部最小长度"—— **两者都只说对了一半。**

### 4.4 300 轮配对压力测试（罕见边界）

`srpsoak.py --rounds 300`，用"线上=哈希=最小长度、`K = H(minb(S))`、salt 原样"的口径：

```
300 轮，97 秒，成功 300 / 失败 0
其中命中罕见边界的 4 轮：
  round  15   S 有前导零（minb(S) = 383）  → OK
  round  92   S 有前导零                  → OK
  round 143   A 有前导零（线上 383 字节）   → OK
  round 281   salt 首字节为 0x00           → OK
```

→ 三条结论：
- **`K = SHA512(minb(S))`（S 丢前导零）是对的**，规格 §2.1 的"S 按 384B 大端"是错的。
- **salt 用收到的 16 字节原样**，pair_ap / owntone 的 bignum 去零口径会挂。
  （pyatv 核对报告的第一条未决项就此关闭。）
- **不存在"1/256 间歇失败"**：连续 300 次快速配对零失败，
  也**没有触发任何 Backoff / MaxTries 限流**（TLV Error 0x03 / 0x05 一次都没出现）。

### 4.5 `latencyMin` 扫描

| `latencyMin` | `arrivalToRenderLatencyMs` | `RECORD` 的 `Audio-Latency` |
|---|---|---|
| 11025 | 85 | 2554 |
| 22050 | 85 | 2554 |
| 44100 | 85 | 2554 |
| 88200 | 85 | 2554 |

→ **`latencyMin` 对 HomePod 的自报延迟毫无影响。**
owntone 那句"AP2 上延迟是靠 SETUP 的 latencyMin 传达的"在 HomePod 2 上**不成立**。
延迟完全由我们自己的 RTP 时间轴（首包 rtptime 与 sync 锚点）决定 ——
这正是 latency-budget 报告的核心论点，现在有真机支持了。

### 4.6 事件通道应答方式

| 应答 | 30 s 推流结果 |
|---|---|
| `200 OK` + `CSeq` + `Audio-Latency: 0`（无 Content-Length） | ✅ |
| 上面再加 `Content-Length: 0` | ✅ |
| 完全不应答 | ❌ **30.10 s 后设备关闭事件通道 + RTSP 连接** |

### 4.7 `shk` 与"音频能不能解密"

| 实验 | 结果 |
|---|---|
| `shk` = `events_write[:32]`（pyatv 口径），推 50 s | 会话存活，无异常 |
| SETUP 里声明一个 `shk`、实际用**另一把随机密钥**加密，推 50 s | **会话同样存活，无异常** |
| 两者的推流中途 `GET /info` 全字段对比 | **完全一致**（含 `statusFlags = 1704964`） |
| 两者的 feedback 响应 | 都是 `{"streams": []}` |

→ §5.2 详述。

### 4.8 bplist 整数宽度

| 编码 | SETUP#1 / SETUP#2 body | 结果 |
|---|---|---|
| plistlib 最小宽度（1/2/4 字节整数） | 455 B / 314 B | ✅ |
| 全部强制 8 字节整数（`bpwide.py`） | 545 B / 417 B | ✅ |

→ **宽度不敏感，C# 用 plist-cil 编出什么都行。** 开放问题关闭。

---

## 5. 两个必须记住的"负面结论"

### 5.1 "30 秒被掐"的真凶是事件通道，不是 shk

旧项目（`hp`）留下的结论是
"音频密钥必须是配对密钥前 32 字节，否则 HomePod ~30 s 掐掉一个看起来健康的会话"。
真机数据表明这个归因是错的：

- 用**完全错误**的密钥加密音频，推 50 秒，设备**一次都没掐**。
- 不应答事件通道，**30.10 秒**准时被掐，而且是**事件通道和 RTSP 一起被关**。

两者的症状（"会话突然死掉"）相同，但机制完全不同。
C# 版**不需要** `enum ShkSource { Random, EventsWriteKeyFirst32, SessionKeyFirst32 }`
这种真机排查开关 —— 直接用 pyatv 口径 `events_write[:32]` 即可，
排查精力应该放在"事件通道读线程是否活着"。

### 5.2 ★ HomePod 对"音频是否成功解码"**零反馈**

这是本次最重要的工程警告。我用一把和 SETUP 声明不一致的密钥加密音频（设备必然解不开），
然后逐项检查所有可能的反馈渠道：

| 渠道 | 正确 shk | 错误 shk | 有区分度？ |
|---|---|---|---|
| 会话是否被 teardown（50 s） | 存活 | 存活 | ❌ |
| timing 请求是否继续 | 每 2.57 s | 每 2.57 s | ❌ |
| `POST /feedback` 响应 | `{"streams": []}` | `{"streams": []}` | ❌ |
| 推流中 `GET /info` 全部 27 个字段 | — | **逐字段相同** | ❌ |
| `statusFlags` | 1704964 | 1704964 | ❌ |
| 事件通道推送内容 | `updateInfo` | `updateInfo` | ❌ |
| 丢包后的重传请求 | 25/25 | 25/25 | ❌ |

再加一个独立对照：把 `start_ts` 人为拨早 10 秒（首包"出生即过期"8.5 秒，
即 latency-budget 报告里的 Bug A 场景），设备的重传行为依旧 **29/29 命中**。

> **结论：不存在任何协议侧手段可以判断音频是否真的在播。**
> "协议全绿"和"扬声器出声"是两件事。
> C# 版的验收必须包含一次**人耳/录音**确认，
> 而且"连上但没声音"这个故障类别在开发期只能靠 A/B 对比参考实现来定位。
>
> 反过来说也有好消息：既然设备对错密钥都不抱怨，
> **就没有必要为"密钥选错"设计运行时回退逻辑** —— 它不会自己暴露，也不会自己恢复。

---

## 6. 设备事实表（供 UI 展示）

`GET /info` 返回的完整 27 个字段（本机实测，原始 JSON 见
`captures/20260906-225326-info/info-plaintext.json`）：

```jsonc
{
  "name":                 "卧室",              // 房间名，UTF-8
  "model":                "AudioAccessory6,1", // HomePod 2 代
  "deviceID":             "02:00:00:AA:BB:01", // AirPlay 设备 ID
  "macAddress":           "02:00:00:AA:BB:02", // 真实网卡 MAC（与 deviceID 不同！）
  "sourceVersion":        "960.13.1",          // AirTunes 版本，= mDNS 的 vs
  "osBuildVersion":       "23L773",            // 系统 build（mDNS 的 osvers 是 "26.6"）
  "protocolVersion":      "1.1",
  "initialVolume":        -15.0,               // dBFS 浮点，不是百分比
  "volumeControlType":    3,
  "features":             4338457174016510464, // = 0x3C354BD04A7FCA00，与 TXT ft 一致
  "featuresEx":           "AMp/StBLNTwQoa54",
  "statusFlags":          525316,              // = 0x80404，空闲态
  "pi":                   "00000000-0000-4000-8000-000000000001",
  "psi":                  "00000000-0000-4000-8000-000000000002",
  "pk":                   "<32 字节 Ed25519 公钥>",
  "deviceEnclosureColor": "2",
  "keepAliveSendStatsAsBody": true,            // 但 feedback body 恒为 {"streams":[]}
  "senderAddress":        "192.168.1.110:59370", // 设备看到的我们的地址+端口（可用来自检 NAT）
  "receiverHDRCapability":"4k60",
  "hasUDPMirroringSupport": true,
  "canRecordScreenStream": false,
  "forwardFrameUserData": false,
  "screenDemoMode":       false,
  "vv":                   1,
  "playbackCapabilities": { /* 8 个 supports* 布尔 */ },
  "supportedFormats":     { "audioStream": 21235712, "screenStream": 21235712,
                            "lowLatencyAudioStream": 4398080065536,
                            "bufferStream": -577021992844656640 },
  "supportedAudioFormatsExtended": { "bufferStream": [ /* 31 个格式 id */ ] }
}
```

**`statusFlags` 的状态迁移**【真机已验】（可用于 UI 的"设备忙"提示）：

| 值 | 十六进制 | 何时观测到 |
|---|---|---|
| 525316 | `0x080404` | 空闲（无会话） |
| 656388 | `0x0A0404` | 配对完成 + SETUP 完成，RECORD 前后 |
| 1704964 | `0x1A0404` | RECORD + FLUSH + SET_PARAMETER 之后（推流中） |

同时 mDNS TXT 里的 `flags` 也跟着从 `0xa0404` 变成 `0x1a0404`
（事件通道推送的 `txtAirPlay` 字段里能直接看到）。

**延迟相关的两个设备自报数字**【真机已验】：

- `arrivalToRenderLatencyMs = 85`（SETUP #2 响应）—— 固定值，与 `latencyMin` 无关。
- `Audio-Latency = 2554`（RECORD 响应）—— 固定值；若单位是帧则 = 57.9 ms。

两者都远小于 owntone 假定的 250 ms。**这对低延迟档是好消息**，
但请注意 §8.3：这两个数的确切语义未经证实。

---

## 7. 超时与生命周期（真机实测）

| 事件 | 实测值 |
|---|---|
| 事件通道请求未应答 → 设备关闭事件通道 **和** RTSP | **30.10 s** |
| RECORD 后完全不推音频 | 至少 8 s 无事（未测更长） |
| 用错密钥推音频 | 至少 50 s 无事 |
| 完全不发 sync 包 | 至少 30 s 无事 |
| TEARDOWN 后设备关闭事件通道 | 立即（<20 ms） |
| 硬断连（无 TEARDOWN）后可重连 | **0.5 s 即可**，完整重建成功 |
| 连续 300 次配对 | 无限流，无 Backoff |
| 设备侧处理耗时 | `/info` 3–10 ms、pair-setup 46–72 ms、**SETUP#2 400–620 ms**、TEARDOWN 97–120 ms |
| timing 请求节奏 | SETUP#1 后连发 3 个，之后每 ~2.57 s |

**Windows 侧定速质量**【真机已验】：Python 3.12 的 `time.sleep`（Win 上用可等待计时器）
按 `t0 + k·352/44100` 绝对时刻调度，推 1753 个包（14 s）只有 **1 次**晚醒、最坏迟到
**0.00 ms**，墙钟总时长 13.984 s vs 音频 13.992 s。
→ 8 ms 包间隔在这台机器上不是问题。C# 用 `Thread.Sleep` 精度不同，
但绝对时刻调度（而非累加相对 sleep）这个写法本身是关键，务必照抄。

---

## 8. 未验证 / 开放问题

### 8.1 【最重要】没有做过声学确认
本机没有物理麦克风（`Get-PnpDevice -Class AudioEndpoint` 只列出
Steam Streaming Microphone 与"网易虚拟音频设备"两个虚拟设备）。
因此**无法客观证明 HomePod 的扬声器真的发出了 440 Hz**。
本报告所有"音频成功"都指协议层面。结合 §5.2，
**这是整个项目剩下的唯一一个高价值未知**，必须用人耳或外部录音设备补上。
复现命令见 §9。

### 8.2 B 的前导零情形未命中
300 轮压测里没有出现 `B` 首字节为 0x00 的会话（期望约 1.2 次，运气不好）。
按 §4.3 确立的"用收到的原始字节"规则，我们已经把 `b_hash` 默认设成 `"wire"`
（即直接用 M2 里那 384 字节），这在逻辑上是安全的，但**没有直接验证过**。

### 8.3 `Audio-Latency: 2554` 与 `arrivalToRenderLatencyMs: 85` 的单位与语义
2554 帧 = 57.9 ms，85 ms = 3748 帧，两者不相等。到底哪个是"包到达→出声"、
哪个包含了什么，无法从观测判断。二者都是常数，不受 `latencyMin` 影响。

### 8.4 低延迟档（latency < 66150）没有做端到端验证
由于 §5.2 的"零反馈"，把 `LATENCY` 从 66150 降到 22050 / 11025 之后
**没有任何协议信号能告诉我们音频是否还在正常播放**。
唯一的好消息是重传检测只要 10–12 ms，窗口足够。
低延迟档必须靠 latency-budget 报告里的 chirp 实测脚本 + 手机录音来定档。

### 8.5 未触及的协议面
- `spf ≠ 352`、`audioFormat`/`ct`/`type` 的其它取值：完全没试（没有判据）。
- `SET_PARAMETER` 的 progress / metadata / artwork（规格 §7）：没试。
- 两只 HomePod 组立体声对、多房间：本环境只有一只。
- `latencyMax` 的作用：只固定用了 88200。
- 音量 `-144.0`（静音）与 `0.0`（最大）：**故意没试**，避免把用户设备留在异常音量。
- 密码保护 / `acl=1` 设备：本机 `acl=0` 无密码。
- 事件通道除 `POST /command` (`updateInfo`) 外的其它请求类型：本次只见过这一种。

### 8.6 sync 包的 NTP 字段口径没有做 A/B
`ts2ntp(head_ts)`（pyatv）与 `ntpNow()`（Kotlin）两种写法，
本次只跑了前者。由于缺乏可观测差异，无法在真机上分辨。

### 8.7 timing 回复用的时钟源
本探针的 timing 服务用 `ntp_now()`（墙钟），而 sync 包用锚定到 `perf_counter`
的单调时钟 —— 两者短时间内几乎相同，但严格来说不自洽。
C# 版建议**两处共用同一个单调 NTP 时钟**（audio-dsp 报告 §3.4 的理由同样适用）。
本次没有观测到问题，也没有做对照。

---

## 9. 如何复跑

```bash
cd tools/probe

# 只读设备信息（最安全，不配对、不出声）
python probe.py --until info

# 配对 + 加密通道验证（不出声，约 0.2 秒）
python probe.py --until keys --info-when after --no-pin-start

# 完整链路，推 10 秒 440 Hz，音量先降到 -30 dB、结束恢复 -15 dB
python probe.py --until stream --seconds 10 --volume -30 --volume2 -15 \
                --no-pin-start --info-when never --drain

# 丢包/重传验证（每 60 包故意丢 1 个）
python probe.py --until stream --seconds 12 --drop-every 60 --volume -30 --volume2 -15

# SRP 边界压测（不出声）
python srpsoak.py --rounds 300 --gap 0.15

# 复现已知失败：IKM 用 hex / A 的补零口径混用 / 事件通道不应答
python probe.py --until keys --ikm hex
python probe.py --until keys --fixed-a $(cat fixed_a.txt) --wire-pad pad --hash-pad min
python probe.py --until stream --seconds 35 --no-event-reply
```

**礼貌事项**（本次全程遵守）：每次跑完必定 TEARDOWN + 关全部 socket；
同一时刻只有一个会话；连续会话之间间隔 2–3 秒；
推流前先把音量设到 −30 dB，结束前恢复到进入时读到的 `initialVolume`。

---

## 10. 给 C# 实现者的改动清单

对照 `docs/research/kotlin-to-csharp-port-spec.md`，下面这些**必须改**：

1. **`Srp6a`**：删掉 `HEX_ENCODE_SESSION_KEY_FOR_HKDF` 开关，IKM 恒为 K 的原始 64 字节。
2. **`Srp6a`**：把"上线的 A"和"哈希里的 A"合并成**同一个 `byte[]`**（§4.3）。
   现有 Kotlin 实现在这里是自相矛盾的，1/256 会挂。
3. **`Srp6a`**：`K = SHA512(minb(S))`（丢前导零）；salt 用收到的 16 字节原样；
   `B` 用 M2 里收到的原始字节；`k`/`u` 里的 g、A、B 补齐 384。
4. **`Srp6a`**：**加上真正的服务器证明校验**（`M2 = H(A_wire ‖ M1 ‖ K)`），
   失败就中止配对 —— 它是唯一能把密钥错误提前暴露的检查点。
5. **`AudioSender.handleRetransmitRequest`**：`lost_seq` 在**偏移 4**，`lost_count` 在偏移 6，
   包长 8 字节；判定用 `data[1] & 0x7F == 0x55`。
6. **`TimingServer`**：请求的 `[1]` 是 **0xD2** 不是 0x52；判定用 `data[1] & 0x7F == 0x52`。
   服务必须在发 SETUP #1 **之前**就开始收包。
7. **`EventChannel`**：读线程是**强制**的，30 s 不应答就整条会话被关。
   `Content-Length: 0` 可留可去（真机都接受）。
8. **`RaopSession`**：删掉 `ShkSource` 三选一开关，直接用 `events_write[:32]`。
9. **`Rtsp`**：无 body 时不要输出 `Content-Type` / `Content-Length`；
   pair-setup 用 `HTTP/1.1`、其余用 `RTSP/1.0`；CSeq 跨明文→加密切换必须连续。
10. **`RaopSession`**：`initialVolume` 是 **dBFS**（本机 −15.0），不是 0..1 的比例 ——
    Kotlin 里 `initialVolume: Float = 0.33f` 那个默认值和赋值口径是错的。
11. **`SETUP #1` 响应**只有 `eventPort` 一个键；**`SETUP #2` 响应**多一个
    `arrivalToRenderLatencyMs`，值得读出来展示。
12. **`RECORD` 响应**要读 `Audio-Latency` 头并记日志。
13. 定速用**绝对时刻**调度（`t0 + k·352/44100`），不要累加相对 sleep。
14. `/pair-pin-start` 可以不发。
