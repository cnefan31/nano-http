namespace NanoHttp.OpcUa;

/// <summary>点位写回结果。</summary>
public enum OpcUaWriteResult
{
    /// <summary>写入成功。</summary>
    Ok = 0,

    /// <summary>节点不存在。</summary>
    NodeNotWritable = 1,

    /// <summary>类型不匹配。</summary>
    TypeMismatch = 2,

    /// <summary>被拒绝（自定义校验/业务规则）。</summary>
    Denied = 3,
}

/// <summary>一个 OPC UA 节点（对象节点或变量节点）。</summary>
public sealed class OpcUaNode
{
    /// <summary>NodeId。</summary>
    public required OpcUaNodeId NodeId { get; init; }

    /// <summary>BrowseName（命名空间索引 + 名字）。</summary>
    public required OpcUaQualifiedName BrowseName { get; init; }

    /// <summary>显示名。</summary>
    public string? DisplayName { get; init; }

    /// <summary>说明。</summary>
    public string? Description { get; init; }

    /// <summary>节点类。</summary>
    public OpcUaNodeClass NodeClass { get; init; } = OpcUaNodeClass.Variable;

    /// <summary>父节点（null 表示挂在 ObjectsFolder 下）。</summary>
    public OpcUaNodeId? Parent { get; init; }

    /// <summary>变量值类型（仅 Variable）。</summary>
    public OpcUaBuiltInType DataType { get; init; } = OpcUaBuiltInType.Double;

    /// <summary>是否允许外部写入（仅 Variable）。</summary>
    public bool Writable { get; init; }

    /// <summary>值（仅 Variable）。由 <c>OpcUaServer.UpdateValue(...)</c> 更新。</summary>
    public OpcUaVariant? Value { get; internal set; }

    /// <summary>值的时间戳。</summary>
    public DateTime Timestamp { get; internal set; } = DateTime.UtcNow;
}

/// <summary>OPC UA 地址空间：节点表与读写。线程安全（读写共享锁）。</summary>
public sealed class OpcUaAddressSpace
{
    private readonly Dictionary<OpcUaNodeId, OpcUaNode> _nodes = new();
    private readonly Dictionary<OpcUaNodeId, List<OpcUaNodeId>> _children = new();
    private readonly object _lock = new();
    private uint _nextNumeric = 1000;

    /// <summary>标准 NamespaceArray（ns=0 标准 + ns=1 本服务端 URI）。</summary>
    public IReadOnlyList<string> NamespaceArray { get; }

    /// <summary>本服务端命名空间索引（固定 1）。</summary>
    public const ushort AppNamespaceIndex = 1;

    /// <summary>构造地址空间，注册标准服务器对象与属性。</summary>
    public OpcUaAddressSpace(string applicationUri)
    {
        ArgumentException.ThrowIfNullOrEmpty(applicationUri);
        NamespaceArray = ["http://opcfoundation.org/UA/", applicationUri];
        RegisterStandardNodes();
    }

    /// <summary>注册一个 Object 节点（文件夹）。<paramref name="id"/> 为 null 时自动分配 ns=1 数字 NodeId。</summary>
    public OpcUaNode AddObject(string browseName, OpcUaNodeId? parent = null, OpcUaNodeId? id = null,
        string? displayName = null, string? description = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(browseName);
        lock (_lock)
        {
            OpcUaNodeId nodeId = id ?? NextId();
            if (_nodes.ContainsKey(nodeId)) throw new InvalidOperationException($"节点已存在：{nodeId}");

            var node = new OpcUaNode
            {
                NodeId = nodeId,
                BrowseName = new OpcUaQualifiedName(AppNamespaceIndex, browseName),
                DisplayName = displayName ?? browseName,
                Description = description,
                NodeClass = OpcUaNodeClass.Object,
                Parent = parent,
            };
            AddCore(node);
            return node;
        }
    }

    /// <summary>
    /// 注册一个变量点位（可读写由 <paramref name="writable"/> 决定）。
    /// <paramref name="initial"/> 是 CLR 值，按 <paramref name="dataType"/> 装箱。
    /// </summary>
    public OpcUaNode AddVariable(
        string browseName,
        OpcUaBuiltInType dataType,
        object? initial = null,
        bool writable = false,
        OpcUaNodeId? parent = null,
        OpcUaNodeId? id = null,
        string? displayName = null,
        string? description = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(browseName);
        lock (_lock)
        {
            OpcUaNodeId nodeId = id ?? NextId();
            if (_nodes.ContainsKey(nodeId)) throw new InvalidOperationException($"节点已存在：{nodeId}");

            var node = new OpcUaNode
            {
                NodeId = nodeId,
                BrowseName = new OpcUaQualifiedName(AppNamespaceIndex, browseName),
                DisplayName = displayName ?? browseName,
                Description = description,
                NodeClass = OpcUaNodeClass.Variable,
                Parent = parent,
                DataType = dataType,
                Writable = writable,
                Value = OpcUaVariant.Box(dataType, initial),
                Timestamp = DateTime.UtcNow,
            };
            AddCore(node);
            return node;
        }
    }

    private void AddCore(OpcUaNode node)
    {
        _nodes[node.NodeId] = node;

        OpcUaNodeId parentId = node.Parent ?? OpcUaStandardNodes.ObjectsFolder;
        if (!_children.TryGetValue(parentId, out List<OpcUaNodeId>? list))
        {
            list = new List<OpcUaNodeId>();
            _children[parentId] = list;
        }
        list.Add(node.NodeId);
    }

    private OpcUaNodeId NextId() => OpcUaNodeId.Numeric(AppNamespaceIndex, _nextNumeric++);

    /// <summary>取节点（不存在返回 null）。</summary>
    public OpcUaNode? TryGetNode(OpcUaNodeId id)
    {
        lock (_lock) return _nodes.TryGetValue(id, out OpcUaNode? node) ? node : null;
    }

    /// <summary>取某个节点的子节点（顺序与注册顺序一致）。</summary>
    public IReadOnlyList<OpcUaNode> GetChildren(OpcUaNodeId parentId)
    {
        lock (_lock)
        {
            if (!_children.TryGetValue(parentId, out List<OpcUaNodeId>? ids)) return [];
            var result = new List<OpcUaNode>(ids.Count);
            foreach (OpcUaNodeId id in ids)
            {
                if (_nodes.TryGetValue(id, out OpcUaNode? node)) result.Add(node);
            }
            return result;
        }
    }

    /// <summary>所有节点（注册顺序）。</summary>
    public IReadOnlyList<OpcUaNode> AllNodes
    {
        get { lock (_lock) return _nodes.Values.ToList(); }
    }

    /// <summary>内部：更新变量值（不做类型检查，由上层保证）。</summary>
    internal void SetValueInternal(OpcUaNode node, OpcUaVariant value, DateTime timestamp)
    {
        node.Value = value;
        node.Timestamp = timestamp;
    }

    /// <summary>内部：判断父节点是否存在。</summary>
    internal bool Contains(OpcUaNodeId id)
    {
        lock (_lock) return _nodes.ContainsKey(id);
    }

    private void RegisterStandardNodes()
    {
        // Root / Objects 文件夹：客户端通常从 ObjectsFolder 开始 Browse。
        AddStandardObject(OpcUaStandardNodes.RootFolder, null, "Root", "Root", opcUaNamespace: true);
        AddStandardChild(OpcUaStandardNodes.RootFolder, OpcUaStandardNodes.ObjectsFolder);
        AddStandardObject(OpcUaStandardNodes.ObjectsFolder, OpcUaStandardNodes.RootFolder, "Objects", "Objects", opcUaNamespace: true);

        // Server 对象与它的属性（客户端常用：NamespaceArray / ServerStatus.State / ServiceLevel）。
        AddStandardObject(OpcUaStandardNodes.Server, OpcUaStandardNodes.ObjectsFolder, "Server", "Server");

        AddStandardVariable(OpcUaStandardNodes.ServerArray, OpcUaStandardNodes.Server, "ServerArray",
            OpcUaBuiltInType.String, new[] { "urn:nanohttp:opcua:server" }, readOnly: true);

        AddStandardVariable(OpcUaStandardNodes.NamespaceArray, OpcUaStandardNodes.Server, "NamespaceArray",
            OpcUaBuiltInType.String, NamespaceArray.ToArray(), readOnly: true);

        AddStandardObject(OpcUaStandardNodes.ServerStatus, OpcUaStandardNodes.Server, "ServerStatus", "ServerStatus");

        AddStandardVariable(OpcUaStandardNodes.ServerStatusStartTime, OpcUaStandardNodes.ServerStatus, "StartTime",
            OpcUaBuiltInType.DateTime, DateTime.UtcNow, readOnly: true);

        AddStandardVariable(OpcUaStandardNodes.ServerStatusCurrentTime, OpcUaStandardNodes.ServerStatus, "CurrentTime",
            OpcUaBuiltInType.DateTime, DateTime.UtcNow, readOnly: true);

        AddStandardVariable(OpcUaStandardNodes.ServerStatusState, OpcUaStandardNodes.ServerStatus, "State",
            OpcUaBuiltInType.Int32, 0, readOnly: true);

        AddStandardVariable(OpcUaStandardNodes.ServiceLevel, OpcUaStandardNodes.Server, "ServiceLevel",
            OpcUaBuiltInType.Byte, (byte)255, readOnly: true);
    }

    private void AddStandardObject(OpcUaNodeId id, OpcUaNodeId? parent, string name, string display,
        bool opcUaNamespace = false)
    {
        var node = new OpcUaNode
        {
            NodeId = id,
            BrowseName = new OpcUaQualifiedName(opcUaNamespace ? (ushort)0 : AppNamespaceIndex, name),
            DisplayName = display,
            NodeClass = OpcUaNodeClass.Object,
            Parent = parent,
        };
        _nodes[id] = node;
        if (parent is not null) AddStandardChild(parent.Value, id);
    }

    private void AddStandardChild(OpcUaNodeId parent, OpcUaNodeId child)
    {
        if (!_children.TryGetValue(parent, out List<OpcUaNodeId>? list))
        {
            list = new List<OpcUaNodeId>();
            _children[parent] = list;
        }
        list.Add(child);
    }

    private void AddStandardVariable(OpcUaNodeId id, OpcUaNodeId parent, string name, OpcUaBuiltInType type,
        object? initial, bool readOnly)
    {
        var node = new OpcUaNode
        {
            NodeId = id,
            BrowseName = new OpcUaQualifiedName(0, name),
            DisplayName = name,
            NodeClass = OpcUaNodeClass.Variable,
            Parent = parent,
            DataType = type,
            Writable = !readOnly,
            Value = OpcUaVariant.Box(type, initial),
            Timestamp = DateTime.UtcNow,
        };
        _nodes[id] = node;
        AddStandardChild(parent, id);
    }
}
