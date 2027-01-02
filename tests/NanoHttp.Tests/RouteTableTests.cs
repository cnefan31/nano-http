using NanoHttp.Server.Routing;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>路由路径参数捕获（issue #1 第 1 项）单元测试。</summary>
public class RouteTableTests
{
    [Fact]
    public void SingleParameterIsCaptured()
    {
        var table = new RouteTable();
        table.Add("/api/items/{id}", (_, _) => Task.CompletedTask, "GET");

        RouteMatch match = table.Match("/api/items/42", "GET");
        Assert.True(match.IsMatched);
        Assert.Equal(new[] { "id" }, match.Entry!.ParameterNames);
        Assert.Equal(new[] { "42" }, match.CapturedValues);
    }

    [Fact]
    public void MultipleParametersKeepOrder()
    {
        var table = new RouteTable();
        table.Add("/api/{tenant}/items/{id}", (_, _) => Task.CompletedTask);

        RouteMatch match = table.Match("/api/acme/items/99", "GET");
        Assert.True(match.IsMatched);
        Assert.Equal(new[] { "tenant", "id" }, match.Entry!.ParameterNames);
        Assert.Equal(new[] { "acme", "99" }, match.CapturedValues);
    }

    [Fact]
    public void LiteralRouteTakesPriorityOverParameterRoute()
    {
        var table = new RouteTable();
        table.Add("/api/items/{id}", (_, _) => Task.CompletedTask, "GET");
        table.Add("/api/items/special", (_, _) => Task.CompletedTask, "GET");
        table.Add("/api/items/special/{action}", (_, _) => Task.CompletedTask, "GET");

        RouteMatch exact = table.Match("/api/items/special", "GET");
        Assert.True(exact.IsMatched);
        Assert.False(exact.Entry!.HasParameters);

        RouteMatch moreLiteral = table.Match("/api/items/special/edit", "GET");
        Assert.True(moreLiteral.IsMatched);
        Assert.Equal(new[] { "action" }, moreLiteral.Entry!.ParameterNames);
        Assert.Equal(new[] { "edit" }, moreLiteral.CapturedValues);

        RouteMatch param = table.Match("/api/items/42", "GET");
        Assert.True(param.IsMatched);
        Assert.Equal(new[] { "42" }, param.CapturedValues);
    }

    [Fact]
    public void ExactRouteWithNoParametersHasZeroAllocationCaptured()
    {
        var table = new RouteTable();
        table.Add("/api/health", (_, _) => Task.CompletedTask, "GET");
        table.Add("/api/{x}", (_, _) => Task.CompletedTask, "GET");

        RouteMatch match = table.Match("/api/health", "GET");
        Assert.True(match.IsMatched);
        Assert.Null(match.CapturedValues);
        Assert.Empty(match.Entry!.ParameterNames);
    }

    [Fact]
    public void ParameterAndWildcardCoexist()
    {
        var table = new RouteTable();
        // 注意：RouteTable 的 '*' 是单段通配（不是 Catch-All 尾段）
        table.Add("/files/{bucket}/2026/*", (_, _) => Task.CompletedTask, "GET");

        RouteMatch match = table.Match("/files/photos/2026/a.jpg", "GET");
        Assert.True(match.IsMatched);
        Assert.Equal(new[] { "bucket" }, match.Entry!.ParameterNames);
        Assert.Equal(new[] { "photos" }, match.CapturedValues);
    }

    [Fact]
    public void ParameterRouteWrongMethodReturns405()
    {
        var table = new RouteTable();
        table.Add("/api/items/{id}", (_, _) => Task.CompletedTask, "GET");
        table.Add("/api/items/{id}", (_, _) => Task.CompletedTask, "PUT");

        RouteMatch match = table.Match("/api/items/42", "DELETE");
        Assert.Equal(RouteMatchKind.MethodNotAllowed, match.Kind);
        Assert.Equal(2, match.AllowedMethods.Length);
        Assert.Contains("GET", match.AllowedMethods);
        Assert.Contains("PUT", match.AllowedMethods);
    }

    [Fact]
    public void CaseInsensitiveLiteralAndParameterKey()
    {
        var table = new RouteTable();
        table.Add("/API/Items/{Id}", (_, _) => Task.CompletedTask, "GET");

        RouteMatch match = table.Match("/api/items/42", "GET");
        Assert.True(match.IsMatched);
        Assert.Equal(new[] { "Id" }, match.Entry!.ParameterNames);
        Assert.Equal(new[] { "42" }, match.CapturedValues);
    }

    [Fact]
    public void EmptySegmentDoesNotMatchParameter()
    {
        var table = new RouteTable();
        table.Add("/api/items/{id}", (_, _) => Task.CompletedTask, "GET");
        Assert.False(table.Match("/api/items", "GET").IsMatched);
        Assert.False(table.Match("/api/items//", "GET").IsMatched);
    }

    [Theory]
    [InlineData("/api/{}")]
    [InlineData("/api/pre-{id}")]
    [InlineData("/api/{a/b}")]
    [InlineData("/api/{id}*")]
    public void InvalidParameterSegmentThrows(string path)
    {
        var table = new RouteTable();
        Assert.Throws<ArgumentException>(() => table.Add(path, (_, _) => Task.CompletedTask));
    }
}
