# 协议栈 vs 真机事实 —— 逐条复核报告

> **审计对象**：`src/HomePodCast.Core/Protocol/**`、`src/HomePodCast.Core/Crypto/**`、
> `src/HomePodCast.Audio/Dsp/**`（后者只查任务书点名的两条）。
> **对照基准**：`docs/research/probe-realdevice.md`（29 个真机会话 + 8 组 A/B，最高权威）
> 与 `docs/integration-checklist.md`。
> **审计员权限**：只读。除本文件外一个字节都没改；`.artifacts/audit` 下的编译产物是隔离的。
> **基线**：`./dn.sh build` 0 警告 0 错误；`./dn.sh test` **359 通过 / 0 失败 / 1 跳过**（未被本次审计影响）。

## 0. 三句话结论

1. **协议栈与真机事实的吻合度非常高。** 我逐字节比对了 SETUP #1/#2 的 bplist、`GET /info`、
   `RECORD`、`FLUSH`、`TEARDOWN`、`/feedback` 的报文长度与头序，以及音频包/sync 包/timing 应答/
   重传应答的实际字节 —— **全部与 `captures/20260906-231900-REFERENCE/` 同构**（细节见 §4 附录）。
   任务书点名"再独立验一遍"的 6 条（timing 判定、lost_seq 偏移、sync 的 NTP 口径、shk 32 字节、
   `initialVolume` dBFS、时间轴锚点）**独立复核全部通过**。
2. **唯一的高危项是一个默认值**：`AbortOnServerProofMismatch` 默认 `false`，
   于是清单 §G 明确要求的"服务器证明校验失败要中止配对"在出厂配置下**不生效** ——
   而它是整条链路上**唯一**能把密钥错误在配对期暴露出来的检查点（真机 §10 第 4 条）。
3. **两个中危项是"没人验过的接缝"**：① sync 线程在时间轴锚定之前就开始发**时间戳冻结**的
   sync 包（真机从没测过这种情形）；② 44.1 kHz 直通时漂移控制**静默失效**（PI 环的输出被
   bypass 分支丢掉）。两个都属于"不会报错、只会在长时间/特定设备上表现为爆音"的类别。

**没有发现任何一处把真机事实抄错的地方**（0xD2/0x52、偏移 4、`ts2ntp(head_ts)`、IKM 原始 64 字节、
A_wire 自洽、`Session: 0`、事件通道读线程 …… 全对）。下面的问题都在"默认值 / 编排顺序 /
生命周期"这一层，不在"字节"这一层。

---

## 1. 逐条对照表 A：`probe-realdevice.md` 的协议事实

图例：**✅符合** · **❌不符合** · **⚠️部分符合/默认值不对** · **❓无法判定**

### 1.1 §2 一次完整会话的时序

| # | 真机事实 | 代码位置 | 结论 | 证据 | 若不符合该怎么改 |
|---|---|---|---|---|---|
| 1 | `GET /info` 在配对前用明文 `RTSP/1.0` 发 | `RaopSession.cs:242-248` | ✅ | 先 `new PlainTransport`，再 `_rtsp.Info()`，之后才 `Pairing` | — |
| 2 | **CSeq 跨明文→加密必须连续、不重置** | `RtspClient.cs:51,107` + `RaopSession.cs:245,267` | ✅ | `_cseq` 是 `RtspClient` 的实例字段；`UseTransport()`（`RtspClient.cs:91`）**只换传输、不换对象**，全程一个实例 | — |
| 3 | SETUP #2 耗时 400–620 ms，读超时不能 < 4 s | `RtspClient.cs:34` (`DefaultTimeoutMs=4000`)、`RaopSession.cs:235-236` | ✅ | `_tcpStream.ReadTimeout = 4000` | — |

### 1.2 §3.1 `GET /info`

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 4 | 请求行是 `RTSP/1.0`，不是 HTTP/1.1 | `RtspClient.cs:119` | ✅ | `HttpSerializer.RtspProtocol` | — |
| 5 | **无 body 时 `Content-Type` 与 `Content-Length` 都不输出** | `HttpMessage.cs:107,110` | ✅ | `contentType is not null` / `body is { Length: > 0 }` 两个门；`Info()` 两者都不传 | — |
| 6 | 请求全长 147/148 B，头序 UA→CSeq→DACP-ID→Active-Remote→Client-Instance | `HttpMessage.cs:101-118` + `RtspClient.cs:109-120` | ✅ | 实测我们生成 **148 B**，与参考抓包 `wire.log:1` 的 148 B 逐字段同构（§4.1） | — |
| 7 | 响应带 `X-Apple-ProcessingTime` / `X-Apple-RequestReceivedTimestamp`，可用于时延监控 | 无 | ❓ | 没有任何代码读它们 | 可选增强；诊断面板想显示设备侧耗时就读这两个头 |

### 1.3 §3.2 瞬态配对

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 8 | 三个 POST 走 **`HTTP/1.1`** | `TransientPairing.cs:161-163` | ✅ | `HttpSerializer.HttpProtocol` | — |
| 9 | 头：`User-Agent: AirPlay/320.20`、`Connection: keep-alive`、`X-Apple-HKP: 4`、`Content-Type: application/octet-stream` | `TransientPairing.cs:155-159` | ✅ | 四个头齐全、值逐字符对 | — |
| 10 | 头序（参考抓包里 `Content-Length` 在最后） | `HttpMessage.cs:110-116` | ✅（功能） | 我们输出的 `Content-Length` 在 `User-Agent` **之前**，与参考抓包顺序不同；但 §4.2 的 A/B 已证明 **HomePod 不依赖头序**，且总长同为 **165 B** | 不必改。若想与参考抓包逐字节一致，把 `Content-Length` 也塞进 `headers` 列表尾部 |
| 11 | M1 = `000100060101130110`（9 B） | `TransientPairing.cs:102-105` | ✅ | 实测编码输出 `000100060101130110`（§4.3） | — |
| 12 | TLV8 >255 分片、解码端拼接相邻同类型条目 | `Tlv8.cs:64-72`（编）、`109-119`（解） | ✅ | M3 = 3 + (2+255)+(2+129) + (2+64) = **457 B**，与真机 457 一致 | — |
| 13 | `M2 = SHA512(A_wire ‖ M1 ‖ K)`，**强烈建议真的校验，失败中止** | `Srp6a.cs:181,186` + `TransientPairing.cs:130-138` | ⚠️ | 算了、也比了，但 `TransientPairing` 只 `_log`；是否中止交给 `RaopSessionOptions.AbortOnServerProofMismatch`，而**该选项默认 `false`**（`RaopSession.cs:71`） | **把默认值改成 `true`**，见 findings #1 |
| 14 | `/pair-pin-start` 可以不发（推荐不发） | `TransientPairing.cs:96` | ⚠️ | 无条件发 | 加一个默认关的开关或直接删掉这一步，见 findings #8 |
| 15 | 没有 M5/M6，M4 之后立刻装 HAP 加密 | `TransientPairing.cs:122-151` + `RaopSession.cs:266` | ✅ | `Pair()` 返回后立刻 `new HapSession` | — |
| 16 | `k = SHA512(minb(N) ‖ pad384(g))` | `Srp6a.cs:62-63` | ✅ | `Hash(Minimal(N), Pad(G))` | — |
| 17 | `u = SHA512(pad384(A) ‖ pad384(B))` | `Srp6a.cs:156` | ✅ | `Hash(Pad(_clientPublic), Pad(b))`，两边都走 BigInteger→384 | — |
| 18 | `x = SHA512(salt ‖ SHA512("Pair-Setup:3939"))`，salt 用**收到的 16 字节原样** | `Srp6a.cs:152-153` | ✅ | 直接传 `salt` 数组，无 bignum 去零 | — |
| 19 | `K = SHA512(minb(S))`（S 丢前导零） | `Srp6a.cs:165` | ✅ | `Hash(Minimal(s))` | — |
| 20 | `M1 = SHA512(minb(H(N)⊕H(g)) ‖ SHA512("Pair-Setup") ‖ salt ‖ A_wire ‖ B_wire ‖ K)` | `Srp6a.cs:172-179` | ✅ | 六段逐一对上 | — |
| 21 | ★ **A 上线什么字节、哈希就用什么字节**（混用 1/256 挂） | `Srp6a.cs:73,92,109,177` | ✅ | 全类只有 `_clientPublicWire` 一份 A 字节；`ClientPublicKey` 与 M1 用同一个数组，结构上不可能分叉 | — |
| 22 | `B_wire` = M2 里**收到的原始字节** | `Srp6a.cs:178` | ✅ | M1 里直接用 `serverPublicKey` 形参，不做任何规范化 | — |

### 1.4 §3.3 HKDF

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 23 | **IKM = K 的原始 64 字节**（hex ASCII 会让设备在第一个加密帧就关 TCP） | `Srp6a.cs:129` | ✅ | `SessionKeyForHkdf => SessionKey`，无开关 | — |
| 24 | HKDF-SHA512，输出长度**一律 32** | `Hkdf.cs:28,36-40` | ✅ | `KeyLength = 32` 作为默认实参，所有调用点都不覆盖 | — |
| 25 | 四个 salt/info 字符串逐字符正确、UTF-8 裸串无 NUL | `Hkdf.cs:18-25,40` | ✅ | `Encoding.ASCII.GetBytes`，无终止符 | — |
| 26 | 控制通道：发 `Control-Write` / 收 `Control-Read` | `TransientPairing.cs:147-148` | ✅ | — | — |
| 27 | ★ 事件通道**方向故意相反**：发 `Events-Read` / 收 `Events-Write` | `EventChannel.cs:82-83` | ✅ | `_outKey = EventsReadInfo`、`_inKey = EventsWriteInfo` | — |

### 1.5 §3.4 HAP 加密封帧 —— 任务书重点 ①

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 28 | 长度前缀 u16 **小端** | `HapSession.cs:103,168` | ✅ | 实测 1024 字节帧的前缀字节 = `00 04`（LE）（§4.5） | — |
| 29 | **AAD 就是那 2 个长度字节** | `HapSession.cs:106,180` | ✅ | `frame.AsSpan(0, 2)` 同时传给收发 | — |
| 30 | nonce = `00 00 00 00 ‖ 计数器 u64 LE` | `HapCrypto.cs:36-41` | ✅ | `WriteUInt64LE(nonce[4..])` | — |
| 31 | ★ 收发计数器**各自独立**、从 0 起、每帧 +1、**跨帧连续不按消息重置** | `HapSession.cs:45-46,109,189` | ✅ | 实测：同一个 session 写 148 B → 计数器 1；再写 1675 B（拆 2 帧）→ 计数器 **3**（§4.5） | — |
| 32 | 单帧明文 ≤1024，超出分帧 | `HapSession.cs:32,81-85` | ✅ | 实测 1675 B → 线上 **1711 B** = (2+1024+16)+(2+651+16) | — |
| 33 | ★ 读取端"不足 2 字节就等"（别抄 pyatv 的健壮性坑） | `HapSession.cs:165` | ✅ | `if (_encryptedBuffer.Count < 2) return;` 显式在解长度**之前** | — |
| 34 | 148 B 明文 → 166 B 密文 | 实测 | ✅ | §4.5 | — |

### 1.6 §3.5–3.7 SETUP #1 / 事件通道 / SETUP #2 —— 任务书重点 ④⑤③

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 35 | SETUP #1 body 的 15 个键、键名/类型/值 | `RaopSession.cs:527-544` | ✅ | 与 `setup1-request.bplist` **逐键比对全过**：15/15 键名一致、类型一致（`timingPort` = int、4 个 bool 是真 bool）、值一致（§4.4） | — |
| 36 | bplist 整数宽度不敏感 | `Bplist.cs`（不查重、最小宽度） | ✅ | 我们生成 483 B vs 真机 455 B（差在字符串不查重），§4.8 的 `bpwide` A/B 已证明 545 B 也被接受 | — |
| 37 | 字典键序 `sort_keys=True` | `Bplist.cs:126` | ✅ | `OrderBy(k, StringComparer.Ordinal)` | — |
| 38 | SETUP #1 响应**只有 `eventPort` 一个键** | `RaopSession.cs:275` | ✅ | 用真机 `setup1-response.bin` 喂我们的 `Bplist.Read` → 1 键，`eventPort=49193`（§4.6） | — |
| 39 | ★ **timing 服务必须在发 SETUP #1 之前就开始收包**（响应后 ~40 ms 连发 3 个） | `RaopSession.cs:270-271` → `274` | ✅ | `_timing.Start()` 在 `_rtsp.Setup(BuildSetup1Body(...))` 的**上一行** | — |
| 40 | `timingPort` 必须是实际 bind 到的端口 | `RaopSession.cs:274` + `TimingServer.cs:37` | ✅ | `_timing.Port` 读的是 `LocalEndPoint.Port` | — |
| 41 | ★ 事件通道读线程**强制**（30.1 s 不应答 → 事件通道 + RTSP 一起被关） | `EventChannel.cs:122-126,132-155` | ✅ | `Connect()` 里起 `raop-events` 线程；`ReadLoop` **先回 200 再派发**（147-148），不让处理器拖住应答 | — |
| 42 | 应答**回显请求的协议版本** | `EventChannel.cs:201` | ✅ | `SerializeResponse(request.Protocol, …)` | — |
| 43 | 应答带/不带 `Content-Length: 0` 都行；`Audio-Latency: 0` + 回显 `CSeq` | `EventChannel.cs:191-199` | ✅ | 实测应答 65 B（真机探针最小形式是 46 B，A/B 已证明两者都被接受，§4.6 表） | — |
| 44 | 连接重试 5 次、间隔 1 s | `EventChannel.cs:48-49,101-113` | ✅ | `MaxAttempts=5`、`Thread.Sleep(1000)` 且只在还有下一次时睡 | — |
| 45 | SETUP #2 body 的 13 个键 | `RaopSession.cs:558-573` | ✅ | 与 `setup2-request.bplist` **逐键比对全过**，且我们生成的 body **恰好也是 314 B**（§4.4） | — |
| 46 | ★ `shk` **恰好 32 字节**，且声明的与实际加密用的是同一串 | `RaopSession.cs:294,298,315` + `555-556` + `AudioSender.cs:102-105` | ✅ | 一个局部变量 `shk` 同时进 `BuildSetup2Body` 和 `AudioSender`；两处各有 32 字节断言；`HkdfSha512.Derive` 默认就出 32（不是"先要 64 再截"） | — |
| 47 | 响应多一个 `arrivalToRenderLatencyMs`，值得读出来 | `RaopSession.cs:304-306` | ✅ | 用真机 `setup2-response.bin` 验证：该字段被 `Bplist.Read` 解成 `Int64`，`a is long` 成立（§4.6） | — |

### 1.7 §3.8–3.9 Timing / Sync —— 任务书重点 ⑤

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 48 | ★ 请求的 `[1]` 是 **0xD2**，判定用 `data[1] & 0x7F == 0x52` | `Packets.cs:132,142-143` | ✅ | 实测把真机 32 字节请求喂进去 → `IsTimingRequest == true` | — |
| 49 | 应答 32 B：`[0]` 回显、`[1]=0xD3`、`[2..3]=0x0007`、reftime = 请求的 sendtime、recvtime/sendtime 同一次 now | `Packets.cs:165-180` | ✅ | 实测输出 `80d3 0007 00000000 <请求 sendtime> <now> <now>`（§4.7） | — |
| 50 | 我们**从不主动**发 timing 请求 | `TimingServer.cs:50-72` | ✅ | 只有 `Receive → Send` 一条路径 | — |
| 51 | sync 20 B 全大端，首包 0x90 之后 0x80，`[1]=0xD4`，`[2..3]=0x0007` | `Packets.cs:112-123` | ✅ | 实测 `90d4 0007 00000000 <ntp_sec> <ntp_frac> 00010266`，与真机首包同构 | — |
| 52 | ★ NTP 两个字段用 **`ts2ntp(head_ts, 44100)`**，不是 `ntpNow()` | `SyncSender.cs:61` | ✅ | `Timing.Ts2Ntp(position.HeadTs, 44100)`，且 `SyncSender` 只接受 `StreamPosition` 提供者、不给传"任意时间"的口子。**旁证**：`Ts2Ntp` 末尾 `<< 16` 会把低 16 位清零，真机抓包的 frac 正是 `d9e3` **`0000`** | — |
| 53 | `[4..7] = rtptime − latency`，`[16..19] = rtptime` | `Packets.cs:118,121` | ✅ | 首包 `rtptime=66150`、`[4..7]=0` —— 与真机首包一致 | — |
| 54 | `ntp2ts` 中间值逼近 2^63，必须用宽整数 | `Timing.cs:55,66` | ✅ | 两处都是 `UInt128` | — |

### 1.8 §3.10–3.11 Feedback / RECORD / FLUSH

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 55 | `POST /feedback`（裸路径、`RTSP/1.0`）、每 2.0 s | `RtspClient.cs:244` + `RaopSession.cs:61,365-376` | ✅ | 实测 152/153 B，与真机 153 B 一致 | — |
| 56 | feedback 与主流程共用连接和 CSeq，必须加锁 | `RtspClient.cs:44-48,105` | ✅ | `_exchangeLock` 包住"发+读"整对 | — |
| 57 | feedback body 恒为 `{"streams": []}`，**不能拿来当"在不在播"的判据** | `RtspClient.cs:244`（丢弃 body）、`AudioSender.cs:42-47` 注释 | ✅ | 无任何代码读它 | — |
| 58 | `RECORD` 无 body、无额外头 | `RtspClient.cs:206` | ✅ | 实测 **176 B**，与参考抓包 `session.log:242` 的 176 B 一致 | — |
| 59 | 读 `RECORD` 响应的 `Audio-Latency` 头并记日志 | `RaopSession.cs:169,327-333` | ✅ | — | — |
| 60 | `FLUSH`：`Range: npt=0-` / `Session: 0` / `RTP-Info: seq=…;rtptime=66150` | `RtspClient.cs:213-221` + `RaopSession.cs:335` | ✅ | 实测 **237 B**，与参考抓包 `session.log:264` 的 237 B 一致；`rtptime` 传 `audio.FirstRtptime == Latency == 66150` | — |

### 1.9 §3.12 音频包与重传 —— 任务书重点 ⑨⑩

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 61 | ★ 1444 B 逐字节布局 | `Packets.cs:51-73` | ✅ | 实测首包 `80 e0 da60 00010266 26e908c2 …`，尾 8 字节全 0；真机 `session.log:314` 是 `80 e0 da 60 00 01 02 66 26 e9 08 c2 …` + 尾 `0000000000000000` —— **逐字段同构**（§4.2） | — |
| 62 | `[4..7]` 首包 rtptime = latency = 66150 | `AudioSender.cs:16,211` | ✅ | `Rtptime = HeadTs − (StartTs − Latency)`，首包 `HeadTs == StartTs` ⇒ 恒等于 Latency | — |
| 63 | `[8..11]` ssrc = RTSP session_id = streamConnectionID | `RaopSession.cs:298,315` | ✅ | 同一个 `_rtsp.SessionId` 喂两处 | — |
| 64 | **AAD = `[4..11]` 八字节**，不是整个 12 字节头 | `Packets.cs:67,79` | ✅ | `packet.AsSpan(4, 8)` | — |
| 65 | 尾 8 字节 = 包计数器 **u64 小端** = nonce 后 8 字节 | `Packets.cs:71` + `HapCrypto.cs:39` | ✅ | 实测第 2 包尾 = `0100000000000000` | — |
| 66 | 只有整条流第一个包是 `0xE0`，其余 `0x60` | `Packets.cs:61` + `AudioSender.cs:210` | ✅ | `first = _packetsSent == 0`；重传走原样重放不重拼（`Packets.cs:230-241`） | — |
| 67 | seq u16 回绕 | `AudioSender.cs:219` | ✅ | `(_seq + 1) & 0xFFFF` | — |
| 68 | ★ 重传请求 8 B、**lost_seq 在偏移 4**、count 在偏移 6、判定 `data[1]&0x7F==0x55` | `Packets.cs:211-222` | ✅ | 把真机原始字节 `80 d5 0001 0038 0001` 喂进去 → **lostSeq=56、count=1**，与报告 §3.12 的解读一致（§4.7） | — |
| 69 | 重传应答 = `80 D6 <lost_seq u16 BE> ‖ 原包 1444 B` = 1448 B | `Packets.cs:230-241` | ✅ | 实测 1448 B，头 4 字节 `80 d6 da60` | — |
| 70 | 环形缓冲 1000，取出时**必须校验槽内 seq** | `AudioSender.cs:56,218,282-285` | ✅ | `if (ReadUInt16BE(original[2..]) != seq) continue;` | — |
| 71 | ★ 重传应答回给**请求的来源地址**，不是 SETUP 给的 controlPort | `AudioSender.cs:245-249` | ✅ | `_controlSocket.Send(reply, len, source)`，`source` 来自 `Receive(ref source)` | — |

### 1.10 §3.13–3.14 音量 / TEARDOWN —— 任务书重点 ⑧

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 72 | `SET_PARAMETER` + `text/parameters` + `volume: -30.0` | `RtspClient.cs:224-234` | ✅ | `$"{name}: {value}"`，无尾部 CRLF | — |
| 73 | 必须固定一位小数 + `InvariantCulture` | `RtspClient.cs:234` | ✅ | `ToString("0.0###", CultureInfo.InvariantCulture)` | — |
| 74 | ★ `initialVolume` 是 **dBFS 浮点**，不是百分比 | `RaopSession.cs:146,247,338` | ✅ | `GetDoubleOrNull("initialVolume")` 直接当 dBFS 送进 `SetVolume`；用真机 `info-plaintext.bin` 验证读出 **−15**（§4.6）。`Bplist` 的 `GetDoubleOrNull` 也接受 real/int 两种（`Bplist.cs:522-526`） | — |
| 75 | 事件通道推的 `updateInfo.initialVolume` 反映设备当前音量 | `RaopSession.cs:347-356` | ✅ | `CurrentDeviceVolumeDbfs` 从推送更新 | — |
| 76 | 负责任的做法：进场记 `initialVolume`、退出前恢复 | `RaopSession.cs:73-79,464-468` | ⚠️ | 有 `RestoreVolumeOnClose`，但**默认 `false`** | 报告只是"建议"，不是协议要求。是否默认打开由产品决定；`ui-spec` 若承诺了"用完还原"就要打开 |
| 77 | ★ `TEARDOWN` 带 `Session: 0`、无 body | `RtspClient.cs:247-252` | ✅ | 实测 **190 B**（CSeq 1 位数），真机 191 B（CSeq 2 位数）—— 逐字段同构（§4.1） | — |
| 78 | ★ 关掉全部 socket；幂等 | `RaopSession.cs:453-501` | ✅ | `_closed` 门 + 9 个 `SafeDispose`，覆盖 sync/events/audio/timing/hap/tcpStream/tcp/data/control | 见 findings #4（顺序导致必然多等 2 秒，不影响正确性） |
| 79 | 设备随后主动关事件通道；RTSP 由我们关 | `EventChannel.cs:132-155`（EOF 静默退出） | ✅ | `ReadLoop` 捕获所有异常、`_running` 已置 false 时不打日志 | — |
| 80 | 崩溃恢复：硬关 socket 后 0.5 s 即可重连 | `RaopSession.cs:209-227` | ❓ | `Reconnect()` 存在且先 `Close()` 再重建，但没有任何"等 0.5 s"的延迟；真机说不需要等，所以**大概率无碍**，未在真机验证 | 若重连偶发失败，第一个尝试是在 `Close()` 与 `RunConnect()` 之间插 500 ms |

### 1.11 §5 / §7 / §8 的负面结论与建议

| # | 真机事实 | 代码位置 | 结论 | 证据 | 改法 |
|---|---|---|---|---|---|
| 81 | 不要留 `ShkSource` 三选一开关，直接用 `events_write[:32]` | `RaopSession.cs:294` | ✅ | 无开关 | — |
| 82 | 不要留 `HEX_ENCODE_SESSION_KEY_FOR_HKDF` 开关 | `Srp6a.cs:129` | ✅ | 无开关 | — |
| 83 | **HomePod 对"音频能不能解密"零反馈**，协议侧不存在自检手段 | `AudioSender.cs:42-47` 注释 | ✅ | 代码没有任何"根据设备反馈判断有没有声音"的逻辑 | UI 侧要如实说明（属 `ui-spec` 范围，本次不判） |
| 84 | 定速用**绝对时刻**调度（`t0 + k·352/44100`），不要累加相对 sleep | 全仓无音频 pacer | ❓ | `AudioSender` 显式不做墙钟 pacing（`AudioSender.cs:32-35`），推包节奏由采集侧驱动（清单 §E 第 2 条要求的就是这个）；目前**还没有把采集接到 `SendPcm` 的组合根**，所以没有可审计的定速实现。`SyncSender`(1 s) / feedback(2 s) 用的是相对 `WaitOne`，但它们的**内容不依赖墙钟**（sync 的 NTP 来自 `head_ts`），抖动无害 | 将来若为"非实时源"补 pacer，必须绝对时刻调度；实时采集路径不要再叠一层 pacing |
| 85 | §8.7 建议 timing 与 sync **共用同一个单调 NTP 时钟** | `TimingServer.cs:32` 用 `Timing.NtpNow`（墙钟）；锚点 `RaopSession.cs:399` 也用墙钟取一次 | ⚠️ | 两处都是墙钟，但音频时间轴取一次后靠 `_headTs += 352` 单调推进 —— w32time 校时后两者会错开 | 见 findings #6：加一个 `MonotonicNtp`（锚一次墙钟 + `Stopwatch` 推进），同时注入 `TimingServer` 与锚点 |

---

## 2. 逐条对照表 B：`integration-checklist.md`

### A. 配对与密钥

| 勾选项 | 结论 | 证据 |
|---|---|---|
| IKM 是 K 的 64 字节原始摘要 | ✅ | `Srp6a.cs:129`（无 hex 开关） |
| HKDF 输出恰好 32 | ✅ | `Hkdf.cs:28,36` |
| salt/info 逐字符正确、无 NUL | ✅ | `Hkdf.cs:18-25,40` |
| 事件通道读写方向与控制通道相反 | ✅ | `EventChannel.cs:82-83` |
| `K = H(S)` 里 S 用最小编码 | ✅ | `Srp6a.cs:165` |
| M1 里的 A、B 也是最小编码 | ⚠️ **清单本身已过期** | 代码用 `A_wire`（最小）+ `B` 的**收到原始字节**（`Srp6a.cs:177-178`）。真机 §4.3 判定"服务器直接拿线上字节算，不做规范化" —— 所以 **B 必须原样、不能最小化**。**代码是对的，清单这条是错的**，见 findings #10 |
| 随机私钥要保证 A 的最小编码正好 384 | ⚠️ **清单已被真机推翻** | 代码不做这个约束（`Srp6a.cs:87-92`）。§4.3/§4.4 证明只要 wire==hash 自洽就永远安全，300 轮压测含 1 次 A 带前导零全过 | 
| `Srp6aAmbiguityException` 捕获后换私钥重试 | ⚠️ **清单已被真机推翻** | 该异常与重试圈已删，`TransientPairing.cs:85-90` 写明了依据 |

### B. 报文 —— 任务书重点 ②

| 勾选项 | 结论 | 证据 |
|---|---|---|
| pair-setup 走 HTTP/1.1，其余 RTSP/1.0 | ✅ | `TransientPairing.cs:162` / `RtspClient.cs:119` |
| 无 body 时一个 `Content-Length` 都不发 | ✅ | `HttpMessage.cs:110`；`Info/Record/Teardown/Feedback/Flush` 均不传 body |
| 头序：请求行 → UA → Content-Type → Content-Length → 其余 | ✅（RTSP）/ ⚠️（pair-setup） | RTSP 路径完全符合（实测 `GET /info` 148 B 与真机同构）；pair-setup 把 UA/CT 放进了 `headers`，导致 `Content-Length` 排到前面。§4.2 A/B 已证明头序无关，总长仍是 165 B |
| `DACP-ID` 大写 hex 不补零 | ✅ | `RtspClient.cs:66` `ToString("X")` |
| RTSP URI 里 session_id 是**十进制** | ✅ | `RtspClient.cs:88`，实测 `rtsp://192.168.1.110/652806338` |
| SETUP 不带 `X-Apple-*` 三个头 | ✅ | `RtspClient.cs:194-199` 不传 `extraHeaders` |
| `FLUSH`/`TEARDOWN` 的 `Session: 0` 是死值 | ✅ | `RtspClient.cs:217,250` |
| 事件通道应答含 `Content-Length: 0` + `Audio-Latency: 0`，协议版本回显 | ✅ | `EventChannel.cs:191-201` |
| HAP 封帧作用在整条字节流；计数器跨帧连续不按消息重置 | ✅ | `HapSession.cs:109,189`，实测 1675 B → 计数器 +2 |
| 读取端显式判断"不足 2 字节就等" | ✅ | `HapSession.cs:165` |

### C. 音频包

| 勾选项 | 结论 | 证据 |
|---|---|---|
| `shk` 恰好 32 字节且声明=实际 | ✅ | `RaopSession.cs:294,298,315`；三处断言 |
| 1444B = 12 + 1408 + 16 + 8(u64 LE) | ✅ | `Packets.cs:18-21,59-72`，实测 |
| 包尾 8 字节 = nonce 后 8 字节 | ✅ | `Packets.cs:71` |
| AAD = RTP 头 `[4..11]` | ✅ | `Packets.cs:67` |
| PCM 是**大端** s16 | ✅ | `Dither.cs:161-162` `WriteInt16BigEndian`；`AudioPipeline.EmitPacket` 直出，framer 不再翻转 |
| 只有第一个包是 0xE0 | ✅ | `AudioSender.cs:210` |
| 重传请求 8 字节、lost_seq 偏移 4、count 偏移 6 | ✅ | `Packets.cs:220-221`，真机字节实测 |
| 判定 `data[1] & 0x7F == 0x55` | ✅ | `Packets.cs:218` |
| 重传应答回给**请求来源地址** | ✅ | `AudioSender.cs:249` |

### D. 时序

| 勾选项 | 结论 | 证据 |
|---|---|---|
| `start_ts`/`head_ts` 在"真正要发第一个包那一刻"初始化；同一刻先发 0x90 sync 再发音频 | ⚠️ | `RaopSession.BeginStreaming()`（391-412）做对了：`AnchorTimeBase` → `SendImmediate(markAsFirst:true)`。**但**（a）`SendPcm` 不校验状态，绕过 `BeginStreaming` 不会报错（findings #5）；（b）sync 线程在 `Connect` 阶段就起了，锚定前会持续发**冻结时间戳**的 sync 包（findings #2） |
| sync 的 NTP 是 `ts2ntp(head_ts, 44100)` | ✅ | `SyncSender.cs:61` |
| `ntp2ts` 用宽整数防溢出 | ✅ | `Timing.cs:55,66` `UInt128` |
| timing 应答 recvtime/sendtime 用同一次 `ntp_now()`；proto 回显 | ✅ | `Packets.cs:172,177-178` |
| `latency` 同时影响四处 | ✅ | 首包 rtptime（`AudioSender.cs:16`）、sync 的 `rtptime−latency`（`Packets.cs:118`）、drain 长度（`AudioSender.cs:303`）、FLUSH 的 `RTP-Info`（`RaopSession.cs:335`） |
| 切延迟档走 TEARDOWN + 重建；绝不热重置时间轴 | ✅ | `Latency` 是 `AudioSender` 的只读属性；`AnchorTimeBase` 在 `_packetsSent != 0` 时抛异常（148-150），注释点明"nonce 复用是密码学灾难" |

### E. Windows 侧（只查任务书点名的两条 + 直接相关项）

| 勾选项 | 结论 | 证据 |
|---|---|---|
| **44100 输入直通、不过重采样器** | ✅ | `PolyphaseResampler.cs:81`（`_bypass = SampleRateIn == 44100`）、`149-155`（bypass 分支直接 `CopyTo`）、`57-59`（群延迟 0） |
| **float32→s16 顺序：限幅 → 抖动 → 量化** | ✅ | `Dither.cs:186-191`（④ 限幅，含 NaN）→ `201-216`（⑦ dither）→ `219`（⑧ `floor(v+d+0.5)`）→ `220-221`（⑨ clamp）。噪声整形反馈夹到 ±2 LSB（`226-228`） |
| 队列水位 PI 控制 + 可微调重采样比 | ❌ **在 44.1k 输入下静默失效** | `AudioPipeline.cs:323-324` 无条件调 `SetTrimPpm`，但 `PolyphaseResampler.Process` 的 bypass 分支根本不看步进 → 见 findings #3 |
| 删掉发送侧的墙钟 pacing | ✅ | `AudioSender.cs:32-35`，全类无 sleep |

### G. 真机探针补充的修正（13 条）

| 勾选项 | 结论 | 证据 |
|---|---|---|
| timing `[1]` 是 0xD2，判定用低 7 位 | ✅ | `Packets.cs:142-143` |
| timing 服务在 SETUP #1 **之前**开始收包 | ✅ | `RaopSession.cs:270-274` |
| `initialVolume` 是 dBFS | ✅ | `RaopSession.cs:247,338` |
| SETUP #1 响应只有 `eventPort`；SETUP #2 多 `arrivalToRenderLatencyMs` | ✅ | `RaopSession.cs:275,304-306`，真机响应实测解析通过 |
| 读 `RECORD` 的 `Audio-Latency` 并记日志 | ✅ | `RaopSession.cs:327-333` |
| **服务器证明校验失败要中止配对（不是只记日志）** | ❌ | `TransientPairing.cs:130-138` 只 `_log`；`RaopSession.cs:71` 的开关**默认 false** → findings #1 |
| `shk` 直接用 `events_write[:32]`，不留三选一 | ✅ | `RaopSession.cs:294` |
| `/pair-pin-start` 可以不发 | ⚠️ | 恒发（`TransientPairing.cs:96`）→ findings #8 |
| 无 body 时 `Content-Type` 与 `Content-Length` 都不输出 | ✅ | `HttpMessage.cs:107,110`（有一个未被触发的口子，见 findings #9） |
| CSeq 跨明文→加密连续 | ✅ | `RtspClient.cs:51,91` + `RaopSession.cs:245,267` |
| 定速用绝对时刻调度 | ❓ | 尚无 pacer，见表 A #84 |
| 事件通道读线程强制 | ✅ | `EventChannel.cs:122-126` |

### H / F

| 勾选项 | 结论 |
|---|---|
| H：HomePod 对"能不能解密"零反馈，UI 不能把"推流正常"说成"在响" | ✅（Core 侧无误导逻辑）/ ❓（UI 文案不在本次范围） |
| F：全部 8 条端到端 | ❓ **必须真机 + 人耳**，本次无法判定。§5.2 已经证明协议侧没有任何替代手段 |

---

## 3. 发现（按严重度排序）

> 每条都给了文件:行号和一句话修法。**没有为了凑数编造问题** —— 表 A/B 里 ✅ 的部分是真的过了，
> 包括任务书点名"再独立验一遍"的那 6 条。

### P1 · 高

**#1 服务器证明校验默认不中止配对** —— `src/HomePodCast.Core/Protocol/RaopSession.cs:71`
（判定点 `RaopSession.cs:260-263`，只记日志的地方 `TransientPairing.cs:130-138`）
`AbortOnServerProofMismatch` 默认 `false`，等于把清单 §G 明确要求的"失败要中止"关掉了。
真机 §10 第 4 条已经把这条从"建议"升级为"必须"：它是**唯一**能把密钥算错在配对期暴露出来的
检查点，错过它之后设备对解密失败零反馈（§5.2），故障会伪装成"连上了没声音"。
**修法**：`public bool AbortOnServerProofMismatch { get; init; } = true;`，
并把 `TransientPairing.cs:78/126-129` 那段"pyatv 不校验、不敢当硬门槛"的注释改成引用真机 §10。

### P2 · 中

**#2 sync 线程早于时间轴锚定就开始发包，且发的是"冻结的时间戳"** ——
`src/HomePodCast.Core/Protocol/RaopSession.cs:320-321`（起线程）vs `391-402`（锚定）
`SyncSender.Start()` 在 `Connect()` 里就跑了，但 `AnchorTimeBase` 要到 `BeginStreaming()` 才执行。
这中间每 1 秒发一个 sync 包，而 `head_ts` 在没发音频包时**根本不动**，于是 `Ts2Ntp(head_ts)`
是一个**恒定不变的 NTP**——墙钟走了 10 秒，我们告诉设备时钟一动没动，然后锚点又突然向前跳。
真机参考会话里这两步只隔 50 ms（`session.log` t=0.46 起 sync、t=0.51 推音频），**这种"长间隔 +
冻结时钟"的情形从没在设备上验证过**，而 §5.2 保证了它出问题时不会有任何协议信号。
**修法**：把 `_sync.Start()` 从 `RunConnect()` 挪进 `BeginStreaming()`（放在 `SendImmediate(markAsFirst:true)`
之后），Connected 阶段不发 sync —— §3.9 的 A/B 已证明"完全不发 sync"对会话存活无影响。

**#3 44.1 kHz 输入下漂移控制静默失效** ——
`src/HomePodCast.Audio/Dsp/AudioPipeline.cs:323-324` + `src/HomePodCast.Audio/Dsp/PolyphaseResampler.cs:149-155`
`EmitPacket` 每包无条件 `_resampler.SetTrimPpm(_drift.Update(...))`，但 bypass 分支
（`fs_in == 44100`）直接 `CopyTo` 输出、**完全不看步进**。结果是：采集设备本来就是 44.1 kHz 时，
PI 环照常计算、照常"下发"修正，而修正被丢弃 —— 队列水位只能单向漂，最后靠欠载拼接
（`BuildConcealment`）或溢出丢包收场，正好违反清单 §E/§F 的"连续推流 30 分钟不断、不爆音"。
Windows 共享模式常见混音格式是 48 kHz，所以日常不一定撞上，但这正是"抄错了不报错"的典型。
**修法**：bypass 下改用整包级插/删帧 + 交叉淡化来吃掉 ppm 差（复用已有的
`SpliceFrames` 等功率淡化路径），或者退一步——在 `AudioPipeline` 构造时发现
`_resampler.IsBypass && _opt.AutoDrift` 就明确告警/把 `AutoDrift` 关掉，别让 PI 环假装在工作。

### P3 · 低

**#4 `Close()` 必然多阻塞 2 秒** —— `src/HomePodCast.Core/Protocol/RaopSession.cs:475` vs `481`
`SafeDispose(_audio)` → `AudioSender.Dispose()` → `_controlThread.Join(2000)`，
而该线程正阻塞在 `_controlSocket.Receive` 上（`AudioSender.cs:245`），
`_controlSocket` 要到 481 行才被关掉 —— Join 必然超时走满 2000 ms。
**修法**：把 `SafeDispose(_controlSocket, …)` 挪到 `SafeDispose(_audio, …)` **之前**
（`_dataSocket` 同理无所谓，它只发不收）。

**#5 `SendPcm` 不校验会话状态，可以绕过时间轴锚定** ——
`src/HomePodCast.Core/Protocol/RaopSession.cs:415-420`
`SendPcm`/`SendSilence` 只检查 `_audio != null`。调用方忘了 `BeginStreaming()` 直接推流，
时间轴仍锚在 SETUP #2 那一刻 —— 这正是清单 §D 第 1 条要防的"首包出生即过期 → 接收端全丢 →
没声音"，而且不会有任何报错。
**修法**：`SendPcm` 开头加 `if (State != RaopSessionState.Streaming) throw new InvalidOperationException(...)`。

**#6 timing 与音频时间轴不共用单调时钟** ——
`src/HomePodCast.Core/Protocol/TimingServer.cs:32`（`Timing.NtpNow` 墙钟）
vs `RaopSession.cs:399`（锚点也取墙钟，之后靠 `_headTs += 352` 推进）
真机报告 §8.7 明确建议"两处共用同一个单调 NTP 时钟"，探针自己就是不自洽的（sync 用
`perf_counter` 锚定、timing 用墙钟）。w32time 一次校时就能让我们报给设备的两套时刻错开。
**修法**：加一个 `MonotonicNtp`（构造时锚一次 `NtpNow()` + `Stopwatch`，`Now()` 按经过时间推进），
同时注入 `TimingServer(now: clock.Now)` 与 `AnchorTimeBase(Ntp2Ts(clock.Now()))`。

**#7 `SyncSender` 的线程安全注释与实际不符** ——
`src/HomePodCast.Core/Protocol/SyncSender.cs:92`
注释写"socket 与 AudioSender 共用，不能并发写、调用方须持 `_sendLock`"，
但 `AudioSender.ControlLoop`（`AudioSender.cs:249`）在另一个线程上用**同一个** `_controlSocket`
发重传应答，且完全不持这把锁。实际 `Socket.SendTo` 对数据报是线程安全的，所以**不是运行时 bug**，
但注释在说谎，后来人照它去"修"会白折腾或加错锁。
**修法**：把注释改成"这把锁只保护 `_first` 标志与 `PacketsSent`，socket 本身并发发送是安全的"。

**#8 `/pair-pin-start` 恒发** —— `src/HomePodCast.Core/Protocol/TransientPairing.cs:96`
真机 A/B（§4.2）证明发不发都能配对，报告建议**不发**：少一次往返，且避免在别的机型上触发 PIN 显示。
**修法**：加个默认 `false` 的 `SendPinStart` 选项，或直接删掉这一步（`Pair()` 从 M1 开始）。

**#9 `SerializeRequest` 允许"有 Content-Type、无 body"** ——
`src/HomePodCast.Core/Protocol/HttpMessage.cs:107` vs `110`
两个条件是独立的：`contentType != null && body == null` 会输出一个孤零零的
`Content-Type` 而没有 `Content-Length`。当前没有调用点触发（`Setup`/`SetParameter` 都带 body），
但这是清单 §B"无 body 时两个都不输出"留下的口子。
**修法**：把第 107 行改成 `if (contentType is not null && body is { Length: > 0 })`。

### 文档级（代码是对的，清单需要更新）

**#10 清单 §A 第 6 条"M1 里的 A、B 也是最小编码"是错的** —— `docs/integration-checklist.md` §A
真机 §4.3 判定：Apple 的 HAP 服务器**直接拿线上/收到的字节串参与 M1，不做任何规范化**。
所以 `B` 必须用 M2 里**收到的原始 384 字节**，不能最小化。代码是对的
（`Srp6a.cs:178` 直接用 `serverPublicKey` 形参），照清单去"改正"反而会在 B 带前导零时
（§8.2：约 1/256，本次 300 轮压测没命中）触发 `TLV Error 0x02`。
**修法**：把该条改成"A 用上线的那份字节、B 用收到的那份字节，两处都不做规范化"。

**#11 清单 §A 第 7、8 条已被真机推翻** —— `docs/integration-checklist.md` §A
"随机私钥要保证 A 的最小编码正好 384"与"`Srp6aAmbiguityException` 捕获后换私钥重试"
都是为 1/256 编码歧义准备的保险；§4.3/§4.4 证明只要 wire==hash 自洽就永远安全
（300 轮里命中 2 次 S 前导零、1 次 A 前导零、1 次 salt 首字节 0x00，全过）。
代码已经删掉了这两处（`TransientPairing.cs:85-90` 有说明）。
**修法**：清单这两条标注"已作废，见 probe-realdevice §4.3/§4.4"。

### 测试覆盖缺口

**#12 没有"我们生成的 SETUP body vs 参考抓包"的自动断言** ——
`tests/HomePodCast.Core.Tests/Protocol/RealDeviceBplistTests.cs`
现有 4 个测试只覆盖"解析真机响应"和"自己写的自己能读回"，**没有**把
`BuildSetup1Body`/`BuildSetup2Body` 的产物与 `captures/20260906-231900-REFERENCE/setup{1,2}-request.bplist`
做逐键（键名 / 类型 / 值）比对。本次是我手工比的，结论是全过（§4.4），但这条线没被钉住 ——
将来谁顺手把某个 `bool` 写成 `0/1`、把 `timingPort` 写成字符串，测试不会红，真机会静默拒绝。
**修法**：加一个测试，用 `plistlib` 语义读参考文件（或把期望值硬编码成表），
对 15 + 13 个键逐一断言键名、CLR 类型与值（端口/UUID/shk 这几个可变的只断言类型）。

---

## 4. 附录：本次实际执行的字节级验证（可复跑）

方法：在 scratchpad 里建一个只引用 `.artifacts/audit/bin/HomePodCast.Core/debug/HomePodCast.Core.dll`
的一次性控制台程序（**未加入解决方案，未改动仓库任何文件**），用反射调 `internal` 的
`BuildSetup1Body`/`BuildSetup2Body`，把产物与 `tools/probe/captures/20260906-231900-REFERENCE/`
的抓包对照。所有数字都是跑出来的，不是读代码推的。

### 4.1 RTSP 报文长度（与参考抓包对照）

| 报文 | 我们生成 | 参考抓包 | 判定 |
|---|---|---|---|
| `GET /info` | 148 B | 148 B（`wire.log:1`） | ✅ 逐字段同构 |
| pair-setup M1 POST | 165 B | 165 B（`wire.log:120`） | ✅ 同长（头序不同，§4.2 已证无关） |
| `RECORD` | 176 B | 176 B（`session.log:242`） | ✅ |
| `FLUSH` | 237 B | 237 B（`session.log:264`） | ✅ |
| `TEARDOWN` | 190 B（CSeq 1 位） | 191 B（CSeq 2 位，`wire.log:1198`） | ✅ 逐字段同构 |
| `POST /feedback` | 152/153 B | 153 B（`session.log:335`） | ✅ |
| 事件通道应答 | 65 B | 46 B（探针最小形式） | ✅ 差别只在 `Content-Length: 0`，§4.6 A/B 证明两者都被接受 |

### 4.2 音频包

```
我们:  80 e0 da60 00010266 26e908c2 …  尾 24 B: …tag16… 0000000000000000
真机:  80 e0 da 60 00 01 02 66 26 e9 08 c2 …  尾: …tag16… 0000000000000000
第 2 包(我们): 8060 da61 000103c6 …   尾 8 B: 0100000000000000
                ^^^^ 0x60   ^^^^^^^^ 66150+352 = 66502 ✓   ^^^^ counter=1 LE ✓
重传应答: 1448 B，头 4 B = 80 d6 da60  ✓
```

### 4.3 TLV8 / SRP

- M1 TLV 编码输出 = `000100060101130110`（9 B），与报告 §3.2 逐字节一致。
- M3 = 3 + (2+255) + (2+129) + (2+64) = **457 B**，与真机 457 一致（>255 分片正确）。

### 4.4 SETUP bplist 逐键比对（本次审计的主要证据）

用 Python `plistlib` 同时读我们生成的和参考抓包的两份，展平后逐路径比较**键名 / 类型 / 值**：

- **SETUP #1**：15 键，**15/15 全部匹配**（`timingPort` 双方都是 `int`；
  `isMultiSelectAirPlay`/`groupContainsGroupLeader`/`senderSupportsRelay`/`statsCollectionEnabled`
  双方都是**真 bool**；`sessionUUID` 双方都是大写 UUID 字符串）。
  长度 483 B vs 455 B —— 差异来自我们的 bplist 编码器**不做对象查重**
  （`Bplist.cs:112` 注释明说），而 `deviceID` 与 `macAddress` 是同一个字符串。
  §4.8 的 `bpwide` A/B 已证明宽度/长度不敏感（545 B 也被接受），**无需修改**。
- **SETUP #2**：13 键，**13/13 全部匹配**，且我们生成的 body **恰好也是 314 B**，与真机一致。
  `audioFormat=2048`、`ct=1`、`latencyMax=88200`、`latencyMin=11025`、`spf=352`、`sr=44100`、
  `type=96`、`shk` 是 `bytes(32)`、`supportsDynamicStreamID` 是真 bool。

### 4.5 HAP 封帧

```
148 B 明文  -> 166 B 上线 (2 + 148 + 16)         writeCounter 0 -> 1
1675 B 明文 -> 1711 B 上线 (2+1024+16)+(2+651+16) writeCounter 1 -> 3   ← 跨帧连续，未按消息重置
第一帧长度前缀字节 = 00 04                        ← 小端 1024 ✓
```
与真机观测（"148 → 166"、"1675 的 `/info` 响应被拆成 1024 + 651"）完全吻合。

### 4.6 用真机响应字节喂我们的解析路径

| 文件 | 结果 |
|---|---|
| `setup1-response.bin`（59 B） | 1 键，`eventPort = 49193` ✅ |
| `setup2-response.bin`（137 B） | `streams[0]` 4 键；`dataPort=51867`、`controlPort=62499`；`arrivalToRenderLatencyMs` 解成 **Int64**，`a is long` 成立 → `RaopSession.cs:304-306` 的模式匹配不会静默落空 ✅ |
| `info-plaintext.bin`（1440 B） | 27 键；`initialVolume = -15`（dBFS）、`statusFlags = 525316`（= 0x80404 空闲）✅ |

### 4.7 timing / 重传解析

```
timing 请求(真机前 32 B)  -> IsTimingRequest = True                  ✓ (0xD2 走低 7 位判定)
timing 应答              -> 80 d3 0007 00000000 <请求 sendtime> <now> <now>   ✓
重传请求 80 d5 0001 0038 0001 -> lostSeq = 56, count = 1             ✓ (偏移 4/6)
sync 包                  -> 90 d4 0007 00000000 ee48a8c2 d9e2 0000 00010266  ✓
                            低 16 位恒为 0，与真机 d9e3 0000 的形态一致（ts2ntp 的特征）
```

### 4.8 复跑方式

```bash
cd 
./dn.sh build HomePodCast.slnx --artifacts-path .artifacts/audit
# 参考抓包比对（只读）：
python -c "import plistlib;print(plistlib.load(open('tools/probe/captures/20260906-231900-REFERENCE/setup1-request.bplist','rb')))"
```
本次用到的一次性比对程序放在 scratchpad，未进仓库；上面的 findings #12 建议把这套比对
固化成正式测试。

---

## 5. 一句话给收编方

**字节层面可以放心**——我拿真机抓包逐条比过了。
**要动手的只有 3 处**：`AbortOnServerProofMismatch` 默认改 `true`（#1）、
`_sync.Start()` 挪进 `BeginStreaming()`（#2）、44.1 kHz 直通时别让漂移 PI 环空转（#3）。
剩下 6 条是低危的顺序/断言/注释问题，顺手改掉即可。
另外请顺带把清单 §A 的第 6/7/8 条标注作废——**它们和真机报告是矛盾的，照清单改代码会引入 bug**。
