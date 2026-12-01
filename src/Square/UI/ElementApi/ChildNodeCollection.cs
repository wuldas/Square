namespace Square.UI.ElementApi;

using Square.Runtime;

/// <summary>
/// Child node list, aligned with DOM <c>childNodes</c>.
/// </summary>
public sealed class ChildNodeCollection : IList<Node>
{
    private readonly Element _owner;
    private readonly List<Node> _list = [];
    private int[]? _elementIndices;

    internal ChildNodeCollection(Element owner) { _owner = owner; }

    /// <summary>获取或设置指定索引处的子节点（设置不支持，抛出异常）。</summary>
    public Node this[int index]
    {
        get => _list[index];
        set => throw new NotSupportedException("Use Insert/RemoveAt to manage child nodes");
    }

    /// <summary>子节点数量。</summary>
    public int Count => _list.Count;

    internal int ElementCount { get; private set; }

    // Text and element nodes share one list. Only mixed lists need a separate index.
    internal int GetElementNodeIndex(int index)
    {
        if ((uint)index >= (uint)ElementCount) throw new ArgumentOutOfRangeException(nameof(index));
        if (ElementCount == Count) return index;
        if (_elementIndices == null)
        {
            var indices = new int[ElementCount];
            var next = 0;
            for (var i = 0; i < _list.Count; i++)
                if (_list[i] is Element) indices[next++] = i;
            _elementIndices = indices;
        }
        return _elementIndices[index];
    }

    /// <summary>是否只读。</summary>
    public bool IsReadOnly => false;

    /// <summary>追加子节点。</summary>
    public void Add(Node item)
    {
        ValidateNewChild(item);
        _list.Add(item);
        Attach(item);
    }

    /// <summary>批量追加子节点。</summary>
    public void AddRange(IEnumerable<Node> items)
    {
        foreach (var item in items) Add(item);
    }

    /// <summary>在指定索引处插入子节点。</summary>
    public void Insert(int index, Node item)
    {
        ValidateNewChild(item);
        _list.Insert(index, item);
        Attach(item);
    }

    /// <summary>在参考子节点之前插入子节点。</summary>
    public void InsertBefore(Node newChild, Node refChild)
    {
        var index = _list.IndexOf(refChild);
        if (index < 0) throw new ArgumentException("refChild not found");
        Insert(index, newChild);
    }

    internal void Move(int oldIndex, int newIndex)
    {
        if (oldIndex == newIndex) return;
        var item = _list[oldIndex];
        _list.RemoveAt(oldIndex);
        _list.Insert(newIndex, item);
        _elementIndices = null;
        if (item is Element) _owner.Style.InvalidateSelectorSiblings();
        InvalidateStructure();
    }

    /// <summary>移除指定子节点。</summary>
    public bool Remove(Node item)
    {
        var index = _list.IndexOf(item);
        if (index < 0) return false;
        RemoveAt(index);
        return true;
    }

    /// <summary>移除指定索引处的子节点。</summary>
    public void RemoveAt(int index)
    {
        var item = _list[index];
        DetachIfNeeded(item);
        if ((uint)index >= (uint)_list.Count || !ReferenceEquals(_list[index], item))
        {
            index = _list.IndexOf(item);
            if (index < 0) return;
        }
        _list.RemoveAt(index);
        _elementIndices = null;
        item.ParentNode = null;
        if (item is Element element)
        {
            ElementCount--;
            _owner.Style.InvalidateSelectorSiblings();
            element.Style.ClearComputedStylesRecursive();
            _owner.OnChildRemoved(element);
        }
        InvalidateStructure(item);
    }

    /// <summary>清空所有子节点。</summary>
    public void Clear()
    {
        foreach (var item in _list)
        {
            DetachIfNeeded(item);
            item.ParentNode = null;
            if (item is Element element)
            {
                element.Style.ClearComputedStylesRecursive();
                _owner.OnChildRemoved(element);
            }
        }
        _list.Clear();
        _elementIndices = null;
        ElementCount = 0;
        _owner.Style.InvalidateSelectorSiblings();
        InvalidateStructure();
    }

    /// <summary>返回指定子节点的索引。</summary>
    public int IndexOf(Node item) => _list.IndexOf(item);

    /// <summary>是否包含指定子节点。</summary>
    public bool Contains(Node item) => _list.Contains(item);

    /// <summary>复制到数组。</summary>
    public void CopyTo(Node[] array, int arrayIndex) => _list.CopyTo(array, arrayIndex);

    /// <summary>返回子节点枚举器（结构体枚举器，foreach 不分配）。</summary>
    public List<Node>.Enumerator GetEnumerator() => _list.GetEnumerator();

    /// <inheritdoc />
    IEnumerator<Node> IEnumerable<Node>.GetEnumerator() => GetEnumerator();

    /// <inheritdoc />
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    private void ValidateNewChild(Node item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.ParentNode != null) throw new InvalidOperationException("Node already has a parent");
        if (ReferenceEquals(item, _owner)) throw new InvalidOperationException("Cannot add an element as its own child");
    }

    private void Attach(Node item)
    {
        _elementIndices = null;
        item.ParentNode = _owner;
        if (item is Element attachedElement)
        {
            ElementCount++;
            _owner.Style.InvalidateSelectorSiblings();
            attachedElement.Style.ClearComputedStylesRecursive();
        }
        item.OwnerDocument = _owner.OwnerDocument;
        if (_owner.OwnerDocument != null)
            _owner.OwnerDocument.AssignOwnerDocument(item);
        if (item is Element element)
        {
            _owner.OnChildAdded(element);
            AttachIfNeeded(element);
        }
        InvalidateStructure(item, added: true);
    }

    private void InvalidateStructure(Node? child = null, bool added = false)
    {
        _owner.InvalidateStructureRevision();
        _owner.InvalidateHitTestOrder();
        if (child == null) _owner.Invalidate(ElementInvalidation.Style | ElementInvalidation.Layout);
        else _owner.InvalidateChildList(child, added);
        _owner.AppWindow?.NotifyInspectionChanged(
            Square.Hosting.ElementInspectionChangeKind.Structure |
            Square.Hosting.ElementInspectionChangeKind.Styles);
    }

    private void AttachIfNeeded(Element item)
    {
        if (_owner.IsAttached) ((IComponentLifecycle)item).OnAttached();
        if (_owner.IsLoaded) ((IComponentLifecycle)item).OnLoaded();
    }

    private static void DetachIfNeeded(Node item)
    {
        if (item is not Element element) return;
        if (element.IsLoaded) ((IComponentLifecycle)element).OnUnloaded();
        if (element.IsAttached) ((IComponentLifecycle)element).OnDetached();
    }
}
