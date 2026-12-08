using Square.CSS.Ast;
using Square.UI;

namespace Square.CSS.Engine;

/// <summary>管理元素树中 CSS 动画的创建与推进。</summary>
public sealed class CssAnimationManager
{
    private readonly CssEngine _engine;
    private readonly List<CssAnimationTimeline> _timelines = [];
    private readonly Dictionary<Element, Element?> _animatedParents = new(ReferenceEqualityComparer.Instance);
    private int _timelineRevision;

    /// <summary>初始化 CssAnimationManager 的新实例。</summary>
    /// <param name="engine">关联的 CSS 引擎。</param>
    public CssAnimationManager(CssEngine engine)
    {
        _engine = engine;
    }

    /// <summary>获取是否存在仍在运行的动画。</summary>
    public bool HasRunningAnimations => _timelines.Count != 0 && _timelines.Any(timeline => !timeline.IsComplete);

    /// <summary>附加到指定根元素，收集并启动其动画时间线。</summary>
    /// <param name="root">根元素。</param>
    public void Attach(Element root)
    {
        if (!_engine.HasKeyFrames)
        {
            Clear();
            return;
        }
        // Preserve progress: a click only changes state pseudo-classes, and re-applying the
        // scope must not rewind an infinite animation to its first frame (extra full frames
        // and a visible jump on every interaction).
        var previous = new Dictionary<Element, CssAnimationTimeline>();
        foreach (var timeline in _timelines)
        {
            if (!timeline.IsComplete)
                previous[timeline.Target] = timeline;
        }
        Clear();
        // A sheet's public AST can change between attachments. Share only within this pass.
        Collect(root, new Dictionary<KeyFramesRule, CssAnimationTimeline.KeyFrameTracks>(ReferenceEqualityComparer.Instance));
        foreach (var timeline in _timelines)
            timeline.Start(previous.TryGetValue(timeline.Target, out var old) && timeline.CanResumeFrom(old)
                ? old.Elapsed : 0f);
    }

    /// <summary>推进所有未完成动画的时间线；重复应用样式不会重置进度。</summary>
    /// <param name="deltaSeconds">增量秒数。</param>
    public void Tick(float deltaSeconds)
    {
        var revision = _timelineRevision;
        for (var i = 0; i < _timelines.Count; i++)
        {
            var timeline = _timelines[i];
            if (timeline.IsComplete)
                timeline.Cancel();
            else
                timeline.Tick(deltaSeconds);
            // 样式回调可同步 Attach/Clear；新列表应从下一 tick 一起推进。
            if (revision != _timelineRevision) return;
        }
        _timelines.RemoveAll(static timeline => timeline.IsComplete);
        if (_timelines.Count == 0) _animatedParents.Clear();
    }

    internal void Clear()
    {
        _timelineRevision++;
        foreach (var timeline in _timelines)
            timeline.Cancel();
        _timelines.Clear();
        _animatedParents.Clear();
    }

    internal bool NeedsRefresh(Element scopeRoot, Element[] styleRoots, IEnumerable<Element> changedBranches)
    {
        if (!_engine.HasKeyFrames) return false;
        foreach (var root in styleRoots)
        {
            if (_animatedParents.ContainsKey(root) || CssStyleReconciler.IsAncestorOrSelf(root, scopeRoot)) return true;
            if (CssStyleReconciler.IsAncestorOrSelf(scopeRoot, root) && HasAnimationStyle(root)) return true;
        }
        // Edits alongside a running animation only need a rebuild if an old branch actually moved.
        if (changedBranches.Any(_animatedParents.ContainsKey))
            foreach (var (element, previousParent) in _animatedParents)
                if (!ReferenceEquals(element.Parent, previousParent)) return true;
        return false;
    }

    private bool HasAnimationStyle(Element element)
    {
        if (element.Style.Get("animation-name") is { } name && _engine.GetKeyFrames(name) != null) return true;
        foreach (var child in element.Children)
            if (HasAnimationStyle(child)) return true;
        return false;
    }

    private void Collect(Element Element, Dictionary<KeyFramesRule, CssAnimationTimeline.KeyFrameTracks> tracksByRule)
    {
        var start = _timelines.Count;
        var timeline = _engine.CreateAnimationTimeline(Element, tracksByRule);
        if (timeline != null) _timelines.Add(timeline);
        foreach (var child in Element.Children)
            Collect(child, tracksByRule);
        if (_timelines.Count != start) _animatedParents.Add(Element, Element.Parent);
    }
}
