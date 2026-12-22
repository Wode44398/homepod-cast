using System.Security.Cryptography;
using System.Text;

namespace HomePodCast.Core.Crypto;

/// <summary>
/// RFC 5869 HKDF-SHA512（规格 §2 第 7 步）。
///
/// 直接用 .NET 内置的 <see cref="System.Security.Cryptography.HKDF"/>（已按 RFC 5869 实现，
/// 空 salt 会按 HashLen 个零字节处理），这里只是把 salt/info 的字符串约定收在一处，
/// 免得调用点手抖打错 "Control-Salt" 这种拼写 —— 拼错不会报错，只会静默配不上对。
/// </summary>
public static class HkdfSha512
{
    private const int HashLength = 64;

    // 控制通道（RTSP 走的那条 TCP）
    public const string ControlSalt = "Control-Salt";
    public const string ControlWriteInfo = "Control-Write-Encryption-Key";
    public const string ControlReadInfo = "Control-Read-Encryption-Key";

    // 事件通道（我们主动连出去的"反向"连接，读写方向与控制通道相反）
    public const string EventsSalt = "Events-Salt";
    public const string EventsWriteInfo = "Events-Write-Encryption-Key";
    public const string EventsReadInfo = "Events-Read-Encryption-Key";

    /// <summary>ChaCha20 密钥长度。HKDF 输出必须正好 32 字节。</summary>
    public const int KeyLength = 32;

    public static byte[] Extract(byte[] salt, byte[] ikm) =>
        HKDF.Extract(HashAlgorithmName.SHA512, ikm, salt.Length == 0 ? new byte[HashLength] : salt);

    public static byte[] Expand(byte[] prk, byte[] info, int length) =>
        HKDF.Expand(HashAlgorithmName.SHA512, prk, length, info);

    public static byte[] Derive(byte[] ikm, byte[] salt, byte[] info, int length = KeyLength) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA512, ikm, length, salt, info);

    public static byte[] Derive(byte[] ikm, string salt, string info, int length = KeyLength) =>
        Derive(ikm, Encoding.ASCII.GetBytes(salt), Encoding.ASCII.GetBytes(info), length);
}
