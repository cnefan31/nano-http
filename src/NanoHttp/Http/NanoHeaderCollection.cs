using System.Collections;

namespace NanoHttp.Http;

/// <summary>
/// 轻量 HTTP 头集合：名字大小写不敏感，顺序保持注册顺序，同名多值可追加。
/// <para>
/// 与 <c>WebHeaderCollection</c> 对齐的一处：索引器读取同名多值时按 ", " 拼接返回；
/// 需要逐条读取（如 Set-Cookie）用 <see cref="GetValues"/>。
/// </para>
/// </summary>
public sealed class NanoHeaderCollection : IEnumerable<KeyValuePair<string, string>>
{
    private readonly Dictionary<string, List<string>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();

    /// <summary>头个数（同名多值合并计一条）。</summary>
    public int Count => _order.Count;

    /// <summary>全部头名（注册顺序）。</summary>
    public IReadOnlyList<string> Names => _order;

    /// <summary>读取头值；同名多值以 ", " 连接。不存在返回 null。</summary>
    public string? this[string name]
    {
        get
        {
            if (!_map.TryGetValue(name, out List<string>? values)) return null;
            return values.Count == 1 ? values[0] : string.Join(", ", values);
        }
        set => Set(name, value ?? string.Empty);
    }

    /// <summary>设置头值（覆盖同名全部旧值）。</summary>
    public void Set(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        if (!_map.TryGetValue(name, out List<string>? values))
        {
            values = new List<string>(1) { value };
            _map[name] = values;
            _order.Add(name);
            return;
        }

        values.Clear();
        values.Add(value);
    }

    /// <summary>追加一个头值（同名多值）。</summary>
    public void Add(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        if (!_map.TryGetValue(name, out List<string>? values))
        {
            values = new List<string>(1) { value };
            _map[name] = values;
            _order.Add(name);
            return;
        }

        values.Add(value);
    }

    /// <summary>读取同名全部值。不存在时返回空数组。</summary>
    public string[] GetValues(string name)
        => _map.TryGetValue(name, out List<string>? values) ? values.ToArray() : Array.Empty<string>();

    /// <summary>存在性判断。</summary>
    public bool Contains(string name) => _map.ContainsKey(name);

    /// <summary>读取头值，不存在返回 false。</summary>
    public bool TryGetValue(string name, out string? value)
    {
        if (_map.TryGetValue(name, out List<string>? values))
        {
            value = values.Count == 1 ? values[0] : string.Join(", ", values);
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>删除同名全部值。</summary>
    public bool Remove(string name)
    {
        if (!_map.Remove(name)) return false;
        _order.Remove(name);
        return true;
    }

    /// <summary>清空。</summary>
    public void Clear()
    {
        _map.Clear();
        _order.Clear();
    }

    /// <summary>按注册顺序枚举 (名, 值)；同名多值分条枚举。</summary>
    public IEnumerable<KeyValuePair<string, string>> EnumerateAll()
    {
        foreach (string name in _order)
        {
            foreach (string value in _map[name])
            {
                yield return new KeyValuePair<string, string>(name, value);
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
