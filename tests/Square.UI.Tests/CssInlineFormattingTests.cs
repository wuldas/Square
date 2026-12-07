using Square.Controls;
using Square.Backends;
using Square.CSS.Engine;
using Square.Graphics;
using Square.Rendering;
using Square.UI;
using Square.UI.Svg;
using Square.Html;
using Xunit;

namespace Square.UI.Tests;

public class CssInlineFormattingTests
{
    [Fact]
    public void AtomicInlineElementsWrapIntoLineBoxes()
    {
        var root = InlineRoot(100);
        var first = Atomic(60, 10);
        var second = Atomic(60, 10);
        root.Children.Add(first);
        root.Children.Add(second);

        CssBlockFormattingTests.Layout(root, 100, 60);

        Assert.Equal(new Rect(0, 0, 60, 10), first.Geometry);
        Assert.Equal(new Rect(0, 10, 60, 10), second.Geometry);
    }

    [Fact]
    public void InlineBlocksWrapAsAtomicInlineLevelBoxes()
    {
        var root = InlineRoot(100);
        var first = InlineBlock(60, 10);
        var second = InlineBlock(60, 10);
        root.Children.Add(first);
        root.Children.Add(second);

        CssBlockFormattingTests.Layout(root, 100, 60);

        Assert.Equal(new Rect(0, 0, 60, 10), first.Geometry);
        Assert.Equal(new Rect(0, 10, 60, 10), second.Geometry);
    }

    [Fact]
    public void BlockMarginSeparatesFollowingInlineButCollapsesThroughWhitespaceBeforeBlock()
    {
        static HTMLParagraphElement Paragraph()
        {
            var paragraph = new HTMLParagraphElement();
            paragraph.Style.Set("height", "10px");
            paragraph.Style.Set("margin", "0 0 16px");
            return paragraph;
        }

        var inlineRoot = new HTMLArticleElement();
        var first = Paragraph();
        var inline = new HTMLSpanElement();
        inline.Style.Set("display", "inline-block");
        inline.Style.Set("width", "20px");
        inline.Style.Set("height", "10px");
        inlineRoot.Children.Add(first);
        inlineRoot.Children.Add(inline);
        new LayoutEngine().MeasureAndArrange(inlineRoot, new Size(100, 80));
        Assert.Equal(first.Geometry.Bottom + 16, inline.Geometry.Y);

        var blockRoot = new HTMLArticleElement();
        var preceding = Paragraph();
        var following = new HTMLDivElement();
        following.Style.Set("height", "10px");
        following.Style.Set("margin-top", "8px");
        blockRoot.Children.Add(preceding);
        blockRoot.ChildNodes.Add(new Square.UI.Text(" \n "));
        blockRoot.Children.Add(following);
        new LayoutEngine().MeasureAndArrange(blockRoot, new Size(100, 80));
        Assert.Equal(preceding.Geometry.Bottom + 16, following.Geometry.Y);
    }

    [Fact]
    public void SquareButtonInHtmlFlowsBesideSvgAtItsTextBaseline()
    {
        var article = new HTMLArticleElement();
        var svg = new SVGSVGElement();
        svg.SetProperty("Width", 20);
        svg.SetProperty("Height", 20);
        var button = new Button("Square");
        button.Style.Set("appearance", "auto");
        button.Style.Set("font-size", "13.3333px");
        button.Style.Set("padding", "1px 6px");
        button.Style.Set("border", "2px outset #d4d4d4");
        article.Children.Add(svg);
        article.Children.Add(button);

        new LayoutEngine().MeasureAndArrange(article, new Size(200, 80));

        Assert.Equal(svg.Geometry.Right, button.Geometry.X);
        Assert.True(button.Geometry.Y > svg.Geometry.Y);
        Assert.True(button.Geometry.Width < article.Geometry.Width);
    }

    [Fact]
    public void HtmlCheckableInputsKeepWidgetSizeAndAuthorPaddingWins()
    {
        var article = new HTMLArticleElement();
        var checkbox = new HTMLInputElement { Type = "checkbox" };
        var radio = new HTMLInputElement { Type = "radio" };
        var text = new HTMLInputElement { Type = "text" };
        article.Children.Add(checkbox);
        article.Children.Add(radio);
        article.Children.Add(text);
        new CssEngine().ApplyStylesToTree(article);

        var layout = new LayoutEngine();
        layout.MeasureAndArrange(article, new Size(400, 80));
        Assert.Equal(new Size(13, 13), checkbox.Geometry.Size);
        Assert.Equal(new Size(13, 13), radio.Geometry.Size);
        Assert.Equal(4, checkbox.Geometry.X);
        Assert.True(text.Geometry.Width > checkbox.Geometry.Width);

        checkbox.Style.Set("padding", "2px");
        layout.MeasureAndArrange(article, new Size(400, 80));
        Assert.Equal(17, checkbox.Geometry.Width);
    }

    [Fact]
    public void InlineTextInputSharesBaselineWithItsLabel()
    {
        var article = new HTMLArticleElement();
        article.Style.Set("font-family", "Arial");
        var label = new HTMLLabelElement();
        label.ChildNodes.Add(new Square.UI.Text("Text "));
        var input = new HTMLInputElement { Type = "text", Value = "Editable text" };
        label.Children.Add(input);
        article.Children.Add(label);
        new CssEngine().ApplyStylesToTree(article);
        new LayoutEngine().MeasureAndArrange(article, new Size(400, 60));

        var editor = Assert.IsType<Input>(Assert.Single(input.VisualSidecars));
        var tree = new DisplayTree();
        tree.BuildFrom(article);
        var labelText = Assert.Single(tree.CollectTextFragments(label), fragment => fragment.Text == "Text");
        var inputText = Assert.Single(tree.CollectTextFragments(editor),
            fragment => fragment.Text == "Editable text");
        var labelBaseline = labelText.Bounds.Y + TextMetrics.GetBaselineOffset(labelText.Font, labelText.Bounds.Height);
        var inputBaseline = inputText.Bounds.Y + TextMetrics.GetBaselineOffset(inputText.Font, inputText.Bounds.Height);

        Assert.InRange(Math.Abs(labelBaseline - inputBaseline), 0, 1f);
    }

    [Fact]
    public void MixedInlineTextUsesOneBaselineAndSelectionBandPerLine()
    {
        var paragraph = new HTMLParagraphElement();
        paragraph.Style.Set("font-size", "16px");
        paragraph.Style.Set("line-height", "26px");
        paragraph.ChildNodes.Add(new Square.UI.Text("正文 "));
        var bold = new Square.Controls.Text("Bold");
        bold.Style.Set("display", "inline");
        bold.Style.Set("font-weight", "bold");
        paragraph.Children.Add(bold);
        var code = new HTMLCodeElement();
        code.Style.Set("display", "inline-block");
        code.Style.Set("font-family", "monospace");
        code.Style.Set("font-size", "11px");
        code.Style.Set("line-height", "15px");
        code.Style.Set("padding", "0 4px");
        code.ChildNodes.Add(new Square.UI.Text("get_id"));
        paragraph.Children.Add(code);
        paragraph.ChildNodes.Add(new Square.UI.Text(" ending"));

        var layout = new LayoutEngine();
        var tree = new DisplayTree();
        foreach (var width in new[] { 400, 70 })
        {
            layout.MeasureAndArrange(paragraph, new Size(width, 140));
            tree.BuildFrom(paragraph);
            var fragments = tree.CollectTextFragments(paragraph);
            var first = fragments.First(fragment => fragment.Text == "正文");
            var last = fragments.Single(fragment => fragment.Text == "ending");
            var codeRun = Assert.Single(fragments, fragment => fragment.Element == code);
            Assert.Equal(code.Geometry.Left, codeRun.Characters[0].SelectionBounds.Left, 2);
            Assert.Equal(code.Geometry.Right, codeRun.Characters[^1].SelectionBounds.Right, 2);
            Assert.InRange(codeRun.Characters[1].SelectionBounds.Left, code.Geometry.Left + 4, code.Geometry.Right - 4);
            const float lineHeight = 26;
            var firstBaseline = Baseline(first);
            foreach (var fragment in fragments)
            {
                // Derive the expected line from the painted text, independently of the selection.
                var lineIndex = MathF.Round((Baseline(fragment) - firstBaseline) / lineHeight);
                Assert.Equal(firstBaseline + lineIndex * lineHeight, Baseline(fragment), 2);
                foreach (var character in fragment.Characters)
                {
                    Assert.Equal(first.Bounds.Top + lineIndex * lineHeight, character.SelectionBounds.Top, 2);
                    Assert.Equal(lineHeight, character.SelectionBounds.Height, 2);
                }
            }
            Assert.Equal(width == 400, Math.Abs(Baseline(first) - Baseline(last)) < 0.01f);
        }

        static float Baseline(TextFragment fragment) => fragment.LayoutOrigin.Y +
            TextMetrics.GetBaselineOffset(fragment.Font, fragment.Font.Size * fragment.Layout!.LineHeight);
    }

    [Fact]
    public void WrappedInlineCodeAlignsItsLastLineWithFollowingText()
    {
        var paragraph = new HTMLParagraphElement();
        paragraph.Style.Set("line-height", "24px");
        var code = new HTMLCodeElement();
        code.Style.Set("display", "inline-block");
        code.Style.Set("width", "60px");
        code.Style.Set("font-size", "12px");
        code.Style.Set("line-height", "16px");
        code.Style.Set("white-space", "pre-wrap");
        code.ChildNodes.Add(new Square.UI.Text("some_long_identifier  with spaces"));
        paragraph.Children.Add(code);
        paragraph.ChildNodes.Add(new Square.UI.Text("尾"));

        new LayoutEngine().MeasureAndArrange(paragraph, new Size(200, 140));
        var tree = new DisplayTree();
        tree.BuildFrom(paragraph);
        var runs = tree.CollectTextFragments(paragraph);
        var codeRuns = runs.Where(run => run.Element == code).ToArray();
        var tail = Assert.Single(runs, run => run.Text == "尾");
        Assert.True(codeRuns[^1].LayoutOrigin.Y > codeRuns[0].LayoutOrigin.Y);
        Assert.Equal(16, codeRuns[0].Characters[0].SelectionBounds.Height, 2);
        var last = codeRuns[^1].Characters[^1].SelectionBounds;
        Assert.Equal(tail.Characters[0].SelectionBounds.Top, last.Top, 2);
        Assert.Equal(tail.Characters[0].SelectionBounds.Bottom, last.Bottom, 2);
    }

    [Fact]
    public void InlineBlockLaysOutChildrenInsideItsBoxModel()
    {
        var root = InlineRoot(100);
        var inlineBlock = InlineBlock(40, 20);
        inlineBlock.Style.Set("padding", "5px");
        inlineBlock.Style.Set("border", "2px");
        inlineBlock.Style.Set("margin", "3px");
        var child = new View();
        child.Style.Set("display", "block");
        child.Style.Set("height", "8px");
        inlineBlock.Children.Add(child);
        root.Children.Add(inlineBlock);

        CssBlockFormattingTests.Layout(root, 100, 80);

        Assert.Equal(new Rect(3, 3, 54, 34), inlineBlock.Geometry);
        Assert.Equal(new Rect(10, 10, 40, 8), child.Geometry);
    }

    [Fact]
    public void InlineBoxesShareABasicBaseline()
    {
        var root = InlineRoot(100);
        var shortBox = Atomic(20, 10);
        var tallBox = Atomic(20, 30);
        root.Children.Add(shortBox);
        root.Children.Add(tallBox);

        CssBlockFormattingTests.Layout(root, 100, 60);

        Assert.Equal(20, shortBox.Geometry.Y);
        Assert.Equal(0, tallBox.Geometry.Y);
        Assert.Equal(shortBox.Geometry.Bottom, tallBox.Geometry.Bottom);
    }

    [Fact]
    public void TextAlignCentersInlineLine()
    {
        var root = InlineRoot(100);
        root.Style.Set("text-align", "center");
        var child = Atomic(40, 10);
        root.Children.Add(child);

        CssBlockFormattingTests.Layout(root, 100, 40);

        Assert.Equal(30, child.Geometry.X);
    }

    [Fact]
    public void TextControlWrapsAsInlineFragments()
    {
        var root = InlineRoot(45);
        var text = new Square.Controls.Text("abcdefghij");
        text.Style.Set("display", "inline");
        root.Children.Add(text);

        CssBlockFormattingTests.Layout(root, 45, 100);

        Assert.True(text.Geometry.Height > text.FontSize);
        Assert.True(text.Geometry.Width <= 45);
    }

    [Fact]
    public void TextControlAppliesCssWhiteSpaceAndTransform()
    {
        var root = InlineRoot(200);
        var text = new Square.Controls.Text("hello\nworld")
        {
            FontSize = 10
        };
        text.Style.Set("display", "inline");
        text.Style.Set("white-space", "pre");
        text.Style.Set("text-transform", "uppercase");
        root.Children.Add(text);

        CssBlockFormattingTests.Layout(root, 200, 100);

        Assert.True(text.Geometry.Height >= text.FontSize * 2);
        var fragments = ElementLayoutStore.Get(text).CssTextFragments;
        Assert.NotNull(fragments);
        Assert.Contains(fragments!, fragment => fragment.Text == "HELLO");
        Assert.Contains(fragments!, fragment => fragment.Text == "WORLD");
    }

    [Fact]
    public void NestedHtmlInlineTextAndBreakStayInDocumentOrder()
    {
        var root = InlineRoot(180);
        var paragraph = new HTMLParagraphElement();
        var before = new Square.UI.Text("Hello ");
        var emphasis = new HTMLStrongElement();
        var middle = new Square.UI.Text("世界");
        var after = new Square.UI.Text(" !");
        var brk = new HTMLBRElement();
        var next = new Square.UI.Text("next");
        emphasis.ChildNodes.Add(middle);
        paragraph.ChildNodes.Add(before);
        paragraph.ChildNodes.Add(emphasis);
        paragraph.ChildNodes.Add(after);
        paragraph.ChildNodes.Add(brk);
        paragraph.ChildNodes.Add(next);
        root.Children.Add(paragraph);

        // DOM shape: Text/strong/Text/br/Text order; Children holds only the two elements.
        Assert.Equal(5, paragraph.ChildNodes.Count);
        Assert.Equal(new Element[] { emphasis, brk }, paragraph.Children.ToArray());
        Assert.Equal(
            new[]
            {
                Node.NodeType.Text, Node.NodeType.Element, Node.NodeType.Text,
                Node.NodeType.Element, Node.NodeType.Text
            },
            paragraph.ChildNodes.Select(node => node.NodeTypeValue).ToArray());

        CssBlockFormattingTests.Layout(root, 180, 100);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        var fragments = tree.CollectTextFragments(paragraph)
            .OrderBy(fragment => fragment.Bounds.Y)
            .ThenBy(fragment => fragment.Bounds.X)
            .ToArray();

        Assert.Equal("Hello 世界 !next", string.Concat(fragments.Select(fragment => fragment.Text)));
        Assert.Equal(new Square.UI.Text[] { before, middle, after, next },
            fragments.Select(fragment => Assert.IsType<Square.UI.Text>(fragment.TextNode)).Distinct().ToArray());
        var middleFragment = Assert.Single(fragments, fragment => ReferenceEquals(fragment.TextNode, middle));
        var nextFragment = Assert.Single(fragments, fragment => ReferenceEquals(fragment.TextNode, next));
        Assert.Equal("世界", middleFragment.Text);
        Assert.Equal("next", nextFragment.Text);
        Assert.Equal(0, middleFragment.TextNodeOffset);
        Assert.Same(emphasis, middleFragment.Element);
        Assert.True(middleFragment.Bounds.X >= fragments.Last(fragment => ReferenceEquals(fragment.TextNode, before)).Bounds.Right);
        Assert.True(fragments.First(fragment => ReferenceEquals(fragment.TextNode, after)).Bounds.X >= middleFragment.Bounds.Right);
        Assert.True(nextFragment.Bounds.Y > middleFragment.Bounds.Y);
    }

    [Fact]
    public void NarrowDomTextWrapPreservesWholeGraphemesAndSourceOffsets()
    {
        var root = InlineRoot(1);
        var paragraph = new HTMLParagraphElement();
        var text = new Square.UI.Text("X👩‍💻e\u0301");
        paragraph.ChildNodes.Add(text);
        root.Children.Add(paragraph);
        CssBlockFormattingTests.Layout(root, 1, 120);
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        var fragments = tree.CollectTextFragments(paragraph).OrderBy(f => f.Bounds.Y).ToArray();
        Assert.Equal(new[] { "X", "👩‍💻", "e\u0301" }, fragments.Select(f => f.Text));
        Assert.Equal(new[] { 0, 1, 6 }, fragments.Select(f => f.TextNodeOffset));
        Assert.Equal(text.Data.Length, fragments[^1].MapCharacterOffsetToTextNode(fragments[^1].Text.Length));
    }

    [Fact]
    public void HtmlDomTextDataEditsInvalidateLayoutAndUpdateFragments()
    {
        var root = InlineRoot(200);
        var paragraph = new HTMLParagraphElement();
        var text = new Square.UI.Text("first");
        paragraph.ChildNodes.Add(text);
        root.Children.Add(paragraph);

        CssBlockFormattingTests.Layout(root, 200, 40);
        root.ClearLayoutDirty();

        text.Data = "second value";

        Assert.True(paragraph.IsLayoutDirty);

        CssBlockFormattingTests.Layout(root, 200, 40);
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        var fragments = tree.CollectTextFragments(paragraph).OrderBy(fragment => fragment.Bounds.X).ToArray();
        Assert.Equal("second value", string.Concat(fragments.Select(fragment => fragment.Text)));
        Assert.All(fragments, fragment => Assert.Same(text, fragment.TextNode));
        Assert.Equal(0, fragments[0].TextNodeOffset);
        Assert.Equal(text.Data.Length, fragments[^1].MapCharacterOffsetToTextNode(fragments[^1].Text.Length));
    }

    [Fact]
    public void HtmlFlowArrangesAndPaintsEmbeddedSvg()
    {
        var root = InlineRoot(200);
        var article = new HTMLArticleElement();
        var svg = new SVGSVGElement { ViewBox = "0 0 90 45" };
        svg.SetProperty("Width", 90);
        svg.SetProperty("Height", 45);
        var circle = new SVGCircleElement();
        circle.SetProperty("CenterX", 24);
        circle.SetProperty("CenterY", 22);
        circle.SetProperty("Radius", 14);
        circle.SetProperty("Fill", "#2b78ee");
        svg.Children.Add(circle);
        article.Children.Add(svg);
        root.Children.Add(article);

        CssBlockFormattingTests.Layout(root, 200, 80);
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        using var bitmap = new Bitmap(200, 80);
        using var context = new RenderContext(bitmap, 1f);
        context.Clear(Color.White);
        tree.Render(context);

        Assert.True(svg.Geometry.Width >= 90);
        var pixel = bitmap.GetPixel((int)svg.Geometry.X + 24, (int)svg.Geometry.Y + 22);
        Assert.True(pixel[0] > pixel[2], $"svg={svg.Geometry}, blue={pixel[0]}, red={pixel[2]}, alpha={pixel[3]}");
    }

    private static View InlineRoot(float width)
    {
        var root = new View();
        root.Style.Set("display", "block");
        root.Style.Set("width", $"{width}px");
        return root;
    }

    private static CssMeasuredBox Atomic(float width, float height)
    {
        var result = new CssMeasuredBox(width, height);
        result.Style.Set("display", "inline");
        result.Style.Set("width", $"{width}px");
        result.Style.Set("height", $"{height}px");
        return result;
    }

    private static View InlineBlock(float width, float height)
    {
        var result = new View();
        result.Style.Set("display", "inline-block");
        result.Style.Set("width", $"{width}px");
        result.Style.Set("height", $"{height}px");
        return result;
    }
}
