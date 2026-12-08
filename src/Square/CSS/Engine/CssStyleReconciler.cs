using Square.CSS.Ast;
using Square.CSS.Properties;
using Square.UI;
using Square.UI.ElementApi;

namespace Square.CSS.Engine;

public static class CssStyleReconciler
{
    private static readonly object Gate = new();
    private static readonly object ApplyGate = new();
    private static readonly List<StyleScope> Scopes = [];
    // null means replay the subtree. Child-list-only changes retain just the inserted roots.
    private static readonly Dictionary<Element, HashSet<Element>?> PendingStyles = new(ReferenceEqualityComparer.Instance);
    [ThreadStatic]
    private static int _applying;

    static CssStyleReconciler()
    {
        Element.GeneralStyleInvalidated += MarkDirty;
        Element.ChildListStyleInvalidated += MarkChildListDirty;
        Element.InteractionStyleInvalidated += MarkInteractionStyleDirty;
    }

    public static bool HasWork
    {
        get { lock (Gate) return PendingStyles.Count > 0; }
    }

    internal static bool HasWorkForTree(Element root)
    {
        ArgumentNullException.ThrowIfNull(root);
        lock (Gate)
            return PendingStyles.Keys.Any(element => ReferenceEquals(FindTreeRoot(element), root));
    }

    internal static bool HasRunningAnimationsForTree(Element root)
    {
        lock (Gate)
        {
            foreach (var scope in Scopes)
                if (scope.Animations.HasRunningAnimations && ReferenceEquals(FindTreeRoot(scope.Root), root))
                    return true;
        }
        return false;
    }

    internal static void RegisterScope(CssEngine engine, Element root)
    {
        _ = HasWork; // Ensures the static constructor subscribed to Element.StyleInvalidated.
        lock (Gate)
        {
            foreach (var scope in Scopes)
            {
                if (ReferenceEquals(scope.Engine, engine) && ReferenceEquals(scope.Root, root))
                    return;
            }
            Scopes.Add(new StyleScope(engine, root));
        }
    }

    internal static void ApplyScope(CssEngine engine, Element root)
    {
        lock (ApplyGate)
        {
            RegisterScope(engine, root);
            var scrollbarPseudoStyleChanges = new HashSet<Element>();
            engine.ApplyStylesToTreeCore(root, scrollbarPseudoStyleChanges);
            foreach (var changed in CssEngine.FinalizePseudoElements(root))
                changed.Invalidate(ElementInvalidation.Layout | ElementInvalidation.DisplayTree | ElementInvalidation.HitTest);
            foreach (var changed in scrollbarPseudoStyleChanges)
                changed.Invalidate(ElementInvalidation.Layout | ElementInvalidation.DisplayTree | ElementInvalidation.HitTest);
            RefreshAnimations(engine, root);
        }
    }

    internal static IDisposable ApplyOwnedScope(CssEngine engine, Element root)
    {
        try
        {
            ApplyScope(engine, root);
            return new ScopeRegistration(engine, root);
        }
        catch
        {
            UnregisterScope(engine, root);
            throw;
        }
    }

    /// <summary>刷新所有脏元素的样式，重新应用级联样式并推进动画。</summary>
    public static void Flush()
    {
        FlushCore(root: null);
    }

    internal static void Flush(Element root)
    {
        ArgumentNullException.ThrowIfNull(root);
        FlushCore(root);
    }

    private static void FlushCore(Element? root)
    {
        lock (ApplyGate)
        {
            StyleScope[] scopes;
            KeyValuePair<Element, HashSet<Element>?>[] changes;
            lock (Gate)
            {
                if (PendingStyles.Count == 0) return;
                if (root == null)
                {
                    changes = PendingStyles.ToArray();
                    PendingStyles.Clear();
                }
                else
                {
                    changes = PendingStyles
                        .Where(change => ReferenceEquals(FindTreeRoot(change.Key), root))
                        .ToArray();
                    if (changes.Length == 0) return;
                    foreach (var change in changes)
                        PendingStyles.Remove(change.Key);
                }
                scopes = Scopes
                    .Where(scope => changes.Any(change => AreInSameStyleBranch(scope.Root, change.Key)))
                    .ToArray();
                var expand = scopes.Any(scope => scope.Engine.HasSiblingCombinators);
                if (expand || changes.Any(change => change.Key is CssGeneratedPseudoElement))
                {
                    scopes = Scopes.Where(scope => changes.Any(change =>
                        AreInSameStyleBranch(scope.Root, GetStyleReplayRoot(change.Key, expand)))).ToArray();
                }
            }
            if (scopes.Length == 0) return;

            _applying++;
            try
            {
                var expandToParent = scopes.Any(scope => scope.Engine.HasSiblingCombinators);
                var replayChildLists = expandToParent || changes.Any(change => change.Value != null) &&
                    scopes.Any(scope => scope.Engine.UsesChildListSelectors());
                var roots = new List<Element>();
                foreach (var (element, additions) in changes)
                {
                    if (additions == null || replayChildLists)
                        roots.Add(GetStyleReplayRoot(element, expandToParent));
                    else
                        foreach (var child in additions)
                            if (ReferenceEquals(child.Parent, element)) roots.Add(child);
                }
                var styleRoots = MinimizeRoots(roots);
                var styleSnapshots = styleRoots.Select(CaptureStyleSnapshot).ToArray();
                var pseudoElementChanges = new HashSet<Element>();
                var scrollbarPseudoStyleChanges = new HashSet<Element>();

                using (Element.SuppressInvalidation())
                {
                    foreach (var styleRoot in styleRoots)
                    {
                        styleRoot.Style.ClearComputedStylesRecursive();
                        ClearCascadedSubtree(styleRoot, scrollbarPseudoStyleChanges);
                    }

                    foreach (var styleRoot in styleRoots)
                    {
                        foreach (var scope in scopes)
                        {
                            var target = IsAncestorOrSelf(scope.Root, styleRoot) ? styleRoot : scope.Root;
                            if (AreInSameStyleBranch(target, styleRoot))
                                scope.Engine.ApplyStylesToTreeCore(target, scrollbarPseudoStyleChanges);
                        }
                    }
                    foreach (var scopeRoot in MinimizeRoots(scopes.Select(scope => scope.Root)))
                        pseudoElementChanges.UnionWith(CssEngine.FinalizePseudoElements(scopeRoot));
                    var changedBranches = changes.Select(change => change.Key).Concat(pseudoElementChanges);
                    if (scopes.Any(scope => scope.Animations.NeedsRefresh(scope.Root, styleRoots, changedBranches)))
                        foreach (var scope in scopes)
                            scope.Animations.Attach(scope.Root);
                }

                foreach (var snapshot in styleSnapshots)
                    ApplyStyleDifferences(snapshot);
                foreach (var changed in pseudoElementChanges)
                    changed.Invalidate(ElementInvalidation.Layout | ElementInvalidation.DisplayTree | ElementInvalidation.HitTest);
                foreach (var changed in scrollbarPseudoStyleChanges)
                    changed.Invalidate(ElementInvalidation.Layout | ElementInvalidation.DisplayTree | ElementInvalidation.HitTest);
            }
            finally
            {
                _applying--;
            }
        }
    }

    private static Element GetStyleReplayRoot(Element element, bool expandToParent)
    {
        if (element is CssGeneratedPseudoElement && element.Parent != null) return element.Parent;
        return expandToParent && element.Parent != null ? element.Parent : element;
    }

    internal static void RefreshAnimations(CssEngine engine, Element root)
    {
        lock (Gate)
        {
            foreach (var scope in Scopes)
            {
                if (!ReferenceEquals(scope.Engine, engine) || !ReferenceEquals(scope.Root, root)) continue;
                scope.Animations.Attach(root);
                return;
            }
        }
    }

    internal static void ReapplyScopesToTree(Element root)
    {
        lock (ApplyGate)
        {
            StyleScope[] scopes;
            lock (Gate)
                scopes = Scopes.Where(scope => ReferenceEquals(FindTreeRoot(scope.Root), root)).ToArray();
            if (scopes.Length == 0) return;

            var styleSnapshot = CaptureStyleSnapshot(root);
            IReadOnlyCollection<Element> pseudoElementChanges;
            var scrollbarPseudoStyleChanges = new HashSet<Element>();
            using (Element.SuppressInvalidation())
            {
                root.Style.ClearComputedStylesRecursive();
                ClearCascadedSubtree(root, scrollbarPseudoStyleChanges);
                foreach (var scope in scopes)
                {
                    scope.Engine.ApplyStylesToTreeCore(scope.Root, scrollbarPseudoStyleChanges);
                    scope.Animations.Attach(scope.Root);
                }
                pseudoElementChanges = CssEngine.FinalizePseudoElements(root);
            }
            ApplyStyleDifferences(styleSnapshot);
            foreach (var changed in pseudoElementChanges)
                changed.Invalidate(ElementInvalidation.Layout | ElementInvalidation.DisplayTree | ElementInvalidation.HitTest);
            foreach (var changed in scrollbarPseudoStyleChanges)
                changed.Invalidate(ElementInvalidation.Layout | ElementInvalidation.DisplayTree | ElementInvalidation.HitTest);
        }
    }

    internal static void InvalidateScopes(CssEngine engine)
    {
        Element[] roots;
        lock (Gate)
            roots = Scopes.Where(scope => ReferenceEquals(scope.Engine, engine))
                .Select(scope => scope.Root)
                .Distinct()
                .ToArray();
        foreach (var root in roots)
        {
            root.Invalidate(ElementInvalidation.Style);
            root.AppWindow?.NotifyInspectionChanged(Square.Hosting.ElementInspectionChangeKind.Styles);
        }
    }

    internal static IReadOnlyList<CssInspectionRule> GetMatchedRules(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        StyleScope[] scopes;
        lock (Gate)
            scopes = Scopes.Where(scope => IsAncestorOrSelf(scope.Root, element)).ToArray();

        return scopes
            .SelectMany(scope => scope.Engine.GetMatchedRules(element))
            .ToArray();
    }

    /// <summary>返回当前为给定元素树提供样式的 distinct 引擎，供运行时样式编辑器枚举资源。</summary>
    internal static IReadOnlyList<CssEngine> GetInspectionEngines(Element root)
    {
        ArgumentNullException.ThrowIfNull(root);
        lock (Gate)
        {
            var engines = new List<CssEngine>();
            foreach (var scope in Scopes)
                if (ReferenceEquals(FindTreeRoot(scope.Root), root) && !engines.Contains(scope.Engine))
                    engines.Add(scope.Engine);
            return engines;
        }
    }

    /// <summary>Resolve an animation from the closest registered component scope.</summary>
    internal static KeyFramesRule? GetKeyFrames(Element element, string name)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (Gate)
            for (var i = Scopes.Count - 1; i >= 0; i--)
                if (IsAncestorOrSelf(Scopes[i].Root, element) &&
                    Scopes[i].Engine.GetKeyFrames(name) is { } keyFrames)
                    return keyFrames;
        return null;
    }

    /// <summary>释放与指定元素树关联的 CSS scope 和待处理样式失效。</summary>
    public static void UnregisterScopesForTree(Element root)
    {
        ArgumentNullException.ThrowIfNull(root);
        StyleScope[] removed;
        lock (ApplyGate)
        {
            lock (Gate)
            {
                removed = Scopes.Where(scope => ReferenceEquals(FindTreeRoot(scope.Root), root)).ToArray();
                Scopes.RemoveAll(scope => removed.Contains(scope));
                RemovePending(element => ReferenceEquals(FindTreeRoot(element), root));
            }
            foreach (var scope in removed)
                scope.Animations.Clear();
            lock (Gate)
                RemovePending(element => ReferenceEquals(FindTreeRoot(element), root));
        }
    }

    internal static void ClearPendingForSubtree(Element subtree)
    {
        ArgumentNullException.ThrowIfNull(subtree);
        lock (Gate)
            RemovePending(element => IsAncestorOrSelf(subtree, element));
    }

    private static void RemovePending(Predicate<Element> matches)
    {
        foreach (var element in PendingStyles.Keys)
            if (matches(element)) PendingStyles.Remove(element);
    }

    private static void UnregisterScope(CssEngine engine, Element root)
    {
        StyleScope? removed = null;
        lock (ApplyGate)
        {
            lock (Gate)
            {
                var index = Scopes.FindIndex(scope =>
                    ReferenceEquals(scope.Engine, engine) && ReferenceEquals(scope.Root, root));
                if (index >= 0)
                {
                    removed = Scopes[index];
                    Scopes.RemoveAt(index);
                }
                RemovePending(element => IsAncestorOrSelf(root, element));
            }
            removed?.Animations.Clear();
            lock (Gate)
                RemovePending(element => IsAncestorOrSelf(root, element));
        }
    }

    /// <summary>Advances animations owned by CSS scopes in the supplied element tree.</summary>
    public static bool TickAnimations(Element root, float deltaSeconds)
    {
        if (!HasRunningAnimationsForTree(root)) return false;
        StyleScope[] scopes;
        lock (Gate)
            scopes = Scopes.Where(scope => ReferenceEquals(FindTreeRoot(scope.Root), root)).ToArray();

        var running = false;
        foreach (var scope in scopes)
        {
            if (!scope.Animations.HasRunningAnimations) continue;
            running = true; // The final tick still needs a frame to present its terminal value.
            scope.Animations.Tick(deltaSeconds);
        }
        return running;
    }

    private static void MarkDirty(Element element)
    {
        if (_applying > 0) return;
        lock (Gate)
            PendingStyles[element] = null;
    }

    private static void MarkChildListDirty(Element parent, Node child, bool added)
    {
        if (_applying > 0) return;
        lock (Gate)
        {
            if (child is CssGeneratedPseudoElement)
            {
                PendingStyles[parent] = null;
                return;
            }
            if (!PendingStyles.TryGetValue(parent, out var additions))
                PendingStyles.Add(parent, additions = new(ReferenceEqualityComparer.Instance));
            if (additions == null || child is not Element element) return;
            if (added) additions.Add(element);
            else additions.Remove(element);
        }
    }

    private static void MarkInteractionStyleDirty(Element element, string pseudo)
    {
        if (_applying > 0) return;
        lock (Gate)
        {
            foreach (var scope in Scopes)
            {
                if (!AreInSameStyleBranch(scope.Root, element) ||
                    !scope.Engine.HasInteractionStyleDependency(element, pseudo)) continue;
                PendingStyles[element] = null;
                break;
            }
        }
    }

    private static void ClearCascadedSubtree(Element element, ISet<Element>? scrollbarPseudoStyleChanges = null)
    {
        element.Style.ClearCascaded();
        if (element.ClearScrollbarPseudoStyles())
            scrollbarPseudoStyleChanges?.Add(element);
        foreach (var child in element.Children.ToArray())
            if (ReferenceEquals(child.Parent, element)) ClearCascadedSubtree(child, scrollbarPseudoStyleChanges);
    }

    private static Element FindTreeRoot(Element element)
    {
        while (element.Parent != null)
            element = element.Parent;
        return element;
    }

    private static bool AreInSameStyleBranch(Element scopeRoot, Element dirtyElement) =>
        IsAncestorOrSelf(scopeRoot, dirtyElement) || IsAncestorOrSelf(dirtyElement, scopeRoot);

    internal static bool IsAncestorOrSelf(Element ancestor, Element element)
    {
        for (var current = element; current != null; current = current.Parent)
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    private static Element[] MinimizeRoots(IEnumerable<Element> elements)
    {
        var roots = elements.Distinct().ToArray();
        if (roots.Length < 2) return roots;
        var candidates = roots.ToHashSet();
        return roots.Where(element =>
        {
            for (var parent = element.Parent; parent != null; parent = parent.Parent)
                if (candidates.Contains(parent)) return false;
            return true;
        }).ToArray();
    }

    private static StyleSnapshot CaptureStyleSnapshot(Element element)
    {
        var properties = CaptureEffectiveProperties(element);
        var authorSpecified = properties.Keys
            .Where(element.Style.IsAuthorSpecified)
            .ToHashSet(StringComparer.Ordinal);
        var children = element.Children.Select(CaptureStyleSnapshot).ToArray();
        return new StyleSnapshot(element, properties, authorSpecified, children);
    }

    private static void ApplyStyleDifferences(StyleSnapshot snapshot)
    {
        foreach (var child in snapshot.Children)
            ApplyStyleDifferences(child);

        var current = CaptureEffectiveProperties(snapshot.Element);
        var currentAuthorSpecified = current.Keys
            .Where(snapshot.Element.Style.IsAuthorSpecified)
            .ToHashSet(StringComparer.Ordinal);
        var invalidation = ElementInvalidation.None;
        foreach (var property in snapshot.Properties.Keys.Concat(current.Keys).Distinct(StringComparer.Ordinal))
        {
            snapshot.Properties.TryGetValue(property, out var previousValue);
            current.TryGetValue(property, out var currentValue);
            if (!string.Equals(previousValue, currentValue, StringComparison.Ordinal) ||
                snapshot.AuthorSpecified.Contains(property) != currentAuthorSpecified.Contains(property))
                invalidation |= StyleInvalidation.ForProperty(property);
        }

        if (invalidation != ElementInvalidation.None)
            snapshot.Element.Invalidate(invalidation);
    }

    private static Dictionary<string, string> CaptureEffectiveProperties(Element element)
    {
        var properties = element.Style.GetAll()
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var property in CssPropertyRegistry.InheritedPropertyNames)
        {
            var value = element.Style.Get(property);
            if (value != null) properties[property] = value;
        }
        if (element.Parent != null)
            foreach (var property in element.Parent.Style.GetAll().Keys.Where(key => key.StartsWith("--", StringComparison.Ordinal)))
            {
                var value = element.Style.Get(property);
                if (value != null) properties[property] = value;
            }
        return properties;
    }

    private sealed record StyleSnapshot(
        Element Element,
        IReadOnlyDictionary<string, string> Properties,
        IReadOnlySet<string> AuthorSpecified,
        IReadOnlyList<StyleSnapshot> Children);

    private sealed class StyleScope
    {
        public StyleScope(CssEngine engine, Element root)
        {
            Engine = engine;
            Root = root;
            Animations = new CssAnimationManager(engine);
        }

        public CssEngine Engine { get; }
        public Element Root { get; }
        public CssAnimationManager Animations { get; }
    }

    private sealed class ScopeRegistration(CssEngine engine, Element root) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            UnregisterScope(engine, root);
        }
    }
}
