# AirPlay 2 发送端《权威修正表》— 以 pyatv master 真实源码为准

> 核对对象：`reference/android-hp/docs/airplay2-porting-spec.md`
> 核对日期：2026-09-06
> 主依据：pyatv `master`（GitHub raw，本次实际下载并逐行阅读）
> 交叉验证：`ejurgensen/pair_ap`（owntone 用的 HAP 配对库，C）、`owntone-server/src/outputs/airplay.c`、`mikebrady/shairport-sync/rtp.c`、`idlesign/srptools`（pyatv 的 SRP 依赖）
>
> 结论先行：**规格里有 4 条会直接导致真机连不上或没声音的硬错误**（§2 第7条 HKDF IKM、§2.1 的 SRP padding 约定、§4 重传请求字节偏移、§4 shk 的实际来源），其余多为"更精确"级别的补充。

---

## 0. 核对用的源码清单（全部 raw.githubusercontent.com / master）

| 文件 | 用途 |
|---|---|
| `pyatv/protocols/raop/protocols/airplayv2.py` | SETUP #1/#2、事件通道、shk、音频包发送、feedback |
| `pyatv/protocols/raop/protocols/__init__.py` | `StreamContext`（latency/rtptime）、`TimingServer` |
| `pyatv/protocols/raop/stream_client.py` | sync 包、重传应答、RECORD/FLUSH、pacing、padding |
| `pyatv/protocols/raop/packets.py` + `pyatv/support/packet.py` | 所有 RTP/RTCP 包字段与端序 |
| `pyatv/protocols/raop/timing.py` | ntp_now / ntp2ts / ts2ntp |
| `pyatv/protocols/raop/parsers.py` | et / md / sr / ch / ss 解析 |
| `pyatv/protocols/raop/audio_source.py` | PCM 大端 byteswap |
| `pyatv/protocols/raop/__init__.py` | initialVolume、INITIAL_VOLUME=33.0 |
| `pyatv/support/rtsp.py` | RTSP 头、方法、URI、SET_PARAMETER |
| `pyatv/support/http.py` | 报文序列化（`_format_message`）、HTTP/1.1 vs RTSP/1.0 |
| `pyatv/support/chacha20.py` | nonce 布局 |
| `pyatv/auth/hap_session.py` | HAP 封帧 |
| `pyatv/auth/hap_channel.py` | 通道读写方向 |
| `pyatv/auth/hap_srp.py` | HKDF、SRP handler |
| `pyatv/auth/hap_tlv8.py` | TLV8 类型码/编解码 |
| `pyatv/protocols/airplay/auth/hap_transient.py` | **瞬态配对全流程 + encryption_keys** |
| `pyatv/protocols/airplay/auth/__init__.py` | Control-Salt 常量、verify_connection |
| `pyatv/protocols/airplay/channels.py` | EventChannel 的 200 OK |
| `pyatv/protocols/airplay/utils.py` | pct_to_dbfs、feature bit 表 |
| `srptools/{common,client,context,constants,utils}.py` | SRP 每一步的 padding 真相 |

---

## 1. 权威修正表

图例：**✅ 一致** / **❌ 错误（必须改）** / **⚠️ 不精确（建议改）** / **➕ 规格缺失（需补）**

### A. 瞬态配对与密钥派生（最高风险区）

| # | 规格原文断言 | pyatv 实际 | 判定 | 证据 | 对我们实现的影响 |
|---|---|---|---|---|---|
| A1 | §2-7：「pyatv 对 K 的 bytes **再做一次 hex 编码**后作为 IKM，长度 **128 字节 ASCII**」；§2 注里还留了个"两种都实现、开关切换"的后门 | **IKM = K 的 64 字节原始 bytes**。`srp.shared_key` 返回的是 srptools 的**十六进制字符串**，pyatv 先 `unhexlify` 还原成 raw bytes 再喂 HKDF | **❌ 错误** | `hap_transient.py:95-97`：<br>`shared = binascii.unhexlify(self.srp.shared_key)`<br>`output_key = hkdf_expand(salt, output_info, shared)`<br>而 `hap_srp.py:64` `return self._session.key`，srptools `common.py:75-76` `def key(self)-> str: return hex_from(self._key)`（`_key` 是 bytes，`hex_from(bytes)` = `.hex()`）。<br>交叉验证 pair_ap `pair_homekit.c:1517,1584`：`session_key = srp_user_get_session_key(...)`，直接把 raw bytes 传给 `hkdf_extract_expand(..., session_key, session_key_len, ...)`；`session_key` 由 `hash_num(alg, usr->S, usr->session_key)` 产生，是 64 字节裸摘要 | **删掉那个开关**。IKM 恒为 64 字节裸 K。用 hex ASCII 会得到完全不同的密钥 → 配对"成功"但之后每一帧都解不开 → 表现为连上就断 |
| A2 | §2-7：HKDF-SHA512，salt `"Control-Salt"`，info `"Control-Write-Encryption-Key"` / `"Control-Read-Encryption-Key"` | 完全一致，**输出长度 32 字节** | **✅** | `airplay/auth/__init__.py:36-38`：<br>`CONTROL_SALT="Control-Salt"`<br>`CONTROL_OUTPUT_INFO="Control-Write-Encryption-Key"`<br>`CONTROL_INPUT_INFO="Control-Read-Encryption-Key"`<br>`hap_srp.py:32-41` `HKDF(algorithm=SHA512(), length=32, salt=salt.encode(), info=info.encode())` | salt/info 都是 **UTF-8 裸串、无 NUL 结尾**。`length` 必须传 32；HKDF-Expand 的性质保证「取 64 字节输出的前 32」等价于「直接要 32 字节」，所以老实现的"截前 32"是等价修复，但直接写 32 更干净 |
| A3 | §3：事件通道 salt `"Events-Salt"`，**发送**用 `"Events-Read-Encryption-Key"`，**接收**用 `"Events-Write-Encryption-Key"`（方向与控制通道相反） | 完全一致 | **✅** | `airplayv2.py:88-96`：`setup_channel(EventChannel, verifier, ip, event_port, EVENTS_SALT, EVENTS_READ_INFO, EVENTS_WRITE_INFO)`；`hap_channel.py:89` `out_key, in_key = verifier.encryption_keys(salt, output_info, input_info)` → `AbstractHAPChannel.__init__(output_key, input_key)` → `HAPSession.enable(out,in)` → `Chacha20Cipher(out_key, in_key)`，`_enc_out` 用于 encrypt | 照抄。控制通道 send=Control-Write，事件通道 send=Events-**Read** |
| A4 | §2：固定 PIN `3939`；头 `User-Agent: AirPlay/320.20`、`Connection: keep-alive`、`X-Apple-HKP: 4`、`Content-Type: application/octet-stream` | 完全一致 | **✅** | `hap_transient.py:23-30`：`_AIRPLAY_HEADERS = {"User-Agent":"AirPlay/320.20","Connection":"keep-alive","X-Apple-HKP":4,"Content-Type":"application/octet-stream"}`；`TRANSIENT_PIN = 3939` | `X-Apple-HKP` 的值是 **int 4**，序列化成 `X-Apple-HKP: 4` |
| A5 | §2-1：先 `POST /pair-pin-start`（空 body） | 真的发，且**在 M1 之前**，body 为 None | **✅** | `hap_transient.py:49`：`await self.http.post("/pair-pin-start", headers=_AIRPLAY_HEADERS)` | 必须发。body 为 None → `_format_message` **不会输出 Content-Length 头**（`if body:` 为假），只有 4 个头 |
| A6 | §2：Flags(0x13)=**0x10** = TransientPairing；Method(0x00)=0x00；SeqNo(0x06)=0x01 / 0x03 | 完全一致 | **✅** | `hap_tlv8.py:37-40` `class Flags(IntEnum): TransientPairing = 0x10`；`hap_transient.py:51-57` `{Method: b"\x00", SeqNo: b"\x01", Flags: to_bytes(0x10,1,"big")}`；pair_ap `pair_homekit.c` `enum pair_flags { PairingFlagsTransient = 0x10 }` | 三个 TLV 项都是 1 字节值 |
| A7 | §2-6：M4 之后**没有 M5/M6**，M4 响应 pyatv 不解析直接视为成功 | 比规格说的更彻底：pyatv **连 M4 响应体都不读**，`verify_credentials()` 直接 `return True` | **✅（可加强）** | `hap_transient.py:78-82`：<br>`await self.http.post("/pair-setup", body=write_tlv(data), headers=_AIRPLAY_HEADERS)`<br>`return True`<br>（返回值丢弃，无 M2 校验）<br>另注：`hap_srp.py:157` 的 `self._session.verify_proof(self._session.key_proof_hash)` 是**拿自己算的值和自己比**，恒为 True，等于没校验 | 我们可以（也建议）真去校验服务器证明 `M2 = H(A ‖ M1 ‖ K)`——这能把"密钥算错"从"连上后神秘失败"提前暴露成"配对期就报错"。但**校验失败不要中断**（先只 log），因为 pyatv 从不校验，我们没有真机验证过 padding 口径 |
| A8 | §2-8：M4 之后立即在同一 TCP 上启用 HAP 封帧 | 一致 | **✅** | `airplay/auth/__init__.py:104-117`：`has_encryption_keys = await verifier.verify_credentials()`（瞬态返回 True）→ `session.enable(output_key, input_key)`；`connection.receive_processor = session.decrypt`；`connection.send_processor = session.encrypt` | 加解密作用在**整条 TCP 字节流**上，不是按 RTSP 消息 |
| A9 | ➕ 规格未写：pair-setup 的请求行协议版本 | 三个 pair POST 走的是 **`HTTP/1.1`**，不是 `RTSP/1.0`；而所有 RTSP 方法（含 `GET /info`、`POST /feedback`）走 **`RTSP/1.0`** | **➕ 补** | `http.py:436-451` `send_and_receive(..., protocol: str = "HTTP/1.1", ...)`，`HttpConnection.post()` 不传 protocol → 默认 HTTP/1.1；`rtsp.py:254-262` `exchange(..., protocol: str = "RTSP/1.0")`，`feedback()`/`info()` 都不覆盖它 | 请求行必须写对：<br>`POST /pair-pin-start HTTP/1.1`<br>`POST /pair-setup HTTP/1.1`<br>`GET rtsp://<ip>/<sid> RTSP/1.0`（`/info` 是 `GET /info RTSP/1.0`）<br>`POST /feedback RTSP/1.0` |

### B. SRP-6a 细节（规格 §2.1 的 padding 约定几乎全错）

`hap_srp.py:140-163` 用的是 **`srptools`**（不是规格里写的 pysrp）：

```python
context = SRPContext("Pair-Setup", str(pin), prime=constants.PRIME_3072,
                     generator=constants.PRIME_3072_GEN, hash_func=hashlib.sha512)
self._session = SRPClientSession(context, binascii.hexlify(self._auth_private).decode())
...
pk_str = binascii.hexlify(atv_pub_key).decode()
salt   = binascii.hexlify(atv_salt).decode()
self._session.process(pk_str, salt)
pub_key = binascii.unhexlify(self._session.public)
proof   = binascii.unhexlify(self._session.key_proof)
```

关键：srptools 的 `hash(*args)` 对 **int 参数**统一走 `int_to_bytes()`：

```python
# srptools/utils.py
def int_to_bytes(val: int) -> bytes:
    length = (val.bit_length() + 7) // 8 or 1
    return val.to_bytes(length, 'big')     # ← 最小长度，前导零全丢
```

只有显式调用 `context.pad(x)` 的地方才补到 384 字节。

| # | 规格原文断言 | pyatv/srptools 实际 | 判定 | 证据 | 正确写法 |
|---|---|---|---|---|---|
| B1 | 群 = RFC5054 3072-bit N，g=5，SHA-512，I=`"Pair-Setup"`，P=`"3939"` | 一致 | **✅** | `srptools/constants.py` `PRIME_3072_GEN='5'`，`PRIME_3072` = RFC5054 3072 位素数（实测 `len(N_bytes)=384`，首字节 `0xff`） | — |
| B2 | `a` = 随机 256bit | 一致（pyatv 复用 Ed25519 私钥的 32 随机字节当 a） | **✅** | `hap_srp.py:148` `SRPClientSession(context, binascii.hexlify(self._auth_private).decode())`，`_auth_private` = `os.urandom(32)` 派生的 Ed25519 raw 私钥；pair_ap `bnum_random(usr->a, 256)` | 任取 32 随机字节即可，别用 srptools 默认的 1024 位 |
| B3 | `k = H(N_bytes ‖ PAD(g))` | 一致，**两侧都按 384 补齐** | **✅** | `srptools/context.py:52` `self.hash(self._prime, self.pad(self._gen))`；pair_ap `k = H_nn_pad(alg, ng->N, ng->g, ng->N_len)` | k 是常量，可硬编码：<br>`a9c2e2559bf0ebb53f0cbbf62282906bede7f2182f00678211fbd5bde5b285033a4993503b87397f9be5ec02080fedbc0835587ad039060879b8621e8c3659e0` |
| B4 | `u = H(A ‖ B)`，「A、B 均按 **384B 大端**」 | 一致，u 这一步**确实补 384** | **✅** | `srptools/context.py:112-114` `"""u = H(PAD(A) | PAD(B))"""` → `self.hash(self.pad(client_public), self.pad(server_public))`；pair_ap `u = H_nn_pad(alg, usr->A, B, ng->N_len)` | u 补齐，别和下面搞混 |
| B5 | `x = H(salt ‖ H("I:P"))` | 一致，**salt 用收到的原始 16 字节，不补零也不去零** | **✅（对 pyatv）** | `srptools/common.py:145-149` `self._salt = unhexlify(salt)`（bytes）；`context.py:167` `self.hash(salt, self.hash(self._user, password, joiner=':', as_bytes=True))`，`conv()` 对 bytes 原样使用<br>⚠️ pair_ap 这里**去前导零**（`H_ns` 用 `bnum_num_bytes(salt)`），两库不一致，约 1/256 会话会分歧 | 按 pyatv：**salt 原样 16 字节**。内层常量：<br>`SHA512("Pair-Setup:3939") = eb0bce4719983af45ea8ea86b5cd992e6ebc4c53d202ef79ffb8ab635a12b9ea7f6541add8703f014ebe26d8aabb1131036761e8b5f52bfed62080e7149c0345` |
| B6 | `S = (B − k·g^x)^(a + u·x) mod N` | 一致（srptools 写成 `B − k·v`，`v = g^x mod N`，等价） | **✅** | `srptools/context.py:124-128` `"""S = (B - (k * g^x)) ^ (a + (u * x)) % N"""` | `B − k·v` 可能为**负数**；Python `pow` 自动处理，Kotlin `BigInteger.modPow` 也接受负底数。别自己先 `mod N` 之外再画蛇添足 |
| B7 | `K = H(S_bytes)`，「**S 按 384B 大端**」 | **❌ 不补 384**：`K = SHA512(minimal-BE(S))`，S 的前导零字节被丢弃 | **❌ 错误** | `srptools/context.py:130-132`：<br>`"""K = H(S)"""`<br>`return self.hash(premaster_secret, as_bytes=True)` → `conv(int)` → `int_to_bytes(S)` 最小长度<br>pair_ap `pair_homekit.c:514` `hash_num(usr->alg, usr->S, usr->session_key)`，`pair.c:246-254` `hash_num` 用 `bnum_num_bytes(n)`，同样最小长度 | **两个独立实现一致**：K = SHA512(去掉前导零的 S 大端串)。补到 384 会有约 1/256 的会话算出不同的 K → 间歇性连不上（最恶心的那种 bug） |
| B8 | `M1 = H( (H(N) XOR H(g)) ‖ H(I) ‖ salt ‖ A ‖ B ‖ K )`，「A、B 均按 **384B 大端**」 | 拼接顺序 ✅；但 **A、B 一律最小长度、不补 384** | **❌ 错误（A/B 的 padding）** | `srptools/context.py:181-192`：<br>`"""M = H(H(N) XOR H(g) | H(U) | s | A | B | K)"""`<br>`h(h(self._prime) ^ h(self._gen), h(self._user), salt, client_public, server_public, session_key, as_bytes=True)`<br>——`client_public`/`server_public` 是 int → `int_to_bytes` 最小长度<br>pair_ap `calculate_M` 用 `update_hash_n(ctx, A)`，`pair.c:235-243` `update_hash_n` 也用 `bnum_num_bytes(n)` | M1 里 A/B **最小长度**。<br>`H(N)^H(g)` 和 `H(I)` 都是常量且首字节非零（实测），两库在这两项上无分歧：<br>`H(N)^H(g) = b3d63ef6aafb2e9796dae006fe60f20e5326fe1e1c52a5021eb21747ca33dfea8ff203bd45a2544395d73d19899c174a683c9e783296dd1693ebc71cf5a53da3`<br>`H("Pair-Setup") = cd3fa890ac891aa9a9d23346f1e4f698b01240ad810cf029d5d57fc79f1b1fc4e2c40862dfb3828ed2c58aa80f678a45a7f4d78b9c4ac33fdc5546f2a10430b3` |
| B9 | 「A 发送时按 N 同长 **384B 大端**」 | **❌** pyatv 把 A 按最小长度上线（可能是 383 字节） | **❌ 错误** | `hap_srp.py:160` `pub_key = binascii.unhexlify(self._session.public)`，`common.py:63-64` `def public(self): return hex_from(self._this_public)`（int → 最小长度）<br>pair_ap `srp_user_start_authentication`：`*len_A = bnum_num_bytes(usr->A)`，且专门有 `#ifdef DEBUG_SHORT_A // This value of "a" will yield a 383 byte A` 的测试钩子 | TLV `PublicKey(0x03)` 里放**最小长度的 A**。设备端按 bignum 解析，长度无所谓。两库一致 ⇒ 照做 |
| B10 | 服务器证明 `M2 = H(A ‖ M1 ‖ K)` | 公式一致，A 同样最小长度 | **⚠️ 补充** | `srptools/context.py:194-202` `"""H(A | M | K)"""` `self.hash(client_public, session_key_proof, session_key, as_bytes=True)` | 若要自校验，A 用最小长度 |
| B11 | 「参考实现：pysrp」 | **不是**。pyatv 用 `srptools`（`from srptools import SRPClientSession, SRPContext, constants`） | **⚠️ 不精确** | `hap_srp.py:22` | 测试向量要按 srptools 口径生成，别用 pysrp（两者在 K 的 padding 上恰好一致，但 salt 口径可能不同） |

#### B-附：可直接嵌入 Kotlin 单测的确定性向量

固定输入（服务端 B 由固定 `b=0x11…11` 反推，已双向验证 `S_client == S_server`）：

```
a    = 0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20
salt = aabbccddeeff00112233445566778899
B    = a2e1abab6c8267b96b688b0caed22a491d76ec9bde5d130f2740894f470cb296
       a7229752bd09ab67e1a8163fa1ef00e0acaacc82b57d01065c1a5fe56690c5f9
       06c5663de00d2255c1ab491e942fe13afa3eaf2f8521a2584d6aefe3068da078
       bd4c13600c2096bc270a255b0f87c46441bf72ba0842fdf76b8d7678d15f7131
       c24a7d1c2c8a4f05c13735b214b079d004ed571c662572d7354652a2889ddaab
       50b1214bb94ed72f4fa7e5e0ece8009e3e521ae658f56c9a694f62409c44feb0
       f6fe95f1b8fd983b91b5872e51ab29ba320cc36466eb80ce31570970f09978bc
       87c64b841d36968219d7e1e39e4d050dd9025deaef1f1a591e9925ad7d598a22
       df493cec5c1178ff5455761cd9d2f94869ecf1eee57be5729ea81a2471184a04
       3547c49755ed586db84f56bbcf7bf1b1e239827d50e5701ba1d23303bcdb80ad
       d3af7a43f5c4590cbf84da5ea5af354a1ac07252bea54ef8c037b0dca73b13ab
       e8daca924149b6edca3ba128177a20561dd3cda3fcaec800b5e0e152bd2640cd   (384B)
```

期望输出：

```
A (上线字节，本例正好 384B)
     = bc0e7cf5dc3babf67dcedbb3b140aacc6cac43f4336b43bbd5de48d6ea7c8eda
       66924e354255225bccad9debe21182e6bb050f3ff3e6cfbb62c229379968c70c
       a436ad649a0b051373184215eef046f6f1f2256838f958581f6c7b2b85fa4afe
       326a0e8a951d4489305331aff88a136fd8d108bcc95fceb7e557c889c828bd23
       fb0702f053e1ca6470fb3c76bce4843fc005c7ea675740f8550212656cfc8919
       d9db805a434a68229e0d9dfe43fc16dc680a5ce74b77cf374353b05759bc1da3
       a9dabde30a4209381c87ca83d9483abdf66b86f9b1cbda9ad82c62712b87ce6f
       b7069b8fc8df344261821a06d0dc5106af76d4245f3f7737a94dbc484b415555
       dc401842d3011204553ba9f611b02bc38de26eba1a76bf8350205a62c436ba1c
       3c7c69d59318bd107fd1c1f5d846b3142e85a5d49e522655e020ed1bfe1e186c
       f923bf328f0b9b4c6a8aa3266ed9125bb98d63827110713be7803122ee4603c5
       4ea31863ce4b10aff31f9073cf63b94733b4f066e72d4ec35687047d5d0db160

K    = 4425756587d5fe1ea474d3b5287ba9e2f88c165a65f444a3ad5ffd77991d1a48
       fe923fdd2a561a7649b8ed328a62c18c73da231eb3466e2e0088d843d1766299
M1   = 82620d7f6a2b71da739f089be6074c38399cfeb1d6b71ebd493244ee53f51568
       d4c3e72a6ed2a6782f1732a0a573305d84c4cc16a08be2ade40b78202df4fd2f
M2   = 65f6227a9aefd2f558df61d0778acc1d945a231c723fa9f95eb0da644b0dc2c4
       a01cf3dfae1fce4f1c242941d26ef8b43e5cd70277e9566d1908c4eb1bef1130

HKDF-SHA512(IKM = K 的 64 原始字节, L=32):
  Control-Salt / Control-Write-Encryption-Key = fdab053851dc8bd92d8f44a94000008fa9e4768c167f653bf9dc6b2e5f8e59c3
  Control-Salt / Control-Read-Encryption-Key  = 547883a49d8a744efd2c97ab282d9939bace324bba2babbeeec51d6f8fe2ec68
  Events-Salt  / Events-Write-Encryption-Key  = 9c1a33ac7d86950a1d3c890a8f31d5857b6abaf54591655fda8bade293569fef   ← 这一把就是 shk
  Events-Salt  / Events-Read-Encryption-Key   = 33f0ab49207883cfbee2f7101a30aefe1f5cb9cc779c34c81b67d2d72caae77d

【反例】若错用 IKM = K.hex() 的 128 字节 ASCII：
  Control-Salt / Control-Write-Encryption-Key = b288f0e37b847cd8408c2facae93094d0221239c1ebb883855b4969ba7555745
```

把最后那个反例也写进单测做"负向断言"，可以永久钉死 A1 这条坑。

### C. HAP 加密封帧

| # | 规格原文断言 | pyatv 实际 | 判定 | 证据 | 影响 |
|---|---|---|---|---|---|
| C1 | 帧格式 `明文长度 u16 **LE** ‖ ciphertext ‖ 16B tag`；**AAD = 这 2 个长度字节** | 完全一致 | **✅** | `hap_session.py:60-65`：<br>`length = int.to_bytes(len(frame), 2, byteorder="little")`<br>`frame = self.chacha20.encrypt(frame, aad=length)`<br>`output += length + frame`<br>解密侧 `:41-48` `int.from_bytes(length, byteorder="little") + AUTH_TAG_LENGTH`，`self.chacha20.decrypt(block, aad=length)` | — |
| C2 | nonce(12B) = `4 个零字节 ‖ 计数器 u64 LE` | 一致（零在**前**） | **✅** | `chacha20.py:49-51` `def _pad_nonce(self, nonce): return b"\x00" * (12 - len(nonce)) + nonce`（8 字节 LE 计数器右对齐）；等价的 `Chacha20Cipher8byteNonce` 用 `Struct("<LQ").pack(0, counter)` | — |
| C3 | 收发各一把密钥、各自独立 u64 计数器，从 0 起每帧 +1，**跨帧连续** | 一致 | **✅** | `chacha20.py:53-73`：`encrypt` 用 `self.out_nonce` 后 `self._out_counter += 1`；`decrypt` 用 `in_nonce` 后 `_in_counter += 1`。计数器在 `Chacha20Cipher` 实例上，跨帧累加 | 一条大消息拆成 N 帧 → 计数器 +N。**不要每条 RTSP 消息重置** |
| C4 | 单帧明文 ≤ 1024B，大消息分帧 | 一致 | **✅** | `hap_session.py:17` `FRAME_LENGTH = 1024  # As specified by HAP, section 5.2.2 (Release R1)` | SETUP #1/#2 的 bplist 一般 <1024，但 artwork 必定分帧 |
| C5 | 读取端累积字节直到凑够 `2 + len + 16` | 一致，但 pyatv 有个健壮性坑 | **⚠️ 补** | `hap_session.py:39-50`：`while self._encrypted_data:` 直接 `self._encrypted_data[0:2]`——若缓冲区只有 1 字节，`int.from_bytes(1字节, "little")` 会算出错误长度（不会崩，但下一轮才修正） | 我们的实现里要显式 `if (buffer.size < 2) break`，别照抄这个 |

### D. RTSP 通道

| # | 规格原文断言 | pyatv 实际 | 判定 | 证据 | 影响 |
|---|---|---|---|---|---|
| D1 | 请求行 `<M> rtsp://<本机IP>/<session_id> RTSP/1.0`，session_id = 随机 u32 | 一致 | **✅** | `rtsp.py:87` `self.session_id: int = randrange(2**32)`；`:92-94` `return f"rtsp://{self.connection.local_ip}/{self.session_id}"` | session_id 是**十进制**打印，不是 hex |
| D2 | 每请求带 `CSeq`(从0递增)、`DACP-ID`、`Active-Remote`、`Client-Instance`、`User-Agent: AirPlay/550.10`；响应按 CSeq 匹配，超时 **4s** | 一致 | **✅** | `rtsp.py:265-273` `hdrs = {"CSeq": cseq, "DACP-ID": self.dacp_id, "Active-Remote": self.active_remote, "Client-Instance": self.dacp_id}`；`:22` `USER_AGENT = "AirPlay/550.10"`；`:316` `async with async_timeout(4)` | `dacp_id = f"{randrange(2**64):X}"`——**大写 hex 且不补零**，可能短于 16 字符。照抄即可 |
| D3 | ➕ 头的输出顺序 | 固定为：请求行 → `User-Agent` → `Content-Type` → `Content-Length` → 其余头 → 空行 → body。**body 为空时完全不发 Content-Length** | **➕ 补** | `http.py:49-77` `_format_message`：<br>`if "User-Agent" not in headers: msg += f"\r\nUser-Agent: {user_agent}"`<br>`if content_type: ...`<br>`if body: msg += f"\r\nContent-Length: {len(body)}"`<br>`for key, value in headers.items(): ...`<br>`msg += 2 * "\r\n"` | 有些接收端对无 body 时出现 `Content-Length: 0` 会挑刺。按 pyatv：**无 body 就一个都不发** |
| D4 | dict body → binary plist，`Content-Type: application/x-apple-binary-plist` | 一致 | **✅** | `rtsp.py:285-289` `hdrs["Content-Type"] = BPLIST_CONTENT_TYPE; body = plistlib.dumps(body, fmt=FMT_BINARY)`；`:51` `BPLIST_CONTENT_TYPE = "application/x-apple-binary-plist"` | 是 bplist **v0.0**（`bplist00` 魔数） |
| D5 | SETUP 请求不带 `X-Apple-*` 头 | 一致：`airplayv2.HEADERS`（含 `X-Apple-ProtocolVersion/Session-ID/Stream-ID`）**只用于 `/play`**，SETUP 走 `rtsp.setup()` 完全不碰它 | **✅** | `airplayv2.py:27-33` 定义 HEADERS；`:242-249` 仅 `play_url` 里 `self.rtsp.connection.post("/play", headers=HEADERS, ...)` | 别给 SETUP 加那三个头 |
| D6 | §12 `FLUSH` 头：`Range: npt=0-`、`Session: 0`、`RTP-Info: seq=<初始seq>;rtptime=<初始rtptime>` | 一致；`Session` 的 **0 是有原因的** | **✅（+解释）** | `stream_client.py:440-448`；`Session` 值取 `self.context.rtsp_session`，而 `context.rtsp_session` **只在 `airplayv1.py:71` 被赋值**（`int(resp.headers["Session"])`），AirPlay 2 路径**从不赋值** → 恒为初始值 `0`（`protocols/__init__.py:39`） | AP2 下 `Session: 0` 是死值。TEARDOWN 同理 |
| D7 | §11 `RECORD`（无 body 无额外头） | 一致 | **✅** | `stream_client.py:438` `await self.rtsp.record()`；`rtsp.py:178-184` `record(headers=None, body=None)` | RECORD 只带 D2 那 5 个通用头 |
| D8 | §15 `TEARDOWN`（头 `Session: 0`） | 一致 | **✅** | `rtsp.py:250-252` `exchange("TEARDOWN", headers={"Session": rtsp_session})` | — |
| D9 | §10 feedback 每 **2.0s**，`POST /feedback`，失败忽略 | 一致 | **✅** | `airplayv2.py:25` `FEEDBACK_INTERVAL = 2.0`；`:172-181` 循环内 `try: await self.rtsp.feedback() except Exception: 忽略`，然后 `await asyncio.sleep(2.0)` | `feedback()` = `exchange("POST", uri="/feedback")` → 请求行 **`POST /feedback RTSP/1.0`**（不是完整 rtsp:// URI，也不是 HTTP/1.1） |
| D10 | §3 `GET /info` 明文、可失败、只取 initialVolume | 一致，且确实在配对之前 | **✅** | `stream_client.py:330` `self._info.update(await self.rtsp.info())` 在 `initialize()` 里，早于 `self._protocol.setup(...)`（`:338`），而配对在 `AirPlayV2._setup_base` 里；`rtsp.py:101-110` `exchange("GET","/info", allow_error=True)`，非 200 返回 `{}` | 请求行是 `GET /info RTSP/1.0` |
| D11 | §0-6 事件通道收到请求只回 `200 OK` + `Audio-Latency: 0` + 回显 `Server`/`CSeq` | 一致，**还要 `Content-Length: 0`** | **⚠️ 补** | `channels.py:73-88`：<br>`headers = {"Content-Length": "0", "Audio-Latency": "0"}`<br>`if "Server" in request.headers: headers["Server"] = ...`<br>`if "CSeq" in request.headers: headers["CSeq"] = ...`<br>`HttpResponse(request.protocol, request.version, 200, "OK", headers, b"")` | 状态行的 protocol/version **回显请求的**（HomePod 发的是 `RTSP/1.0`）。加上 `Content-Length: 0` |
| D12 | §0-6 事件通道连接重试 5 次、间隔 1s | 一致 | **✅** | `airplayv2.py:84-103` `retries = 5` … `except ConnectionRefusedError: retries -= 1; if retries == 0: raise; await asyncio.sleep(1.0)` | — |

### E. SETUP #1 / #2 的 bplist

| # | 规格原文断言 | pyatv 实际 | 判定 | 证据 | 影响 |
|---|---|---|---|---|---|
| E1 | SETUP #1 的 13 个键与取值 | **逐字一致**（`name` 除外：pyatv 是 `"pyatv"`，规格写 `"Pod"`，随意） | **✅** | `airplayv2.py:56-74`（完整 dict，见下方"可直接抄"节） | 类型必须对：`timingPort` 是**整数**；四个 bool 是**真 bool**；其余是 string |
| E2 | SETUP #2 的 12 个键 | **逐字一致** | **✅** | `airplayv2.py:127-147` | `audioFormat: 0x800`(2048)、`ct: 1`、`spf: 352`、`sr: 44100`、`type: 0x60`(96)、`latencyMin: 11025`、`latencyMax: 88200`、`isMedia: true`、`audioMode: "default"`、`supportsDynamicStreamID: false`、`controlPort`=本机 control UDP 端口、`streamConnectionID`=`rtsp.session_id`（同 D1 那个随机 u32，也是 RTP 的 ssrc） |
| E3 | `shk`：「pyatv **直接截取事件通道写密钥前 32B**，注释说明任意值均可」 | 半对半错。真相是：<br>`shk = HKDF(salt="Events-Salt", info="Events-Write-Encryption-Key", IKM=K, L=32)`，**HKDF 输出本来就是 32 字节**，`[0:32]` 是空操作 | **⚠️ 表述有害** | `airplayv2.py:117-125`：<br>注释：*"It doesn't really matter what the key is (could be hardcoded) as it's merely a security feature."*<br>`out_key, _ = self._verifier.encryption_keys(EVENTS_SALT, EVENTS_WRITE_INFO, EVENTS_READ_INFO)`<br>`shared_secret = out_key[0:32]`<br>注意参数顺序：这里 output_info 传的是 **WRITE**，与 `setup_channel` 里传 READ 相反，所以 `out_key` 确实是 `Events-Write-Encryption-Key` | **这就是"截前 32 字节"死坑的根**：只要你的 HKDF 一次输出 64 字节（SHA-512 摘要长度）就必须截到 32。<br>HKDF-Expand 的构造保证「64 字节输出的前 32」≡「直接要 32 字节」，所以两种写法等价——**但 shk 送进 bplist 的必须恰好 32 字节，ChaCha20 的 key 也必须恰好 32 字节**。送 64 字节的 shk → 设备接受 SETUP，但音频解不开 → 经典的"连上了没声音"。<br>交叉验证 owntone `airplay.c:96-98`：<br>`// For transient pairing the key_len will be 64 bytes, but only 32 are used for audio payload encryption.`<br>`#define AIRPLAY_AUDIO_KEY_LEN 32`<br>`airplay.c:1460` `chacha_open(session->shared_secret, AIRPLAY_AUDIO_KEY_LEN)`；`:2630` `wplist_dict_add_data(stream, "shk", session->shared_secret, AIRPLAY_AUDIO_KEY_LEN)`——owntone 更干脆，直接拿 **SRP K 的前 32 字节**当 shk，根本不做 HKDF。<br>⇒ **shk 的具体来源无关紧要，长度必须 32，且 bplist 里声明的和实际加密用的必须是同一串** |
| E4 | 响应取 `streams[0].dataPort`（音频 UDP）与 `streams[0].controlPort`（同步包目的端口）；SETUP #1 响应取 `eventPort` | 一致 | **✅** | `airplayv2.py:151-154`：`stream = resp["streams"][0]`；`self.context.control_port = stream["controlPort"]`；`self.context.server_port = stream["dataPort"]`；`:78` `event_port = resp.get("eventPort", 0)` | `eventPort` 用 `.get(..., 0)` 兜底；`streams[0]` 的两个端口用 `[]` 直取（缺了就异常） |
| E5 | ➕ 规格未提：`ct` 可以是 2(ALAC) | owntone 用 `audioFormat: 0x40000, ct: 2`（ALAC）也能连 HomePod | **➕ 情报** | `owntone airplay.c:2623-2626` | 我们保持 pyatv 的 `0x800 / ct:1`（裸 PCM），省一个 ALAC 编码器 |

### F. 音频包

| # | 规格原文断言 | pyatv 实际 | 判定 | 证据 | 影响 |
|---|---|---|---|---|---|
| F1 | PCM 44100/16/立体声/**大端**，交错；每包 352 帧 = 1408B | 一致 | **✅** | `audio_source.py:36-50` `_to_audio_samples`：`output = array.array("h", data)`；`if sys.byteorder == "little": output.byteswap()`（注释自嘲"不知道为啥能work"，但行为就是 LE 主机 → 线上 BE）；`rtsp.py:21` `FRAMES_PER_PACKET = 352`；`protocols/__init__.py:71-73` `packet_size = 352 * channels * bytes_per_channel = 1408` | Kotlin/Android 上必须显式把 s16 转 **big-endian**（`ByteBuffer.order(BIG_ENDIAN).putShort`） |
| F2 | RTP 头 12B 全 BE：`0x80`、type（首包 **0xE0**，之后 **0x60**）、seq u16、timestamp u32、ssrc u32 = RTSP session_id | 一致 | **✅** | `packets.py:5,27-31` `RtpHeader = defpacket(proto="B", type="B", seqno="H")` + `extend(timestamp="I", ssrc="I")`；`support/packet.py:9` `fmt = ">" + ...`（**全部大端、无对齐填充**）；`stream_client.py:581-587` `AudioPacketHeader.encode(0x80, 0xE0 if first_packet else 0x60, rtpseq, rtptime, self.rtsp.session_id)` | `first_packet` = `stats.total_frames == 0` → **整条流只有第一个包**是 0xE0；补速发的包一律传 `False`（`_send_number_of_packets:615`） |
| F3 | nonce = `4×0 ‖ 包计数器 u64 LE`，从 0 起每包 +1 | 一致 | **✅** | `airplayv2.py:156` `self._cipher = Chacha20Cipher8byteNonce(shared_secret, shared_secret)`（收发同一把 shk）；`:189-199` `nonce = self._cipher.out_nonce`（**先取后加密**，encrypt 内部自增计数器） | pyatv 的注释很关键：*"Do not pass nonce=nonce here as that not increase the internal counter … We did that in the past and Apple doesn't seem to care, but other vendors might do."*<br>owntone 换了个做法：直接用 **RTP seqnum** 当计数器（`airplay.c:1919-1931`），好处是重传时 nonce 天然对得上。两者都行，因为 nonce 随包上线 |
| F4 | AAD = RTP 头第 **[4:12]** 字节（timestamp ‖ ssrc） | 一致 | **✅** | `airplayv2.py:194` `aad = rtp_header[4:12]`；owntone `airplay.c:1938` `chacha_encrypt(..., pkt->header + 4, 8, ...)` | 8 字节 |
| F5 | 线上：`RTP头(12) ‖ 密文(1408) ‖ tag(16) ‖ nonce 低 8 字节(8)` = **1444B** | 一致 | **✅** | `airplayv2.py:201-204` `packet = rtp_header + audio + nonce[-8:]`（`audio` 是 ChaCha20-Poly1305 输出 = 密文+tag）；owntone `airplay.c:1925,1948` `*out_len = data_len + sizeof(authtag) + sizeof(nonce) - 4`，`memcpy(write_ptr, nonce + 4, 8)` | 12+1408+16+8 = 1444。**包尾那 8 字节 = nonce 的后 8 字节 = 计数器 u64 LE**，不是别的东西 |
| F6 | 流结束继续发全零包直到补满 `latency = 22050 + 44100 = 66150` 帧 | 一致 | **✅** | `protocols/__init__.py:28,51` `self.latency = 22050 + self.sample_rate`；`stream_client.py:566-575`：`if self.context.padding_sent >= self.context.latency: return 0`；无帧可读时 `frames = packet_size * b"\x00"; padding_sent += frames/frame_size` | 注意 latency 随采样率变（22050 + sr），不是死值 66150 |
| F7 | 保留最近 **1000** 个完整已发包 | 一致 | **✅** | `stream_client.py:44` `PACKET_BACKLOG_SIZE = 1000`；`:599` `self._packet_backlog[rtpseq] = packet`（存**加密后的完整 1444B**） | 存的是完整线上字节，重传时原样重放（nonce/tag 都对） |
| F8 | 重传请求：`0x80, 0xD5, lost_seq u16, lost_count u16` | **❌ 少了一个字段**。真实是 **8 字节**：`0x80, 0xD5, <请求方自己的 seqno u16>, <lost_seq u16>, <lost_count u16>`，lost_seq 在**偏移 4**，不是偏移 2 | **❌ 错误** | `packets.py:33-35`：<br>`RetransmitReqeust = RtpHeader.extend("RetransmitPacket", lost_seqno="H", lost_packets="H")`<br>`RtpHeader` 已含 `proto B, type B, seqno H` ⇒ 总长 8，字段序 proto/type/**seqno**/lost_seqno/lost_packets<br>`stream_client.py:148-151` `actual_type = data[1] & 0x7F; if actual_type == 0x55: RetransmitReqeust.decode(data)`<br>**独立验证**（shairport-sync 作为接收端**发**这个包）`rtp.c:1191-1206`：<br>`char req[8];`<br>`req[0] = 0x80;`<br>`req[1] = 0xD5; // Airplay 2 'resend'`<br>`*(unsigned short *)(req + 2) = htons(1);     // our sequence number`<br>`*(unsigned short *)(req + 4) = htons(first); // missed seqnum`<br>`*(unsigned short *)(req + 6) = htons(count); // count` | **按错误偏移解析 → 重传全部乱套 → 弱网下音频永久卡顿/爆音**。<br>另注 pyatv 用 `data[1] & 0x7F == 0x55` 判定，即 0xD5 和 0x55 都接受 |
| F9 | 重传应答：`0x80, 0xD6, 原包seq u16 ‖ 原包全部 1444 字节` | 一致（总长 **1448**） | **✅** | `stream_client.py:158-168`：<br>`original_seqno = packet[2:4]`<br>`resp = b"\x80\xd6" + original_seqno + packet`<br>`self.transport.sendto(resp, addr)`<br>接收端验证：shairport-sync `rtp.c:244-249` `if (type == 0x60 \|\| type == 0x56) { if (type == 0x56) { pktp += 4; plen -= 4; } ... }`——跳过 4 字节头，seqno 从**内嵌的原始 RTP 包**里读，那 2 字节其实被忽略 | 从**本机 control UDP socket** 回给请求的来源地址（`addr`），不是回给 SETUP 给的 controlPort |

### G. 时序

| # | 规格原文断言 | pyatv 实际 | 判定 | 证据 | 影响 |
|---|---|---|---|---|---|
| G1 | `sec = unix秒 + 0x83AA7E80`，`frac = 微秒 × 2^32 / 1e6`，64bit = `sec<<32 \| frac` | 一致 | **✅** | `timing.py:11-16`：<br>`now_us = time_ns() / 1000`<br>`seconds = int(now_us / 1000000)`<br>`frac = int(now_us - seconds * 1000000)`<br>`return (seconds + 0x83AA7E80) << 32 \| (int((frac << 32) / 1000000))` | 注意 pyatv 是 `(frac << 32) / 1000000` 的**整除**；Kotlin 用 `Long`/`BigInteger` 都行，`frac<<32` 最大 ~4.3e15，Long 装得下 |
| G2 | `ntp2ts(ntp,rate) = ((ntp>>16) × rate) >> 16`；`ts2ntp(ts,rate) = ((ts<<16)/rate)<<16` | 一致 | **✅** | `timing.py:24-31`：`return int((ntp >> 16) * rate) >> 16` / `return int(int(timestamp << 16) / rate) << 16` | `ntp>>16` 后乘 44100 仍可能超 64 位（ntp 高位约 2^64，>>16 后 2^48，×44100 ≈ 2^63.4）→ **Kotlin 必须用 BigInteger 或 ULong 小心处理**，Long 会溢出 |
| G3 | `rtpseq = 随机 u16`；`start_ts = ntp2ts(now, 44100)`；`head_ts = start_ts`；`latency = 66150` | 一致 | **✅** | `protocols/__init__.py:43-52` `reset()`：`self.rtpseq = randrange(2**16)`；`self.start_ts = timing.ntp2ts(timing.ntp_now(), self.sample_rate)`；`self.head_ts = self.start_ts`；`self.latency = 22050 + self.sample_rate` | `reset()` 在 `send_audio()` 开头调用，即 **SETUP 之后**才生成 rtpseq/start_ts |
| G4 | 第 1 个音频包 rtptime = `head_ts − (start_ts − latency)` = **66150**，之后每包 `head_ts += 352` | 一致 | **✅** | `protocols/__init__.py:54-57` `@property def rtptime(self): return self.head_ts - (self.start_ts - self.latency)`；`stream_client.py:602` `self.context.head_ts += int(len(frames) / self.context.frame_size)` | 交叉验证 owntone `raop.c:3007-3014` 的注释（同结构，只是它用 88200）：<br>`// sync pkt: cur_pos = 0, rtptime = 88200`<br>`// audio pkt: rtptime = 88200`<br>`// RECORD: rtptime = 88200` |
| G5 | 定速：墙钟 pacing，落后 ≥352 帧时每轮最多补发 **3** 个包 | 一致 | **✅** | `stream_client.py:41` `MAX_PACKETS_COMPENSATE = 3`；`:498-509` `if frames_behind >= FRAMES_PER_PACKET: max_packets = min(int(frames_behind / 352), 3)`；`:529-534` `diff = total_frames/sample_rate - (monotonic() - initial_time); if diff > 0: await asyncio.sleep(diff)` | 用**单调时钟**，别用 wall clock |
| G6 | §5.1 timing 应答 32B：`0x80, 0xD3, 0x0007, 4B 0, reftime=请求的sendtime, recvtime=ntp_now(), sendtime=ntp_now()` | 两处不精确：①`proto` 是**回显请求的**，不是硬编码 0x80；②`sendtime` 用的是**和 recvtime 完全相同的值**（只取一次 ntp_now） | **⚠️ 不精确** | `protocols/__init__.py:124-140`：<br>`req = TimingPacket.decode(data)`<br>`recvtime_sec, recvtime_frac = timing.ntp2parts(timing.ntp_now())`<br>`resp = TimingPacket.encode(req.proto, 0x53 \| 0x80, 7, 0, req.sendtime_sec, req.sendtime_frac, recvtime_sec, recvtime_frac, recvtime_sec, recvtime_frac)`<br>`self.transport.sendto(resp, addr)`<br>包结构 `packets.py:7-16`：proto B, type B, seqno H, padding I, reftime_sec I, reftime_frac I, recvtime_sec I, recvtime_frac I, sendtime_sec I, sendtime_frac I = **32B 全 BE** | 实践上 HomePod 发的 proto 就是 0x80，硬编码也能过；但回显更保险。`0x53\|0x80 = 0xD3`，seqno 字段固定 **7**。**只应答，从不主动请求** ✅ |
| G7 | §5.2 sync 包 20B BE：`proto`(首包 **0x90**，之后 0x80)、`0xD4`、`0x0007`、`rtptime−latency u32`、`ntp_sec u32`、`ntp_frac u32`、`rtptime u32`，每 1.0s | 结构一致；➕ 规格没说 **ntp 那两个字段从哪来** | **✅（+关键补充）** | `stream_client.py:103-134`：<br>`current_time = timing.ts2ntp(self.context.head_ts, self.context.sample_rate)`<br>`current_sec, current_frac = timing.ntp2parts(current_time)`<br>`packet = SyncPacket.encode(0x90 if first_packet else 0x80, 0xD4, 0x0007, self.context.rtptime - self.context.latency, current_sec, current_frac, self.context.rtptime)`<br>`await asyncio.sleep(1.0)`<br>`current_time = timing.ts2ntp(self.context.head_ts, self.context.sample_rate)`<br>包结构 `packets.py:18-24`：proto B, type B, seqno H, now_without_latency I, last_sync_sec I, last_sync_frac I, now I = **20B 全 BE** | **ntp 时间不是 `ntp_now()`，而是 `ts2ntp(head_ts, 44100)`**——即"当前已推到的音频位置"对应的 NTP 时刻。写成 ntp_now() 会和 rtptime 字段的口径对不齐 → 接收端时钟拟合跑偏。<br>offset 4 的 `rtptime − latency` 恰好 = `head_ts − start_ts`（从 0 开始递增）。<br>交叉验证 owntone `rtp_common.c:308-343` `sync_packet_ntp_make`：`data[0]=type; data[1]=0xd4; data[2]=0x00; data[3]=0x07;` + cur_pos(4) + ntp sec/frac(8) + rtptime(16) |

### H. 音量 / 元数据 / mDNS

| # | 规格原文断言 | pyatv 实际 | 判定 | 证据 | 影响 |
|---|---|---|---|---|---|
| H1 | 0% → −144.0；1–100% 线性映射到 −30…0 dB | 一致 | **✅** | `airplay/utils.py:29-32` `DBFS_MIN=-30.0, DBFS_MAX=0.0, PERCENTAGE_MIN=0.0, PERCENTAGE_MAX=100.0`；`:281-291` `def pct_to_dbfs(level): if math.isclose(level, 0.0): return -144.0; return map_range(level, 0.0, 100.0, -30.0, 0.0)` | 公式：`dbfs = -30.0 + level*0.30`（level∈(0,100]），level==0 时特判 −144.0 |
| H2 | `SET_PARAMETER`，`Content-Type: text/parameters`，body `volume: <dBFS>` | 一致 | **✅** | `rtsp.py:194-200` `exchange("SET_PARAMETER", content_type="text/parameters", body=f"{parameter}: {value}")` | body 是 `volume: -12.5`，**冒号后一个空格，末尾无 CRLF** |
| H3 | 默认初始音量用 `/info` 的 `initialVolume`，缺省 **33%** | 一致，但 `initialVolume` 是 **dBFS 浮点，不是百分比** | **⚠️ 关键澄清** | `raop/__init__.py:384-391`：`initial_volume = client.info["initialVolume"]`；`if not isinstance(initial_volume, float): raise ProtocolError`；`context.volume = initial_volume`（**直接赋给 dBFS 字段**）；`:286-292` `volume` property 返回 `dbfs_to_pct(vol)`，vol 为 None 时返回 `INITIAL_VOLUME`；`:67` `INITIAL_VOLUME = 33.0  # Percent` | `/info` 的 `initialVolume` 是 bplist 里的 **real（double）**，值域 −30…0（或 −144）。想显示成百分比要过 `dbfs_to_pct`（`level < -30 → 0%`） |
| H4 | §7 metadata：DMAP `mlit` 容器含 `minm`/`asal`/`asar`；artwork `image/jpeg`；progress `text/parameters` body `progress: <s>/<n>/<e>` | 一致；➕ metadata/artwork 还要带 `Session` 和 `RTP-Info` 头 | **⚠️ 补** | `rtsp.py:202-244`：metadata `content_type="application/x-dmap-tagged"`，`headers={"Session": rtsp_session, "RTP-Info": f"seq={rtpseq};rtptime={rtptime}"}`，body `tags.container_tag("mlit", payload)`；artwork `content_type="image/jpeg"`，同样两个头<br>`stream_client.py:400-404` progress：`end = start + source.duration * sample_rate`，`set_parameter("progress", f"{start}/{now}/{end}")`（progress **不带**那两个头） | metadata/artwork 的 `Session` 同样是 0（见 D6）。progress 的三个值：start=now=当前 rtptime（=66150），end=start+时长×44100 |
| H5 | §8 `md`：0=text,1=artwork,2=progress | 一致 | **✅** | `parsers.py:75-96` | 你的 HomePod `md=0,1,2` ⇒ 三种都支持 |
| H6 | §8 `et`：0=unencrypted,1=RSA,3=FairPlay,4=MFiSAP,5=FairPlaySAPv25 | 一致 | **✅** | `parsers.py:49-72`（注意 **没有 2**） | 你的 HomePod `et=0,3,5` ⇒ 不含 MFiSAP(4) |
| H7 | ➕ 规格未提：`auth-setup` | pyatv 只在 **MFiSAP ∈ et 且 `am` 以 `"AirPort"` 开头**时发 `POST /auth-setup` | **➕ 情报** | `stream_client.py:353-363` `_requires_auth_setup`；`:334-335` `if self._requires_auth_setup: await self.rtsp.auth_setup()` | 你的 HomePod `am=AudioAccessory6,1` ⇒ **不需要 auth-setup**，可以完全不实现 |
| H8 | §8 bit 38 或 bit 48 → AP2；bit 43 或 bit 48 → 瞬态配对 | 一致 | **✅** | `airplay/utils.py:241-256` `get_protocol_version`：`if SupportsUnifiedMediaControl(1<<38) in f or SupportsCoreUtilsPairingAndEncryption(1<<48) in f: return AirPlayV2`；`airplay/auth/__init__.py:127-132`：`if SupportsSystemPairing(1<<43) in flags or SupportsCoreUtilsPairingAndEncryption(1<<48) in flags: return TRANSIENT_CREDENTIALS`；`utils.py:104-116` `parse_features`：`"0xLOW,0xHIGH"` → `HIGH<<32 \| LOW` | 你的 `ft=0x4A7FCA00,0x3C354BD0` → 完整值 `0x3C354BD04A7FCA00`。实测 bit 38 ✅、bit 43 ✅、bit 48 ✅ ⇒ **AP2 + 瞬态配对全支持**，无需 X25519/Ed25519 |

### I. TLV8

| # | 断言 | pyatv 实际 | 判定 | 证据 | 影响 |
|---|---|---|---|---|---|
| I1 | 类型码表 | 一致 | **✅** | `hap_tlv8.py:13-34`（`Method=0x00 … FragmentLast=0x0D`，`Name=0x11`，`Flags=0x13`） | — |
| I2 | `type(1B) ‖ len(1B) ‖ value`，>255B 拆成多条同类型连续项，解码时同类型相邻项拼接 | 一致 | **✅** | `hap_tlv8.py:103-123` `write_tlv`（`size = min(length, 255)` 循环）；`:77-100` `read_tlv`（`if tag in result: result[tag] += value`） | **坑**：`write_tlv` 是 `while pos < len(value)`，**零长度 value 会被整条跳过**（一个字节都不输出）。我们的实现要么照抄这个语义，要么保证不传空值 |

---

## 2. 可直接抄的代码/常量

### 2.1 SETUP #1 body（bplist dict，键序无所谓）

```
deviceID                : "AA:BB:CC:DD:EE:FF"        (string)
sessionUUID             : <大写 UUID4>                (string)
timingPort              : <本机 timing UDP 端口>      (integer)
timingProtocol          : "NTP"                       (string)
isMultiSelectAirPlay    : true                        (bool)
groupContainsGroupLeader: false                       (bool)
macAddress              : "AA:BB:CC:DD:EE:FF"        (string)
model                   : "iPhone14,3"                (string)
name                    : "pyatv"                     (string, 随意)
osBuildVersion          : "20F66"                     (string)
osName                  : "iPhone OS"                 (string)
osVersion               : "16.5"                      (string)
senderSupportsRelay     : false                       (bool)
sourceVersion           : "690.7.1"                   (string)
statsCollectionEnabled  : false                       (bool)
```

### 2.2 SETUP #2 body

```
streams: [ {
  audioFormat             : 0x800   (2048, integer)
  audioMode               : "default"
  controlPort             : <本机 control UDP 端口>  (integer)
  ct                      : 1       (integer, 裸 PCM)
  isMedia                 : true
  latencyMax              : 88200   (integer)
  latencyMin              : 11025   (integer)
  shk                     : <恰好 32 字节 data>
  spf                     : 352     (integer)
  sr                      : 44100   (integer)
  type                    : 0x60    (96, integer)
  supportsDynamicStreamID : false
  streamConnectionID      : <rtsp session_id, 同 ssrc>  (integer)
} ]
```

### 2.3 字节布局速查

```
音频包（UDP → dataPort），共 1444 字节，全 BE：
  [0]      0x80
  [1]      0xE0（整条流的第一个包） / 0x60（其余）
  [2..3]   seq   u16 BE          随机起始，逐包 +1 回绕 2^16
  [4..7]   rtptime u32 BE        首包 66150，之后 +352
  [8..11]  ssrc  u32 BE          = RTSP session_id
  [12..1419]  ChaCha20-Poly1305 密文（1408B）
              key   = shk（32B）
              nonce = 00 00 00 00 | counter u64 LE     ← counter 从 0 起，每包 +1
              AAD   = 本包 [4..11]（timestamp‖ssrc，8 字节）
  [1420..1435] Poly1305 tag（16B）
  [1436..1443] counter u64 LE（= nonce 的后 8 字节）

sync 包（每 1.0s → controlPort），20 字节，全 BE：
  [0]      0x90（第一个）/ 0x80
  [1]      0xD4
  [2..3]   0x0007
  [4..7]   head_ts - start_ts               u32 BE   （= rtptime - latency，从 0 起）
  [8..11]  ntp_sec  of ts2ntp(head_ts,44100) u32 BE
  [12..15] ntp_frac of ts2ntp(head_ts,44100) u32 BE
  [16..19] rtptime = head_ts-(start_ts-66150) u32 BE

timing 请求（HomePod → 本机 timingPort），32 字节 BE：
  [0]=0x80 [1]=0x52 [2..3]=seq [4..7]=0
  [8..15]=reftime  [16..23]=recvtime  [24..31]=sendtime
timing 应答（本机 → 来源 addr），32 字节 BE：
  [0]=回显 req.proto  [1]=0xD3  [2..3]=0x0007  [4..7]=0
  [8..15]  = 请求的 sendtime（原样回显）
  [16..23] = ntp_now()
  [24..31] = 同上那个 ntp_now()（pyatv 只取一次）

重传请求（HomePod → 本机 control UDP 端口），8 字节 BE：★ 规格写错的地方
  [0]=0x80  [1]=0xD5（或 0x55，判定用 data[1]&0x7F==0x55）
  [2..3] = 请求方自己的 seqno（忽略即可，shairport-sync 恒发 1）
  [4..5] = 第一个丢失的 seq  u16 BE
  [6..7] = 丢失包数量        u16 BE
重传应答（本机 → 请求来源 addr），1448 字节：
  [0]=0x80  [1]=0xD6
  [2..3] = 原包的 seq（从 backlog 里那 1444B 的 [2..3] 直接切出来）
  [4..1447] = 原包完整 1444 字节（加密后的原样重放）

HAP 封帧（TCP，控制通道与事件通道通用）：
  len_lo len_hi        ← 明文长度 u16 **LE**
  ciphertext (len)
  tag (16)
  nonce = 00 00 00 00 | frame_counter u64 LE     收发各一个计数器，从 0 起，跨帧连续
  AAD   = 那 2 个长度字节
  明文分帧上限 1024
```

### 2.4 会话顺序（pyatv 实际执行序，已核对）

```
1  TCP connect <ip>:7000
2  GET /info RTSP/1.0                        （明文，allow_error，取 initialVolume）
   [若 et 含 MFiSAP 且 am 以 "AirPort" 开头 → POST /auth-setup；HomePod 不需要]
3  POST /pair-pin-start HTTP/1.1             （无 body）
4  POST /pair-setup HTTP/1.1  TLV{Method=00, SeqNo=01, Flags=10}
5  ← M2: TLV{Salt(16B), PublicKey(B)}
6  POST /pair-setup HTTP/1.1  TLV{SeqNo=03, PublicKey=A, Proof=M1}
7  ← M4（pyatv 完全不读）
8  【此后整条 TCP 切 HAP 封帧】
9  SETUP rtsp://<localip>/<sid> RTSP/1.0     body=SETUP#1  → 取 eventPort
10 新 TCP → <ip>:eventPort，用 Events 密钥封帧（失败重试 5 次，间隔 1s）
11 SETUP （同一条 RTSP TCP）body=SETUP#2     → 取 streams[0].dataPort / controlPort
--- 以下在 send_audio() 里，先 context.reset() 生成 rtpseq/start_ts ---
12 建 audio UDP socket（remote = ip:dataPort）
13 启动 sync 任务（每 1.0s → ip:controlPort）
14 [md 含 progress] SET_PARAMETER progress
15 [md 含 text]     SET_PARAMETER metadata（DMAP mlit）
16 [md 含 artwork]  SET_PARAMETER artwork
17 启动 feedback 任务（每 2.0s，POST /feedback RTSP/1.0，失败忽略）
18 RECORD（无 body 无额外头）
19 FLUSH  headers: Range: npt=0- / Session: 0 / RTP-Info: seq=<初始seq>;rtptime=66150
20 [有音量] SET_PARAMETER volume
21 推音频包（墙钟 pacing），流尽后补全零包直到 padding_sent >= 66150
22 finally: TEARDOWN (Session: 0) → 关所有 socket
```

---

## 3. 关于「延迟能不能压低」（问题 #11）

### 事实

- **pyatv 硬编码 latency = `22050 + sample_rate` = 66150 帧 = 1.5 秒**（`protocols/__init__.py:28,51`）。这是**发送端自己选的常量**，不是协议要求，也不来自设备。
- `latencyMin: 11025` / `latencyMax: 88200` 在 SETUP #2 里声明。owntone 对这两个字段的注释很老实：
  `airplay.c:2628` `wplist_dict_add_uint(stream, "latencyMax", 88200); // TODO how do these latencys work?`
  `airplay.c:2629` `wplist_dict_add_uint(stream, "latencyMin", 11025); // AIRPLAY_AUDIO_LATENCY_MS in samples, see comment in rtp_sync_packet_next()`
- owntone 在 sync 包构造处写得更明确（`rtp_common.c:318-326`）：
  > AirPlay 1/RAOP: These values are used by iTunes/Apple Music, and according to shairport-sync's rtp.c they tell the speaker to add a 11025 sample latency. …
  > **AirPlay 2: Values don't seem to be used, instead the latency is communicated via `latencyMin` in the SETUP stream request.**
- owntone 认定的**设备侧延迟下限是 250 ms**：
  `airplay.c:89-94`
  ```c
  // Quoting shairport-sync's rtp.c:
  // The value of 11025 (0.25 seconds) is a guess based on the "Audio-Latency"
  // parameter returned by an AE. Sigh, it would be nice to have a published protocol...
  #define AIRPLAY_AUDIO_LATENCY_MS  250
  ```
  可控部分 = `start_buffer_ms - 250`：`airplay.c:1197-1207` `output_buffer_samples = (buffer_duration_ms - AIRPLAY_AUDIO_LATENCY_MS) * sample_rate / 1000`，且 `if (buffer_duration_ms <= 250) 报错`。
- owntone 的默认缓冲配置注释（`owntone.conf.in`）：
  > Milliseconds the audio outputs should buffer before starting playback. The default is **2250 ms due to old Airplay device hardcoding**. You may be able to reduce this to **500 ms**, which most listeners will perceive as starting "instantly".

### 给我们的结论

1. **66150 不是必须的**。它只是 pyatv 挑的一个保守值，来自 AirPort Express 时代的 88200（2 s）习惯。owntone 用 88200 做 RAOP，用可配置的 `start_buffer_ms`（默认 2250 ms，文档建议可降到 500 ms）做 AP2。
2. **可以尝试的最低值 ≈ latencyMin = 11025 帧（250 ms）**。低于这个，owntone 直接拒绝配置，理由是设备自身的固定处理延迟就有 ~250 ms。
3. 具体改法（我们的实现里改一个常量即可，因为它同时驱动三处）：
   - `latency` 常量 → 影响首包 rtptime（= latency）
   - sync 包 offset-4 与 offset-16 的差值（= latency）
   - 流尾补零包的总帧数（= latency）
   把 `latency` 从 66150 改成例如 **22050（500 ms）** 或 **11025（250 ms）**，其余逻辑一字不动。
4. **`latencyMin/latencyMax` 声明值本身对接收端的影响，owntone 也只是"看起来"（"don't seem to be used…instead"），没有权威依据。** 建议真机上做 A/B：固定 `latencyMin=11025, latencyMax=88200`，只调发送端 `latency`，测「按下播放 → 出声」和「音量键 → 生效」的墙钟延迟。
5. shairport-sync 的 `audio_backend_latency_offset_in_seconds` 是**接收端**的参数（补偿本地 DAC/ALSA 延迟），我们做发送端，**用不上**；它对 HomePod 更没有意义（HomePod 不跑 shairport-sync）。
6. 风险提示：latency 调太低时，如果 pacing 抖动（Android 上 GC / 调度）导致包晚到，接收端来不及就会丢帧爆音。建议做成**可配置**，默认先用 pyatv 的 66150 把「能出声」跑通，再逐档下探。

---

## 4. 必改清单（按优先级，直接可执行）

1. **删掉 SRP K 的 hex/raw 开关，固定 IKM = K 的 64 原始字节**（A1）。
2. **SRP 的 padding 口径全面改成"只有 k 和 u 补 384，其余最小长度"**（B7/B8/B9）：
   - `K = SHA512(minimalBE(S))`
   - `M1 = SHA512(H(N)^H(g) ‖ H(I) ‖ salt原样16B ‖ minimalBE(A) ‖ minimalBE(B) ‖ K)`
   - TLV 里的 `PublicKey` 送 `minimalBE(A)`
   - `k = SHA512(N_384 ‖ pad384(g))`、`u = SHA512(pad384(A) ‖ pad384(B))` 保持补齐
3. **重传请求的 `lost_seq` 从偏移 2 改到偏移 4，包长 8 字节**（F8）。
4. **确认 shk 恰好 32 字节**（bplist data 与 ChaCha20 key 同一串）（E3）。把"HKDF 输出 32 字节"写死，不要靠事后截断。
5. **sync 包的 NTP 字段改成 `ts2ntp(head_ts, 44100)`，不是 `ntp_now()`**（G7）。
6. **pair-setup 三个 POST 的请求行用 `HTTP/1.1`，其余 RTSP 方法用 `RTSP/1.0`**（A9）。
7. **无 body 时不发 `Content-Length`**（D3）。
8. **事件通道 200 OK 补上 `Content-Length: 0`，状态行回显请求的 protocol/version**（D11）。
9. **`ntp2ts` 的中间值会超 Long**，改用 BigInteger 或分段运算（G2）。
10. 把 §2.1 里的「参考 pysrp」改成「参考 srptools」，测试向量用第 1 节 B-附 的那组（含负向断言）。

---

## 5. 尚未确定 / 需真机验证

1. **salt 的前导零口径分歧**：pyatv/srptools 用收到的原始 16 字节；pair_ap/owntone 把 salt 当 bignum 会去掉前导零。约 1/256 的会话两者会算出不同的 x → 不同的 K。本次没有 HomePod 抓包能判定哪个对。**按 pyatv 实现（原样 16 字节）**，但如果真机上出现"偶尔配对失败、重试就好"，第一个怀疑对象就是这里。
2. **`A` 上线是否需要补到 384 字节**：pyatv 与 pair_ap 都送最小长度（pair_ap 甚至有 `DEBUG_SHORT_A` 专门测 383 字节的 A），所以按最小长度实现。但没有真机证据证明 HomePod 在 A 为 383 字节时也接受。
3. **`latencyMin` 是否真的驱动 HomePod 的缓冲**：owntone 的注释是推测（"don't seem to be used…"），无权威文档。压低延迟必须真机 A/B 测。
4. **HomePod 端的实际延迟下限**：250 ms 这个数字来自 shairport-sync 对 AirPort Express `Audio-Latency` 头的猜测，HomePod 2 代未必相同。
5. **`RECORD` 响应里的 `Audio-Latency` 头**：owntone 会读（`raop.c:3436-3441`），pyatv 完全忽略。HomePod 是否返回、返回什么值，未验证——如果返回了，那是设备自报的延迟，值得抓来看。
6. **服务器证明 M2 的校验**：pyatv 的校验是空操作，我们若要自校验，其 padding 口径（A 用最小长度）只有源码依据、无真机验证。
7. **`streamConnectionID` 的类型**：pyatv 传 Python int（bplist integer，随机 u32 可能被编码成 8 字节 int）。HomePod 是否对宽度敏感未验证。
8. **零长度 TLV 项**：pyatv 的 `write_tlv` 会静默跳过零长度值。本流程用不到，但若将来发 `Method` 为空之类会踩。
9. 本报告全部结论来自**源码阅读**，未在 192.168.1.120 上做过任何实际握手。
