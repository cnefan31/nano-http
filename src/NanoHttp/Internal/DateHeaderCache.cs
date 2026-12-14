using System.Globalization;

namespace NanoHttp.Internal;

/// <summary>
/// 缓存 <c>Date</c> 头文本：每秒只格式化一次，避免每请求做一次 UTC 时间格式化。
/// 无锁（读多写少，最坏情况多格式化一次，无正确性问题）。
/// </summary>
internal sealed class DateHeaderCache
{
    private long _cachedSecond = -1;
    private string _cachedText = string.Empty;

    public string Get()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now == Volatile.Read(ref _cachedSecond))
        {
            return _cachedText;
        }

        string text = DateTimeOffset.FromUnixTimeSeconds(now).ToString("r", CultureInfo.InvariantCulture);
        _cachedText = text;
        Volatile.Write(ref _cachedSecond, now);
        return text;
    }
}
