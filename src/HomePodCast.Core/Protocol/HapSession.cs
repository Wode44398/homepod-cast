using System.Security.Cryptography;
using HomePodCast.Core.Crypto;
using HomePodCast.Core.Util;

namespace HomePodCast.Core.Protocol;

/// <summary>
/// HAP 加密封帧（修正表 §C，对应 pyatv <c>auth/hap_session.py</c>）。
///
/// **作用在整条 TCP 字节流上，不是按 RTSP 消息**（§A8）：配对完成后同一条 TCP 上的
/// 每一个字节都过这一层，一条 RTSP 消息可能横跨若干帧，一帧也可能装下多条消息的碎片。
///
/// <code>
/// 一帧：
///   [0..1]        明文长度 u16 **小端**
///   [2..2+len-1]  密文
///   [..+16]       Poly1305 tag
/// AAD = 上面那 2 个长度字节本身
/// nonce = 00 00 00 00 ‖ 帧计数器 u64 LE
/// </code>
///
/// **收发各一把密钥、各一个 u64 计数器，都从 0 起、每帧 +1、跨帧连续**（§C3）。
/// 一条 2500 字节的消息拆 3 帧就把发送计数器推进 3，绝不能"每条消息重置"。
/// 计数器一旦与对端错开，之后每一帧都解不开 —— 联调时"配对成功但第一个 RTSP 响应解不开"
/// 99% 是这里（比如把某个请求重发了一次）。
///
/// 单帧明文上限 1024（HAP 规范 §5.2.2），超了分帧。
/// </summary>
public sealed class HapSession : IDisposable
{
    /// <summary>单帧明文上限，HAP Release R1 §5.2.2 规定。</summary>
    public const int MaxFramePlaintext = 1024;

    private const int LengthPrefixBytes = 2;
    private const int TagBytes = HapCrypto.TagSize;

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly HapCrypto _writeCipher;
    private readonly HapCrypto _readCipher;

    private readonly Lock _writeLock = new();
    private readonly Lock _readLock = new();

    private ulong _writeCounter;
    private ulong _readCounter;

    /// <summary>还没凑齐一帧的密文。</summary>
    private readonly ByteQueue _encryptedBuffer = new();

    /// <summary>已解出但调用方还没取走的明文。</summary>
    private readonly ByteQueue _plaintextBuffer = new();

    private readonly byte[] _readChunk = new byte[8192];
    private bool _disposed;

    /// <param name="writeKey">我们发送方向的密钥（控制通道 = Control-Write，事件通道 = Events-Read）。</param>
    /// <param name="readKey">我们接收方向的密钥（控制通道 = Control-Read，事件通道 = Events-Write）。</param>
    public HapSession(Stream input, Stream output, byte[] writeKey, byte[] readKey)
    {
        _input = input;
        _output = output;
        _writeCipher = new HapCrypto(writeKey);
        _readCipher = new HapCrypto(readKey);
    }

    /// <summary>已发出的帧数（= 下一帧要用的计数器）。诊断/单测用。</summary>
    public ulong WriteCounter { get { lock (_writeLock) return _writeCounter; } }

    /// <summary>已收下的帧数。</summary>
    public ulong ReadCounter { get { lock (_readLock) return _readCounter; } }

    /// <summary>把一条消息封成 1..N 帧写出去。空消息也会写出一个长度为 0 的帧。</summary>
    public void Write(ReadOnlySpan<byte> message)
    {
        lock (_writeLock)
        {
            int offset = 0;
            do
            {
                int chunk = Math.Min(MaxFramePlaintext, message.Length - offset);
                _output.Write(EncryptFrame(message.Slice(offset, chunk)));
                offset += chunk;
            }
            while (offset < message.Length);

            _output.Flush();
        }
    }

    /// <summary>
    /// 只封帧不写出（单测和"先攒后发"的场景用）。
    /// 每调一次推进一次发送计数器，所以顺序不能乱。
    /// </summary>
    internal byte[] EncryptFrame(ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.Length > MaxFramePlaintext)
            throw new ArgumentException(
                Msg.T($"单帧明文不能超过 {MaxFramePlaintext} 字节，收到 {plaintext.Length}", $"A frame cannot carry more than {MaxFramePlaintext} bytes of plaintext, got {plaintext.Length}"), nameof(plaintext));

        byte[] frame = new byte[LengthPrefixBytes + plaintext.Length + TagBytes];
        // 长度前缀是**小端**，而协议里其它多字节整数都是大端 —— 这里最容易顺手写成大端
        ByteOps.WriteUInt16LE(frame, (ushort)plaintext.Length);

        byte[] sealedPayload = _writeCipher.Encrypt(
            plaintext, _writeCounter, frame.AsSpan(0, LengthPrefixBytes));
        sealedPayload.CopyTo(frame, LengthPrefixBytes);

        _writeCounter++;
        return frame;
    }

    /// <summary>读满 <paramref name="count"/> 字节明文，跨帧重组。</summary>
    public byte[] ReadExactly(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return [];

        lock (_readLock)
        {
            while (_plaintextBuffer.Count < count)
            {
                int read = _input.Read(_readChunk, 0, _readChunk.Length);
                if (read <= 0)
                    throw new EndOfStreamException(
                        Msg.T($"HAP 连接在还差 {count - _plaintextBuffer.Count} 字节明文时断开", $"The HAP connection closed with {count - _plaintextBuffer.Count} bytes of plaintext missing"));
                Feed(_readChunk.AsSpan(0, read));
            }

            return _plaintextBuffer.Take(count);
        }
    }

    /// <summary>读一帧的明文（至少读到有数据为止）。事件通道那种"一帧一消息"的场景用。</summary>
    public byte[] ReadMessage()
    {
        lock (_readLock)
        {
            while (_plaintextBuffer.Count == 0)
            {
                int read = _input.Read(_readChunk, 0, _readChunk.Length);
                if (read <= 0) throw new EndOfStreamException(Msg.T("HAP 连接已断开", "The HAP connection was closed"));
                Feed(_readChunk.AsSpan(0, read));
            }

            return _plaintextBuffer.Take(_plaintextBuffer.Count);
        }
    }

    /// <summary>
    /// 喂入刚从 socket 读到的密文字节，把能解的帧全解出来放进明文缓冲。
    ///
    /// **必须显式判断"缓冲区不足 2 字节就等"**：pyatv 那里是
    /// <c>while self._encrypted_data:</c> 然后直接切 <c>[0:2]</c>，只有 1 字节时
    /// <c>int.from_bytes</c> 会算出一个错误的长度（不崩，但要等下一轮才自愈）。
    /// 别照抄（修正表 §C5）。
    /// </summary>
    internal void Feed(ReadOnlySpan<byte> encrypted)
    {
        _encryptedBuffer.Append(encrypted);
        Span<byte> lengthPrefix = stackalloc byte[LengthPrefixBytes];

        while (true)
        {
            if (_encryptedBuffer.Count < LengthPrefixBytes) return; // ← §C5 说的那个显式判断

            _encryptedBuffer.Peek(lengthPrefix);
            int plaintextLength = ByteOps.ReadUInt16LE(lengthPrefix);

            int frameLength = LengthPrefixBytes + plaintextLength + TagBytes;
            if (_encryptedBuffer.Count < frameLength) return;

            byte[] frame = _encryptedBuffer.Take(frameLength);
            byte[] plaintext;
            try
            {
                plaintext = _readCipher.Decrypt(
                    frame.AsSpan(LengthPrefixBytes),
                    _readCounter,
                    frame.AsSpan(0, LengthPrefixBytes));
            }
            catch (CryptographicException ex)
            {
                // 包成 IOException：调用方（RTSP/事件通道）统一按"连接坏了"处理
                throw new IOException(
                    Msg.T($"HAP 第 {_readCounter} 帧解密失败（tag 不符）—— 多半是收发计数器错位或密钥方向反了", $"HAP frame {_readCounter} could not be decrypted (tag mismatch); probably misaligned counters or swapped keys"), ex);
            }

            _readCounter++;
            _plaintextBuffer.Append(plaintext);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writeCipher.Dispose();
        _readCipher.Dispose();
    }

    /// <summary>
    /// 先进先出的字节缓冲。
    ///
    /// 不要用"每次 ToArray() 再 CopyOfRange"的写法：RTSP 逐字节读响应行，
    /// 一个几 KB 的 SETUP 响应会触发几千次全量拷贝（安卓版就是 O(n²)）。
    /// 这里是环形数组，取走是 O(取走长度)。
    /// </summary>
    private sealed class ByteQueue
    {
        private byte[] _buffer = new byte[4096];
        private int _head;
        private int _count;

        public int Count => _count;

        public void Append(ReadOnlySpan<byte> data)
        {
            EnsureCapacity(_count + data.Length);
            int tail = (_head + _count) % _buffer.Length;
            int firstChunk = Math.Min(data.Length, _buffer.Length - tail);
            data[..firstChunk].CopyTo(_buffer.AsSpan(tail));
            if (firstChunk < data.Length)
                data[firstChunk..].CopyTo(_buffer.AsSpan(0));
            _count += data.Length;
        }

        public void Peek(Span<byte> destination)
        {
            if (destination.Length > _count)
                throw new InvalidOperationException(Msg.T("缓冲区里的字节不够 Peek", "Not enough buffered bytes to peek"));
            int firstChunk = Math.Min(destination.Length, _buffer.Length - _head);
            _buffer.AsSpan(_head, firstChunk).CopyTo(destination);
            if (firstChunk < destination.Length)
                _buffer.AsSpan(0, destination.Length - firstChunk).CopyTo(destination[firstChunk..]);
        }

        public byte[] Take(int count)
        {
            byte[] result = new byte[count];
            Peek(result);
            _head = (_head + count) % _buffer.Length;
            _count -= count;
            if (_count == 0) _head = 0;
            return result;
        }

        private void EnsureCapacity(int required)
        {
            if (required <= _buffer.Length) return;
            int capacity = _buffer.Length;
            while (capacity < required) capacity *= 2;

            byte[] grown = new byte[capacity];
            int firstChunk = Math.Min(_count, _buffer.Length - _head);
            _buffer.AsSpan(_head, firstChunk).CopyTo(grown);
            if (firstChunk < _count)
                _buffer.AsSpan(0, _count - firstChunk).CopyTo(grown.AsSpan(firstChunk));
            _buffer = grown;
            _head = 0;
        }
    }
}
