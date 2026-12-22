# JVM 移植陷阱探针

安卓版是 Kotlin/JVM，而协议实现里有一批规则依赖**精确的字节口径**。
C# 有 `BigInteger(bytes, isUnsigned: true, isBigEndian: true)` 和 `ulong`，
JVM 两个都没有 —— 同一份逻辑照抄过去会静默出错。

跑一次（需要 JDK 11+，单文件源码启动）：

```bash
java tools/jvm-traps/BiProbe.java
```

本机实测输出（JDK 26，2026-09-08）：

| # | 现象 | 数字 |
|---|---|---|
| 1 | `BigInteger(1, raw).toByteArray()`，raw 最高位为 1 | 返回 **385** 字节（多一个 `00` 符号字节），原始是 384 |
| 1b | `BigInteger(raw)`（不给 signum） | 被解释成**负数** |
| 2 | 同上，raw 带 2 字节前导零 | 返回 **382** 字节，前导零被吃掉 |
| 3 | `(byte)0xD2 == 0x52` | `false`；`(b and 0x7F) == 0x52` 才是 `true`；`b.toInt()` 是 `-46` 不是 `210` |
| 4 | `(ntp shr 16) * 44100`，ntp 最高位为 1 | 溢出成负数 `-1133096145769305900`，正确值是 `11279950327170623700` |

## 每条对应的协议规则

1 / 1b / 2 → **SRP 的「上线什么字节、哈希就用什么字节」**（`docs/research/probe-realdevice.md` §4.3）。
   Apple 的服务器拿收到的 A/B 字节串**原样**算 M1，不做规范化。
   所以 Kotlin 里**绝不能**用 `toByteArray()` 的结果直接上线或哈希 ——
   必须自己做定长左补零到 384，并且**同一份 ByteArray 既上线又哈希**。
   B 更要命：设备发来的是 384 字节原始串，必须原样哈希，不能过一遍 BigInteger 再转回来。

3 → **timing 请求的 `[1]` 是 `0xD2`**，判定必须写 `(data[1].toInt() and 0x7F) == 0x52`。
   抄成 `data[1] == 0x52` 在 C# 里就错，在 Kotlin 里因为 ByteArray 有符号而错得更隐蔽。
   同类还有重传判定 `data[1] and 0x7F == 0x55`。

4 → **`ntp2ts` 里 `(ntp>>16)*44100` 逼近 2^63**。Kotlin 用 `ULong` 可以
   （ULong 上限 1.8e19 > 1.13e19），或者用 `BigInteger`。注意光把 `shr` 换成 `ushr`
   不够 —— 乘法本身还会溢出。
