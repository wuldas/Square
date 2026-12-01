using Square.UI;
using Square.UI.ElementApi;

namespace Square.CSS.Engine;

/// <summary>CSS 结构选择器使用的直接子元素及其文档序，不包含生成的伪元素。</summary>
internal sealed class CssSiblingIndex
{
    private readonly List<Element> _children;
    private readonly Dictionary<Element, int> _positions;

    internal CssSiblingIndex(ChildrenCollection children)
    {
        _children = new(children.Count);
        _positions = new(children.Count, ReferenceEqualityComparer.Instance);
        foreach (var child in children)
        {
            if (child is CssGeneratedPseudoElement) continue;
            _positions.Add(child, _children.Count);
            _children.Add(child);
        }
    }

    internal int Count => _children.Count;
    internal Element this[int index] => _children[index];
    internal int IndexOf(Element child) => _positions.GetValueOrDefault(child, -1);
}
