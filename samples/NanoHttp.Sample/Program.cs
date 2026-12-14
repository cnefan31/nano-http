using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NLog.Extensions.Logging;
using NanoHttp.Http;
using NanoHttp.Sample;
using NanoHttp.Sample.Di;
using NanoHttp.Sample.Jobs;
using NanoHttp.Sample.Push;
using NanoHttp.Server;
using NanoHttp.Server.Hosting;
using NanoHttp.Server.Http;
using NanoHttp.Server.Security;
using NanoHttp.Server.WebSockets;

namespace NanoHttp.Sample;

/// <summary>
/// NanoHttp.Sample：NanoHttp.Server 的完整能力测试台。
/// 覆盖路由、中间件、静态文件、JWT 鉴权、Cookie、上传下载、SSE/分块/WebSocket、
/// SSRF 防护、DI 每请求作用域、后台任务、服务端推送与结构化日志。
/// <code>
/// dotnet run -- --standalone   # 独立模式（自建 Main 循环）
/// dotnet run                   # 通用主机模式（IHost + DI + 日志 + 优雅停机）
/// </code>
/// </summary>
public static class Program
{
    private const string ApiKey = "nanohttp-sample-secret";
    private const string JwtSecret = "nanohttp_sample_jwt_secret_2026";
    private const int Port = 8091;
    private const long MaxUploadBytes = 32L * 1024 * 1024;

    public static async Task<int> Main(string[] args)
    {
        bool standalone = args.Contains("--standalone");
        return standalone
            ? await RunStandaloneAsync().ConfigureAwait(false)
            : await RunGenericHostAsync(args).ConfigureAwait(false);
    }

    // ============ 方式一：通用主机 ============
    private static async Task<int> RunGenericHostAsync(string[] args)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

        // 日志：改用 NLog。nlog.config 随程序发布，同时输出控制台与滚动文件。
        builder.Logging.ClearProviders();
        builder.Logging.AddNLog();

        builder.Services.AddNanoServer(
            options =>
            {
                options.Host = "127.0.0.1";
                options.Port = Port;
                options.JwtSecret = JwtSecret;
                options.JwtClockSkew = TimeSpan.FromSeconds(30);
                options.BlacklistCleanupInterval = TimeSpan.FromMinutes(5);
                options.EnableCors = true;
                options.EnableWebSocket = true;
                options.EnableWebSocketHeartbeat = true;
                options.StaticFilePrefix = "/";
                options.StaticFileRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
                // 公开静态站点：静态先于鉴权，dotfile 探测由静态中间件直接拒绝（403）。
                options.StaticFilesBeforeAuth = true;

                foreach (string path in AnonymousPaths())
                {
                    options.AnonymousPaths.Add(path);
                }
            },
            server =>
            {
                RegisterRoutes(server);
                JobEndpoints.Map(server);
                PushEndpoints.Map(server);
            });

        // ===== 依赖注入验证：三种生命周期各注册一个 =====
        builder.Services.AddSingleton<SingletonCounter>();
        builder.Services.AddScoped<ScopedStamp>();
        builder.Services.AddTransient<TransientStamp>();
        builder.Services.AddScoped<DiShowcase>();

        // ===== 后台任务 =====
        builder.Services.AddSingleton<JobService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<JobService>());

        // ===== WebSocket 定时推送 =====
        builder.Services.AddSingleton<PushService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PushService>());

        using IHost host = builder.Build();

        // 访问日志调优（演示）：
        //   NANO_DISABLE_ACCESSLOG=1  → 完全关闭（压测对照）
        //   NANO_ACCESSLOG_SAMPLE=10  → 每 10 条记 1 条
        var srv0 = host.Services.GetRequiredService<NanoWebServer>();
        if (Environment.GetEnvironmentVariable("NANO_DISABLE_ACCESSLOG") == "1")
        {
            srv0.AccessLog.Enabled = false;
            Console.WriteLine("访问日志已关闭（对照实验）");
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("NANO_ACCESSLOG_SAMPLE"), out int sample) && sample > 1)
        {
            srv0.AccessLog.SampleEvery = sample;
            Console.WriteLine($"访问日志采样率：每 {sample} 条记 1 条");
        }

        var server = host.Services.GetRequiredService<NanoWebServer>();
        RegisterWebSocket(server);

        Console.WriteLine($"启动方式：通用主机（IHost）  端口 {Port}");
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    // ============ 方式二：独立模式 ============
    private static async Task<int> RunStandaloneAsync()
    {
        // 独立模式自建一个最小容器：不引入通用主机，但 DI 能力照常可用。
        var services = new ServiceCollection();
        services.AddSingleton<SingletonCounter>();
        services.AddScoped<ScopedStamp>();
        services.AddTransient<TransientStamp>();
        services.AddScoped<DiShowcase>();
        services.AddSingleton<JobService>();
        services.AddSingleton<PushService>();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddNLog();
        });

        await using var server = new NanoWebServer();

        // WebSocketHub 挂在 server 上，注册为单例后容器与服务器共享同一实例
        services.AddSingleton<WebSocketHub>(server.WebSockets);
        // 服务器自身也进容器：/api/logs/info 通过 RequireService<NanoWebServer>() 读 AccessLog 配置
        services.AddSingleton(server);
        ServiceProvider provider = services.BuildServiceProvider();

        server.ServiceProvider = provider;   // 关键：交给服务器，之后每请求自动开作用域

        // 独立模式下手动注入日志器（通用主机模式由 AddNanoServer 自动完成）
        server.Logger = provider.GetRequiredService<ILogger<NanoWebServer>>();
        server.WebSockets.Logger = provider.GetRequiredService<ILogger<WebSocketHub>>();

        server.EnableWebSocket = true;
        server.WebSockets.Options.EnableHeartbeat = true;

        foreach (string path in AnonymousPaths())
        {
            server.AllowAnonymous(path);
        }

        // 中间件顺序即执行顺序：CORS → 静态 → 鉴权。
        server.UseCors();
        server.Use((req, res) =>
        {
            Console.WriteLine($"[req] {req.Method} {req.Path}");
            return Task.FromResult(true);
        });

        RegisterRoutes(server);
        JobEndpoints.Map(server);
        PushEndpoints.Map(server);
        RegisterWebSocket(server);

        var jobs = provider.GetRequiredService<JobService>();
        var push = provider.GetRequiredService<PushService>();
        // 独立模式没有宿主来托管后台服务，这里手动启动推送循环。
        _ = push.StartAsync(CancellationToken.None);

        // 静态先于鉴权，与通用主机模式保持一致。
        server.UseStaticFiles("/", Path.Combine(AppContext.BaseDirectory, "wwwroot"), 0, server.Logger);
        server.UseJwtAuth(JwtSecret, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), server.Logger);

        server.Listen("127.0.0.1", Port);
        await server.StartAsync().ConfigureAwait(false);

        Console.WriteLine($"启动方式：独立模式  地址 {server.Prefix}");
        Console.WriteLine("按 Ctrl+C 停止…");

        var quit = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.TrySetResult(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => quit.TrySetResult();
        await quit.Task.ConfigureAwait(false);

        // 独立模式下需要自己停后台服务并释放容器。
        await push.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await jobs.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await provider.DisposeAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>免鉴权路径（两种启动模式共用同一份清单）。</summary>
    private static string[] AnonymousPaths() =>
    [
        "/api/health",
        "/api/runtime",
        "/api/login",
        "/api/di",
        "/api/di/log",
        "/api/jobs",
        "/api/logs/info",
        "/api/push",
        "/api/protocol/selftest",
        "/",
        "/index.html",
        "/tiny.txt",
    ];

    // ============ 共用的路由与 WebSocket ============
    private static void RegisterRoutes(NanoWebServer server)
    {
        // 健康检查：返回结构化 JSON（源生成序列化，AOT 必需）
        server.MapGet("/api/health", (req, res) =>
            res.WriteJsonAsync(JsonSerializer.Serialize(
                new HealthResponse("ok", Environment.Version.ToString()), SampleJson.Default.HealthResponse)));

        // 运行时信息：isAot 供页面顶部徽标显示，实现与运行模式一致
        server.MapGet("/api/runtime", (req, res) =>
        {
            bool isAot = !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled;
            return res.WriteJsonAsync(JsonSerializer.Serialize(
                new RuntimeInfo(Environment.Version.ToString(), Environment.ProcessorCount, isAot),
                SampleJson.Default.RuntimeInfo));
        });

        // 登录换 JWT
        server.MapPost("/api/login", async (req, res) =>
        {
            string body = await req.ReadBodyAsStringAsync().ConfigureAwait(false);

            string key;
            if (string.IsNullOrWhiteSpace(body))
            {
                key = req.GetQuery("apiKey") ?? string.Empty;
            }
            else
            {
                // 体非空但不是合法 JSON 对象 -> 400；不能默默当成空 key 再回 401，
                // 否则调用方无法区分「格式错」与「凭据错」。
                if (!TryReadApiKey(body, out string? parsed))
                {
                    await res.WriteErrorAsync(400, "invalid json body").ConfigureAwait(false);
                    return;
                }
                key = parsed ?? req.GetQuery("apiKey") ?? string.Empty;
            }

            if (key != ApiKey)
            {
                await res.WriteErrorAsync(401, "invalid apiKey").ConfigureAwait(false);
                return;
            }

            long exp = NanoWebServer.UnixSeconds(3600);
            string token = Jwt.Generate($"{{\"sub\":\"nanohttp-client\",\"role\":\"user\",\"exp\":{exp}}}", JwtSecret);
            await res.WriteJsonAsync(JsonSerializer.Serialize(new LoginResponse(token, exp), SampleJson.Default.LoginResponse))
                .ConfigureAwait(false);
        });

        // 解码自身身份
        server.MapGet("/api/me", (req, res) =>
        {
            string? token = req.ExtractToken();
            if (string.IsNullOrEmpty(token)) return res.WriteErrorAsync(401, "missing token");

            string payload = Jwt.DecodePayload(token);
            return res.WriteJsonAsync($"{{\"code\":1,\"payload\":{payload}}}");
        });

        // 登出：拉黑
        server.MapPost("/api/logout", (req, res) =>
        {
            string? token = req.ExtractToken();
            if (string.IsNullOrEmpty(token)) return res.WriteErrorAsync(400, "missing token");

            string payload = Jwt.DecodePayload(token);
            long exp = Jwt.ReadLongClaim(payload, "exp") ?? NanoWebServer.UnixSeconds(3600);
            server.Blacklist.Add(token, exp);

            return res.WriteJsonAsync($"{{\"code\":1,\"revokedUntil\":{exp}}}");
        });

        // 请求信息（协议层实测：方法/路径/查询串/方案/版本/对端地址）
        server.MapGet("/api/info", (req, res) => res.WriteJsonAsync(JsonSerializer.Serialize(
            new InfoResponse(req.Method, req.Path, req.QueryString, req.Scheme, req.ProtocolVersion, req.RemoteEndPoint?.ToString()),
            SampleJson.Default.InfoResponse)));

        // 回声：读请求体原样返回（验证 Content-Length 与 chunked 两种解码）
        server.MapPost("/api/echo", async (req, res) =>
        {
            string body = await req.ReadBodyAsStringAsync().ConfigureAwait(false);
            await res.WriteAsync(body, ContentTypes.Json).ConfigureAwait(false);
        });

        // SSE
        server.MapGet("/api/events", async (req, res) =>
        {
            int count = req.GetQuery<int>("count");
            if (count <= 0 || count > 50) count = 5;

            res.ContentType = ContentTypes.EventStream;
            res.Headers["Cache-Control"] = "no-cache";

            for (int i = 1; i <= count; i++)
            {
                await res.WriteTextAsync($"event: tick\nid: {i}\ndata: {{\"seq\":{i}}}\n\n").ConfigureAwait(false);
                if (i < count) await Task.Delay(200).ConfigureAwait(false);
            }
            await res.WriteTextAsync("event: done\ndata: {\"closed\":true}\n\n").ConfigureAwait(false);
            await res.CompleteAsync().ConfigureAwait(false);
        });

        // 分块长连接
        server.MapGet("/api/chunk", async (req, res) =>
        {
            int count = req.GetQuery<int>("count");
            if (count <= 0 || count > 20) count = 3;

            res.ContentType = ContentTypes.Plain;
            for (int i = 1; i <= count; i++)
            {
                await res.WriteTextAsync($"chunk {i}/{count}\r\n").ConfigureAwait(false);
                if (i < count) await Task.Delay(150).ConfigureAwait(false);
            }
            await res.WriteTextAsync("end\r\n").ConfigureAwait(false);
            await res.CompleteAsync().ConfigureAwait(false);
        });

        // Cookie
        server.MapGet("/api/cookie", (req, res) =>
        {
            if (req.TryGetCookie("nano_sid", out string? sid) && !string.IsNullOrEmpty(sid))
            {
                return res.WriteJsonAsync(JsonSerializer.Serialize(
                    new CookieResponse(1, sid, true), SampleJson.Default.CookieResponse));
            }

            sid = Guid.NewGuid().ToString("N");
            res.AppendCookie("nano_sid", sid, new CookieExtensions.CookieOptions
            {
                Path = "/",
                HttpOnly = true,
                Expires = DateTimeOffset.UtcNow.AddHours(1),
            });
            return res.WriteJsonAsync(JsonSerializer.Serialize(
                new CookieResponse(1, sid, false), SampleJson.Default.CookieResponse));
        });

        // 文件上传
        server.MapPost("/api/upload", async (req, res) =>
        {
            // 上传大小限制：无此限制时，攻击者可反复上传大文件耗尽磁盘。
            if (req.ContentLength64 > MaxUploadBytes)
            {
                await res.WriteErrorAsync(413, "payload too large (max 32MB)").ConfigureAwait(false);
                return;
            }

            string? name = req.Headers["filename"];
            if (string.IsNullOrWhiteSpace(name))
            {
                await res.WriteErrorAsync(400, "filename header required").ConfigureAwait(false);
                return;
            }
            if (name.Contains("..") || name.Contains('/') || name.Contains('\\'))
            {
                await res.WriteErrorAsync(400, "invalid filename").ConfigureAwait(false);
                return;
            }

            string dir = Path.Combine(AppContext.BaseDirectory, "data");
            string savePath = Path.Combine(dir, name);
            bool ok = await req.SaveFileAsync(savePath).ConfigureAwait(false);
            if (!ok)
            {
                await res.WriteErrorAsync(500, "upload failed").ConfigureAwait(false);
                return;
            }

            // 二次校验：分块传输时 Content-Length 为 -1，须以实际落盘大小为准。
            long actual = new FileInfo(savePath).Length;
            if (actual > MaxUploadBytes)
            {
                try { File.Delete(savePath); } catch (IOException) { }
                await res.WriteErrorAsync(413, "payload too large").ConfigureAwait(false);
                return;
            }
            await res.WriteJsonAsync(JsonSerializer.Serialize(
                new UploadResponse(1, name), SampleJson.Default.UploadResponse)).ConfigureAwait(false);
        });

        // 文件下载（支持 Range）
        server.MapGet("/api/download", (req, res) =>
        {
            string name = req.GetQuery("name") ?? "sample.txt";
            if (name.Contains("..") || name.Contains('/') || name.Contains('\\'))
            {
                return res.WriteErrorAsync(400, "invalid name");
            }
            return res.SendFileAsync(Path.Combine(AppContext.BaseDirectory, "data", name), asAttachment: false, req);
        });

        // 协议级自测：裸 socket 发畸形请求，断言拒绝路径（浏览器 fetch 造不出来的用例）
        ProtocolEndpoints.Map(server);

        // ============ 任务 CRUD（内存） ============
        server.MapGet("/api/tasks", (req, res) =>
        {
            TaskItem[] items = TaskStore.Snapshot();
            return res.WriteJsonAsync(JsonSerializer.Serialize(
                new TaskListResponse(1, items.Length, items), SampleJson.Default.TaskListResponse));
        });

        server.MapPost("/api/tasks", async (req, res) =>
        {
            string raw = await req.ReadBodyAsStringAsync().ConfigureAwait(false);
            string title = string.Empty;

            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("title", out JsonElement t) &&
                        t.ValueKind == JsonValueKind.String)
                    {
                        title = t.GetString() ?? string.Empty;
                    }
                }
                catch (JsonException)
                {
                    await res.WriteErrorAsync(400, "invalid json body").ConfigureAwait(false);
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(title)) title = req.GetQuery("title") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(title))
            {
                await res.WriteErrorAsync(400, "title required").ConfigureAwait(false);
                return;
            }
            if (title.Length > 200)
            {
                await res.WriteErrorAsync(400, "title too long (max 200)").ConfigureAwait(false);
                return;
            }

            TaskStore.Item created = TaskStore.Add(title);
            await res.WriteJsonAsync(JsonSerializer.Serialize(
                new TaskCreateResponse(created.Id, created.Title, created.Done),
                SampleJson.Default.TaskCreateResponse), 201).ConfigureAwait(false);
        });

        // 只允许 DELETE：其余方法由路由层自动回 405 并带 Allow 头
        server.MapDelete("/api/tasks/*", (req, res) =>
        {
            string id = LastSegment(req.Path);
            if (!TaskStore.Remove(id)) return res.WriteErrorAsync(404, $"task {id} not found");
            return res.WriteJsonAsync(JsonSerializer.Serialize(
                new TaskDeleteResponse(1, id), SampleJson.Default.TaskDeleteResponse));
        });

        // 上游探活（SSRF 防护）
        server.MapGet("/api/upstream", async (req, res) =>
        {
            string target = req.GetQuery("url") ?? string.Empty;

            // SSRF 防护：只允许 http(s)，且目标解析后不得是回环/内网/链路本地地址。
            // 注意必须校验「解析后的 IP」，只查域名文本会被 nip.io 之类绕过。
            if (!SsrfGuard.IsSafe(target, out SsrfGuard.Verdict verdict))
            {
                ILogger log = req.GetService<ILoggerFactory>()?.CreateLogger("NanoHttp.Sample.Ssrf")
                               ?? NullLogger.Instance;
                NanoHttp.Server.Logging.NanoLogger.SsrfBlocked(log, target, verdict.ToString());
                await res.WriteErrorAsync(400, $"url rejected: {verdict}").ConfigureAwait(false);
                return;
            }

            var uri = new Uri(target);

            try
            {
                using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
                {
                    Timeout = TimeSpan.FromSeconds(8),
                };
                using HttpResponseMessage r = await http.GetAsync(uri).ConfigureAwait(false);
                await res.WriteJsonAsync(JsonSerializer.Serialize(
                    new UpstreamResponse(1, (int)r.StatusCode), SampleJson.Default.UpstreamResponse)).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                await res.WriteErrorAsync(502, "upstream error").ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                await res.WriteErrorAsync(504, "upstream timeout").ConfigureAwait(false);
            }
        });
    }

    private static void RegisterWebSocket(NanoWebServer server)
    {
        server.WebSockets.OnConnectionChanged = (id, connected) =>
        {
            Console.WriteLine($"[ws] {id} {(connected ? "connected" : "disconnected")} (online={server.WebSockets.Count})");
            return Task.CompletedTask;
        };

        server.WebSockets.OnMessage = async (id, message, reply) =>
        {
            string escaped = message.Replace("\\", "\\\\").Replace("\"", "\\\"");
            await reply($"{{\"echo\":\"{escaped}\",\"client\":\"{id}\"}}").ConfigureAwait(false);
        };
    }

    private static string LastSegment(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        string trimmed = path.TrimEnd('/');
        int i = trimmed.LastIndexOf('/');
        return i < 0 ? string.Empty : trimmed[(i + 1)..];
    }

    /// <summary>
    /// 从 JSON 体里取 apiKey。
    /// 返回 false 表示体不是合法 JSON 对象（调用方应回 400）。
    /// </summary>
    private static bool TryReadApiKey(string json, out string? apiKey)
    {
        apiKey = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("apiKey", out JsonElement v) && v.ValueKind == JsonValueKind.String)
            {
                apiKey = v.GetString();
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
