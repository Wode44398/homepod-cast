using System.Text;

namespace HomePodCast.Core.Discovery;

/// <summary>
/// DNS 域名 —— 以「标签数组」而不是一个字符串保存。
///
/// 为什么不用 <c>string</c>：mDNS 的服务实例名是**任意 UTF-8 字节**，里面完全可以带点号
/// （AirPlay 的房间名就是用户随手起的，"客厅.二楼" 是合法的）。若把名字拍平成
/// "客厅.二楼._raop._tcp.local" 再按 '.' 切回来，就会把一个标签劈成两个，实例名与服务类型全错位。
/// 线格式本身是长度前缀的，标签边界是无歧义的，这里就把这份无歧义性保留到内存里。
///
/// 比较按 RFC 1035 §2.3.3 大小写无关（ASCII 口径，用 OrdinalIgnoreCase）。
/// </summary>
public sealed class DnsName : IEquatable<DnsName>
{
    /// <summary>空名（线格式里的单个 0 字节，即根）。</summary>
    public static readonly DnsName Empty = new(Array.Empty<string>());

    private readonly string[] _labels;
    private string? _text;

    public DnsName(params string[] labels) => _labels = labels ?? throw new ArgumentNullException(nameof(labels));

    public IReadOnlyList<string> Labels => _labels;

    public int Count => _labels.Length;

    public string this[int index] => _labels[index];

    /// <summary>第一个标签。对服务实例名而言就是「实例名」本身（如 <c>020000AABB01@客厅</c>）。</summary>
    public string First => _labels.Length > 0 ? _labels[0] : string.Empty;

    /// <summary>
    /// 从展示形式解析。<c>\.</c> 表示标签内的字面点号，<c>\</c> 表示字面反斜杠。
    /// 只给写死的服务类型常量用（<c>_raop._tcp.local</c> 这种），不用来解析线上收到的名字。
    /// </summary>
    public static DnsName Parse(string dotted)
    {
        ArgumentNullException.ThrowIfNull(dotted);
        var labels = new List<string>();
        var sb = new StringBuilder();
        for (int i = 0; i < dotted.Length; i++)
        {
            char c = dotted[i];
            if (c == '\\' && i + 1 < dotted.Length)
            {
                sb.Append(dotted[++i]);
            }
            else if (c == '.')
            {
                if (sb.Length > 0) labels.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }
        if (sb.Length > 0) labels.Add(sb.ToString());
        return new DnsName(labels.ToArray());
    }

    /// <summary>本名是否以 <paramref name="suffix"/> 结尾（按标签、大小写无关）。</summary>
    public bool EndsWith(DnsName suffix)
    {
        ArgumentNullException.ThrowIfNull(suffix);
        if (suffix._labels.Length > _labels.Length) return false;
        int offset = _labels.Length - suffix._labels.Length;
        for (int i = 0; i < suffix._labels.Length; i++)
        {
            if (!string.Equals(_labels[offset + i], suffix._labels[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>去掉末尾 <paramref name="count"/> 个标签后剩下的名字（不足则返回 <see cref="Empty"/>）。</summary>
    public DnsName TrimSuffix(int count)
    {
        if (count <= 0) return this;
        if (count >= _labels.Length) return Empty;
        return new DnsName(_labels[..(_labels.Length - count)]);
    }

    public bool Equals(DnsName? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (_labels.Length != other._labels.Length) return false;
        for (int i = 0; i < _labels.Length; i++)
        {
            if (!string.Equals(_labels[i], other._labels[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as DnsName);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (string label in _labels)
            hash.Add(label, StringComparer.OrdinalIgnoreCase);
        return hash.ToHashCode();
    }

    /// <summary>展示形式；标签内的 '.' 与 '\' 会被转义，保证 ToString→Parse 可往返。</summary>
    public override string ToString()
    {
        if (_text is not null) return _text;
        var sb = new StringBuilder();
        for (int i = 0; i < _labels.Length; i++)
        {
            if (i > 0) sb.Append('.');
            foreach (char c in _labels[i])
            {
                if (c is '.' or '\\') sb.Append('\\');
                sb.Append(c);
            }
        }
        return _text = sb.ToString();
    }

    public static bool operator ==(DnsName? a, DnsName? b) => a?.Equals(b) ?? b is null;

    public static bool operator !=(DnsName? a, DnsName? b) => !(a == b);
}
