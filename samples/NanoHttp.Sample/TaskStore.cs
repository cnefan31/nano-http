namespace NanoHttp.Sample;

/// <summary>演示用的内存任务仓库。真实项目请替换为数据库。</summary>
internal static class TaskStore
{
    internal sealed record Item(string Id, string Title, bool Done);

    private static readonly object Gate = new();
    private static readonly List<Item> Items =
    [
        new("t-1", "接入 NanoHttp.Server 路由", true),
        new("t-2", "验证 JWT 鉴权链路", true),
        new("t-3", "通用主机启动验证", false),
    ];
    private static int _seq = 100;

    public static Item Add(string title)
    {
        lock (Gate)
        {
            var item = new Item($"t-{Interlocked.Increment(ref _seq)}", title, false);
            Items.Add(item);
            return item;
        }
    }

    public static bool Remove(string id)
    {
        lock (Gate)
        {
            int idx = Items.FindIndex(x => x.Id == id);
            if (idx < 0) return false;
            Items.RemoveAt(idx);
            return true;
        }
    }

    /// <summary>导出为 DTO 数组（源生成序列化用，避免手写 JSON 转义）。</summary>
    public static TaskItem[] Snapshot()
    {
        lock (Gate)
        {
            return Items.Select(x => new TaskItem(x.Id, x.Title, x.Done)).ToArray();
        }
    }
}
