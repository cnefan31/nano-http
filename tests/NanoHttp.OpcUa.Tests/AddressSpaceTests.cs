using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using NanoHttp.OpcUa;
using NanoHttp.OpcUa.Encoding;
using Xunit;

namespace NanoHttp.OpcUa.Tests;

/// <summary>地址空间与服务器基础测试（不走网络）。</summary>
public class AddressSpaceTests
{
    [Fact]
    public void StandardNodesAreRegistered()
    {
        var space = new OpcUaAddressSpace("urn:test:app");

        Assert.NotNull(space.TryGetNode(OpcUaStandardNodes.RootFolder));
        Assert.NotNull(space.TryGetNode(OpcUaStandardNodes.ObjectsFolder));
        Assert.NotNull(space.TryGetNode(OpcUaStandardNodes.Server));
        Assert.NotNull(space.TryGetNode(OpcUaStandardNodes.NamespaceArray));
        Assert.NotNull(space.TryGetNode(OpcUaStandardNodes.ServerStatusCurrentTime));
        Assert.NotNull(space.TryGetNode(OpcUaStandardNodes.ServiceLevel));
    }

    [Fact]
    public void NamespaceArrayHasTwoEntries()
    {
        var space = new OpcUaAddressSpace("urn:test:app");
        OpcUaNode? node = space.TryGetNode(OpcUaStandardNodes.NamespaceArray);

        Assert.NotNull(node);
        Assert.True(node!.Value!.IsArray);
        string?[] names = (string?[])node.Value.Array!;
        Assert.Equal(2, names.Length);
        Assert.Equal("http://opcfoundation.org/UA/", names[0]);
        Assert.Equal("urn:test:app", names[1]);
    }

    [Fact]
    public void AddObjectAndVariableWithAutoIds()
    {
        var space = new OpcUaAddressSpace("urn:test:app");
        OpcUaNode process = space.AddObject("Process");

        Assert.Equal(OpcUaAddressSpace.AppNamespaceIndex, process.NodeId.NamespaceIndex);
        Assert.Equal("Process", process.BrowseName.Name);
        Assert.Equal(OpcUaNodeClass.Object, process.NodeClass);

        OpcUaNode temp = space.AddVariable("Temperature", OpcUaBuiltInType.Double, 21.5, writable: false,
            parent: process.NodeId);

        Assert.NotEqual(process.NodeId, temp.NodeId);
        Assert.Equal(OpcUaBuiltInType.Double, temp.DataType);
        Assert.False(temp.Writable);
        Assert.Equal(21.5, (double)temp.Value!.Scalar!);
    }

    [Fact]
    public void AddVariableWithCustomStringId()
    {
        var space = new OpcUaAddressSpace("urn:test:app");
        OpcUaNodeId id = OpcUaNodeId.String(1, "Temperature");
        OpcUaNode node = space.AddVariable("Temperature", OpcUaBuiltInType.Double, 1.0, id: id);

        Assert.Equal(id, node.NodeId);
        Assert.True(node.NodeId.IsString);
        Assert.Same(node, space.TryGetNode(id));
    }

    [Fact]
    public void DuplicateNodeIdRejected()
    {
        var space = new OpcUaAddressSpace("urn:test:app");
        OpcUaNodeId id = OpcUaNodeId.String(1, "Dup");
        space.AddVariable("Dup", OpcUaBuiltInType.Int32, 1, id: id);

        Assert.Throws<InvalidOperationException>(() =>
            space.AddVariable("Dup2", OpcUaBuiltInType.Int32, 1, id: id));
    }

    [Fact]
    public void GetChildrenReturnsRegisteredChildrenInOrder()
    {
        var space = new OpcUaAddressSpace("urn:test:app");
        OpcUaNode folder = space.AddObject("Folder");
        space.AddVariable("A", OpcUaBuiltInType.Int32, 1, parent: folder.NodeId);
        space.AddVariable("B", OpcUaBuiltInType.Int32, 2, parent: folder.NodeId);
        space.AddVariable("C", OpcUaBuiltInType.Int32, 3, parent: folder.NodeId);

        IReadOnlyList<OpcUaNode> children = space.GetChildren(folder.NodeId);
        Assert.Equal(["A", "B", "C"], children.Select(c => c.BrowseName.Name));
    }

    [Fact]
    public void VariablesWithoutParentGoUnderObjectsFolder()
    {
        var space = new OpcUaAddressSpace("urn:test:app");
        OpcUaNode variable = space.AddVariable("Loose", OpcUaBuiltInType.Int32, 1);

        IReadOnlyList<OpcUaNode> children = space.GetChildren(OpcUaStandardNodes.ObjectsFolder);
        Assert.Contains(children, c => c.NodeId == variable.NodeId);
    }

    [Fact]
    public async Task UpdateValueChangesStoredValueAndTimestamp()
    {
        await using var server = new OpcUaServer(new OpcUaServerOptions());
        OpcUaNodeId id = OpcUaNodeId.String(1, "Counter");
        server.AddressSpace.AddVariable("Counter", OpcUaBuiltInType.Int32, 0, writable: true, id: id);

        DateTime before = DateTime.UtcNow;
        bool ok = server.UpdateValue(id, 42);

        Assert.True(ok);
        OpcUaNode? node = server.AddressSpace.TryGetNode(id);
        Assert.Equal(42, (int)node!.Value!.Scalar!);
        Assert.True(node.Timestamp >= before);
    }

    [Fact]
    public async Task UpdateValueReturnsFalseForUnknownNode()
    {
        await using var server = new OpcUaServer(new OpcUaServerOptions());
        Assert.False(server.UpdateValue(OpcUaNodeId.String(1, "Nope"), 1));
    }

    [Fact]
    public async Task UpdateValueReturnsFalseForObjectNode()
    {
        await using var server = new OpcUaServer(new OpcUaServerOptions());
        OpcUaNode folder = server.AddressSpace.AddObject("Folder");
        Assert.False(server.UpdateValue(folder.NodeId, 1));
    }

    [Fact]
    public async Task FindByBrowseNameWorks()
    {
        await using var server = new OpcUaServer(new OpcUaServerOptions());
        OpcUaNode folder = server.AddressSpace.AddObject("Folder");
        OpcUaNode child = server.AddressSpace.AddVariable("Target", OpcUaBuiltInType.Double, 1.0, parent: folder.NodeId);

        OpcUaNode? found = server.FindByBrowseName(folder.NodeId, "Target");
        Assert.NotNull(found);
        Assert.Equal(child.NodeId, found!.NodeId);
        Assert.Null(server.FindByBrowseName(folder.NodeId, "Missing"));
    }

    [Fact]
    public async Task CreateBoundListenSocketHookIsUsed()
    {
        var options = new OpcUaServerOptions { Port = 0 };
        bool called = false;
        options.Transport.CreateBoundListenSocket = endPoint =>
        {
            called = true;
            var socket = new System.Net.Sockets.Socket(endPoint.AddressFamily,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            socket.Bind(endPoint);
            return socket;
        };

        await using var server = new OpcUaServer(options);
        await server.StartAsync();

        Assert.True(called);
        Assert.True(server.BoundPort > 0);
        await server.StopAsync();
    }

    [Fact]
    public async Task StartBindsEphemeralPortAndStops()
    {
        await using var server = new OpcUaServer(new OpcUaServerOptions { Port = 0 });
        await server.StartAsync();

        Assert.True(server.BoundPort > 0);
        Assert.Equal(0, server.SessionCount);

        await server.StopAsync();
    }
}
