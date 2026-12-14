using System.Globalization;

namespace NanoHttp.Internal;

/// <summary>
/// 缓存 <c>Date</c> 头文本与字节：每秒只格式化一次，避免每请求做一次 UTC 时间格式化。
/// 无锁（读多写少，最坏情况多格式化一次，无正确性问题）。
/// <para>
/// 文本与字节装在同一个不可变条目里一起换掉：这样读到的文本与字节必属同一秒，
/// 且不会出现半更新（早期只缓存字符串，写响应时每请求再 GetBytes 一次）。
/// </para>
/// </summary>
internal sealed class DateHeaderCache
{
    private sealed class Entry
    {
        public Entry(long second, string text, byte[] bytes)
        {
            Second = second;
            Text = text;
            Bytes = bytes;
        }

        public long Second { get; }
        public string Text { get; }
        public byte[] Bytes { get; }
    }

    private Entry _entry = new(-1, string.Empty, Array.Empty<byte>());

    public string Get() => GetEntry().Text;

    /// <summary>取 <c>Date</c> 头值的 ASCII 字节（无分配）。</summary>
    public ReadOnlySpan<byte> GetBytes() => GetEntry().Bytes;

    private Entry GetEntry()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Entry current = Volatile.Read(ref _entry);
        if (now == current.Second) return current;

        string text = DateTimeOffset.FromUnixTimeSeconds(now).ToString("r", CultureInfo.InvariantCulture);
        byte[] bytes = new byte[text.Length];
        for (int i = 0; i < text.Length; i++) bytes[i] = (byte)text[i];

        var next = new Entry(now, text, bytes);
        Volatile.Write(ref _entry, next);
        return next;
    }
}
