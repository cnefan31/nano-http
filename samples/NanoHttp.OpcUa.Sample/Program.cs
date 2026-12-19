using System.Text;
using NanoHttp.OpcUa;
using NanoHttp.OpcUa.Encoding;

namespace NanoHttp.OpcUa.Sample;

/// <summary>
/// NanoHttp.OpcUa 示例服务端：注册点位、周期更新数据，支持外部 OPC UA 客户端读写。
/// <code>
/// dotnet run                    # 监听 opc.tcp://127.0.0.1:4840
/// dotnet run -- --port 4841     # 换端口
/// dotnet run -- --auth          # 生产加固：关匿名 + 用户名认证 + 空闲超时（口令 opcua-demo）
/// dotnet run -- --selftest      # 进程内自测（编码往返 + 地址空间）
/// </code>
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--selftest"))
        {
            return SelfTest.Run();
        }

        int port = 4840;
        int index = Array.IndexOf(args, "--port");
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int parsed)) port = parsed;

        var options = new OpcUaServerOptions
        {
            ApplicationName = "NanoHttp.OpcUa 示例服务端",
            ApplicationUri = "urn:nanohttp:opcua:sample",
            Port = port,
        };

        // --auth：演示「上生产必备的三件」（docs/DEPLOYMENT.md §1.3）。
        // 口令从环境变量取（OPCUA_PASSWORD），不写死在代码里；未设时用 examples 的演示口令。
        if (args.Contains("--auth"))
        {
            options.AllowAnonymous = false;
            options.UserName = "operator";
            options.Password = Environment.GetEnvironmentVariable("OPCUA_PASSWORD") ?? "opcua-demo";
            options.IdleTimeoutMilliseconds = 300_000;
        }

        await using var server = new OpcUaServer(options);
        RegisterPoints(server);

        await server.StartAsync().ConfigureAwait(false);
        Console.WriteLine($"OPC UA 服务端已启动：opc.tcp://127.0.0.1:{server.BoundPort}");
        Console.WriteLine("点位：ns=1;s=Temperature（可读）、ns=1;s=Pressure（可读写）、ns=1;s=Running（可读写 bool）、ns=1;s=Uptime（只读）");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        // 周期更新示例点位（模拟采集）
        var random = new Random(42);
        DateTime start = DateTime.UtcNow;
        while (!cts.IsCancellationRequested)
        {
            await Task.Delay(1000, cts.Token).ConfigureAwait(false);
            double temperature = 20 + random.NextDouble() * 5;
            server.UpdateValue(OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, "Temperature"), temperature);
            server.UpdateValue(OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, "Uptime"),
                (DateTime.UtcNow - start).TotalSeconds);
        }

        return 0;
    }

    /// <summary>注册示例点位到地址空间。</summary>
    public static void RegisterPoints(OpcUaServer server)
    {
        OpcUaAddressSpace space = server.AddressSpace;

        // 一个对象节点作为点位容器
        OpcUaNode process = space.AddObject("Process", displayName: "Process",
            description: "示例点位容器");

        // 只读点位（由服务端周期更新）
        space.AddVariable("Temperature", OpcUaBuiltInType.Double, 21.5, writable: false,
            parent: process.NodeId, id: OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, "Temperature"),
            displayName: "Temperature", description: "温度（只读，周期更新）");

        // 可写点位
        space.AddVariable("Pressure", OpcUaBuiltInType.Double, 101.3, writable: true,
            parent: process.NodeId, id: OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, "Pressure"),
            displayName: "Pressure", description: "压力（可读写）");

        space.AddVariable("Running", OpcUaBuiltInType.Boolean, true, writable: true,
            parent: process.NodeId, id: OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, "Running"),
            displayName: "Running", description: "运行状态（可读写）");

        space.AddVariable("Uptime", OpcUaBuiltInType.Double, 0.0, writable: false,
            parent: process.NodeId, id: OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, "Uptime"),
            displayName: "Uptime", description: "运行秒数（只读）");

        space.AddVariable("Counter", OpcUaBuiltInType.Int32, 0, writable: true,
            parent: process.NodeId, id: OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, "Counter"),
            displayName: "Counter", description: "整型计数（可读写）");

        space.AddVariable("Label", OpcUaBuiltInType.String, "NanoHttp", writable: true,
            parent: process.NodeId, id: OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, "Label"),
            displayName: "Label", description: "字符串（可读写）");
    }
}

/// <summary>进程内自测：二进制编码往返 + 地址空间读写。</summary>
public static class SelfTest
{
    public static int Run()
    {
        var results = new List<(string Name, bool Ok, string Detail)>();

        void Check(string name, bool ok, string detail = "") => results.Add((name, ok, detail));

        // ---- 1. NodeId 编码往返 ----
        Check("NodeId numeric ns=1;i=1000", RoundTripNodeId(OpcUaNodeId.Numeric(1, 1000)),
            "两字节/四字节/数值编码");
        Check("NodeId string ns=1;s=Temperature",
            RoundTripNodeId(OpcUaNodeId.String(1, "Temperature")), "字符串编码");

        // ---- 2. Variant 编码往返 ----
        Check("Variant Double", RoundTripVariant(OpcUaVariant.FromDouble(3.25)), "double");
        Check("Variant Int32", RoundTripVariant(OpcUaVariant.FromInt32(-42)), "int32");
        Check("Variant Boolean", RoundTripVariant(OpcUaVariant.FromBoolean(true)), "bool");
        Check("Variant String 中文", RoundTripVariant(OpcUaVariant.FromString("温度℃")), "字符串");
        Check("Variant UInt64", RoundTripVariant(OpcUaVariant.FromUInt64(ulong.MaxValue)), "uint64");
        Check("Variant Double 数组",
            RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.Double, new[] { 1.5, 2.5, 3.5 })), "数组");
        Check("Variant String 数组",
            RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.String, new[] { "a", "b" })), "字符串数组");
        Check("Variant DateTime",
            RoundTripVariant(OpcUaVariant.FromDateTime(new DateTime(2026, 12, 19, 2, 30, 0, DateTimeKind.Utc))), "UTC 时间");
        Check("Variant ByteString",
            RoundTripVariant(OpcUaVariant.FromByteString(new byte[] { 1, 2, 3, 0xFF })), "字节串");
        Check("Variant NodeId",
            RoundTripVariant(OpcUaVariant.FromNodeId(OpcUaNodeId.String(1, "Temperature"))), "NodeId");
        Check("Variant QualifiedName",
            RoundTripVariant(OpcUaVariant.FromQualifiedName(new OpcUaQualifiedName(1, "Pressure"))), "QualifiedName");
        Check("Variant LocalizedText",
            RoundTripVariant(OpcUaVariant.FromLocalizedText(new OpcUaLocalizedText("温度", "zh"))), "LocalizedText");
        Check("Variant StatusCode",
            RoundTripVariant(OpcUaVariant.FromStatusCode(0x80340000)), "StatusCode");

        // ---- 3. DataValue ----
        Check("DataValue 带时间戳", RoundTripDataValue(), "值+时间戳");

        // ---- 4. 时间换算 ----
        DateTime now = new(2026, 12, 19, 2, 30, 0, DateTimeKind.Utc);
        Check("Time 往返", OpcUaTime.FromFileTimeUtc(OpcUaTime.ToFileTimeUtc(now)) == now,
            OpcUaTime.ToFileTimeUtc(now).ToString());

        // ---- 5. 地址空间 ----
        var space = new OpcUaAddressSpace("urn:test");
        OpcUaNode process = space.AddObject("Process");
        OpcUaNode temp = space.AddVariable("Temperature", OpcUaBuiltInType.Double, 21.5,
            parent: process.NodeId, id: OpcUaNodeId.String(1, "Temperature"));
        Check("地址空间注册点位", space.TryGetNode(temp.NodeId) is not null, temp.NodeId.ToString());
        Check("地址空间子节点", space.GetChildren(process.NodeId).Count == 1, "1 个子节点");
        Check("标准 NamespaceArray", space.TryGetNode(OpcUaStandardNodes.NamespaceArray)?.Value?.IsArray == true,
            "2 个命名空间");

        int pass = results.Count(r => r.Ok);
        int fail = results.Count - pass;

        var sb = new StringBuilder();
        sb.Append("{\n  \"pass\": ").Append(pass).Append(",\n  \"fail\": ").Append(fail).Append(",\n  \"items\": [\n");
        for (int i = 0; i < results.Count; i++)
        {
            (string name, bool ok, string detail) = results[i];
            sb.Append("    {\"name\": \"").Append(Escape(name))
              .Append("\", \"ok\": ").Append(ok ? "true" : "false")
              .Append(", \"detail\": \"").Append(Escape(detail)).Append("\"}");
            if (i < results.Count - 1) sb.Append(',');
            sb.Append('\n');
        }
        sb.Append("  ]\n}");
        Console.WriteLine(sb.ToString());
        return fail == 0 ? 0 : 1;
    }

    private static string Escape(string text) =>
        text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    private static bool RoundTripNodeId(OpcUaNodeId nodeId)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(32);
        var writer = new Encoding.OpcUaBinaryWriter(buffer);
        writer.WriteNodeId(nodeId);

        var reader = new Encoding.OpcUaBinaryReader(buffer.WrittenSpan);
        OpcUaNodeId decoded = reader.ReadNodeId();
        return decoded.Equals(nodeId) && reader.Remaining == 0;
    }

    private static bool RoundTripVariant(OpcUaVariant variant)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(64);
        var writer = new Encoding.OpcUaBinaryWriter(buffer);
        writer.WriteVariant(variant);

        var reader = new Encoding.OpcUaBinaryReader(buffer.WrittenSpan);
        OpcUaVariant decoded = reader.ReadVariant();
        if (decoded.Type != variant.Type || decoded.IsArray != variant.IsArray || reader.Remaining != 0) return false;

        if (!variant.IsArray)
        {
            if (variant.Type == OpcUaBuiltInType.ByteString)
            {
                byte[]? x = variant.Scalar as byte[];
                byte[]? y = decoded.Scalar as byte[];
                if (x is null || y is null) return x is null && y is null;
                return x.AsSpan().SequenceEqual(y);
            }
            return Equals(decoded.Scalar, variant.Scalar);
        }

        Array a = variant.Array!;
        Array b = decoded.Array!;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!Equals(a.GetValue(i), b.GetValue(i))) return false;
        }
        return true;
    }

    private static bool RoundTripDataValue()
    {
        DateTime timestamp = new(2026, 12, 19, 2, 30, 5, DateTimeKind.Utc);
        OpcUaDataValue original = OpcUaDataValue.Of(OpcUaVariant.FromDouble(42.5), timestamp);

        var buffer = new System.Buffers.ArrayBufferWriter<byte>(64);
        var writer = new Encoding.OpcUaBinaryWriter(buffer);
        writer.WriteDataValue(original);

        var reader = new Encoding.OpcUaBinaryReader(buffer.WrittenSpan);
        OpcUaDataValue decoded = reader.ReadDataValue();
        return decoded.Value?.Type == OpcUaBuiltInType.Double
            && decoded.Value.Scalar is double d && Math.Abs(d - 42.5) < 1e-9
            && decoded.SourceTimestamp == timestamp
            && reader.Remaining == 0;
    }
}
