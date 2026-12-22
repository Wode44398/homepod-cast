using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Crypto;

public class Srp6aException(string message) : Exception(message);

/// <summary>
/// SRP-6a 客户端（HAP 瞬态配对用）：RFC 5054 3072 位群、g=5、SHA-512、
/// 用户名 <c>Pair-Setup</c>、密码 = 固定 PIN <c>3939</c>。
///
/// **实现基准是 srptools**（pyatv 用的那个库），不是教科书 SRP-6a。srptools 有几处
/// 非标准行为，必须逐字节照抄，否则证明对不上而配对静默失败：
///
/// <list type="number">
/// <item>它的 hash() 把整数参数按**最小长度**大端编码（'%x' 补到偶数位再 unhexlify），
///   **不**补齐到 N 的长度。只有显式调用 pad() 的两处（k 里的 g、u 里的 A 和 B）才是 384 字节。</item>
/// <item>因此 <c>K = H(S)</c> 里的 S 是最小编码，<c>M1</c>/<c>HAMK</c> 里的 A、B 也是最小编码 ——
///   与"一律按 384B 大端"的说法相反。</item>
/// <item>会话密钥对外是 **hex 字符串**（<c>hex_from(_key)</c>），所以很容易误以为 HKDF 的 IKM
///   是那 128 字节 ASCII —— 其实 pyatv 每个使用点都先 unhexlify 回 64 字节原始摘要。
///   见 <see cref="SessionKeyForHkdf"/>。</item>
/// </list>
///
/// 全部口径已在真机 HomePod 2 代上做过 A/B 对照并跑了 300 轮压测
/// （<c>docs/research/probe-realdevice.md</c> §4.1/§4.3/§4.4）：
/// <list type="bullet">
/// <item>只有 <c>k = H(N‖PAD(g))</c> 与 <c>u = H(PAD(A)‖PAD(B))</c> 补齐到 384；</item>
/// <item><c>K = H(minb(S))</c>，S 带前导零也照算（压测命中 2 次，全过）；</item>
/// <item>M1/HAMK 里的 A、B 一律用**线上原始字节**，不做任何规范化。</item>
/// </list>
/// </summary>
public sealed class Srp6a
{
    /// <summary>N 的字节长度（3072 位）。A/B 在 u 的计算里按这个长度左补零。</summary>
    public const int NLengthBytes = 384;

    public const string Username = "Pair-Setup";
    public const string TransientPin = "3939";

    /// <summary>RFC 5054 §2 的 3072 位素数。</summary>
    private const string PrimeHex =
        "ffffffffffffffffc90fdaa22168c234c4c6628b80dc1cd129024e088a67cc74" +
        "020bbea63b139b22514a08798e3404ddef9519b3cd3a431b302b0a6df25f1437" +
        "4fe1356d6d51c245e485b576625e7ec6f44c42e9a637ed6b0bff5cb6f406b7ed" +
        "ee386bfb5a899fa5ae9f24117c4b1fe649286651ece45b3dc2007cb8a163bf05" +
        "98da48361c55d39a69163fa8fd24cf5f83655d23dca3ad961c62f356208552bb" +
        "9ed529077096966d670c354e4abc9804f1746c08ca18217c32905e462e36ce3b" +
        "e39e772c180e86039b2783a2ec07a28fb5c55df06f4c52c9de2bcbf695581718" +
        "3995497cea956ae515d2261898fa051015728e5a8aaac42dad33170d04507a33" +
        "a85521abdf1cba64ecfb850458dbef0a8aea71575d060c7db3970f85a6e1e4c7" +
        "abf5ae8cdb0933d71e8c94e04a25619dcee3d2261ad2ee6bf12ffa06d98a0864" +
        "d87602733ec86a64521f2b18177b200cbbe117577a615d6c770988c0bad946e2" +
        "08e24fa074e5ab3143db5bfce0fd108e4b82d120a93ad2caffffffffffffffff";

    public static readonly BigInteger N = ByteOps.FromHex(PrimeHex).ToUnsignedBigInteger();
    public static readonly BigInteger G = new(5);

    /// <summary>k = H(N ‖ PAD(g))</summary>
    private static readonly BigInteger Multiplier =
        Hash(Minimal(N), Pad(G)).ToUnsignedBigInteger();

    private readonly string _password;
    private readonly BigInteger _clientPrivate;
    private readonly BigInteger _clientPublic;

    /// <summary>
    /// A 的**上线字节**。整个类里只有这一份 A 的字节表示：既发给设备，也参与 M1/HAMK 的哈希。
    /// 见 <see cref="ClientPublicKey"/> 上的说明 —— 这两处用不同字节串是安卓版的真 bug。
    /// </summary>
    private readonly byte[] _clientPublicWire;

    private byte[]? _sessionKey;
    private byte[]? _clientProof;
    private byte[]? _expectedServerProof;

    /// <param name="password">瞬态配对固定是 <see cref="TransientPin"/>；将来支持带密码的设备时传用户输入的 PIN。</param>
    /// <param name="clientPrivate">固定私钥，仅供测试对向量用；生产留空即随机取。</param>
    public Srp6a(string password = TransientPin, byte[]? clientPrivate = null)
    {
        _password = password;

        do
        {
            _clientPrivate = (clientPrivate ?? RandomNumberGenerator.GetBytes(32)).ToUnsignedBigInteger();
        }
        while (clientPrivate is null && _clientPrivate.IsZero);

        _clientPublic = BigInteger.ModPow(G, _clientPrivate, N);
        _clientPublicWire = Minimal(_clientPublic);
    }

    /// <summary>
    /// A = g^a mod N 的上线字节（TLV PublicKey），**最小长度大端**（正常 384 字节，
    /// A 恰好有前导零时 383）。
    ///
    /// 真机 A/B 实测（`docs/research/probe-realdevice.md` §4.3）：Apple 的 HAP 服务器
    /// **直接拿收到的 A 字节串参与 M1 计算，不做任何规范化**。所以：
    /// <list type="bullet">
    /// <item>线上 383 + 哈希 383 → ✅</item>
    /// <item>线上 384 + 哈希 384 → ✅</item>
    /// <item>两者混用 → ❌ <c>TLV Error 0x02 Authentication</c></item>
    /// </list>
    /// 安卓版正是混用的（上线 <c>pad(384)</c>、M1 里却用最小长度），约 1/256 会话必挂。
    /// 这里全程只用 <see cref="_clientPublicWire"/> 这一份字节，从结构上杜绝这种分叉。
    /// </summary>
    public byte[] ClientPublicKey => _clientPublicWire;

    /// <summary>K：SRP 会话密钥（SHA-512 摘要，64 字节）。<see cref="ProcessChallenge"/> 之后可用。</summary>
    public byte[] SessionKey => _sessionKey
        ?? throw new InvalidOperationException(Msg.T("还没处理服务器挑战，会话密钥不存在", "The server challenge has not been processed; no session key"));

    /// <summary>
    /// 送进 HKDF 的 IKM = **K 的 64 字节原始摘要**（就是 <see cref="SessionKey"/> 本身）。
    ///
    /// 这里有个极易搞反的坑：srptools 的 <c>session.key</c> 属性返回的是 **hex 字符串**
    /// （<c>hex_from(self._key)</c>），于是很容易以为 pyatv 把这 128 字节 ASCII 当成了 IKM。
    /// 实际 pyatv 每个使用点都先还原回原始字节 ——
    /// <c>pyatv/protocols/airplay/auth/hap_transient.py:95</c>：
    /// <code>shared = binascii.unhexlify(self.srp.shared_key)
    /// output_key = hkdf_expand(salt, output_info, shared)</code>
    ///
    /// **真机 A/B 已判决**（`docs/research/probe-realdevice.md` §4.1）：改用 128 字节
    /// hex ASCII 后，HomePod 在收到**第一个加密 RTSP 帧**时就直接关掉 TCP 连接。
    /// 所以这里不留开关 —— 留一个只会有人去翻它。安卓版默认走的正是错的那条。
    /// </summary>
    public byte[] SessionKeyForHkdf => SessionKey;

    /// <summary>M1：客户端证明，随 A 一起在 M3 里发出。</summary>
    public byte[] ClientProof => _clientProof
        ?? throw new InvalidOperationException(Msg.T("还没处理服务器挑战，客户端证明不存在", "The server challenge has not been processed; no client proof"));

    /// <summary>
    /// 服务器应当回的证明 H(A ‖ M1 ‖ K)。pyatv 不校验 M4，但我们校验 ——
    /// 校验通过才说明双方真的算出了同一把 K，能把"配上了但后面全是乱码"提前暴露出来。
    /// </summary>
    public byte[] ExpectedServerProof => _expectedServerProof
        ?? throw new InvalidOperationException(Msg.T("还没处理服务器挑战", "The server challenge has not been processed"));

    /// <summary>
    /// 处理 M2（salt + 服务器公钥 B），算出 K、M1、期望的服务器证明。返回 M1。
    /// </summary>
    public byte[] ProcessChallenge(byte[] salt, byte[] serverPublicKey)
    {
        BigInteger b = serverPublicKey.ToUnsignedBigInteger();
        if ((b % N).IsZero)
            throw new Srp6aException(Msg.T("服务器公钥非法：B % N 为 0", "Invalid server public key: B % N is 0"));

        // x = H(salt ‖ H(I ":" P))；salt 用收到的原始字节，不补零也不去零【真机已验】
        byte[] innerHash = Hash(Encoding.UTF8.GetBytes($"{Username}:{_password}"));
        BigInteger x = Hash(salt, innerHash).ToUnsignedBigInteger();

        // u = H(PAD(A) ‖ PAD(B))：只有这里（和 k 里的 g）补齐到 384【真机已验】
        BigInteger u = Hash(Pad(_clientPublic), Pad(b)).ToUnsignedBigInteger();

        // S = (B − k·g^x)^(a + u·x) mod N
        BigInteger v = BigInteger.ModPow(G, x, N);
        BigInteger s = ByteOps.ModPowPositive(b - Multiplier * v, _clientPrivate + u * x, N);

        // K = H(minb(S))：S 用最小编码，前导零丢掉。
        // 300 轮真机压测里命中过 2 次 S 带前导零（minb=383）的会话，全部正常通过 ——
        // 所以这不是需要规避的边界，照算即可。
        _sessionKey = Hash(Minimal(s));

        // M1 = H( (H(N) XOR H(g)) ‖ H(I) ‖ salt ‖ A ‖ B ‖ K )
        //
        // A 用**上线的那一份字节**，B 用**收到的那一份字节** —— 服务器就是拿线上字节串直接
        // 参与计算、不做规范化，所以我们这边也必须逐字节照搬，任何"顺手规范化"都会导致
        // TLV Error 0x02（详见 ClientPublicKey 的注释与 probe-realdevice.md §4.3）。
        byte[] groupXor = ByteOps.Xor(Hash(Minimal(N)), Hash(Minimal(G)));
        _clientProof = Hash(
            Minimal(groupXor.ToUnsignedBigInteger()),
            Hash(Encoding.UTF8.GetBytes(Username)),
            salt,
            _clientPublicWire,
            serverPublicKey,
            _sessionKey);

        _expectedServerProof = Hash(_clientPublicWire, _clientProof, _sessionKey);
        return _clientProof;
    }

    /// <summary>定时安全地校验服务器在 M4 里回的证明。</summary>
    public bool VerifyServerProof(ReadOnlySpan<byte> serverProof) =>
        ByteOps.FixedTimeEquals(ExpectedServerProof, serverProof);

    // ---------------------------------------------------------------- 编码约定

    /// <summary>
    /// srptools 的 <c>int_to_bytes</c>：'%x' 得到 hex（奇数位补前导 0）再 unhexlify，
    /// 也就是**最小长度**大端编码，不补齐到 N 的长度。
    /// </summary>
    internal static byte[] Minimal(BigInteger value) =>
        value.IsZero ? [0] : value.ToByteArray(isUnsigned: true, isBigEndian: true);

    /// <summary>srptools 的 <c>pad()</c>：左补零到 N 的字节长度。</summary>
    internal static byte[] Pad(BigInteger value) => value.ToFixedBigEndian(NLengthBytes);

    private static byte[] Hash(params byte[][] parts) => SHA512.HashData(ByteOps.Concat(parts));
}
