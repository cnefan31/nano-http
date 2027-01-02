using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NanoHttp.Server;
using NanoHttp.Server.Security;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>ITokenRevocationStore 持久化抽象（issue #1 第 7 项）测试。</summary>
public class TokenRevocationStoreTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "nanohttp-revocations-" + Guid.NewGuid().ToString("N") + ".json");
    private const string Secret = "test-secret-for-revocation-store-123456";

    public void Dispose()
    {
        try { File.Delete(_file); } catch (IOException) { }
    }

    /// <summary>演示用文件持久化实现：进程重启后撤销状态仍在。</summary>
    private sealed class FileRevocationStore(string path) : ITokenRevocationStore
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, long> _entries = Load(path);

        private static Dictionary<string, long> Load(string path)
        {
            if (!File.Exists(path)) return new(StringComparer.Ordinal);
            var dict = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (JsonProperty p in JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateObject())
            {
                dict[p.Name] = p.Value.GetInt64();
            }
            return dict;
        }

        private void Save()
        {
            var sb = new StringBuilder("{");
            bool first = true;
            foreach (var kv in _entries)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kv.Key.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\":")
                  .Append(kv.Value.ToString(CultureInfo.InvariantCulture));
            }
            sb.Append('}');
            File.WriteAllText(path, sb.ToString());
        }

        public void Add(string tokenId, long expireAtUnixSeconds)
        {
            lock (_lock) { _entries[tokenId] = expireAtUnixSeconds; Save(); }
        }

        public bool Contains(string? tokenId)
        {
            if (string.IsNullOrEmpty(tokenId)) return false;
            lock (_lock)
            {
                if (!_entries.TryGetValue(tokenId, out long exp)) return false;
                if (exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                {
                    _entries.Remove(tokenId);
                    Save();
                    return false;
                }
                return true;
            }
        }

        public bool Remove(string tokenId)
        {
            lock (_lock)
            {
                if (_entries.Remove(tokenId)) { Save(); return true; }
                return false;
            }
        }

        public int CleanExpired()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_lock)
            {
                int before = _entries.Count;
                foreach (string key in _entries.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToArray())
                    _entries.Remove(key);
                if (_entries.Count != before) Save();
                return before - _entries.Count;
            }
        }
    }

    private static async Task<(NanoWebServer Web, int Port)> StartAsync(FileRevocationStore store)
    {
        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        web.UseJwtAuth(Secret, store);
        web.MapGet("/api/ping", (_, res) => res.WriteAsync("pong"));
        web.Listen("127.0.0.1", 0);
        await web.StartAsync();
        return (web, web.Http.BoundEndpoints[0].Port);
    }

    private static async Task<string> GetAsync(int port, string? token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, port);
        using var stream = new NetworkStream(socket, ownsSocket: false);
        string auth = token is null ? "" : $"Authorization: Bearer {token}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /api/ping HTTP/1.1\r\nHost: a\r\n{auth}Connection: close\r\n\r\n"));

        using var cts = new CancellationTokenSource(3000);
        var sb = new StringBuilder();
        byte[] buf = new byte[4096];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buf, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            }
        }
        catch (OperationCanceledException) { }
        return sb.ToString();
    }

    [Fact]
    public async Task CustomRevocationStoreSurvivesServerRestart()
    {
        var store = new FileRevocationStore(_file);
        long exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        string token = Jwt.Generate($"{{\"sub\":\"u1\",\"exp\":{exp.ToString(CultureInfo.InvariantCulture)}}}", Secret);

        var (web1, port1) = await StartAsync(store);
        try
        {
            Assert.Contains("200 OK", await GetAsync(port1, token));
            Assert.Contains("401", await GetAsync(port1, null));

            store.Add(token, exp);
            Assert.Contains("401", await GetAsync(port1, token));
        }
        finally { await web1.StopAsync(); await web1.DisposeAsync(); }

        // 模拟进程重启：全新 server 实例 + 全新 store 实例，仍从磁盘读到吊销状态
        var store2 = new FileRevocationStore(_file);
        Assert.True(store2.Contains(token));
        var (web2, port2) = await StartAsync(store2);
        try
        {
            Assert.Contains("401", await GetAsync(port2, token));
            Assert.True(store2.Remove(token));
            Assert.Contains("200 OK", await GetAsync(port2, token));
        }
        finally { await web2.StopAsync(); await web2.DisposeAsync(); }
    }

    [Fact]
    public async Task DefaultBlacklistStillWorks()
    {
        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        web.UseJwtAuth(Secret);
        web.MapGet("/api/ping", (_, res) => res.WriteAsync("pong"));
        web.Listen("127.0.0.1", 0);
        await web.StartAsync();
        try
        {
            long exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
            string token = Jwt.Generate($"{{\"sub\":\"u2\",\"exp\":{exp.ToString(CultureInfo.InvariantCulture)}}}", Secret);
            Assert.Contains("200 OK", await GetAsync(web.Http.BoundEndpoints[0].Port, token));
            web.Blacklist.Add(token, exp);
            Assert.Contains("401", await GetAsync(web.Http.BoundEndpoints[0].Port, token));
            Assert.Same(web.Blacklist, (ITokenRevocationStore)web.Blacklist);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }
}
