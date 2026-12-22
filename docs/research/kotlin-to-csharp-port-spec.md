# Kotlin → C# 逐类移植规格（AirPlay 2 发送端协议栈）

> 来源：`reference/android-hp/src/main/java/dev/podapp/**`
> 权威协议文档：`reference/android-hp/docs/airplay2-porting-spec.md`（下称**规格**）
> 目标：`src/HomePodCast.Core`（net10.0，不依赖 Windows）
> 状态：Kotlin 版编译通过 + 75 个 JVM 单测全绿，**从未上真机**。移植后测试必须同样全绿，那是唯一的客观验收线。
>
> 本文里所有 .NET API 与 SRP/HKDF/ChaCha 向量都是我**在本机实际编译运行验证过**的（.NET 10.0.400，
> `%USERPROFILE%/.dotnet/dotnet.exe`），不是凭记忆写的。没验证的地方一律进 §8 待验证清单。

---

## 0. 一页速查：移植顺序与验收门

按依赖顺序移植，每一层写完立刻跑该层测试，别攒到最后：

| 批次 | 类 | 依赖 | 验收 |
|---|---|---|---|
| 1 | `Tlv8`, `Hkdf`, `HapCrypto`, `Timing`, `VolumeMap`, `TxtParser` | 无 | 纯向量测试，全部离线 |
| 2 | `Srp6a` | Hkdf/Sha512 | srptools 固定向量逐字节 |
| 3 | `Bplist`, `HapSession` | HapCrypto | 往返 + 分帧字节数 |
| 4 | `TransientPairing`, `Rtsp`, `EventChannel` | 1–3 | 脚本化假 HomePod（loopback TCP） |
| 5 | `PacketFramer`, `Resampler` | 无 | 字节级往返 |
| 6 | `TimingServer`, `SyncSender`, `AudioSender` | HapCrypto/Timing | 逐字节包布局 + loopback UDP |
| 7 | `RaopSession` | 全部 | 无单测，靠真机 |

**三条铁律**（Kotlin 版已经踩对，移植时最容易破）：

1. **所有多字节整数默认大端**。唯一例外：HAP 帧的 2 字节长度前缀、所有 ChaCha nonce 计数器、音频包尾部 8 字节计数器 —— 这三处是**小端**。
2. **ChaCha20-Poly1305 的密文和 tag 在线上是连着的**（`ct || tag16`）。.NET 的 `ChaCha20Poly1305` API 把 tag 分开传，移植时必须自己拼回去，否则所有字节断言都错位 16 字节。
3. **`BigInteger` 在 .NET 里是小端且带符号位**。绝不能用 `ToByteArray()` 裸调，必须 `ToByteArray(isUnsigned: true, isBigEndian: true)`。

---

## 1. 建议的 C# 工程分层

现有骨架已经对了，填内容即可：

```
src/HomePodCast.Core/          net10.0        ← 零 Windows 依赖，全部协议栈 + 纯 DSP
src/HomePodCast.Audio/         net10.0-windows ← WASAPI 采集 / Media Foundation 解码
src/HomePodCast.App/           net10.0-windows ← WPF UI
tests/HomePodCast.Core.Tests/  net10.0 xunit  ← 对应 Kotlin 的 75 个测试
```

### 1.1 进 `HomePodCast.Core`（**必须**跨平台、可单测、不 `#if WINDOWS`）

`Tlv8` `Hkdf` `Srp6a` `HapCrypto` `HapSession` `Bplist` `TransientPairing` `Rtsp` `EventChannel`
`RaopSession` `Timing` `TimingServer` `SyncSender` `AudioSender` `PacketFramer` `Resampler`
`TxtParser` `VolumeMap` `IPcmSource` `SilenceSource` `AirplayDevice`

Core 只需要两个包引用：

```xml
<PackageReference Include="plist-cil" Version="2.3.1" />   <!-- Bplist；dd-plist 的 C# 移植，作者同源 -->
```

ChaCha20-Poly1305 / HKDF-SHA512 / SHA-512 / BigInteger 全部走 BCL，**不需要 BouncyCastle**
（Kotlin 版引 BC 是因为 Android 各厂 JCA provider 的 ChaCha 实现不一致，.NET 没这问题）。
我已实测 `ChaCha20Poly1305.IsSupported == True`，且 RFC 7539 §2.8.2 向量逐字节命中。

### 1.2 进 `HomePodCast.Audio`（Windows 专属）

- **WASAPI loopback 采集**（对应 Android `SystemPcmSource`）：拿系统混音。注意 loopback 默认给
  **float32 @ 设备混音率（多为 48000）**，要先转 s16 再喂 Core 的 `Resampler`。
- **本地文件解码**（对应 `FilePcmSource`）：Media Foundation（NAudio 的 `MediaFoundationReader`）
  或 `AudioFileReader`。
- 这两个类只需实现 Core 定义的 `IPcmSource`，别把 Windows 类型泄进 Core 的签名。

### 1.3 mDNS 发现放哪儿 —— 有决策要做

Kotlin 版用 Android `NsdManager`，.NET 没有对应 BCL API。三个选项：

| 方案 | 放哪 | 代价 |
|---|---|---|
| `Makaretu.Dns.Multicast.New` 2.x / 0.38.0（托管实现） | Core | 跨平台、可单测；需自己绑定网卡 |
| Win32 `dnsapi.dll` `DnsServiceBrowse` | Audio 或新建 `.Platform` | Windows 10+ 原生 DNS-SD，P/Invoke 手写 |
| 手写原始 UDP 多播查询 `_raop._tcp.local` | Core | 全可控，工作量最大 |

**推荐**：Core 里只定义 `IAirplayDiscovery` + `AirplayDevice` + `TxtParser`（TXT 解析本来就是纯逻辑，
已有 9 个单测），发现实现放平台层。**本机必踩的坑**：这台机器有 WSL 虚拟网卡 `172.19.64.1`，
多播 socket 必须显式绑到 `192.168.1.110`（`socket.SetSocketOption(IPv4, MulticastInterface, ...)`），
否则查询发到 WSL 网段，一台设备都扫不到。

### 1.4 Windows 专属的运行期坑（Core 之外但必须处理）

- `TimingServer` 与 `AudioSender` 的 control socket 是**入站 UDP**，Windows Defender 防火墙首次
  会弹窗。要么 App 首次启动申请规则，要么在 README 写清楚。
- `new UdpClient(0)` 绑 `IPAddress.Any`；发出去的源 IP 由路由决定。SETUP #1 里的 `timingPort` /
  SETUP #2 里的 `controlPort` 是我们告诉 HomePod 的**本机端口**，必须取实际 bind 到的端口
  （`((IPEndPoint)socket.LocalEndPoint).Port`），不能写 0。
- RTSP 那条 TCP 的本机 IP（`rtsp://<本机IP>/<sessionId>` 里的）要取
  `((IPEndPoint)tcpSocket.LocalEndPoint).Address`，同样别取到 WSL 网卡。

---

## 2. 跨类通用的 Kotlin → C# 翻译规则

这一节是全篇最省事的部分，先读完再看具体类。

### 2.1 字节数组语义

| Kotlin | C# | 备注 |
|---|---|---|
| `ByteArray(n)` | `new byte[n]` | 都零初始化 |
| `b.copyOfRange(from, to)` | `b[from..to]` 或 `b.AsSpan(from, to-from).ToArray()` | 上界都是**排他** |
| `b.copyOf()` | `(byte[])b.Clone()` | |
| `b + c`（数组拼接） | 自己写 `Concat(params byte[][])` | C# 的 `+` 不重载 |
| `data[i].toInt() and 0xFF` | `data[i]`（C# `byte` 本来无符号） | **Kotlin 的 Byte 有符号，C# 的 byte 无符号 → 所有 `and 0xFF` 都可以直接删掉** |
| `0x80.toByte()` | `0x80`（直接赋 byte 即可） | Kotlin 需要 `.toByte()` 是因为字面量是 Int |
| `ByteArrayOutputStream` | `MemoryStream` / `ArrayBufferWriter<byte>` | |

写一个静态工具类放 Core：

```csharp
internal static class Bytes
{
    public static byte[] Concat(params byte[][] parts)
    {
        var total = 0; foreach (var p in parts) total += p.Length;
        var o = new byte[total]; var i = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, o, i, p.Length); i += p.Length; }
        return o;
    }
    public static void WriteU32Be(Span<byte> dst, int off, long v)
    { for (var i = 0; i < 4; i++) dst[off + i] = (byte)(v >>> (24 - 8 * i)); }
    public static void WriteU64Be(Span<byte> dst, int off, long v)
    { for (var i = 0; i < 8; i++) dst[off + i] = (byte)(v >>> (56 - 8 * i)); }
    public static void WriteU64Le(Span<byte> dst, int off, long v)
    { for (var i = 0; i < 8; i++) dst[off + i] = (byte)(v >>> (8 * i)); }
}
```

C# 11 起有 `>>>`（无符号右移），语义等于 Kotlin 的 `ushr`。**别用 `>>`**：`long` 是有符号的，
`>>` 对负数会补 1，NTP 时间戳（`sec << 32` 后经常是负 long）会立刻算错。

### 2.2 `BigInteger`（最容易出错的一处）

.NET 的 `System.Numerics.BigInteger` 与 Java 的语义差异：

| 差异 | Java/Kotlin | .NET | 移植做法 |
|---|---|---|---|
| 字节序 | `toByteArray()` = **大端**，带符号位 | `ToByteArray()` = **小端**，带符号位 | **一律用** `ToByteArray(isUnsigned: true, isBigEndian: true)` |
| 从字节构造 | `BigInteger(1, bytes)` = 无符号大端 | `new BigInteger(bytes, isUnsigned: true, isBigEndian: true)` | 两个具名参数一个都不能漏 |
| 取模 | `.mod(n)` 结果**非负** | `%` 结果**取被除数符号** | 自己写 `Mod()`，见下 |
| 十六进制字符串 | `BigInteger("FFFF...", 16)` | `BigInteger.Parse(s, NumberStyles.HexNumber)` **首位 ≥8 会被当成负数** | 字符串前面补一个 `"00"` |

```csharp
internal static BigInteger Mod(BigInteger a, BigInteger n)
{ var r = a % n; return r.Sign < 0 ? r + n : r; }

// Kotlin Srp6a.toBytes()：最小长度大端（无前导零）
internal static byte[] ToBytes(BigInteger v) => v.ToByteArray(isUnsigned: true, isBigEndian: true);

// Kotlin Srp6a.pad()：左补零到 length
internal static byte[] Pad(byte[] b, int length)
{ if (b.Length > length) throw new ArgumentException(...); var o = new byte[length];
  Buffer.BlockCopy(b, 0, o, length - b.Length, b.Length); return o; }
```

我实测确认：`ToByteArray(isUnsigned:true, isBigEndian:true)` 对 `0xFF0001` 返回 3 字节 `FF 00 01`
（不加前导零），与 Kotlin 的 `toBytes()` 语义完全一致；`BigInteger.ModPow(v, e, m)` 与 Java 的
`modPow` 结果一致。

### 2.3 无符号类型

`TxtParser` 用了 Kotlin 的 `ULong`。C# 直接用 `ulong`，`1uL shl bit` → `1UL << bit`。
`java.lang.Long.parseUnsignedLong(s, 16)` → `ulong.Parse(s, NumberStyles.HexNumber)`
或 `Convert.ToUInt64(s, 16)`。

### 2.4 线程 / 协程

**好消息：`airplay/` 包里除了 `RaopSession` 的两行 `StateFlow`，一个 kotlinx 协程都没用。**
全部是裸 `Thread(...).apply { isDaemon = true; start() }` + `@Volatile` 布尔 + `Thread.sleep`。

| Kotlin | C# |
|---|---|
| `Thread({...}, "name").apply { isDaemon = true; start() }` | `new Thread(Run) { IsBackground = true, Name = "name" }.Start()`，或 `Task.Factory.StartNew(..., TaskCreationOptions.LongRunning)` |
| `@Volatile var running` | `private volatile bool _running`（bool 可以 volatile） |
| `thread?.join(2000)` | `thread.Join(2000)` |
| `thread?.interrupt()` | **C# 没有安全的 interrupt** → 用 `CancellationTokenSource` + `token.WaitHandle.WaitOne(ms)` 代替 `Thread.sleep` |
| `@Synchronized fun` | `lock (_gate) { ... }`（别用 `[MethodImpl(Synchronized)]`，锁的是 `this`） |
| `MutableStateFlow<T>` / `StateFlow<T>` | `event EventHandler<State>` + `State CurrentState { get; }`，UI 层再包 `INotifyPropertyChanged` |
| `Socket.soTimeout = 4000` | `socket.ReceiveTimeout = 4000`（`Socket`/`TcpClient`），超时抛 `SocketException(TimedOut)` 而不是 `SocketTimeoutException` |

**关键**：所有 sleep 换成 `CancellationToken` 等待，`close()` 里 cancel + join，否则 WPF 退出时
`SyncSender` / `feedbackLoop` 会挂住 2 秒。

### 2.5 异常映射

| Kotlin | C# |
|---|---|
| `require(cond) { msg }` | `if (!cond) throw new ArgumentException(msg)` |
| `check(cond) { msg }` / `error(msg)` | `throw new InvalidOperationException(msg)` |
| `IllegalArgumentException` | `ArgumentException` |
| `IOException` / `EOFException` | `IOException` / `EndOfStreamException` |
| `InvalidCipherTextException`（BC） | `CryptographicException`（.NET AEAD 认证失败抛这个） |

### 2.6 舍入（隐蔽但会破测试）

Kotlin 的 `roundToInt()` = `floor(x + 0.5)`（**half-up**）。
C# 的 `Math.Round(x)` 默认 = **banker's rounding（half-to-even）**。

`VolumeMap` 和 `Resampler.lerp` 两处都用了 `roundToInt`，必须写成：

```csharp
static int RoundHalfUp(double x) => (int)Math.Floor(x + 0.5);
static int RoundHalfUp(float x)  => (int)MathF.Floor(x + 0.5f);
// 或 (int)Math.Round(x, MidpointRounding.AwayFromZero) —— 但对负数语义不同，本项目输入非负，两者等价
```

### 2.7 字符串

`"abc".toByteArray(Charsets.US_ASCII)` → `Encoding.ASCII.GetBytes("abc")`
`"abc".toByteArray(Charsets.UTF_8)` → `Encoding.UTF8.GetBytes("abc")`
（SRP 的 `"Pair-Setup:3939"` 用的是 UTF-8，纯 ASCII 内容所以两者等价，照抄 UTF-8 即可。）

`Float` 插值 `"volume: $db"`：Kotlin 对 `-15.0f` 输出 `"volume: -15.0"`（测试断言了这个字面串）。
C# 的 `$"volume: {db}"` 对 `-15.0f` 输出 `"volume: -15"`（少了 `.0`）。**必须写成
`db.ToString("0.0##########", CultureInfo.InvariantCulture)` 之类**，见 §3.9。项目已开
`InvariantGlobalization`，但格式串还得自己给。

---

## 3. 逐类规格

### 3.1 `Tlv8`

**文件**：`airplay/Tlv8.kt`（74 行）
**职责**：HAP TLV8 编解码。`type(1B) ‖ len(1B) ‖ value`，value >255B 拆成多条同类型连续条目，
解码时相邻同类型条目拼回。

**常量（全部照抄，一个都不能改）**：

```
METHOD=0x00  IDENTIFIER=0x01  SALT=0x02  PUBLIC_KEY=0x03  PROOF=0x04
ENCRYPTED_DATA=0x05  SEQ_NO=0x06  ERROR=0x07  BACK_OFF=0x08  CERTIFICATE=0x09
SIGNATURE=0x0A  PERMISSIONS=0x0B  FRAGMENT_DATA=0x0C  FRAGMENT_LAST=0x0D
NAME=0x11  FLAGS=0x13
MAX_ENTRY_LENGTH = 255
```

**API**：

```kotlin
fun encode(entries: List<Pair<Int, ByteArray>>): ByteArray
fun encode(map: Map<Int, ByteArray>): ByteArray
fun decode(data: ByteArray): Map<Int, ByteArray>   // LinkedHashMap，保插入序
```

```csharp
public static class Tlv8
{
    public const byte Method = 0x00, Identifier = 0x01, Salt = 0x02, PublicKey = 0x03,
                      Proof = 0x04, EncryptedData = 0x05, SeqNo = 0x06, Error = 0x07,
                      BackOff = 0x08, Certificate = 0x09, Signature = 0x0A, Permissions = 0x0B,
                      FragmentData = 0x0C, FragmentLast = 0x0D, Name = 0x11, Flags = 0x13;

    public static byte[] Encode(IReadOnlyList<(byte Type, byte[] Value)> entries);
    public static Dictionary<byte, byte[]> Decode(ReadOnlySpan<byte> data);  // 用有序字典或保持插入序
}
```

**编码规则细节**（易漏）：
- `value` 为**空数组**时写出 `type, 0x00`（长度 0 的条目），**不是**跳过。
- 300B 值 → `type,255,<255B>` + `type,45,<45B>`；256B 值 → `type,255,<255B>` + `type,1,<1B>`。
- 解码时只有**相邻**同类型才拼接：`1:"aa", 1:"bb", 2:"cc"` → `{1:"aabb", 2:"cc"}`；
  `1:"aa", 2:"cc", 1:"bb"` 则 `1` 被**覆盖**成 `"bb"`（Kotlin 逻辑：`type == lastType` 才拼，否则 `result[type] = value`）。照抄这个行为。

**单测断言**（`Tlv8Test.kt`，5 个）：
1. `round trip`：`{0x00:[0x00], 0x06:[0x01], 0x13:[0x10], 0x02:[0..15]}` 编解码后 key 集合与每个 value 相同。
2. `300-byte value`：`encode.size == 2+255+2+45 == 304`；`encoded[0]==0x03`、`encoded[1]==255`、`encoded[257]==0x03`、`encoded[258]==45`；解码还原 300B。
3. `255/256 边界`：255B → `2+255`；256B → `(2+255)+(2+1)`；都能还原。
4. `相邻同类型才拼接`：上面那个 `aabb`/`c` 例子。
5. `空 value` → `encode == byteArrayOf(0,0)`，解码得长度 0。

---

### 3.2 `Hkdf`

**文件**：`airplay/Hkdf.kt`（44 行）
**职责**：RFC 5869 HKDF-SHA512。

**常量**：`ALGORITHM = "HmacSHA512"`，`HASH_LENGTH = 64`。
salt 为空时用 **64 个零字节**（RFC 5869 §2.2）。

**API → C#**：

```kotlin
fun extract(salt: ByteArray, ikm: ByteArray): ByteArray            // 64B PRK
fun expand(prk: ByteArray, info: ByteArray, length: Int): ByteArray
fun derive(ikm, salt, info, length: Int = 32): ByteArray
```

```csharp
public static class Hkdf
{
    public static byte[] Extract(byte[] salt, byte[] ikm)
        => HKDF.Extract(HashAlgorithmName.SHA512, ikm, salt);           // salt 传空数组即可
    public static byte[] Expand(byte[] prk, byte[] info, int length)
        => HKDF.Expand(HashAlgorithmName.SHA512, prk, length, info);
    public static byte[] Derive(byte[] ikm, byte[] salt, byte[] info, int length = 32)
        => HKDF.DeriveKey(HashAlgorithmName.SHA512, ikm, length, salt, info);
}
```

> **注意参数顺序全变了**：Kotlin 是 `extract(salt, ikm)`，.NET 是 `HKDF.Extract(hash, ikm, salt)`；
> Kotlin 是 `expand(prk, info, length)`，.NET 是 `HKDF.Expand(hash, prk, outputLength, info)`。
> 我实测过 `HKDF.Extract` 的 `salt` 形参类型是 `byte[]?`（不是 `ReadOnlySpan<byte>`，
> 传 `ReadOnlySpan<byte>.Empty` 编译不过），传 `Array.Empty<byte>()` 时结果与 64 零字节 salt 一致。

**单测断言**（`HkdfTest.kt`，4 个；RFC 5869 只有 SHA-256 向量，这里的是 SHA-512 版，
由 `gen_vectors.py` 用 Python hashlib 生成）。**我已在 .NET 上跑通 case 1 和 case 3，逐字节命中**：

Case 1：`IKM = 0x0b × 22`，`salt = 000102030405060708090a0b0c`，`info = f0f1f2f3f4f5f6f7f8f9`，`L=42`
```
PRK = 665799823737ded04a88e47e54a5890bb2c3d247c7a4254a8e61350723590a26
      c36238127d8661b88cf80ef802d57e2f7cebcf1e00e083848be19929c61b4237
OKM = 832390086cda71fb47625bb5ceb168e4c8e26a1a16ed34d9fc7fe92c148157
      9338da362cb8d9f925d7cb
```

Case 2：`IKM = 00..4f`（80B），`salt = 60..af`（80B），`info = b0..ff`（80B），`L=82`
```
PRK = 35672542907d4e142c00e84499e74e1de08be86535f924e022804ad775dde2
      7ec86cd1e5b7d178c74489bdbeb30712beb82d4f97416c5a94ea81ebdf3e629e4a
OKM = ce6c97192805b346e6161e821ed165673b84f400a2b514b2fe23d84cd189dd
      f1b695b48cbd1c8388441137b3ce28f16aa64ba33ba466b24df6cfcb021ecff2
      35f6a2056ce3af1de44d572097a8505d9e7a93
```

Case 3：`IKM = 0x0b × 22`，salt/info 均空，`L=42`
```
PRK = fd200c4987ac491313bd4a2a13287121247239e11c9ef82802044b66ef357e
      5b194498d0682611382348572a7b1611de54764094286320578a863f36562b0df6
OKM = f5fa02b18298a72a8c23898a8703472c6eb179dc204c03425c970e3b164bf9
      0fff22d04836d0e2343bac
```

> 上面的换行是 Kotlin 源码里的字符串拼接位置，实际是连续 hex，抄的时候拼掉换行。

第 4 个测试：`derive(ikm, "Control-Salt", "Control-Write-Encryption-Key")`
`== expand(extract(salt, ikm), info, 32)`，其中
`ikm = 11780629c579eec6f56d67e7595740db32770d54fe9fb225186b6c9829ff2e30`。

---

### 3.3 `Srp6a`

**文件**：`airplay/Srp6a.kt`（167 行）—— **全篇最难移植的一个类**，但我已经用 C# 完整复现并对上了所有向量。

**职责**：HAP 瞬态配对的客户端 SRP-6a。RFC 5054 3072-bit 群，g=5，SHA-512，`I="Pair-Setup"`，`P="3939"`。

**常量**：

```
USERNAME = "Pair-Setup"
HEX_ENCODE_SESSION_KEY_FOR_HKDF = false    ← 见 §6 偏差清单第 1 条
N = RFC 5054 3072-bit 素数（下面给全）
G = 5
A_BYTES = 32                                ← 客户端临时私钥 a 长度（256 bit）
N_BYTES = toBytes(N).size = 384
K_MULTIPLIER = SHA512(toBytes(N) ‖ pad(toBytes(G), 384))
```

N 的十六进制（照抄 Kotlin 源码里的拼接，C# 里注意**前面补 "00"** 再 `Parse(..., NumberStyles.HexNumber)`）：

```
FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD
EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED
EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F
83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B
E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510
15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7
ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C
BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF
```

（Kotlin 源码里这串是分 12 段拼的，段边界与上面 8 行不同，但连起来是同一个数。我已验证
`ToBytes(N).Length == 384`。）

**算法逐步（拼接顺序是命门，pad 与不 pad 混用）**：

| 量 | 公式 | pad 到 384？ |
|---|---|---|
| `a` | 随机 32 字节（测试注入固定值） | — |
| `A` | `G^a mod N` | **发送/`clientPublic()` 时 pad**；进 M1 哈希时**不 pad** |
| `k` | `SHA512(toBytes(N) ‖ pad(toBytes(G)))` | g **pad** |
| `u` | `SHA512(pad(A) ‖ pad(B))` | **两个都 pad** |
| `x` | `SHA512(salt ‖ SHA512("Pair-Setup:3939"))` | — |
| `v` | `G^x mod N` | — |
| `S` | `((B − k·v) mod N)^(a + u·x) mod N` | **`mod N` 必须是非负模** |
| `K` | `SHA512(toBytes(S))` | S **不 pad**（最小长度） |
| `M1` | `SHA512( toBytes(H(N) XOR H(g)) ‖ SHA512("Pair-Setup") ‖ salt ‖ toBytes(A) ‖ toBytes(B) ‖ K )` | A/B **都不 pad** |
| `HAMK` | `SHA512(toBytes(A) ‖ M1 ‖ K)` | A **不 pad** |

`H(N) XOR H(g)`：分别对 `toBytes(N)`、`toBytes(G)`（G=5 → 单字节 `05`）做 SHA-512，
把两个 64B 摘要当作**无符号大整数**异或，再取 `toBytes()`。实测结果是 64 字节（最高位非零，
不会被截短），但代码不能假设 —— 照抄 BigInteger 路径。

**安全检查**：`B mod N == 0` 抛 `Srp6aException("SRP-6a safety check failed: B % N == 0")`
（测试断言 message 含 `"B % N"`）。

**API → C#**：

```kotlin
class Srp6a(password: String, random: SecureRandom = SecureRandom())
internal constructor(password: String, aBytes: ByteArray)   // 测试注入固定 a
fun clientPublic(): ByteArray            // 384B，大端左补零
fun processChallenge(salt: ByteArray, serverPublicB: ByteArray): ByteArray  // → M1 (64B)
fun expectedServerProof(): ByteArray     // HAMK
fun sessionKey(): ByteArray              // K，64B
fun sessionKeyForHkdf(): ByteArray       // K 或 K 的 128B ASCII hex，取决于开关
companion object { N, G, N_BYTES, K_MULTIPLIER, USERNAME, HEX_ENCODE_SESSION_KEY_FOR_HKDF,
                   sha512(), toBytes(), pad(), toHex() }
```

```csharp
public sealed class Srp6aException(string message) : Exception(message);

public sealed class Srp6a
{
    public const string Username = "Pair-Setup";
    public const bool HexEncodeSessionKeyForHkdf = false;    // ← 联调开关
    public static readonly BigInteger N;
    public static readonly BigInteger G = 5;
    public static readonly int NBytes = 384;

    public Srp6a(string password);
    internal Srp6a(string password, byte[] fixedA);          // 测试用
    public byte[] ClientPublic();
    public byte[] ProcessChallenge(byte[] salt, byte[] serverPublicB);
    public byte[] ExpectedServerProof();
    public byte[] SessionKey();
    public byte[] SessionKeyForHkdf();
}
```

`clientPublic()` 在 Kotlin 里是 `by lazy` 的 `publicA`，C# 用 `Lazy<BigInteger>` 或者构造时算完。
随机源：`RandomNumberGenerator.Fill(span)`（别用 `Random`）。

**⚠️ `toHex()` 必须小写**（Kotlin 手写的 `"0123456789abcdef"` 表）。C# 的
`Convert.ToHexString()` 是**大写**，如果 `HexEncodeSessionKeyForHkdf` 翻成 true，
必须 `.ToLowerInvariant()`，否则派生出的密钥完全不同。

**单测断言**（`Srp6aTest.kt`，3 个）。固定输入：

```
salt = 000102030405060708090a0b0c0d0e0f                              (16B, 即 00..0f)
a    = 000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f   (32B, 即 00..1f)
b    = 20..3f（服务端私钥，只用于生成下面的 B）
```

期望输出（由 `gen_vectors.py` 用 srptools = pyatv 的参考实现生成，并与 pysrp rfc5054 模式交叉验证）：

`A`（384B，`clientPublic()` 的返回值，注意是 pad 后的）：
```
203e5bc55133e8d2917aac4b7d78b82c725d9085efc46dd33c449ebfb09816bee2ae6e218c9873a99a1e01bd0e7ca47e
dca05889319bfebb30bdea7701cba20c6419a59b7c6ee0f80c59fcb9ec9e43da57885775e6d343288c7bdca766361e51
1c8d7f1ac4c521c2fbdd22e145fb83fcf0722949ab5520de4963661c5d27658a010cb50514a6d8ff10a8448117545c4a
9cd12002b1bf0f81775f0426ad609d2eaaee21736fc6d766a9e8977a4b467c1a67a4de79e6c185b555028633cd028b39
17fc6f0d8e07871b2d531ea6e4f9f5bbed5cf6aaee6f1f429126c6bac9644df264bf61fcf5a8c5a42c99d42f1bf87c89
488649991be2bcdce6c1d87a6a463a7998150a20b33e7fbbcaa366e8a77c5529421dadf8132ef97e09d30eadae3149b8
f15025354b7c6148fbd754c9ca6caead032f4e322fc93049805f5ea415bf535deab62f603340cc2d9bd99874c9bdf2c6
a07d1963bfb79ee527fc252db63696b00ec434bdc69e9158ba02ac9dbe0ff85e5263c57f178dd4d529eaa23940ed2e47
```

`B`（384B，测试输入的服务端公钥）：
```
1fbc468c1ed5ec3350a0677ab00fe9dac2746d0a60d3a4118ec0fc53d8dc1c058963d1ddf396e3f3848d3e91410e1fb2
06dddb717c0046b1d17c2601d8a114d0eb0c71ad25f7fee047113c90cbf711671e9a9bd98c2898797f8099a768b404fa
92b0c510f6d3b2a375739cf7d61c339b9082de7f047047b17049c5c9411cbbb83b7293597055270270db10a239c01a36
69d71bc684ce2cab4559a47f31b3596a8932339969cef8e8edfdc65b2a6bf388949ab3d8d0ff9f2a205b2ab6ae085481
e3befe6d7e7ea20ed395681a3df6fbaea78cf95e13aaf27eadaba3b60a577fea36d110a9c893b62823f41778aa46a3bb
7f0c3d421aaaa4d7535ca14d75115f2076f3a27bf90ba035aac7012f5aa5735c28fd46caaa6097f93756ff7ae6c43da3
ef0a9d29ddc5a5482aed0ff1df800a29af8fbc95706c89595eddf3a3b8214c85c2f7eb953d90b4d489af68ad5cb2aa15
6c751a6f85d75d475f6cd05abc4886f48c9e7a321fe2b050f49cb1be18ed38ad1c769d450281fbcecf6b6d0f8f45e0dc
```

`M1`（64B）：
```
a24c4388a0541c4008b9ec4e66d1cdf6e590ff109bad3e58bf6b58f378337acc
e4958a13782bcef3cd8e11af327cf15c579123bf8665a66e0f4bf9e99fddc836
```

`HAMK`（64B）：
```
78cdff82b135259b0c42b07ccd12d31a78e802252a152adb194ddae2877c0b4f
6c5db1f0ee22a50dd5d92a5162030b15e39c910d85642a818939e6f7bbb094f3
```

`K`（64B）：
```
11780629c579eec6f56d67e7595740db32770d54fe9fb225186b6c9829ff2e30
fee57f7ed9247c01377fa56e307da32b25f24bdc809d1254752298d563b87a11
```

三个测试：
1. `matches srptools reference vectors`：`clientPublic().size == 384`；A/M1/HAMK/K 四项逐字节。
2. `rejects B congruent to zero mod N`：传 `pad(toBytes(N))` 作为 B → 抛 `Srp6aException`，message 含 `"B % N"`。
3. `session key for HKDF defaults to raw 64-byte K`：断言 `HEX_ENCODE_SESSION_KEY_FOR_HKDF == false`
   且 `sessionKeyForHkdf() == K`。

> **我已在 .NET 10 上用上述翻译规则完整复现过这个类的数学部分，A / K / M1 / HAMK 四项全部逐字节命中。**
> 移植风险点只剩：`Mod()` 忘了写非负版本、`BigInteger.Parse` 忘了补 `"00"`、pad/不pad 抄错。

---

### 3.4 `HapCrypto`

**文件**：`airplay/HapCrypto.kt`（57 行）
**职责**：ChaCha20-Poly1305 封装 + HAP nonce 布局。

**常量**：`TAG_BITS = 128`（16 字节 tag）。
**nonce 布局（12B）**：`00 00 00 00 ‖ counter u64 小端`。

```
偏移  0 1 2 3 | 4 5 6 7 8 9 10 11
内容  00      | counter 的 8 字节，低位在前
```

**API → C#**：

```kotlin
class HapCrypto(key: ByteArray)
fun encrypt(plaintext, counter: Long, aad): ByteArray   // 返回 ciphertext ‖ 16B tag
fun decrypt(ciphertextAndTag, counter: Long, aad): ByteArray
internal fun encrypt(plaintext, nonce: ByteArray, aad)  // 裸 nonce，供 RFC7539 向量测试
internal fun decrypt(ciphertextAndTag, nonce: ByteArray, aad)
companion object { fun nonce(counter: Long): ByteArray }
```

```csharp
public sealed class HapCrypto : IDisposable
{
    private readonly ChaCha20Poly1305 _aead;
    public HapCrypto(ReadOnlySpan<byte> key) { _aead = new ChaCha20Poly1305(key); }

    public byte[] Encrypt(byte[] plaintext, long counter, byte[] aad)
        => Encrypt(plaintext, Nonce(counter), aad);
    public byte[] Decrypt(byte[] ciphertextAndTag, long counter, byte[] aad)
        => Decrypt(ciphertextAndTag, Nonce(counter), aad);

    internal byte[] Encrypt(byte[] plaintext, byte[] nonce, byte[] aad)
    {
        var outBuf = new byte[plaintext.Length + 16];                 // ct ‖ tag 连着放
        _aead.Encrypt(nonce, plaintext,
                      outBuf.AsSpan(0, plaintext.Length),
                      outBuf.AsSpan(plaintext.Length, 16), aad);
        return outBuf;
    }
    internal byte[] Decrypt(byte[] ctAndTag, byte[] nonce, byte[] aad)
    {
        var ctLen = ctAndTag.Length - 16;
        var plain = new byte[ctLen];
        _aead.Decrypt(nonce, ctAndTag.AsSpan(0, ctLen),
                      ctAndTag.AsSpan(ctLen, 16), plain, aad);        // 失败抛 CryptographicException
        return plain;
    }

    public static byte[] Nonce(long counter)
    { var n = new byte[12]; for (var i = 0; i < 8; i++) n[4 + i] = (byte)(counter >>> (8 * i)); return n; }
    public void Dispose() => _aead.Dispose();
}
```

**移植注意**：
- **BC 返回 `ct||tag` 拼一起，.NET 要分开传**。上面的写法保持了「拼一起」的外部契约，
  所有下游（`HapSession`、`AudioSender`）的字节布局就不用改。
- `.NET ChaCha20Poly1305` 是 `IDisposable`，包着一个 BCrypt key handle。**没有文档保证线程安全**
  → 一个 key 一个实例 + `lock`，或每次调用新建（125 包/秒，新建开销可接受但有 GC 压力；建议缓存 + 锁）。
- Kotlin 版每次调用都 `new ChaCha20Poly1305()`（BC 的轻量对象），所以原代码天然线程安全；C# 缓存实例后要自己加锁。
- 认证失败：BC 抛 `InvalidCipherTextException` → .NET 抛 `CryptographicException`。`HapSession` 里的 catch 要改。

**单测断言**（`HapCryptoTest.kt`，3 个）：

1. **RFC 7539 §2.8.2 向量**（我已在 .NET 上跑通，逐字节命中）：
```
key   = 808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f
aad   = 50515253c0c1c2c3c4c5c6c7
nonce = 070000004041424344454647          ← 首字节 07，HAP 布局表达不了，所以要有裸 nonce 重载
plain = "Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it."  (ASCII)
期望 ct‖tag =
d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d6
3dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b3692
ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc3ff4
def08e4b7a9de576d26586cec64b6116
1ae10b594f09e26a7e902ecbd0600691          ← 最后 16B 是 tag
```
（这里的换行同样是源码拼接位置，实际连续。）

2. **nonce 布局**：
```
nonce(1)                  == 000000000100000000000000
nonce(0x1122334455667788) == 000000008877665544332211
```

3. **往返 + 篡改检测**：key = `00..1f`，aad = `[0x55, 0x02]`，明文 `"hello hap"`；
   `encrypted.size == 9 + 16`；翻转最后一个字节 → 解密抛异常。

---

### 3.5 `HapSession`

**文件**：`airplay/HapSession.kt`（121 行）
**职责**：HAP 加密封帧层，跑在裸 `InputStream`/`OutputStream` 上（所以可以脱离 socket 单测）。

**帧格式**：

```
偏移  0..1        2 .. 2+len-1      2+len .. 2+len+15
内容  明文长度     密文              Poly1305 tag (16B)
      u16 小端
AAD = 上面那 2 个长度字节本身
```

- 收发**各一把密钥、各一个 u64 帧计数器**，都从 0 起，每帧 +1。
- 单帧明文上限 `MAX_FRAME_PLAINTEXT = 1024`，超了分帧。
- **空消息也要写一个长度为 0 的帧**（`write(ByteArray(0))` → `writeFrame(empty)`）。
- 读端累积字节直到凑够 `2 + len + 16`。

**API → C#**：

```kotlin
class HapSession(input: InputStream, output: OutputStream, writeKey: ByteArray, readKey: ByteArray)
@Synchronized fun write(message: ByteArray)
@Synchronized fun readFully(n: Int): ByteArray      // 跨帧重组，返回恰好 n 字节
fun readMessage(maxLen: Int = 1024): ByteArray      // 只读一帧
companion object { MAX_FRAME_PLAINTEXT = 1024; TAG_BYTES = 16 }
```

```csharp
public sealed class HapSession : IDisposable
{
    public const int MaxFramePlaintext = 1024;
    private const int TagBytes = 16;
    public HapSession(Stream input, Stream output, byte[] writeKey, byte[] readKey);
    public void Write(ReadOnlySpan<byte> message);   // lock
    public byte[] ReadFully(int n);                  // lock
    public byte[] ReadMessage(int maxLen = MaxFramePlaintext);
}
```

C# 用 `NetworkStream`（`new NetworkStream(socket, ownsSocket: false)`）替代 Java 的
`socket.getInputStream()/getOutputStream()`，测试里用 `MemoryStream`。

**⚠️ 一个必须修的性能坑**：Kotlin 的 `readFully` 每次都 `plaintextBuffer.toByteArray()`（整份拷贝），
再 `copyOfRange`，是 O(n²)。而 `Rtsp.readAsciiLine` 会**每个字节调一次 `readFully(1)`** ——
读一个几 KB 的 SETUP 响应头就是几千次全量拷贝。C# 里换成 `Queue<byte>` 或
`System.IO.Pipelines` / 环形缓冲，行为不变但别照抄这个实现。

**状态机**：无显式状态，只有两个单调递增的计数器 `writeCounter` / `readCounter`。
**这两个计数器一旦与对端错开，之后每一帧都解不开** —— 联调时如果「配对成功但第一个 RTSP 响应解不开」，
99% 是这里（比如把 `GET /info` 的失败重发了一次）。

**单测断言**（`HapSessionTest.kt`，5 个）：
1. `multi-frame`：2500B 消息 → 线上字节数 `(2+1024+16)*2 + (2+452+16) = 2554`；对端 `readFully(2500)` 还原。
2. `readFully 任意分块`：3000B 消息，交替按 777 / 13 字节读，拼回原文。
3. `readMessage` 返回一帧（`"ping"`）。
4. 篡改最后一字节 → `readFully` 抛 `IOException`（C# 里把 `CryptographicException` 包成 `IOException`）。
5. **双向计数器独立**：A 写 `"one"`、`"two"`，B 写 `"reply"`；B 顺序读出 `one`/`two`，A 读出 `reply`。
   测试用的两把 key：`keyAtoB = 00..1f`，`keyBtoA = 20..3f`。

---

### 3.6 `Bplist`

**文件**：`airplay/Bplist.kt`（66 行）
**职责**：`Map<String, Any?>` ↔ binary plist 字节的薄封装（Kotlin 用 dd-plist）。

**类型映射**：

| Kotlin | NSObject | 反向 |
|---|---|---|
| `null` | `NSString("")` | — |
| `String` | `NSString` | `.content` |
| `Boolean` | `NSNumber(bool)` | `isBoolean` → `boolValue()` |
| `Int` / `Long` | `NSNumber` | `isInteger` → `longValue()`，落在 int 范围返回 `Int`，否则 `Long` |
| `ByteArray` | `NSData` | `.bytes()` |
| `List<*>` | `NSArray` | `.array.map{}` |
| `Map<*,*>` | `NSDictionary` | `allKeys().associateWith{}` |
| 其他 | 抛 `IllegalArgumentException` | 同 |

**C# 用 `plist-cil` 2.3.1**（`Claunia.PropertyList` 命名空间，dd-plist 的 C# 移植）。
**我已实测通过**：嵌套 dict + array + NSData(32B) + bool + long(3735928559) 的往返，
输出 185 字节、magic `bplist00`，读回全对。

**API 差异（dd-plist → plist-cil，别照抄）**：

| dd-plist (Java) | plist-cil (C#) |
|---|---|
| `NSArray(size)` + `setValue(i, v)` | **`new NSArray()` + `arr.Add(obj)`** ← `NSArray(int)` 不预分配，`SetValue(0,…)` 会抛 `ArgumentOutOfRangeException` |
| `PropertyListParser.saveAsBinary(obj, out)` | `PropertyListParser.SaveAsBinary(obj, stream)` |
| `PropertyListParser.parse(bytes)` | `PropertyListParser.Parse(bytes)` |
| `num.longValue()` | `num.ToLong()` |
| `num.isBoolean` | `num.isBoolean()`（是方法） |
| `num.boolValue()` | `num.ToBool()` |
| `data.bytes()` | `data.Bytes`（属性） |
| `dict.allKeys()` | `dict.Keys` |

```csharp
public static class Bplist
{
    public static byte[] ToBytes(IReadOnlyDictionary<string, object?> map);
    public static Dictionary<string, object?> FromBytes(byte[] bytes);
}
```

C# 侧建议直接把 `int`/`long`/`bool`/`string`/`byte[]`/`IEnumerable<object?>`/
`IReadOnlyDictionary<string,object?>` 映射过去，其余抛 `ArgumentException`。

**单测断言**（`BplistTest.kt`，2 个）：
1. 含全部支持类型的嵌套 dict 往返相等（ByteArray 按内容比，不是按引用）。
2. `5_000_000_000L` 超 int 范围，往返后仍是 `long`。

---

### 3.7 `TransientPairing`

**文件**：`airplay/TransientPairing.kt`（167 行）
**职责**：HAP 瞬态配对全流程，跑在**尚未加密**的那条 TCP 上（配对完之后同一条连接切成 HAP 封帧给 RTSP 用）。

**常量**：

```
PIN = "3939"
FLAG_TRANSIENT = 0x10
CONTROL_SALT       = "Control-Salt"                   (ASCII)
CONTROL_WRITE_INFO = "Control-Write-Encryption-Key"   (ASCII)
CONTROL_READ_INFO  = "Control-Read-Encryption-Key"    (ASCII)
```

**HTTP 请求模板（逐字节，头顺序照抄）**：

```
POST <path> HTTP/1.1\r\n
User-Agent: AirPlay/320.20\r\n
Connection: keep-alive\r\n
X-Apple-HKP: 4\r\n
Content-Type: application/octet-stream\r\n
Content-Length: <n>\r\n
\r\n
<body>
```

> 注意配对用的 UA 是 **`AirPlay/320.20`**，RTSP 用的是 **`AirPlay/550.10`**，两者不同，别统一。

**流程 / 状态机**：

```
pair()
 ├─ POST /pair-pin-start   body 空                       期望 200
 ├─ POST /pair-setup       TLV{ Method=0x00:[0x00],
 │                              SeqNo=0x06:[0x01],
 │                              Flags=0x13:[0x10] }       期望 200 → M2
 ├─ 解析 M2：必须含 Salt(0x02) 与 PublicKey(0x03)，
 │            缺任一 → PairingException(200, "M2 response missing …")
 ├─ srp.processChallenge(salt, B) → M1 proof
 ├─ POST /pair-setup       TLV{ SeqNo=0x06:[0x03],
 │                              PublicKey=0x03:A(384B),
 │                              Proof=0x04:M1(64B) }      期望 200 → M4
 │            ★ M4 里的服务端证明【不校验】（pyatv 也不校验），200 即成功
 └─ 派生：ikm = srp.sessionKeyForHkdf()
          writeKey = HKDF(ikm, "Control-Salt", "Control-Write-Encryption-Key", 32)
          readKey  = HKDF(ikm, "Control-Salt", "Control-Read-Encryption-Key",  32)
```

**没有 M5/M6，没有 pair-verify，所以完全不需要 X25519/Ed25519。**

**返回值**：

```kotlin
class Result(val writeKey: ByteArray, val readKey: ByteArray,
             val sessionKey: ByteArray /*raw K 64B*/, val hkdfIkm: ByteArray)
```

```csharp
public sealed record PairingResult(byte[] WriteKey, byte[] ReadKey, byte[] SessionKey, byte[] HkdfIkm);

public sealed class PairingException(int statusCode, string message) : IOException(message)
{ public int StatusCode { get; } = statusCode; }

public sealed class TransientPairing
{
    public const string Pin = "3939";
    public TransientPairing(Stream input, Stream output, string pin = Pin, Srp6a? srp = null);
    public PairingResult Pair();
}
```

`hkdfIkm` 要往外传，因为 `EventChannel` 还要拿它派生 Events 密钥。

**HTTP 响应解析**：状态行按空格 split 取第 2 段当状态码；逐行读头（大小写不敏感找
`Content-Length`）；读 body；**先读完 body 再判状态码**（不然连接里残留字节会毒掉后续 RTSP）。
非 200 抛 `PairingException(code, ...)`。

**单测断言**（`TransientPairingTest.kt`，2 个，用 loopback `ServerSocket` 脚本化假 HomePod）：
1. `full exchange`：
   - 假 HomePod 断言第一个请求 path 是 `/pair-pin-start`，第二个是 `/pair-setup`；
   - M1 的 TLV 必须是 `Method=[0x00]`、`SeqNo=[0x01]`、`Flags=[0x10]`；
   - M2 回 `Salt=<上面那个 16B salt>` + `PublicKey=<B>`；
   - M3 的 TLV 必须是 `SeqNo=[0x03]`、`PublicKey=<期望 A 384B>`、`Proof=<期望 M1>`；
   - M4 回 `Proof=<HAMK>`；
   - 客户端 `result.sessionKey == K`、`result.hkdfIkm == K`（默认 raw）、
     `result.writeKey == HKDF(K,"Control-Salt","Control-Write-Encryption-Key")`、readKey 同理。
   （用的是 §3.3 那套完全相同的固定向量。）
2. `/pair-pin-start` 返回 500 → 抛 `PairingException`，`statusCode == 500`。

---

### 3.8 `Rtsp`

**文件**：`airplay/Rtsp.kt`（250 行）
**职责**：RAOP 的最小 RTSP 客户端，可跑在明文流或 `HapSession` 上。

**构造参数**：

```kotlin
Rtsp(localIp: String,
     sessionId: Long = SecureRandom().nextLong() and 0xFFFFFFFF,   // u32
     dacpId: String = randomDacpId(),                              // 16 位大写 hex
     activeRemote: Long = SecureRandom().nextLong() and 0xFFFFFFFF)
```

**请求逐字节模板**：

```
<METHOD> <uri> RTSP/1.0\r\n           uri 默认 rtsp://<localIp>/<sessionId>
CSeq: <n>\r\n                          从 0 起，每次 exchange +1
DACP-ID: <dacpId>\r\n
Active-Remote: <activeRemote>\r\n      十进制
Client-Instance: <dacpId>\r\n          与 DACP-ID 相同
User-Agent: AirPlay/550.10\r\n
<调用者传入的额外头，按传入顺序>\r\n
Content-Type: <见下>\r\n               ← 仅当有 body
Content-Length: <n>\r\n                ← 仅当有 body
\r\n
<body>
```

**body 类型 → Content-Type**：

| body | Content-Type | 序列化 |
|---|---|---|
| `null` | 不发 | — |
| `Map<String,Any?>` | `application/x-apple-binary-plist` | `Bplist.toBytes` |
| `String` | `text/parameters` | UTF-8 |
| `ByteArray` | `application/octet-stream` | 原样 |

**Transport 抽象**（关键设计，保留）：

```kotlin
interface Transport { fun write(bytes: ByteArray); fun readFully(n: Int): ByteArray }
class PlainTransport(input, output) : Transport
class HapTransport(session: HapSession) : Transport
fun usePlainTransport(input, output)
fun useHapSession(session)
```

```csharp
public interface IRtspTransport { void Write(ReadOnlySpan<byte> bytes); byte[] ReadFully(int n); }
public sealed class PlainTransport(Stream input, Stream output) : IRtspTransport;
public sealed class HapTransport(HapSession session) : IRtspTransport;
```

**响应**：状态行 + 头（`TreeMap(CASE_INSENSITIVE_ORDER)` → C# 用
`new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)`）+ 按 `Content-Length` 读 body。
`bodyAsMap()` 空 body 返回空 map。
`CSeq` 不匹配抛 `IOException("RTSP CSeq mismatch: sent X, got Y")`。
状态码不在 `200..299` 抛 `RtspException(code, body, "<METHOD> failed: <code> <msg>")`。

**便捷方法（全部照抄）**：

```kotlin
fun getInfo(): Map<String, Any?>            // GET，uri = "/info"，任何异常 → 空 map（不抛）
fun setParameterVolume(db: Float)           // SET_PARAMETER，body = "volume: $db"
fun postFeedback()                          // POST，uri = "/feedback"
fun record()                                // RECORD，无头无 body
fun flush(seq: Int, rtptime: Long)          // FLUSH + Range/Session/RTP-Info
fun teardown()                              // TEARDOWN + Session: 0
```

`flush` 的三个头（顺序照抄）：
```
Range: npt=0-
Session: 0
RTP-Info: seq=<seq>;rtptime=<rtptime>
```

**⚠️ `setParameterVolume` 的格式化**：Kotlin `"volume: $db"` 对 `-15.0f` 出 `"volume: -15.0"`，
测试逐字符断言了这串。C# 必须：

```csharp
public void SetParameterVolume(float db)
    => Exchange("SET_PARAMETER", body: "volume: " + db.ToString("0.0###", CultureInfo.InvariantCulture));
```
（`-15.0f` → `"-15.0"`；`-144.0f` → `"-144.0"`；`-20.7f` → `"-20.7"`。别用 `{db}` 插值。）

**`randomDacpId()`**：`Long.toHexString(random)` 大写补齐 16 位。
C#：`RandomNumberGenerator.GetBytes(8)` → `Convert.ToHexString(bytes)`（本来就大写，正好 16 位）。

**超时**：Kotlin 靠调用方在 socket 上设 `soTimeout = 4000`。
C#：`socket.ReceiveTimeout = 4000` 或 `NetworkStream.ReadTimeout = 4000`；超时抛 `IOException`
（内含 `SocketException`），别指望 `SocketTimeoutException`。

**单测断言**（`RtspTest.kt`，6 个）：
1. `plain SETUP`：请求行必须是 `SETUP rtsp://10.0.0.5/123 RTSP/1.0`；头 `CSeq=0`、
   `DACP-ID=0123456789ABCDEF`、`Active-Remote=42`、`Client-Instance=0123456789ABCDEF`、
   `User-Agent=AirPlay/550.10`、`Content-Type=application/x-apple-binary-plist`；
   body bplist 解析等于原 map；响应 bplist 里的 `eventPort=5999` 能读出来。
2. `exchange over HapSession both ends`：请求行 `GET /info RTSP/1.0`，双向 HAP 封帧，
   响应字段读得出。
3. `cseq increments`：连发 `record()` + `teardown()`，服务端看到 CSeq 0、1。
4. `flush and volume`：`flush(0x1234, 66150)` → `Range: npt=0-`、`Session: 0`、
   `RTP-Info: seq=4660;rtptime=66150`；`setParameterVolume(-15.0f)` →
   `Content-Type: text/parameters`，body 恰好 `"volume: -15.0"`。
5. 403 → `RtspException`，`statusCode==403`，`body == "denied"`。
6. `getInfo` 遇到 500 → 返回空 map，不抛。

---

### 3.9 `EventChannel`

**文件**：`airplay/EventChannel.kt`（135 行）
**职责**：连到 receiver 的 `eventPort` 的第二条 TCP，用 Events 密钥做 HAP 封帧；
收到任何请求只回 `200 OK`，别的什么都不做。

**常量**：

```
MAX_ATTEMPTS = 5
retryDelayMs 默认 1000
EVENTS_SALT    = "Events-Salt"
EVENTS_OUT_INFO = "Events-Read-Encryption-Key"    ← 我们【发送】用
EVENTS_IN_INFO  = "Events-Write-Encryption-Key"   ← 我们【接收】用
```

**★ 方向是故意反的**（这是反直觉但正确的地方，规格 §3 明说）：事件通道是我们主动连出去的
「反向」连接，所以 read/write 互换。移植时**不要**「顺手改正」。

密钥派生：`outKey = HKDF(hkdfIkm, "Events-Salt", "Events-Read-Encryption-Key", 32)`，
`inKey = HKDF(hkdfIkm, "Events-Salt", "Events-Write-Encryption-Key", 32)`，
然后 `HapSession(in, out, writeKey = outKey, readKey = inKey)`。

**连接**：最多 5 次，间隔 1s（receiver 是懒启动的，第一次多半连不上）。5 次都失败抛
`IOException("event channel connect failed after 5 attempts", lastError)`。

**读循环（daemon 线程 "raop-events"）**：
读请求行 → 读头 → 按 `Content-Length` 读 body 并丢弃 → 回：

```
RTSP/1.0 200 OK\r\n
CSeq: <回显，仅当请求里有>\r\n
Server: <回显，仅当请求里有>\r\n
Audio-Latency: 0\r\n
Content-Length: 0\r\n
\r\n
```

任何异常（EOF / socket 关闭 / 封帧错）→ 直接 return，不重连。

> **⚠️ 这个回复内容是真机联调的高危点，见 §6 偏差清单第 2 条。**

**API → C#**：

```csharp
public sealed class EventChannel : IDisposable
{
    public EventChannel(string host, int port, byte[] hkdfIkm, int retryDelayMs = 1000);
    internal EventChannel(Func<Socket> connector, byte[] hkdfIkm, int retryDelayMs);  // 测试用
    public void Connect();
    public void Dispose();   // running=false; socket.Close(); thread.Join(2000)
}
```

C# 的 `Socket(host, port)` 对应 `new TcpClient(host, port)`。测试用的「已连接 socket」
构造器保留（`internal`，供 xunit 用 `InternalsVisibleTo`）。

**单测断言**（`EventChannelTest.kt`，3 个）：
1. 假服务端用**镜像密钥**（`HapSession(in, out, inKey, outKey)`，与客户端相反）发一个
   `POST /reverse RTSP/1.0` + `CSeq: 7` + `Server: AirTunes/366.0` + 一个无关头 + `Content-Length: 0`；
   客户端必须回 `RTSP/1.0 200 OK`，头含 `CSeq=7`、`Server=AirTunes/366.0`、
   `Audio-Latency=0`、`Content-Length=0`。测试用 `ikm = ByteArray(64){ it*3+5 }`。
2. 前两次连接抛 `ConnectException`，第三次成功 → `attempts == 3`。
3. 一直失败 → 第 5 次后抛 `IOException`，`attempts == 5`。

---

### 3.10 `Timing`

**文件**：`airplay/Timing.kt`（58 行）
**职责**：NTP 时间与 RTP 时间戳换算。

**常量**：`NTP_EPOCH_OFFSET = 0x83AA7E80L`（= 2208988800，1900→1970 的秒差）。

**公式**：

```
microsToNtp(µs) = ((floorDiv(µs,1e6) + 0x83AA7E80) << 32) | (floorMod(µs,1e6) * 2^32 / 1e6)
ntpSec(ntp)  = ntp >>> 32
ntpFrac(ntp) = ntp & 0xFFFFFFFF
ntp2ts(ntp, rate) = ((ntp >> 16) * rate) >> 16      ← ntp 当【无符号 64 位】
ts2ntp(ts,  rate) = ((ts  << 16) / rate) << 16      ← 同上
```

**⚠️ 为什么必须用 BigInteger**：`(ntp >> 16) * 44100` 会溢出 64 位。Kotlin 用
`BigInteger(1, bytes)` 把 Long 当无符号处理。C# 里可以直接用 `System.UInt128`（.NET 7+）
或 `BigInteger`：

```csharp
public static long Ntp2Ts(long ntp, long rate)
{
    if (rate <= 0) throw new ArgumentException(...);
    var u = (UInt128)(ulong)ntp;                    // 无符号重解释
    return (long)(ulong)(((u >> 16) * (ulong)rate) >> 16);
}
public static long Ts2Ntp(long ts, long rate)
{
    var u = (UInt128)(ulong)ts;
    return (long)(ulong)(((u << 16) / (ulong)rate) << 16);
}
```

`UInt128` 比 BigInteger 快得多且无分配；`(ulong)ntp` 是无损位重解释。
`ts2ntp` 的除法是**向零截断**（与 BigInteger.divide 一致）。

`Math.floorDiv/floorMod` → C# 里 `µs` 恒为正（来自 `DateTimeOffset`），
但为保险写：`var sec = (long)Math.Floor(micros / 1_000_000.0)` 不行（精度），
用 `var sec = micros >= 0 ? micros / 1_000_000 : (micros - 999_999) / 1_000_000;`
或直接 `Math.DivRem`。

`ntpNow()`：Kotlin 是 `System.currentTimeMillis() * 1000`（**只有毫秒精度**）。
C#：`DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L`。照抄毫秒精度即可，
别升级成 `Stopwatch`/`DateTime.UtcNow.Ticks`（会改变 sync 包内容，与 Kotlin 版行为不一致）。

**单测断言**（`TimingTest.kt`，5 个）：
```
ntp2ts(1<<32, 44100)                  == 44100
ntp2ts((2<<32)|(1<<31), 44100)        == 110250
ntp2ts(0, 44100)                      == 0
ts2ntp(44100, 44100)                  == 1<<32
ts2ntp(0, 44100)                      == 0
microsToNtp(500_000)   → sec == NTP_EPOCH_OFFSET,     frac == 0x80000000
microsToNtp(1_250_000) → sec == NTP_EPOCH_OFFSET + 1, frac == 0x40000000
往返 |ntp2ts(ts2ntp(ts,r),r) - ts| <= 1，对 rate ∈ {44100,48000,11025} × ts ∈ {0,1,352,66150,123456789,2^40}
ntpNow() 的秒部分与 (unixSec + OFFSET) 相差 <= 1
```

---

### 3.11 `TimingServer`

**文件**：`airplay/TimingServer.kt`（89 行）
**职责**：本机 NTP timing UDP 应答器。**只应答，从不主动发**。端口在 SETUP #1 里告诉 receiver。

**请求 32B（大端）**：

```
偏移  0     1     2..3     4..7   8..15      16..23     24..31
内容  0x80  0x52  seq u16  4B 0   reftime    recvtime   sendtime
```

**回复 32B（大端）**：

```
偏移  0     1     2..3    4..7   8..15                16..23      24..31
内容  0x80  0xD3  0x0007  4B 0   = 请求的 sendtime     ntpNow()    ntpNow()
                                   （即请求 [24..31]）
```

注意：`recvtime` 与 `sendtime` 各调一次 `now()`（Kotlin 写了两次 `now()`），
测试里注入固定 clock 所以两者相同；真机上会差几十微秒。照抄。

**API → C#**：

```csharp
public sealed class TimingServer : IDisposable
{
    public const int RequestBytes = 32, ReplyBytes = 32;
    public TimingServer(UdpClient? socket = null, Func<long>? now = null);   // 默认 new UdpClient(0)
    public int Port { get; }
    public void Start();                                     // daemon 线程 "timing-server"
    public static byte[] BuildReply(byte[] request, Func<long> now);   // 无 socket，测试用
    public void Dispose();
}
```

`socket.receive()` 阻塞 → 关 socket 解阻塞（Kotlin 就是这么停的）。
C# 里 `UdpClient.Close()` 会让阻塞中的 `Receive` 抛 `SocketException/ObjectDisposedException`，
在 `_running == false` 时吞掉即可。长度 < 32 的包直接丢。

**单测断言**（`TimingServerTest.kt`，2 个）：
1. 固定 `now = 0x0102030405060708`，请求 reftime=`0x11`×8 / recvtime=`0x22`×8 / sendtime=`0x33`×8：
   回复 32B，`[0]=0x80 [1]=0xD3 [2]=0x00 [3]=0x07`，`[4..7]` 全 0，
   `[8..15]` 全 `0x33`，`[16..23]` 与 `[24..31]` 都是 `01 02 03 04 05 06 07 08`。
2. loopback UDP：发一个 sendtime=`0x55`×8 的请求，收到 32B，`[0]=0x80 [1]=0xD3`，`[8..15]` 全 `0x55`。

---

### 3.12 `SyncSender`

**文件**：`airplay/SyncSender.kt`（88 行）
**职责**：每 1.0s 往 receiver 的 controlPort 发一个 20B 时钟同步包。

**常量**：`LATENCY = 66150L`，`PACKET_BYTES = 20`，`intervalMs = 1000`。

**包布局（20B，全大端）**：

```
偏移  0                    1     2..3    4..7               8..11      12..15      16..19
内容  首包 0x90 / 之后 0x80  0xD4  0x0007  rtptime - latency  ntp_sec    ntp_frac    rtptime
                                          (u32)              (u32)      (u32)       (u32)
```

`rtptime` 从 `rtptimeProvider()` 拿（实际是 `AudioSender.currentRtptime`），
`ntp` 从 `now()` 拿（默认 `Timing.ntpNow`）。

**API → C#**：

```csharp
public sealed class SyncSender : IDisposable
{
    public const long Latency = 66150L;
    public const int PacketBytes = 20;
    public SyncSender(UdpClient socket, IPAddress receiverAddress, int receiverControlPort,
                      Func<long> rtptimeProvider, long latency = Latency,
                      Func<long>? now = null, int intervalMs = 1000);
    public void Start();
    public static byte[] BuildSyncPacket(bool first, long rtptime, long ntp, long latency);
    public void Dispose();   // 不关 socket（socket 是 AudioSender 共用的 control socket）
}
```

**注意**：`Dispose()` **不关 socket**（Kotlin 注释明说 "does not close socket"）——
它和 `AudioSender` 的 control 监听共用同一个 `DatagramSocket`。C# 里同理，
`RaopSession` 统一负责关。

Kotlin 用 `Thread.sleep(intervalMs)` + `interrupt()` 停止；C# 换 `CancellationToken.WaitHandle.WaitOne(intervalMs)`。

**单测断言**（`SyncSenderTest.kt`，2 个）：
1. `ntp = 0x1111111122222222`，`rtptime = 70000`，`latency = 66150`，`first = true`：
```
[0]=0x90 [1]=0xD4 [2]=0x00 [3]=0x07
[4..7]   = 00 00 0F 0A        (70000-66150 = 3850)
[8..11]  = 11 11 11 11
[12..15] = 22 22 22 22
[16..19] = 00 01 11 70        (70000)
size = 20
first=false 时 [0]=0x80
```
2. loopback UDP，`intervalMs=50`：第一个包 `[0]=0x90`，第二个 `[0]=0x80`，都是 20B。

---

### 3.13 `AudioSender`

**文件**：`airplay/AudioSender.kt`（217 行）—— **字节布局最要命的一个类**。

**常量**：

```
SAMPLE_RATE       = 44100L
FRAMES_PER_PACKET = 352
PCM_BYTES         = 1408      (352 帧 × 2 声道 × 2 字节)
PACKET_BYTES      = 1444
LATENCY           = 66150L
RING_SIZE         = 1000
TYPE_FIRST        = 0xE0      (第一个包)
TYPE_AUDIO        = 0x60      (之后所有包)
```

**1444 字节包的完整偏移表**（**这是全项目最重要的一张表**）：

```
偏移        长度   内容                                      字节序
--------------------------------------------------------------------------
   0          1   0x80                                       —
   1          1   0xE0（packetsSent==0）/ 0x60（之后）        —
   2 ..    3    2   seq u16                                   大端
   4 ..    7    4   rtptime u32                               大端
   8 ..   11    4   ssrc u32 (= RTSP sessionId)               大端
  12 .. 1419 1408   ChaCha20-Poly1305 密文（明文 = 1408B 大端 PCM）
1420 .. 1435   16   Poly1305 tag
1436 .. 1443    8   包计数器 u64                              【小端】
--------------------------------------------------------------------------
                    合计 1444
```

- 加密 key = `shk`（SETUP #2 里声明的那 32 字节）
- nonce = `4×0x00 ‖ 包计数器 u64 小端`，计数器从 0 起，**每发一包 +1**
- **AAD = RTP 头的第 [4:12] 字节**（即 `rtptime ‖ ssrc`，8 字节），**不是**整个 12 字节头
- 密文+tag 在代码里是一次 `crypto.encrypt()` 拿到的 1424 字节，整块拷到偏移 12

**时间戳**：

```
currentRtptime = headTs - (startTs - LATENCY)
headTs 初值 = startTs，每包 += 352
⇒ 第 k 个包（k 从 0）的 rtptime = 66150 + 352*k    （startTs 完全抵消掉了）
firstRtptime = LATENCY = 66150（给 FLUSH 头用）
```

**seq**：初值 `initialSeq and 0xFFFF`，每包 `(seq + 1) and 0xFFFF` 回绕。

**定速 `pace()`**：

```kotlin
if (pacingStartNanos < 0) { pacingStartNanos = nanoTime(); return }   // 第一次不睡
val elapsed  = nanoTime() - pacingStartNanos
val framesSent = packetsSent * 352
val dueNanos = framesSent * 1_000_000_000L / 44100L
val ahead    = dueNanos - elapsed
if (ahead > 0) sleep(ahead / 1_000_000L, (ahead % 1_000_000L).toInt())
```
落后时**不睡也不限速补发**（规格说落后时每轮最多补 3 个包 —— 见 §6 偏差第 3 条）。

C# 没有 `Thread.Sleep(long millis, int nanos)`。移植：

```csharp
private void Pace()
{
    if (_pacingStartTicks < 0) { _pacingStartTicks = _nowTicks(); return; }
    long elapsedNanos = (_nowTicks() - _pacingStartTicks) * NanosPerTick;
    long framesSent = _packetsSent * FramesPerPacket;
    long dueNanos = framesSent * 1_000_000_000L / SampleRate;
    long ahead = dueNanos - elapsedNanos;
    if (ahead > 0) _sleep(ahead);          // 参数用【纳秒】，测试注入的假时钟直接加
}
```
`nanoTime()` → `Stopwatch.GetTimestamp()`，`NanosPerTick = 1_000_000_000.0 / Stopwatch.Frequency`
（在 Windows 上 Frequency 通常是 10_000_000，即 1 tick = 100ns）。
**真实 sleep 用 `Thread.Sleep(TimeSpan.FromTicks(ahead / 100))`；.NET 的最小睡眠粒度约 1ms，
和 Java 一样，8ms 的包间隔勉强够用，但建议做「攒够 2–3 个包再睡」的抖动吸收。**
把 `nanoTime` 和 `sleep` 做成可注入委托（Kotlin 就是这么做的），单测才能跑。

**重传（`handleRetransmitRequest`）**：

请求（receiver → 我们的 control 端口）：
```
偏移  0     1     2..3          4..5
内容  0x80  0xD5  lost_seq u16  lost_count u16    （大端）
```
回复（每个丢包一条）：
```
偏移  0     1     2..3           4 .. 4+1443
内容  0x80  0xD6  原包 seq u16   原包全部 1444 字节
总长 1448
```
校验：请求 < 6 字节、`[0]!=0x80`、`[1]!=0xD5` → 返回空列表。
从 `ring[lost % 1000]` 取包，并**再校验槽里那个包的 seq 确实等于 lost**（防止被新包挤掉后误发旧包）。

**API → C#**：

```csharp
public sealed class AudioSender : IDisposable
{
    public const long SampleRate = 44100L;
    public const int FramesPerPacket = 352, PcmBytes = 1408, PacketBytes = 1444, RingSize = 1000;
    public const long Latency = 66150L;

    public AudioSender(UdpClient dataSocket, UdpClient controlSocket, IPAddress receiverAddress,
                       int dataPort, byte[] shk, long ssrc, int initialSeq, long startTs,
                       Func<long>? nowTicks = null, Action<long>? sleepNanos = null);

    public long Ssrc { get; }
    public int InitialSeq { get; }
    public long CurrentRtptime { get; }
    public int CurrentSeq { get; }
    public long FirstRtptime => Latency;

    public void SendPcm(byte[] pcm);                       // pcm.Length 必须 == 1408
    internal byte[] NextPacket(byte[] pcm);                // 无 socket，测试用
    public IReadOnlyList<byte[]> HandleRetransmitRequest(byte[] request);
    public void StartControlListener();                    // daemon 线程 "raop-control"
    public void Drain();                                   // 188 个全零包
    public void Dispose();
}
```

`Drain()`：`packets = ceil(66150 / 352) = 188`，发 188 个 1408 字节全零 PCM 包（= 66176 帧填充）。

**单测断言**（`AudioSenderTest.kt`，6 个）。固定输入：
`shk = ByteArray(32){ it*7+1 }`，`pcm = ByteArray(1408){ it % 251 }`，`ssrc = 0x01020304`，
`initialSeq = 0x1234`，`startTs = 0`。

1. **首包逐字节**（最重要）：
```
packet.size == 1444
packet[0] == 0x80
packet[1] == 0xE0
packet[2..3]     == 12 34
packet[4..7]     == 00 01 02 66      （66150）
packet[8..11]    == 01 02 03 04
packet[1436..1443] == 00 00 00 00 00 00 00 00   （计数器 0，小端）
HapCrypto(shk).decrypt(packet[12..1436], counter=0, aad=packet[4..12]) == pcm
```
2. **第二包**：`[1]==0x60`，`[2..3]==12 35`，`[4..7]==00 01 03 C6`（66502），
   `[1436..1443]==01 00 00 00 00 00 00 00`，解密回原 pcm（counter=1）。
3. **定速**：发 10 个包后假时钟 `nanos == 9L * 352 * 1_000_000_000L / 44100L`
   （= **71836734** 纳秒 ≈ 71.8 ms；注意运算顺序，先乘后除且全程 `long`，别写成 `352/44100*1e9`）。
4. **重传回复**：请求 `80 D5 12 34 00 02` → 2 条回复，每条 `4+1444 == 1448` 字节，
   头 `80 D6 12 34` / `80 D6 12 35`，`reply[4..]` 与原包逐字节相同；
   请求 `80 D5 55 55 00 01`（未知 seq）→ 空列表。
5. **淘汰**：`initialSeq=0`，调 1001 次 `nextPacket` 后请求 seq 0 → 空；请求 seq 1 → 1 条。
6. **seq 回绕**：`initialSeq=0xFFFF`，第二个包 `[2..3] == 00 00`。

---

### 3.14 `PacketFramer`

**文件**：`audio/PacketFramer.kt`（59 行）
**职责**：把连续的 **s16 小端** PCM 字节流切成恰好 1408 字节的 **大端** 包，在拼包时顺手做字节交换。

**关键点**：AirPlay 的裸 PCM 是**大端**，而 Windows/Android 的音频管线全是小端 → 每个 16 位样本要 byteswap。

```kotlin
class PacketFramer {
    val pendingByteCount: Int
    fun feed(input: ByteArray): List<ByteArray>   // input.size 必须是偶数
    fun flush(): ByteArray?                       // 有余量则零填充成整包返回，否则 null；之后可复用
}
```

```csharp
public sealed class PacketFramer
{
    public int PendingByteCount { get; }
    public IReadOnlyList<byte[]> Feed(ReadOnlySpan<byte> input);   // 长度必须偶数，否则 ArgumentException
    public byte[]? Flush();
}
```

交换逻辑（照抄，`filled` 与 `take` 恒为偶数所以样本不会跨包裂开）：

```
packet[filled + j]     = input[i + j + 1]    // 高字节在前
packet[filled + j + 1] = input[i + j]
```

`flush()`：把内部 `packet` 拷一份，从 `filled` 起清零（后面残留的是上一包的脏数据），
`filled = 0`，返回。`filled == 0` 时返回 `null`。

**单测断言**（`PacketFramerTest.kt`，4 个）：
1. 喂 2816B（2 整包）→ 2 个包，每个 1408B，`pendingByteCount == 0`，内容 = 参考 swapPairs 结果，`flush() == null`。
2. 按 1000 字节分块喂 3000B → 2 个包，`pendingByteCount == 3000 - 2816 == 184`；
   `flush()` 返回 1408B，前 184 字节是交换后的剩余，其余为 0；再 `flush()` → null。
3. 无余量时 `flush()` 返回 null。
4. 奇数长度（3、1409）→ 抛 `IllegalArgumentException` / `ArgumentException`。

测试用的输入模式：`ByteArray(size) { ((it * 37) xor (it shr 3)).toByte() }`
（C#：`(byte)((i * 37) ^ (i >> 3))`）。

---

### 3.15 `Resampler`

**文件**：`audio/Resampler.kt`（142 行）
**职责**：线性插值重采样，任意 (采样率, 声道数) 的 s16 小端 → 44100Hz 立体声 s16 小端。
**输出仍是小端**（之后再交给 `PacketFramer` 转大端）。

**模型**：输出第 k 帧 = 源信号在位置 `k * (srcRate / 44100)` 的线性插值。
右邻居还没到的输出位置**先扣着**，`flush()` 时用最后一个源帧常数外推补齐。

**声道映射**：单声道复制到 L/R；≥2 声道只取前两个。

**状态字段**（移植时一个都不能少）：

```
ratio     = srcRate / 44100.0        (double)
frameBytes = srcChannels * 2
pending: ByteArray                    不足一个源帧的剩余字节
base:    Long                         本次 process 首个源帧的全局下标
outPos:  Long                         下一个输出帧的全局下标
prevL, prevR: Int                     上一次 process 的最后一个立体声帧
hasPrev: Boolean
flushed: Boolean
```

**核心循环**：

```kotlin
while (true) {
    val p = outPos * ratio
    val i = floor(p).toLong()
    if (i + 1 > lastGlobal) break          // 右邻居还没有
    val frac = p - i
    out += lerp(sampleAt(i, 0), sampleAt(i+1, 0), frac)
    out += lerp(sampleAt(i, 1), sampleAt(i+1, 1), frac)
    outPos++
}
```

`sampleAt(global, ch)`：`global == base - 1` 时返回 `prevL/prevR`（跨 process 调用的左邻居），
否则从本次 frames 数组取。

`lerp(a, b, frac) = (a + (b-a)*frac).roundToInt().coerceIn(-32768, 32767)`
→ C#：`Math.Clamp((int)Math.Floor(a + (b - a) * frac + 0.5), -32768, 32767)`（**half-up，见 §2.6**）。

`flush()`：`lastGlobal = base - 1`，把所有 `floor(outPos*ratio) <= lastGlobal` 的位置
用 `prevL/prevR` 常数填满。`hasPrev == false`（一帧都没喂过）→ 返回空数组。

```csharp
public sealed class Resampler
{
    public Resampler(int srcRate, int srcChannels);   // <=0 抛 ArgumentException
    public byte[] Process(ReadOnlySpan<byte> input);  // flush 后再调抛 InvalidOperationException
    public byte[] Flush();                            // 调两次抛 InvalidOperationException
}
```

**⚠️ 移植陷阱**：解码源样本 Kotlin 写的是
`(data[off] and 0xFF) or (data[off+1].toInt() shl 8)` —— 高字节**保留符号**（`toInt()` 对
Kotlin 的有符号 Byte 会符号扩展），这正是 s16 小端的正确解码。C# 的 `byte` 无符号，必须写：

```csharp
int l = data[off] | ((sbyte)data[off + 1] << 8);     // 或 (short)(data[off] | (data[off+1] << 8))
```
直接写 `data[off] | (data[off+1] << 8)` 会得到 0..65535 的无符号值，**所有负样本全错**。

**单测断言**（`ResamplerTest.kt`，7 个）：
1. `44100/2` 直通：随机 4224B 输入，`process + flush` 逐字节等于输入（恒等）。
2. `22050 单声道`：输入斜坡 `F[k] = 1000k`（10 帧）→ 20 立体声帧；
   `j < 18` 时 L=R=`500*j`，`j = 18,19` 时 L=R=`9000`。
3. `48000→44100`：4800 帧 440Hz 正弦（幅度 12000）→ 帧数 `4410 ± 4`，每帧与理论正弦误差 ≤ 32。
4. **分块 = 一次性**：32000Hz 立体声 32000B 随机数据，按 `{1000,999,1001,7,333,1661}` 循环切块，
   结果与一次性处理**逐字节相同**。（这条最能抓住状态机 bug。）
5. 不足一帧被缓冲：22050 单声道，喂 `[100]` → 0 字节；喂 `[0, 200]` → 0 字节；
   喂 `[0, 42]` → `{100,100,150,150}`；`flush()` → `{200,200,200,200}`。
6. 4 声道只取前两个：验证第 3/4 声道（值 30000）被忽略。
7. 构造参数 `srcRate=0` 或 `srcChannels=0` → 抛 `IllegalArgumentException`。

---

### 3.16 `TxtParser`

**文件**：`discovery/TxtParser.kt`（91 行）
**职责**：把 mDNS TXT 记录解析成 `AirplayDevice`。纯逻辑，无 Android 依赖。

**常量**：

```
MAC_PREFIX = Regex("^[0-9A-Fa-f]{12}@")
BIT_AP2_LEGACY        = 38
BIT_TRANSIENT_PAIRING = 43
BIT_AIRPLAY2          = 48
SF_PASSWORD_REQUIRED  = 0x80L
```

**规则**：

| 字段 | 规则 |
|---|---|
| `ft` 或 `features` | `"0x<低32>,0x<高32>"` → `(high << 32) | low`（ULong） |
| `supportsAp2` | bit 48 **或** bit 38 |
| `supportsTransientPairing` | bit 48 **或** bit 43 |
| `acl` | `trim() == "1"` → `aclRestricted`（仅限家庭，第三方连不上） |
| `sf` 或 `flags` | `& 0x80 != 0` → 需密码；另外 legacy `pw == "true"`（忽略大小写）也算 |
| `sr` / `ch` / `ss` | 缺省 44100 / 2 / 16（解析出 0 也用缺省） |
| `md` | `"0,1,2"` → `[0,1,2]` |
| `am` | 机型字符串 |
| `roomName` | `instanceName` 去掉 `^[0-9A-Fa-f]{12}@` 前缀 |
| 全部 TXT | 以 UTF-8 字符串形式留存到 `txt` |

`parseNumber`：`0x` 前缀走 `parseUnsignedLong(hex)`，否则十进制；解析失败返回 0。
C#：`ulong.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)`，`try/catch` → 0。

```csharp
public static class TxtParser
{
    public static AirplayDevice Parse(string instanceName, string host, int port,
                                      IReadOnlyDictionary<string, byte[]> attributes);
    internal static ulong ParseFeatures(string? value);
    internal static long ParseNumber(string? value);
    internal static List<int> ParseIntList(string? value);
}
```

`AirplayDevice` 是个 data class → C# `record`（15 个字段，见 `discovery/AirplayDevice.kt`）。

**本机真实设备的 TXT（可以直接拿来当额外测试用例）**：
```
woshi.local = 192.168.1.120:7000
_raop:    ft=0x4A7FCA00,0x3C354BD0   sf=0x80404   md=0,1,2
          am=AudioAccessory6,1   et=0,3,5   vs=960.13.1   ov=26.6
_airplay: acl=0
```
高位 `0x3C354BD0` 的 bit16 置位（`0x...5....` 的最低位）→ 全局 bit 48 置位 →
`supportsAp2 == true` 且 `supportsTransientPairing == true`。
`sf = 0x80404`：`& 0x80 == 0` → **不需要密码**。`acl = 0` → 不受限。**这台设备可连。**

**单测断言**（`TxtParserTest.kt`，9 个）：
1. 一份完整的真机 TXT（`ft=0x4A7FCA00,0x56BD0`，`sf=0x404`，`md=0,1,2`，`am=AudioAccessory1,1`，
   实例名 `AABBCCDDEEFF@客厅 HomePod`）→ AP2 ✓、transient ✓、acl ✗、密码 ✗、
   `metadataFlags == [0,1,2]`、`sampleRate/channels/bits == 44100/2/16`、
   `roomName == "客厅 HomePod"`、原始 TXT 里 `vn == "65537"`。
2. 无 `ft` → 都 false。
3. `features` 作为 `ft` 的 fallback 生效。
4. `ft=0x4A7FCA00,0x40`（只有 bit 38）→ AP2 ✓、transient ✗。
5. `acl=1` → restricted。
6. `sf=0x80` → 需密码。
7. `pw=true` → 需密码。
8. `sr=48000, ch=2, ss=24` 覆盖缺省。
9. 无 MAC 前缀的实例名原样当 roomName。

> 小瑕疵：源码注释把 bit 38 标成「低 32 位内」，实际它在高 32 位（测试注释是对的）。
> 行为无误（`hasBit` 作用在拼好的 ULong 上），移植时把注释改对即可。

---

### 3.17 `VolumeMap`

**文件**：`service/VolumeMap.kt`（14 行）
**职责**：`GET /info` 的 `initialVolume`（0..1 float）↔ UI 百分比。

```kotlin
fun percentFromInitial(initial: Float): Int = (initial * 100f).roundToInt().coerceIn(0, 100)
```

```csharp
public static class VolumeMap
{
    public static int PercentFromInitial(float initial)
        => Math.Clamp((int)MathF.Floor(initial * 100f + 0.5f), 0, 100);
}
```

**⚠️ 别用 `Math.Round`**（banker's rounding），见 §2.6。

反方向的 dBFS 映射在 `RaopSession.setVolume` 里（不在这个类）：
```
percent <= 0  →  -144.0f （静音）
否则          →  -30.0f + 0.3f * percent    （1..100 → -29.7 .. 0.0 dB）
```

**单测断言**（`VolumeMapTest.kt`，3 个）：
```
0f→0   0.33f→33   0.5f→50   1f→100
0.335f→34   0.664f→66
-0.2f→0   1.5f→100
```

---

### 3.18 `RaopSession`

**文件**：`airplay/RaopSession.kt`（311 行）
**职责**：把上面全部串成一次完整推流会话。**没有单测**（唯一靠真机验证的类）。

**常量**：

```
RTSP_TIMEOUT_MS      = 4000
FEEDBACK_INTERVAL_MS = 2000
DEVICE_ID            = "AA:BB:CC:DD:EE:FF"（deviceID 与 macAddress 都用它，写死）
initialVolume 缺省    = 0.33f
```

**状态机**：

```
Idle ──connect()──▶ Pairing ──配对+SETUP+RECORD+FLUSH 成功──▶ Connected
                       │                                        │
                       │ 任一步异常                              │ startStreaming(source)
                       ▼                                        ▼
                    Error(msg) ──close()──▶ Closed          Streaming
                                                                │ 源耗尽 → drain() → Connected
                                                                │ 异常 → Error → close() → Closed
                                                                ▼
                                              close() ──▶ Closed（TEARDOWN + 关全部 socket）
```

C#：
```csharp
public abstract record RaopState
{
    public sealed record Idle : RaopState;
    public sealed record Pairing : RaopState;
    public sealed record Connected : RaopState;
    public sealed record Streaming : RaopState;
    public sealed record Closed : RaopState;
    public sealed record Error(string Message) : RaopState;
}
public sealed class RaopSession : IDisposable
{
    public RaopSession(string host, int port, string deviceName = "Pod");
    public RaopState State { get; }
    public event EventHandler<RaopState>? StateChanged;   // 替代 MutableStateFlow
    public float InitialVolume { get; }
    public void Connect();                                 // 立即返回，工作在后台线程
    public void StartStreaming(IPcmSource source);         // 同上
    public void SetVolume(int percent);
    public void Close();                                   // 幂等，lock 保护
}
```

**`runConnect()` 的完整步骤（顺序不能动）**：

```
 1. TcpClient(host, 7000)，ReceiveTimeout = 4000
 2. State = Pairing
 3. TransientPairing(stream, stream).Pair() → keys
 4. localIp = 本地端点地址
 5. Rtsp(localIp) + UseHapSession(new HapSession(in, out, keys.WriteKey, keys.ReadKey))
        ★ 从这一刻起，这条 TCP 上所有字节都走 HAP 封帧
 6. rtsp.GetInfo() → initialVolume（失败忽略）           ← 见 §6 偏差第 4 条
 7. TimingServer().Start()
 8. SETUP #1（下面给 body）→ 取 eventPort
 9. EventChannel(host, eventPort, keys.HkdfIkm).Connect()
10. shk = 随机 32 字节；data/control 两个 UDP socket 绑 0 端口
11. SETUP #2（下面给 body）→ 取 streams[0].dataPort / streams[0].controlPort
12. AudioSender(...startTs = Timing.Ntp2Ts(Timing.NtpNow(), 44100)) + StartControlListener()
13. SyncSender(control socket, receiverAddress, receiverControlPort,
               rtptimeProvider = () => sender.CurrentRtptime).Start()
14. feedback 线程：每 2000ms POST /feedback，异常全吞
15. rtsp.Record()
16. rtsp.Flush(sender.InitialSeq, sender.FirstRtptime /* = 66150 */)
17. State = Connected
```

**SETUP #1 body（bplist dict，键名逐字符照抄）**：

```
deviceID                 : "AA:BB:CC:DD:EE:FF"
sessionUUID              : UUID.NewGuid().ToString().ToUpperInvariant()
timingPort               : <TimingServer 实际端口>
timingProtocol           : "NTP"
isMultiSelectAirPlay     : true
groupContainsGroupLeader : false
macAddress               : "AA:BB:CC:DD:EE:FF"
model                    : "iPhone14,3"
name                     : <deviceName，默认 "Pod">
osBuildVersion           : "20F66"
osName                   : "iPhone OS"
osVersion                : "16.5"
senderSupportsRelay      : false
sourceVersion            : "690.7.1"
statsCollectionEnabled   : false
```
> `UUID.randomUUID().toString().uppercase()` 生成的是 `XXXXXXXX-XXXX-...` 带连字符的大写形式。
> C# `Guid.NewGuid().ToString()` 默认也是带连字符小写 → 加 `.ToUpperInvariant()`。

**SETUP #2 body**：`{ "streams": [ { ... } ] }`，内层：

```
audioFormat            : 0x800   (2048 = PCM 44100/16/2)
audioMode              : "default"
controlPort            : <本机 control UDP 端口>
ct                     : 1       (裸 PCM)
isMedia                : true
latencyMax             : 88200
latencyMin             : 11025
shk                    : <32 字节>   ← 见 §6 偏差第 5 条（高危）
spf                    : 352
sr                     : 44100
type                   : 0x60    (96)
supportsDynamicStreamID: false
streamConnectionID     : <rtsp.sessionId>
```

**`close()` 的顺序**（幂等，`lock` 保护）：
`closed = true` → 停 feedback → `TEARDOWN`（尽力，失败忽略）→
`syncSender.Close()` → `eventChannel.Close()` → `audioSender.Close()` → `timingServer.Close()` →
join feedback 线程 → 关 source → 关 TCP → 关 data/control UDP → 全部字段置 null → `State = Closed`。

**移植注意**：
- Kotlin 的 `Socket.getInputStream()` 每次返回**同一个**流对象；C# 里 `TcpClient.GetStream()`
  也是同一个 `NetworkStream`，但**要保存下来复用**，别在 `TransientPairing` 和 `HapSession`
  各自 `GetStream()` 之后又被 Dispose 掉。
- `asInt(value)`：bplist 里的数字可能是 `int` 或 `long`，统一转 int。
- `Timing.Ntp2Ts(NtpNow(), 44100)` 得到的 `startTs` 在 rtptime 计算里**完全抵消**（见 §3.13），
  所以它目前只是个装饰。保留即可，但别指望它影响什么。

---

## 4. 移植后测试清单（75 → C# 对照）

| 测试类 | 用例数 | C# 对应 |
|---|---|---|
| `Tlv8Test` | 5 | `Tlv8Tests` |
| `HkdfTest` | 4 | `HkdfTests`（3 组 RFC 向量 + derive 一致性） |
| `HapCryptoTest` | 3 | `HapCryptoTests`（RFC 7539 + nonce 布局 + 篡改） |
| `Srp6aTest` | 3 | `Srp6aTests`（srptools 向量 + B%N + 开关） |
| `HapSessionTest` | 5 | `HapSessionTests`（用 `MemoryStream` 代替 `ByteArrayInput/OutputStream`） |
| `BplistTest` | 2 | `BplistTests` |
| `TransientPairingTest` | 2 | `TransientPairingTests`（loopback `TcpListener`） |
| `RtspTest` | 6 | `RtspTests` |
| `EventChannelTest` | 3 | `EventChannelTests` |
| `TimingTest` | 5 | `TimingTests` |
| `TimingServerTest` | 2 | `TimingServerTests` |
| `SyncSenderTest` | 2 | `SyncSenderTests` |
| `AudioSenderTest` | 6 | `AudioSenderTests` ← **1444B 逐字节那条是核心** |
| `PacketFramerTest` | 4 | `PacketFramerTests` |
| `ResamplerTest` | 7 | `ResamplerTests` |
| `TxtParserTest` | 9 | `TxtParserTests` |
| `VolumeMapTest` | 3 | `VolumeMapTests` |
| `SilenceSourceTest` / `SanityTest` | 4 | 略 |

xunit 映射：`assertEquals(a, b)` → `Assert.Equal(a, b)`；
`assertArrayEquals` → `Assert.Equal<byte>(expected, actual)`（byte[] 有值语义比较）；
`assertThrows` → `Assert.Throws<T>(() => ...)`；
`fail("...")` → `Assert.Fail("...")`。
`internal` 成员给测试用：在 Core 的 csproj 加
`<ItemGroup><InternalsVisibleTo Include="HomePodCast.Core.Tests" /></ItemGroup>`。

---

## 5. 真机联调排查顺序（症状 → 怀疑点）

| 症状 | 先查 |
|---|---|
| `/pair-setup` M3 返回非 200 | SRP 拼接顺序（pad/不pad）、`Flags=0x10` 有没有发、`X-Apple-HKP: 4` |
| 配对成功，第一个 RTSP 响应解不开 | HAP 帧计数器错位；`Control-Write` / `Control-Read` 派生方向反了；IKM 口径（§6.1） |
| SETUP 成功但 HomePod 不出声 | **shk 口径（§6.5）** → 事件通道 200 OK 的头（§6.2） → 音频包 AAD 是不是取了 `[4:12]` |
| 连着但约 30s 后被掐 | HomePod 判「无音频超时」；同上两条 |
| 有声但断续 / 卡顿 | 定速（§6.3）、Windows 定时器精度、UDP 发送阻塞 |
| 音量拖不动 | `SET_PARAMETER` body 格式（`"volume: -15.0"` 的 `.0`）、`text/parameters` |
| 扫不到设备 | 多播绑到 WSL 网卡 172.19.64.1 了（§1.3） |

---

## 6. 本实现与 `docs/airplay2-porting-spec.md` 的偏差清单（真机排查表）

按「上真机时最先要试」的顺序排。**每一条在 C# 版里都建议做成 `const bool` 开关或配置项。**

### 6.1 ★ `Srp6a.HEX_ENCODE_SESSION_KEY_FOR_HKDF` —— 规格明说「两种都实现，用开关」

- **规格 §2 步骤 7**：「pyatv 对 K 的 bytes 再做一次 hex 编码后作为 IKM，即
  `IKM = K.bytes.toHexString().toByteArray()`，长度 128 字节 ASCII」，并补了一句
  「若无法确认，两种都实现并用常量开关，真机联调时定」。
- **代码现状**：`Srp6a.kt:115` `const val HEX_ENCODE_SESSION_KEY_FOR_HKDF = false`
  → **默认走 raw 64 字节 K**，注释理由是「current pyatv master unhexlifies back to the raw 64 bytes」。
- **矛盾证据**：仓库根的 `gen_srp_test.py`（生成 `Srp6aTest.kt` 的脚本）里的模板断言的是
  `assertTrue(Srp6a.HEX_ENCODE_SESSION_KEY_FOR_HKDF)` 和 hex-ASCII 口径 —— 与最终签入的
  `Srp6aTest.kt`（断言 `!HEX_ENCODE...` 和 raw）**相反**。说明这个默认值在开发过程中被翻过，
  脚本没同步。**真机上这是第一个要翻的开关。**
- **C# 做法**：`public const bool HexEncodeSessionKeyForHkdf = false;`，hex 编码必须**小写**
  （Kotlin 手写小写表，`Convert.ToHexString` 是大写）。翻开关后 Control 与 Events 两组密钥同时变，
  一翻全翻。

### 6.2 ★ 事件通道 200 OK 的头 —— 与前代实现的实战结论冲突

- **规格 §0 步骤 6**：「收到任何请求只回 `200 OK`（+ `Audio-Latency: 0`，回显 `Server`/`CSeq`）」。
- **代码现状**：`EventChannel.kt:98-104` 回 `CSeq` + `Server` + `Audio-Latency: 0` + **`Content-Length: 0`**。
- **冲突**：同一台机器上更早的一版实现（`hp`，另一套代码，同样没上过真机）
  留下的记录写着：「事件通道的 200 OK **必须极简**（多一个 `Content-Length` 就变成"连着但没声音"）」。
  规格 §0 也没提 `Content-Length`。
- **结论**：C# 版把这一行做成开关 `EventChannel.IncludeContentLength = false`（**建议默认 false，
  即比 Kotlin 版更极简**），真机上如果无声先试去掉它。

### 6.3 定速的「落后补发上限 3 包」没实现

- **规格 §5**：「落后 ≥352 帧时每轮循环最多补发 **3** 个包」。
- **代码现状**：`AudioSender.pace()` 落后时**完全不睡**，由调用方的 per-packet 循环自然突发，
  没有上限。注释自称 "matching pyatv's catch-up behavior"。
- **影响**：解码/采集卡顿后会一次性猛灌，可能触发 receiver 的缓冲保护。
  Windows 的 `Thread.Sleep` 精度比 Android 差，这条更容易被触发。
- **建议**：C# 版实现规格口径（每轮最多 3 包），并保留 `MaxCatchUpPackets` 常量。

### 6.4 `GET /info` 的时机：规格是「配对前明文」，代码是「配对后加密」

- **规格 §0**：步骤 3（`GET /info` 明文，可失败）在步骤 4（配对）**之前**。
- **代码现状**：`RaopSession.runConnect()` 在装好 HAP 会话之后才 `rtsp.getInfo()`。
  `README.md` 的「已知联调观察点」也把这条列为待验证项。
- **影响**：只影响 `initialVolume` 的取值（失败就用缺省 0.33）。风险低但要知道。
- **建议**：C# 版做成 `InfoBeforePairing` 开关；**注意配对前 `Rtsp` 要用 `PlainTransport`，
  配对后要换成 `HapTransport`，而 `Rtsp` 的 `cseq` 计数器是连续的** —— 换 transport 时别重置。

### 6.5 ★★ `shk`（音频加密密钥）的来源 —— 最高危的一条

- **规格 §4**：「key = `shk`（SETUP #2 里声明的那 32 字节；**pyatv 直接截取事件通道写密钥前 32B**，
  注释说明**任意值均可**，只要与 SETUP 声明一致）」。
- **代码现状**：`RaopSession.kt:124` `val shk = ByteArray(32).also { random.nextBytes(it) }`
  —— **完全随机**，走的是「任意值均可」那条。
- **冲突证据**：同机更早那版实现留下的记录（源自 `akustikrausch/airplay2-sender-cpp` 的 README）
  写着：「**最阴的坑**：音频密钥 = 配对密钥的**前 32 字节原样**（不做 HKDF）。transient 的 K 是
  64 字节，整个喂给 ChaCha 会每包抛异常 → 一个字节音频都发不出去 → HomePod 按'无音频超时'
  在 ~30s 后掐掉一个看起来完全健康的会话。」
- **两种口径不兼容**，且失败症状（配对/控制通道全正常，就是没声音，30s 后断）与「shk 随机」
  这条完全一致 —— 如果 HomePod 其实并不接受任意 shk，现在这版就是这个症状。
- **C# 必须做成三选一的枚举开关**：
  ```csharp
  public enum ShkSource { Random, EventsWriteKeyFirst32, SessionKeyFirst32 }
  // Random                = 现 Kotlin 行为（pyatv 口径）
  // EventsWriteKeyFirst32 = HKDF(ikm,"Events-Salt","Events-Write-Encryption-Key",32)  ← 规格里 pyatv 实际做法
  // SessionKeyFirst32     = K[0..32]，无 HKDF                                          ← 前代实现的结论
  ```
  无论选哪个，**SETUP #2 里声明的 `shk` 必须与实际加密用的字节完全一致**。
  真机排查顺序建议：`EventsWriteKeyFirst32` → `SessionKeyFirst32` → `Random`。

### 6.6 规格里列了但代码完全没实现的步骤

| 规格步骤 | 代码 | 影响 |
|---|---|---|
| §0 步骤 9 / §7：`SET_PARAMETER` progress / metadata / artwork（按 `md` 位门控） | 未实现 | 只影响 HomePod 上的显示信息，不影响出声 |
| §0 步骤 13：连接后主动发一次初始音量 | 未实现（只有用户拖滑条才发） | HomePod 用自己当前音量 |
| §8：`sf` 的 `0x200` / `0x8` = 强制配对 | `TxtParser` 只看 `0x80`（密码） | 遇到强制配对设备不会提示 |
| §8：`et`/`cn`/`tp`/`vs`/`pk` | 只存进 `txt` map，不解析 | 无 |

### 6.7 其它小偏差

- `SyncSender` 的 `rtptime` 取自 `AudioSender.CurrentRtptime`，而它**只在发包时前进**。
  所以从 `Connected` 到 `startStreaming` 之间的那些 sync 包会重复携带 `rtptime = 66150`。
  规格没说这段该发什么。**真机上如果 HomePod 在 RECORD 后就抱怨时钟不同步，先查这里。**
- `AudioSender.Drain()` 发 188 包 = 66176 帧，比 `LATENCY = 66150` 多 26 帧（向上取整）。规格说「补满」，不冲突。
- `TimingServer.buildReply` 里 `recvtime` 和 `sendtime` 各调一次 `now()`（真机上会差几十微秒）。规格没规定。
- `TxtParser` 源码注释把 bit 38 标成「低 32 位内」，实际在高 32 位（行为正确，注释错）。

---

## 7. 我实际验证过的东西（可以当既成事实用）

在本机（Windows 11、.NET SDK 10.0.400、`%USERPROFILE%/.dotnet/dotnet.exe`）编译运行确认：

1. `System.Security.Cryptography.ChaCha20Poly1305.IsSupported == True`，
   RFC 7539 §2.8.2 向量输出与 Kotlin 测试期望**逐字节相同**。
2. `HKDF.Extract/Expand(HashAlgorithmName.SHA512, ...)` 输出与 `HkdfTest` 的 case 1 / case 3
   期望**逐字节相同**；`HKDF.Extract` 的 salt 参数类型是 `byte[]?`，传 `Array.Empty<byte>()`
   与 64 零字节 salt 等价。
3. `new BigInteger(bytes, isUnsigned: true, isBigEndian: true)` 与
   `ToByteArray(isUnsigned: true, isBigEndian: true)` 语义等同 Java 的 `BigInteger(1, b)` / `toByteArray()` 去符号位。
4. **用本文 §2.2 的翻译规则在 C# 里完整重算了 Srp6a：`A`（384B）、`K`、`M1`、`HAMK` 四项
   全部与 `Srp6aTest.kt` 的固定向量逐字节命中**，`N_BYTES == 384`，`H(N) XOR H(g)` 为 64 字节。
5. `plist-cil` 2.3.1 在 net10.0 上可用；嵌套 dict/array/NSData/bool/long 二进制 plist 往返正确，
   magic 为 `bplist00`。API 与 dd-plist 的差异见 §3.6 表。
6. NuGet 上确有 `plist-cil` 2.3.1、`Makaretu.Dns.Multicast` 0.27.0 / `Makaretu.Dns.Multicast.New` 0.38.0。

---

## 8. 待验证 / 没敢写成肯定句的部分

1. **`.NET ChaCha20Poly1305` 实例是否线程安全**：文档没写。本文按「不安全」处理（缓存 + 锁）。
2. **`Thread.Sleep` 在 Windows 上的实际粒度**：默认时钟中断 15.6ms，可能不足以精确定速 8ms 的包间隔。
   是否需要 `timeBeginPeriod(1)`（winmm）或改用 `Stopwatch` 自旋，**要在真机上量**。这是 Windows 相对 Android 的新增风险。
3. **WASAPI loopback 的实际输出格式**（float32 vs s16、混音率）随设备而变，需实测后决定转换链。
4. **mDNS 方案选型**：`Makaretu.Dns.Multicast` 在多网卡（本机有 WSL 172.19.64.1）下的网卡绑定行为我没测。
   Win32 `DnsServiceBrowse` 的 P/Invoke 签名我也没验证过，不要照抄任何未经编译的声明。
5. §6 的**全部 5 条高危偏差**都需要真机 A/B 才能定，尤其 §6.5 的 `shk` 口径和 §6.2 的事件通道回复。
6. `bplist` 里 `int` vs `long` 的编码宽度：dd-plist 与 plist-cil 对同一个 `2048` 可能编成不同宽度的整数。
   Kotlin 版真机没验过，C# 版更要留意 —— 如果 SETUP 被 HomePod 拒，**先把 SETUP body 的字节 dump 出来对比**。
7. `Rtsp` 的头顺序是否被 HomePod 依赖：本实现固定顺序，pyatv 也是固定顺序，但没有证据说明能不能乱序。移植时照抄顺序，别用 `Dictionary` 打乱。
