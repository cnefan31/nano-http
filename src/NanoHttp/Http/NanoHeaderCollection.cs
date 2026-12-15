using System.Collections;
using NanoHttp.Parsing;

namespace NanoHttp.Http;

/// <summary>
/// 轻量 HTTP 头集合：名字大小写不敏感，顺序保持注册顺序，同名多值可追加。
/// <para>
/// 与 <c>WebHeaderCollection</c> 对齐的一处：索引器读取同名多值时按 ", " 拼接返回；
/// 需要逐条读取（如 Set-Cookie）用 <see cref="GetValues"/>。
/// </para>
/// <para>
/// 存储策略：绝大多数头都是单值的，主存储是 <c>Dictionary&lt;string, string&gt;</c>，
/// 只有真的出现同名多值时才建 <c>_multi</c>（早期实现每个头都分配一个 List，
/// 实测 20 个头即多耗 ~600 B）。这样常见请求零额外分配。
/// </para>
/// </summary>
public sealed class NanoHeaderCollection : IEnumerable<KeyValuePair<string, string>>
{
    private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();

    // 仅当某头名出现第二个值时创建：名字 → 全部值（首个在前）。
    private Dictionary<string, List<string>>? _multi;

    /// <summary>头个数（同名多值合并计一条）。</summary>
    public int Count => _order.Count;

    /// <summary>全部头名（注册顺序）。</summary>
    public IReadOnlyList<string> Names => _order;

    /// <summary>读取头值；同名多值以 ", " 连接。不存在返回 null。</summary>
    public string? this[string name]
    {
        get
        {
            if (_multi is not null && _multi.TryGetValue(name, out List<string>? values))
            {
                return values.Count == 1 ? values[0] : string.Join(", ", values);
            }
            return _map.TryGetValue(name, out string? value) ? value : null;
        }
        set => Set(name, value ?? string.Empty);
    }

    /// <summary>设置头值（覆盖同名全部旧值）。</summary>
    public void Set(string name, string value)
    {
        ValidateName(name);
        ValidateValue(value);

        if (_multi is not null && _multi.TryGetValue(name, out List<string>? values))
        {
            values.Clear();
            values.Add(value);
            return;
        }

        if (!_map.ContainsKey(name)) _order.Add(name);
        _map[name] = value;
    }

    /// <summary>追加一个头值（同名多值）。</summary>
    public void Add(string name, string value)
    {
        ValidateName(name);
        ValidateValue(value);

        if (_multi is not null && _multi.TryGetValue(name, out List<string>? values))
        {
            values.Add(value);
            return;
        }

        if (!_map.TryGetValue(name, out string? first))
        {
            _map[name] = value;
            _order.Add(name);
            return;
        }

        // 第二个值：升级为多值存储。
        _multi ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        _multi[name] = new List<string>(2) { first, value };
    }

    /// <summary>
    /// 头名校验：必须是合法的 token 字符（RFC 9110 §5.6.2），否则写响应时会拆分头。
    /// </summary>
    private static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (HttpCharacters.IndexOfInvalidTokenChar(name.AsSpan()) >= 0)
        {
            throw new ArgumentException($"非法的 HTTP 头名：{name}", nameof(name));
        }
    }

    /// <summary>
    /// 头值校验：禁止 CR / LF / NUL（响应头注入的正源）。其余可见字符与 HTAB 允许。
    /// <para>
    /// 上层若把 URL 解码后的用户输入（查询串可含 %0D%0A）写进 Location / Content-Disposition
    /// 等响应头，没有这道校验就会构成响应拆分。
    /// </para>
    /// </summary>
    private static void ValidateValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new ArgumentException($"HTTP 头值不得包含 CR/LF/NUL：{Sanitize(value)}", nameof(value));
        }
    }

    private static string Sanitize(string value)
    {
        // 错误消息里不要回显原样的 CR/LF 字节，避免把注入内容写进日志。
        return value.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ');
    }

    /// <summary>读取同名全部值。不存在时返回空数组。</summary>
    public string[] GetValues(string name)
    {
        if (_multi is not null && _multi.TryGetValue(name, out List<string>? values)) return values.ToArray();
        return _map.TryGetValue(name, out string? single) ? new[] { single } : Array.Empty<string>();
    }

    /// <summary>存在性判断。</summary>
    public bool Contains(string name)
        => (_multi is not null && _multi.ContainsKey(name)) || _map.ContainsKey(name);

    /// <summary>读取头值，不存在返回 false。</summary>
    public bool TryGetValue(string name, out string? value)
    {
        if (_multi is not null && _multi.TryGetValue(name, out List<string>? values))
        {
            value = values.Count == 1 ? values[0] : string.Join(", ", values);
            return true;
        }
        if (_map.TryGetValue(name, out string? single))
        {
            value = single;
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>删除同名全部值。</summary>
    public bool Remove(string name)
    {
        bool removed = _multi is not null && _multi.Remove(name);
        removed |= _map.Remove(name);
        if (!removed) return false;
        _order.Remove(name);
        return true;
    }

    /// <summary>清空。</summary>
    public void Clear()
    {
        _map.Clear();
        _order.Clear();
        _multi?.Clear();
    }

    /// <summary>按注册顺序枚举 (名, 值)；同名多值分条枚举。</summary>
    public IEnumerable<KeyValuePair<string, string>> EnumerateAll()
    {
        foreach (KeyValuePair<string, string> pair in EnumerateAllCore()) yield return pair;
    }

    /// <summary>
    /// 结构体枚举器版本：热路径（写响应头）用这个，避免 yield 迭代器的对象分配
    /// （实测每次约 100 B/req）。同名多值分条枚举。
    /// </summary>
    public Enumerator GetEnumeratorFast() => new(this);

    /// <summary>结构体枚举器：按注册顺序产出 (名, 值)，同名多值分条。</summary>
    public struct Enumerator
    {
        private readonly NanoHeaderCollection _owner;
        private int _index;
        private int _multiIndex;
        private string? _currentName;

        internal Enumerator(NanoHeaderCollection owner)
        {
            _owner = owner;
            _index = -1;
            _multiIndex = 0;
            _currentName = null;
        }

        public KeyValuePair<string, string> Current { get; private set; }

        public Enumerator GetEnumerator() => this;

        public void Dispose() { }

        public bool MoveNext()
        {
            // 多值头还没吐完：继续吐下一个值。
            if (_currentName is not null && _owner._multi is not null
                && _owner._multi.TryGetValue(_currentName, out List<string>? values))
            {
                if (++_multiIndex < values.Count)
                {
                    Current = new KeyValuePair<string, string>(_currentName, values[_multiIndex]);
                    return true;
                }
            }

            _currentName = null;
            while (++_index < _owner._order.Count)
            {
                string name = _owner._order[_index];
                if (_owner._multi is not null && _owner._multi.TryGetValue(name, out List<string>? multi))
                {
                    _currentName = name;
                    _multiIndex = 0;
                    Current = new KeyValuePair<string, string>(name, multi[0]);
                    return true;
                }
                if (_owner._map.TryGetValue(name, out string? single))
                {
                    Current = new KeyValuePair<string, string>(name, single);
                    return true;
                }
            }
            return false;
        }
    }

    private IEnumerable<KeyValuePair<string, string>> EnumerateAllCore()
    {
        foreach (string name in _order)
        {
            if (_multi is not null && _multi.TryGetValue(name, out List<string>? values))
            {
                foreach (string value in values)
                {
                    yield return new KeyValuePair<string, string>(name, value);
                }
            }
            else if (_map.TryGetValue(name, out string? single))
            {
                yield return new KeyValuePair<string, string>(name, single);
            }
        }
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    {
        foreach (string name in _order)
        {
            yield return new KeyValuePair<string, string>(name, this[name]!);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
