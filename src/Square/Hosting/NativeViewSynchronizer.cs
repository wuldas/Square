using Square.UI;

namespace Square.Hosting;

internal sealed class NativeViewSynchronizer(Element root)
{
    private readonly List<(Element Element, INativeViewElement View)> _views = [];
    private long _structureRevision = -1;

    public void Synchronize(float dpiScale)
    {
        if (!float.IsFinite(dpiScale) || dpiScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(dpiScale));

        var revision = root.StructureRevision;
        if (_structureRevision != revision)
        {
            _views.Clear();
            Collect(root);
            _structureRevision = revision;
        }

        // Geometry and visibility can change without a structural edit.
        foreach (var (element, view) in _views)
            view.SynchronizeNativeView(new NativeViewLayout(element.Geometry, dpiScale,
                element.IsEffectivelyVisible && element.IsCssDisplayed() && !element.IsCssVisibilityHidden()));
    }

    private void Collect(Element element)
    {
        if (element is INativeViewElement view) _views.Add((element, view));
        foreach (var child in element.Children) Collect(child);
    }
}
