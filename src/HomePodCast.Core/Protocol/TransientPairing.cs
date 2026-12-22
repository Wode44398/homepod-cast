using HomePodCast.Core.Crypto;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Protocol;

/// <summary>配对失败。<see cref="TlvErrorCode"/> 非空时是设备明确回的 TLV Error。</summary>
public sealed class PairingException(string message, int statusCode = 0, TlvError? tlvError = null)
    : IOException(message)
{
    public int StatusCode { get; } = statusCode;
    public TlvError? TlvErrorCode { get; } = tlvError;
}

/// <summary>
/// 配对产物。<see cref="HkdfIkm"/> 要往外传，事件通道还要拿它派生 Events 密钥、
/// SETUP #2 还要拿它派生 shk。
/// </summary>
public sealed record PairingResult(byte[] WriteKey, byte[] ReadKey, byte[] SessionKey, byte[] HkdfIkm);

/// <summary>
/// HAP 瞬态配对（修正表 §A + §B），跑在**尚未加密**的那条 TCP 上；
/// 配对完成后同一条连接切成 HAP 封帧给 RTSP 用。
///
/// 只有 M1→M2→M3→M4 四步，**没有 M5/M6，没有 pair-verify**，所以完全不需要
/// X25519/Ed25519（HomePod 的 feature bit 43/48 都置位，支持瞬态配对，§H8）。
///
/// 三个 POST 全部走 <b><c>HTTP/1.1</c></b>（§A9），头也和 RTSP 那套不同：
/// <code>
/// POST &lt;path&gt; HTTP/1.1
/// [Content-Length: n]                 ← 有 body 才发
/// User-Agent: AirPlay/320.20          ← 注意不是 RTSP 用的 550.10
/// Connection: keep-alive
/// X-Apple-HKP: 4
/// Content-Type: application/octet-stream
/// </code>
///
/// 密钥派生（§A1，全项目最容易抄错的一处）：
/// <c>IKM = SRP 会话密钥 K 的 64 字节原始摘要</c>，**不是它的 hex ASCII**。
/// 抄成 hex 不会报任何错，配对照样"成功"，但之后每一帧都用错密钥 —— 表现为连上就断。
/// </summary>
public sealed class TransientPairing
{
    public const string PairPinStartPath = "/pair-pin-start";
    public const string PairSetupPath = "/pair-setup";
    public const string PairingUserAgent = "AirPlay/320.20";

    /// <summary>TLV Flags(0x13) 的值：TransientPairing。</summary>
    public const byte FlagTransient = 0x10;

    private const byte MethodPairSetup = 0x00;
    private const byte SeqM1 = 0x01;
    private const byte SeqM3 = 0x03;

    private readonly IByteTransport _transport;
    private readonly string _pin;
    private readonly Func<string, Srp6a> _srpFactory;
    private readonly Action<string>? _log;

    public TransientPairing(
        Stream input, Stream output, string pin = Srp6a.TransientPin,
        Func<string, Srp6a>? srpFactory = null, Action<string>? log = null)
        : this(new PlainTransport(input, output), pin, srpFactory, log)
    {
    }

    public TransientPairing(
        IByteTransport transport, string pin = Srp6a.TransientPin,
        Func<string, Srp6a>? srpFactory = null, Action<string>? log = null)
    {
        _transport = transport;
        _pin = pin;
        _srpFactory = srpFactory ?? (p => new Srp6a(p));
        _log = log;
    }

    /// <summary>
    /// 服务器证明是否校验通过（M4 没带证明时为 null）。pyatv 从不校验，本类校验但**不中断** ——
    /// 要不要把它变成硬门槛由 <see cref="RaopSessionOptions.AbortOnServerProofMismatch"/> 决定。
    /// </summary>
    public bool? ServerProofVerified { get; private set; }

    /// <summary>
    /// 跑完一次完整配对，返回控制通道的收发密钥。
    ///
    /// <b>这里曾经有一圈"撞上 SRP 编码歧义就换私钥重试 3 次"的逻辑，已经删掉。</b>
    /// 那圈重试是防"S 或 A 带前导零时最小编码与补齐口径不等价"（约 1/256）的保险，
    /// 而真机把这个问题彻底解掉了（<c>probe-realdevice.md</c> §4.3 / §4.4）：
    /// 服务器直接拿收到的字节串参与计算、不做规范化，只要我们"上线什么字节、哈希就用什么字节"
    /// 就永远自洽；300 轮压测里命中过 2 次 S 带前导零的会话，全部正常通过。
    /// <see cref="Srp6a"/> 现在也不再抛那个异常了。
    /// </summary>
    public PairingResult Pair()
    {
        // ── 步骤 1：POST /pair-pin-start（无 body）
        // body 为 None ⇒ 一个 Content-Length 都不发（§A5/§D3）
        HttpMessage started = Post(PairPinStartPath, null);
        if (!started.IsSuccess)
            throw new PairingException(
                Msg.T($"{PairPinStartPath} 返回 {started.StatusCode} {started.ReasonPhrase}", $"{PairPinStartPath} returned {started.StatusCode} {started.ReasonPhrase}"), started.StatusCode);

        // ── 步骤 2：M1 —— Method=0x00, SeqNo=0x01, Flags=0x10
        byte[] m1 = Tlv8.Encode(
            Tlv8.Byte(TlvType.Method, MethodPairSetup),
            Tlv8.Byte(TlvType.SeqNo, SeqM1),
            Tlv8.Byte(TlvType.Flags, FlagTransient));

        HttpMessage m2Response = Post(PairSetupPath, m1);
        Dictionary<byte, byte[]> m2 = ParseTlvResponse(m2Response, "M2");

        byte[] salt = m2.Require(TlvType.Salt, "SRP salt");
        byte[] serverPublic = m2.Require(TlvType.PublicKey, Msg.T("SRP 服务器公钥 B", "the SRP server public key B"));

        // ── 步骤 3：算 M1 证明
        Srp6a srp = _srpFactory(_pin);
        byte[] proof = srp.ProcessChallenge(salt, serverPublic);

        byte[] m3 = Tlv8.Encode(
            Tlv8.Byte(TlvType.SeqNo, SeqM3),
            (TlvType.PublicKey, srp.ClientPublicKey),
            (TlvType.Proof, proof));

        HttpMessage m4Response = Post(PairSetupPath, m3);
        Dictionary<byte, byte[]> m4 = ParseTlvResponse(m4Response, "M4");

        // ── 步骤 4：校验服务器证明。
        // pyatv 完全不读 M4（`verify_credentials` 直接 return True），我们读并校验 ——
        // 校验通过说明双方真的算出了同一把 K，能把"密钥算错"从"连上后神秘失败"
        // 提前暴露成"配对期就有日志"。但**失败不中断**：我们没有真机验证过
        // srptools 的 padding 口径（修正表 §5 第 6 条），不敢拿它当硬门槛。
        if (m4.TryGetValue(TlvType.Proof, out byte[]? serverProof))
        {
            ServerProofVerified = srp.VerifyServerProof(serverProof);
            if (ServerProofVerified == false)
                _log?.Invoke(
                    Msg.T("警告：服务器证明 M2 校验不通过（pyatv 从不校验，故不中断）。", "Warning: the server proof M2 does not match (pyatv never checks it, so pairing continues). ")
                    + Msg.T($"期望 {srp.ExpectedServerProof.ToHex()[..16]}…，收到 {serverProof.ToHex()[..Math.Min(16, serverProof.Length * 2)]}…", $"Expected {srp.ExpectedServerProof.ToHex()[..16]}…, got {serverProof.ToHex()[..Math.Min(16, serverProof.Length * 2)]}…")
                    + Msg.T(" —— 若后续 RTSP 响应解不开，第一个怀疑对象就是 SRP 的 padding 口径", "; if later RTSP responses cannot be decrypted, check the SRP padding first"));
        }
        else
        {
            ServerProofVerified = null;
            _log?.Invoke(Msg.T("M4 里没有服务器证明（pyatv 也不读），跳过校验", "M4 carries no server proof (pyatv does not read it either), check skipped"));
        }

        byte[] ikm = srp.SessionKeyForHkdf;
        return new PairingResult(
            WriteKey: HkdfSha512.Derive(ikm, HkdfSha512.ControlSalt, HkdfSha512.ControlWriteInfo),
            ReadKey: HkdfSha512.Derive(ikm, HkdfSha512.ControlSalt, HkdfSha512.ControlReadInfo),
            SessionKey: srp.SessionKey,
            HkdfIkm: ikm);
    }

    private HttpMessage Post(string path, byte[]? body)
    {
        var headers = new HttpHeaders();
        headers.Add("User-Agent", PairingUserAgent);
        headers.Add("Connection", "keep-alive");
        headers.Add("X-Apple-HKP", "4"); // pyatv 传的是 int 4，序列化出来就是 "4"
        headers.Add("Content-Type", RtspClient.OctetStreamContentType);

        _transport.Write(HttpSerializer.SerializeRequest(
            "POST", path, HttpSerializer.HttpProtocol,
            userAgent: null, contentType: null, headers: headers, body: body));

        HttpMessage response = HttpSerializer.Read(_transport.ReadExactly);
        if (response.IsRequest)
            throw new PairingException(Msg.T($"配对期间收到了一条请求而不是响应：{response.Method} {response.Uri}", $"Received a request instead of a response while pairing: {response.Method} {response.Uri}"));
        return response;
    }

    private static Dictionary<byte, byte[]> ParseTlvResponse(HttpMessage response, string step)
    {
        if (!response.IsSuccess)
            throw new PairingException(
                Msg.T($"{step} 返回 {response.StatusCode} {response.ReasonPhrase}", $"{step} returned {response.StatusCode} {response.ReasonPhrase}"), response.StatusCode);

        Dictionary<byte, byte[]> tlv = Tlv8.Decode(response.Body);

        TlvError? error = tlv.GetError();
        if (error is not null)
            throw new PairingException(Msg.T($"{step} 返回配对错误：{Describe(error.Value, tlv)}", $"{step} returned a pairing error: {Describe(error.Value, tlv)}"), 200, error);

        return tlv;
    }

    /// <summary>把 TLV Error 翻成人话 —— 排障时最想看到的就是这一行。</summary>
    internal static string Describe(TlvError error, Dictionary<byte, byte[]>? tlv = null)
    {
        string text = error switch
        {
            TlvError.Unknown => Msg.T("0x01 未知错误", "0x01 unknown error"),
            TlvError.Authentication => Msg.T("0x02 认证失败（PIN 不对，或 SRP 证明算错 —— 先查 padding 口径与 IKM）", "0x02 pairing rejected (wrong PIN or SRP proof; check the padding and IKM first)"),
            TlvError.Backoff => Msg.T("0x03 要求退避（短时间内试得太频繁，等一会儿再连）", "0x03 too many attempts in a short time, wait a moment before reconnecting"),
            TlvError.MaxPeers => Msg.T("0x04 配对方数量已达上限", "0x04 the maximum number of paired devices was reached"),
            TlvError.MaxTries => Msg.T("0x05 尝试次数已达上限", "0x05 the maximum number of attempts was reached"),
            TlvError.Unavailable => Msg.T("0x06 设备当前不可配对（多半是被别的发送端占着）", "0x06 the device cannot be paired now (probably in use by another sender)"),
            TlvError.Busy => Msg.T("0x07 设备忙，稍后重试", "0x07 the device is occupied, try again later"),
            _ => Msg.T($"0x{(byte)error:X2} 未定义的错误码", $"0x{(byte)error:X2} undefined error code"),
        };

        if (error == TlvError.Backoff && tlv is not null &&
            tlv.TryGetValue(TlvType.BackOff, out byte[]? backoff) && backoff.Length > 0)
        {
            // BackOff 是小端整数，单位秒
            ulong seconds = 0;
            for (int i = backoff.Length - 1; i >= 0; i--) seconds = (seconds << 8) | backoff[i];
            text += Msg.T($"，设备建议等待 {seconds} 秒", $", the device suggests waiting {seconds} s");
        }

        return text;
    }
}
