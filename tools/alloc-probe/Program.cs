using System.Net;
using System.Text;
using NanoHttp;
using NanoHttp.Http;

// 用法：probe <总请求数> <预热请求数> <scenario: empty|body|hdrs20>
int total = int.Parse(args[0]);
int warmup = int.Parse(args[1]);
string scenario = args.Length > 2 ? args[2] : "body";

long count = 0;
long baseline = 0;
bool started = false;

byte[] body = Encoding.UTF8.GetBytes("{\"status\":\"ok\",\"runtime\":\"10.0.15\"}");

var srv = new NanoHttpServer();
srv.Handler = (req, res) =>
{
    long n = Interlocked.Increment(ref count);
    if (n == warmup) { baseline = GC.GetTotalAllocatedBytes(precise: true); started = true; }
    if (n >= total + warmup && started)
    {
        long after = GC.GetTotalAllocatedBytes(precise: true);
        Console.WriteLine($"SCENARIO={scenario} 分配={(after - baseline) / (double)total:F0} B/req");
        Console.Out.Flush();
        Environment.Exit(0);
    }

    if (scenario == "empty")
    {
        res.StatusCode = 204;
        res.ContentLength = 0;
        return Task.CompletedTask;
    }

    if (scenario == "string")
    {
        return res.WriteJsonAsync("{\"status\":\"ok\",\"runtime\":\"10.0.15\"}");
    }
    res.StatusCode = 200;
    res.Headers["Content-Type"] = "application/json; charset=utf-8";
    res.ContentLength = body.Length;
    return res.Body.WriteAsync(body).AsTask();
};

srv.Listen(IPAddress.Loopback, 8099);
await srv.StartAsync();
Console.WriteLine("ready");
Console.Out.Flush();
await Task.Delay(Timeout.Infinite);
