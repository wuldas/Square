using Square.Controls;
using Square.CSS.Engine;
using Square.Extensions.Markdown;
using Square.Graphics;
using Square.Graphics.Svg;
using Square.Rendering;
using Square.Runtime;
using Xunit;

namespace Square.UI.Tests;

public class MarkdownDocumentTests
{
    [Fact]
    public void ParseCreatesIndependentBlockModel()
    {
        var document = MarkdownDocument.Parse("# Heading\n\nParagraph");

        var heading = Assert.IsType<MarkdownHeading>(document.Blocks[0]);
        var paragraph = Assert.IsType<MarkdownParagraph>(document.Blocks[1]);
        Assert.Equal(1, heading.Level);
        Assert.Equal("Heading", heading.PlainText);
        Assert.Equal("Paragraph", paragraph.PlainText);
        Assert.Equal("Heading\nParagraph", document.PlainText);
    }

    [Fact]
    public void ParsePreservesInlineSemantics()
    {
        var document = MarkdownDocument.Parse(
            "Text **bold** *italic* ~~removed~~ `code` [link](https://example.test \"Example\")");

        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(document.Blocks));
        Assert.Contains(paragraph.Inlines, inline =>
            inline is MarkdownEmphasis { Kind: MarkdownEmphasisKind.Bold, PlainText: "bold" });
        Assert.Contains(paragraph.Inlines, inline =>
            inline is MarkdownEmphasis { Kind: MarkdownEmphasisKind.Italic, PlainText: "italic" });
        Assert.Contains(paragraph.Inlines, inline =>
            inline is MarkdownEmphasis { Kind: MarkdownEmphasisKind.Strikethrough, PlainText: "removed" });
        Assert.Contains(paragraph.Inlines, inline => inline is MarkdownCode { Code: "code" });

        var link = Assert.Single(paragraph.Inlines.OfType<MarkdownLink>());
        Assert.Equal("https://example.test", link.Destination);
        Assert.Equal("Example", link.Title);
        Assert.Equal("link", link.PlainText);
    }

    [Fact]
    public void ParsePreservesNestedListBlocks()
    {
        var document = MarkdownDocument.Parse("3. first\n4. second\n   - nested");

        var list = Assert.IsType<MarkdownList>(Assert.Single(document.Blocks));
        Assert.True(list.IsOrdered);
        Assert.Equal(3, list.Start);
        Assert.Equal(2, list.Items.Count);

        var nested = Assert.IsType<MarkdownList>(list.Items[1].Blocks[1]);
        Assert.False(nested.IsOrdered);
        Assert.Equal("nested", Assert.Single(nested.Items).PlainText);
    }

    [Fact]
    public void ParsePreservesCodeLanguageAndQuoteStructure()
    {
        var document = MarkdownDocument.Parse(
            "> quoted\n\n```csharp title=sample\nvar value = 1;\n```");

        var quote = Assert.IsType<MarkdownQuote>(document.Blocks[0]);
        Assert.IsType<MarkdownParagraph>(Assert.Single(quote.Blocks));

        var code = Assert.IsType<MarkdownCodeBlock>(document.Blocks[1]);
        Assert.Equal("csharp", code.Language);
        Assert.Equal("var value = 1;", code.Code);
    }

    [Fact]
    public void ParsePreservesTaskListState()
    {
        var document = MarkdownDocument.Parse("- [x] complete\n- [ ] pending");

        var list = Assert.IsType<MarkdownList>(Assert.Single(document.Blocks));
        Assert.All(list.Items, item => Assert.True(item.IsTask));
        Assert.True(list.Items[0].IsChecked);
        Assert.False(list.Items[1].IsChecked);
        Assert.Equal("complete", list.Items[0].PlainText);
        Assert.Equal("pending", list.Items[1].PlainText);
    }

    [Fact]
    public void ParsePreservesTableStructureAndAlignment()
    {
        var document = MarkdownDocument.Parse(
            "| Name | Count |\n|:-----|------:|\n| Item | 2 |");

        var table = Assert.IsType<MarkdownTable>(Assert.Single(document.Blocks));
        Assert.Equal([MarkdownTableAlignment.Left, MarkdownTableAlignment.Right], table.Alignments);
        Assert.Equal(2, table.Rows.Count);
        Assert.True(table.Rows[0].IsHeader);
        Assert.False(table.Rows[1].IsHeader);
        Assert.Equal("Name\tCount\nItem\t2", table.PlainText);
    }

    [Fact]
    public void ParsePreservesImageMetadata()
    {
        var document = MarkdownDocument.Parse("![diagram](assets/diagram.png \"Architecture\")");

        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(document.Blocks));
        var image = Assert.IsType<MarkdownImage>(Assert.Single(paragraph.Inlines));
        Assert.Equal("assets/diagram.png", image.Source);
        Assert.Equal("diagram", image.AltText);
        Assert.Equal("Architecture", image.Title);
    }

    [Fact]
    public void ViewerParsesContentBeforeAttachment()
    {
        var viewer = new MarkdownViewer { Content = "# Ready" };

        var heading = Assert.IsType<MarkdownHeading>(Assert.Single(viewer.Document.Blocks));
        Assert.Equal("Ready", heading.PlainText);
    }

    [Fact]
    public void ViewerRendersPreparsedDocumentWithoutReplacingIt()
    {
        var document = new MarkdownDocument([
            new MarkdownParagraph([
                new MarkdownText("Open "),
                new MarkdownLink("https://example.test", null, [new MarkdownText("link")]),
                new MarkdownText(" and "),
                new MarkdownImage("image.png", "preview")]),
            new MarkdownList(false, 1, [
                new MarkdownListItem([
                    new MarkdownParagraph([new MarkdownText("done")])
                ], isTask: true, isChecked: true)
            ]),
            new MarkdownTable(
                [MarkdownTableAlignment.Left, MarkdownTableAlignment.Right],
                [new MarkdownTableRow(true, [
                    new MarkdownTableCell([new MarkdownParagraph([new MarkdownText("Name")])]),
                    new MarkdownTableCell([new MarkdownParagraph([new MarkdownText("Count")])])
                ])])
        ]);
        var viewer = new MarkdownViewer
        {
            Content = "# ignored",
            SourceDocument = document
        };

        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();

        Assert.Same(document, viewer.Document);
        var link = Assert.Single(viewer.QueryAll<Link>());
        Assert.Equal("https://example.test", link.Href);
        Assert.Equal("link", link.TextContent);
        Assert.Equal("image.png", Assert.Single(viewer.QueryAll<Square.Controls.Image>()).Source);
        var task = Assert.Single(viewer.QueryAll<CheckBox>());
        Assert.True(task.IsChecked);
        Assert.False(task.IsEnabled);
        var table = Assert.Single(viewer.QueryAll<View>(), view => view.ClassList.Contains("markdown-table"));
        var row = Assert.Single(table.Children);
        Assert.True(row.ClassList.Contains("markdown-table-row"));
        Assert.Equal(2, row.Children.Count);
    }

    [Fact]
    public void DynamicMarkdownChildrenReceiveComponentStylesBeforeLayout()
    {
        var window = new Square.Hosting.AppWindow("Markdown styles");
        var viewer = new MarkdownViewer { Content = "# Heading\n\n- Item" };
        window.Load(viewer);
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();

        Assert.True(CssStyleReconciler.HasWork);
        CssStyleReconciler.Flush();

        var heading = Assert.Single(
            viewer.QueryAll<View>(),
            view => view.ClassList.Contains("markdown-heading-1"));
        var list = Assert.Single(
            viewer.QueryAll<View>(),
            view => view.ClassList.Contains("markdown-list"));
        Assert.Equal("28px", heading.Style.Get("font-size"));
        Assert.Equal("6px", list.Style.Get("gap"));
        CssStyleReconciler.UnregisterScopesForTree(window.WindowDocument.DocumentElement);
    }

    [Fact]
    public void TaskMarkersAlignWithTheFirstLineAndUseTheRegularListGutter()
    {
        var viewer = new MarkdownViewer { Content = "- Plain\n- [x] Done\n- [ ] A long task that wraps onto a second line" };
        var window = new Square.Hosting.AppWindow("Markdown layout");
        window.Load(viewer);
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();
        try
        {
            CssStyleReconciler.Flush();
            new LayoutEngine().Arrange(viewer, new Rect(0, 0, 150, 220));
            var rows = viewer.QueryAll<View>().Where(e => e.ClassList.Contains("markdown-list-item")).ToArray();
            var regular = Assert.Single(rows[0].Children[1].QueryAll<Square.Controls.Text>());
            Assert.Equal(rows[0].Geometry.Height, rows[1].Geometry.Height);
            Assert.True(rows[2].Geometry.Height > rows[1].Geometry.Height);
            foreach (var row in rows.Skip(1))
            {
                var marker = Assert.Single(row.QueryAll<CheckBox>());
                var label = Assert.Single(row.Children[1].QueryAll<Square.Controls.Text>());
                Assert.Equal(regular.Geometry.Left, label.Geometry.Left);
                Assert.Equal(8, label.Geometry.Left - marker.Geometry.Right);
                Assert.InRange(Math.Abs(marker.Geometry.Center.Y - (label.Geometry.Top + regular.Geometry.Height / 2)), 0, 1);
            }
        }
        finally { CssStyleReconciler.UnregisterScopesForTree(window.WindowDocument.DocumentElement); }
    }

    [Fact]
    public void InlineCodeSharesTheTextBaselineAndWrapsInsideANarrowParagraph()
    {
        var viewer = new MarkdownViewer { Content = "# Title `code`\n\n`longIdentifierWithTwo  Spaces`" };
        var window = new Square.Hosting.AppWindow("Inline code");
        window.Load(viewer);
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();
        try
        {
            CssStyleReconciler.Flush();
            var layout = new LayoutEngine();
            layout.Arrange(viewer, new Rect(0, 0, 400, 200));
            var texts = viewer.QueryAll<Square.Controls.Text>();
            var heading = Assert.Single(texts, e => e.TextContent.StartsWith("Title", StringComparison.Ordinal));
            var code = Assert.Single(texts, e => e.TextContent == "code");
            Assert.InRange(Math.Abs(Baseline(heading) - Baseline(code)), 0, 1);
            layout.Arrange(viewer, new Rect(0, 0, 118, 220));
            var longCode = Assert.Single(texts, e => e.TextContent.Contains("  ", StringComparison.Ordinal));
            Assert.True(longCode.Geometry.Height >= 40);
            Assert.True(longCode.Geometry.Right <= longCode.Parent!.Geometry.Right);
            Assert.True(longCode.Parent.Geometry.Right <= viewer.Geometry.Right);
        }
        finally { CssStyleReconciler.UnregisterScopesForTree(window.WindowDocument.DocumentElement); }

        static float Baseline(Square.Controls.Text text)
        {
            var font = ControlDrawing.ResolveFont(text, text.FontSize);
            var height = ControlDrawing.GetStyledLineHeight(text, font.Size);
            return text.Geometry.Top + TextMetrics.GetBaselineOffset(font, height);
        }
    }

    [Fact]
    public void TableOccupiesLayoutSpaceBeforeFollowingContent()
    {
        var viewer = new MarkdownViewer
        {
            Content = "| Name | Count |\n|:-----|------:|\n| Item | 2 |\n\nAfter table"
        };
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();
        var layout = new LayoutEngine();

        layout.Measure(viewer, new Size(600, float.PositiveInfinity));
        layout.Arrange(viewer, new Rect(0, 0, 600, 400));

        var table = Assert.Single(viewer.QueryAll<View>(), view => view.ClassList.Contains("markdown-table"));
        var after = Assert.Single(
            viewer.QueryAll<Square.Controls.Text>(),
            text => text.TextContent == "After table");
        Assert.True(table.Geometry.Height > 0);
        Assert.True(after.Geometry.Top >= table.Geometry.Bottom);
    }

    [Fact]
    public void TableHeaderAndBodyUseTheSameColumnGeometry()
    {
        var viewer = new MarkdownViewer
        {
            Content = "| Short | A much longer heading |\n|:------|----------------------:|\n| A very long body value | 2 |"
        };
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();
        var layout = new LayoutEngine();

        layout.Measure(viewer, new Size(600, float.PositiveInfinity));
        layout.Arrange(viewer, new Rect(0, 0, 600, 400));

        var table = Assert.Single(viewer.QueryAll<View>(), view => view.ClassList.Contains("markdown-table"));
        Assert.Equal(2, table.Children.Count);
        var header = table.Children[0];
        var body = table.Children[1];
        Assert.Equal(2, header.Children.Count);
        Assert.Equal(2, body.Children.Count);
        Assert.Equal(header.Children[0].Geometry.X, body.Children[0].Geometry.X);
        Assert.Equal(header.Children[0].Geometry.Width, body.Children[0].Geometry.Width);
        Assert.Equal(header.Children[1].Geometry.X, body.Children[1].Geometry.X);
        Assert.Equal(header.Children[1].Geometry.Width, body.Children[1].Geometry.Width);
        var headerFirstText = Assert.Single(header.Children[0].QueryAll<Square.Controls.Text>());
        var bodyFirstText = Assert.Single(body.Children[0].QueryAll<Square.Controls.Text>());
        var headerSecondText = Assert.Single(header.Children[1].QueryAll<Square.Controls.Text>());
        var bodySecondText = Assert.Single(body.Children[1].QueryAll<Square.Controls.Text>());
        Assert.Equal(headerFirstText.Geometry.X, bodyFirstText.Geometry.X);
        Assert.Equal(headerSecondText.Geometry.X, bodySecondText.Geometry.X);
        Assert.True(header.Children[0].ClassList.Contains("markdown-table-cell"));
        Assert.True(header.Children[0].ClassList.Contains("markdown-table-header"));
    }

    [Fact]
    public void ViewerDecodesInlineSvgDataImage()
    {
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='20' height='10'><rect width='20' height='10' fill='red'/></svg>";
        var source = "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
        var viewer = new MarkdownViewer { Content = $"![preview]({source})" };
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();

        var image = Assert.Single(viewer.QueryAll<Square.Controls.Image>());
        Assert.IsType<SvgImage>(image.ImageContent);
        Assert.Empty(image.Source);
    }

    [Fact]
    public void CodeBackgroundIsRenderedByAContainerInsteadOfText()
    {
        var viewer = new MarkdownViewer
        {
            Content = "Paragraph with `inline` code.\n\n```csharp\nvar value = 1;\n```"
        };
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();

        var block = Assert.Single(
            viewer.QueryAll<View>(),
            view => view.ClassList.Contains("markdown-code"));
        var blockText = Assert.Single(block.Children);
        Assert.True(blockText.ClassList.Contains("markdown-code-text"));
        Assert.True(blockText.ClassList.Contains("language-csharp"));
        Assert.Equal("var value = 1;", Assert.IsAssignableFrom<ITextSelectable>(blockText).SelectableText);

        var inline = Assert.Single(
            viewer.QueryAll<View>(),
            view => view.ClassList.Contains("markdown-inline-code"));
        var inlineText = Assert.Single(inline.QueryAll<Square.Controls.Text>());
        Assert.True(inlineText.ClassList.Contains("markdown-inline-code-text"));
        Assert.Equal("inline", inlineText.TextContent);
    }

    [Theory]
    [InlineData("cs", "var value = 42;", "var", "value", true)]
    [InlineData("csharp", "var text = \"hello\";", "var", "hello", true)]
    [InlineData("csharp", "var value = 42; // note", "var", "note", true)]
    [InlineData("json", "{\"value\":42}", "value", "42", true)]
    [InlineData("html", "<script>var value = 42;</script>", "var", "value", true)]
    [InlineData("not-a-language", "var value = 42;", "var", "value", false)]
    public void CodeHighlightingPreservesTextAndLexicalRoles(
        string language, string source, string firstToken, string secondToken, bool highlighted)
    {
        var viewer = new MarkdownViewer { Content = $"```{language}\n{source}\n```" };
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();
        var code = Assert.Single(viewer.QueryAll<UIElement>(),
            element => element.ClassList.Contains("markdown-code-text"));
        using var context = new TextRecordingContext();

        code.Paint(context);

        Assert.Equal(source, string.Concat(context.Text.Select(draw => draw.Text)));
        var first = ColorAt(source.IndexOf(firstToken, StringComparison.Ordinal));
        var second = ColorAt(source.IndexOf(secondToken, StringComparison.Ordinal));
        if (highlighted) Assert.NotEqual(first, second);
        else Assert.Equal(first, second);

        Color ColorAt(int offset)
        {
            foreach (var draw in context.Text)
            {
                if (offset < draw.Text.Length) return draw.Color;
                offset -= draw.Text.Length;
            }
            throw new InvalidOperationException("Code character was not painted.");
        }
    }

    [Fact]
    public void CodeAndTableRemainInTheSameSelectableTextTree()
    {
        var viewer = new MarkdownViewer
        {
            Content = "```csharp\nvar value = 1;\n```\n\n| Layer | Responsibility |\n|:------|:---------------|\n| Parser | Markdown to document |"
        };
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();
        var layout = new LayoutEngine();
        layout.Measure(viewer, new Size(600, float.PositiveInfinity));
        layout.Arrange(viewer, new Rect(0, 0, 600, 400));
        var tree = new DisplayTree();
        tree.BuildFrom(viewer);

        var fragments = tree.CollectTextFragments(viewer);

        var codeFragments = fragments
            .Where(fragment => fragment.Element.ClassList.Contains("markdown-code-text"))
            .ToArray();
        Assert.Equal("var value = 1;", string.Concat(codeFragments.Select(fragment => fragment.Text)));
        Assert.Contains(fragments, fragment => fragment.Text == "Layer");
        Assert.Contains(fragments, fragment => fragment.Text == "Responsibility");
        Assert.Contains(fragments, fragment => fragment.Text == "Parser");
        Assert.All(fragments, fragment => Assert.True(fragment.Element.IsUserSelectText()));
    }

    [Fact]
    public void HighlightedCodeFragmentsMergeIntoContinuousSelectableText()
    {
        var viewer = new MarkdownViewer
        {
            Content = "```csharp\nvar viewer = new MarkdownViewer { Content = \"# Hello\" };\n```",
        };
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();
        var layout = new LayoutEngine();
        layout.Measure(viewer, new Size(700, float.PositiveInfinity));
        layout.Arrange(viewer, new Rect(0, 0, 700, 200));
        var tree = new DisplayTree();
        tree.BuildFrom(viewer);

        var codeElement = Assert.Single(
            viewer.QueryAll<UIElement>(),
            element => element.ClassList.Contains("markdown-code-text"));
        var selectable = Assert.IsAssignableFrom<ITextSelectable>(codeElement);
        var fragments = tree.CollectTextFragments(viewer)
            .Where(fragment => ReferenceEquals(fragment.Element, codeElement))
            .ToArray();
        var merged = Square.Hosting.DesktopApplication.MergeSelectableTextFragments(
            codeElement,
            selectable.SelectableText,
            fragments);

        Assert.Equal(selectable.SelectableText, merged.Text);
        Assert.Equal(0, merged.Characters[0].StartOffset);
        Assert.Equal(3, merged.Characters[2].EndOffset);
        Assert.Equal(0, merged.HitTestOffset(new Point(merged.Bounds.Left, merged.Bounds.Top + 2)));
    }

    [Fact]
    public void HighlightedCodeExposesDomTextForCrossBlockCopy()
    {
        var viewer = new MarkdownViewer
        {
            Content = "Before\n\n```csharp\nvar value = 1;\n```\n\nAfter",
        };
        var document = new UIDocument();
        document.Body.AppendChild(viewer);
        viewer.BuildElementTree();
        ((IComponentLifecycle)viewer).OnAttached();

        var codeElement = Assert.Single(
            viewer.QueryAll<UIElement>(),
            element => element.ClassList.Contains("markdown-code-text"));
        var codeNode = Assert.Single(codeElement.ChildNodes.OfType<Square.UI.Text>());
        Assert.Equal("var value = 1;", codeNode.Data);

        var textNodes = EnumerateTextNodes(viewer).ToArray();
        var before = Assert.Single(textNodes, node => node.Data == "Before");
        var after = Assert.Single(textNodes, node => node.Data == "After");
        var range = document.CreateRange();
        range.SetStart(before, 0);
        range.SetEnd(after, after.Length);

        Assert.Equal("Before\nvar value = 1;\nAfter", range.ToString());

        static IEnumerable<Square.UI.Text> EnumerateTextNodes(Node node)
        {
            if (node is not Element element) yield break;
            foreach (var child in element.ChildNodes)
            {
                if (child is Square.UI.Text text) yield return text;
                foreach (var descendant in EnumerateTextNodes(child)) yield return descendant;
            }
        }
    }

    [Fact]
    public void MarkdownHorizontalOverdragKeepsNearestVisualRow()
    {
        var bounds = new[]
        {
            new Rect(0, 0, 20, 10),
            new Rect(30, 0, 20, 10),
            new Rect(0, 20, 100, 10)
        };

        Assert.Equal(1, Square.Hosting.DesktopApplication.FindNearestTextBoundsIndex(bounds, new Point(1000, 5)));
        Assert.Equal(0, Square.Hosting.DesktopApplication.FindNearestTextBoundsIndex(bounds, new Point(-1000, 5)));
        Assert.Equal(2, Square.Hosting.DesktopApplication.FindNearestTextBoundsIndex(bounds, new Point(1000, 25)));

        var fractional = new[]
        {
            new Rect(0, 0, 20, 10),
            new Rect(0, 10.0005f, 100, 10)
        };
        Assert.Equal(0,
            Square.Hosting.DesktopApplication.FindNearestTextBoundsIndex(fractional, new Point(1000, 10.0002f)));

        Assert.Equal(1, Square.Hosting.DesktopApplication.FindNearestTextBoundsIndex(
            [Rect.Empty, new Rect(0, 0, 20, 10)], new Point(-1000, 5)));
        Assert.Equal(-1, Square.Hosting.DesktopApplication.FindNearestTextBoundsIndex(
            [Rect.Empty, new Rect(float.NaN, 0, 20, 10)], new Point(0, 0)));
        Assert.False(Square.Hosting.DesktopApplication.IsValidTextSelectionBounds(Rect.Empty));
        Assert.False(Square.Hosting.DesktopApplication.IsValidTextSelectionBounds(
            new Rect(0, 0, float.PositiveInfinity, 10)));
        Assert.False(Square.Hosting.DesktopApplication.IsValidTextSelectionBounds(
            new Rect(float.MaxValue, 0, float.MaxValue, 10)));
        Assert.True(Square.Hosting.DesktopApplication.IsValidTextSelectionBounds(
            new Rect(0, 0, 20, 10)));
    }

    [Fact]
    public void ScrolledCodeSelectionUsesTheVisibleOverflowClip()
    {
        var scroll = new ScrollViewer { Geometry = new Rect(0, 100, 600, 300) };
        scroll.SetScrollContentSize(new Size(600, 900));
        scroll.ScrollTo(0, 240);
        var code = new View { Geometry = new Rect(20, 360, 560, 60) };
        code.Style.Set("overflow", "hidden");
        var text = new Square.Controls.Text("var value = 1;")
        {
            Geometry = new Rect(36, 376, 160, 20)
        };
        scroll.Children.Add(code);
        code.Children.Add(text);

        var clipMethod = typeof(Square.Hosting.DesktopApplication).GetMethod(
            "GetTextSelectionClip",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var clip = Assert.IsType<Rect>(clipMethod.Invoke(null, [text]));

        Assert.Equal(new Rect(20, 120, 560, 60), clip);
        Assert.True(clip.Contains(new Point(36, 136)));
        Assert.Equal(
            new Rect(36, 120, 160, 10),
            Square.Hosting.DesktopApplication.GetVisibleTextSelectionBounds(
                text, new Rect(36, 110, 160, 20)));
        Assert.True(Square.Hosting.DesktopApplication.GetVisibleTextSelectionBounds(
            text, new Rect(36, 80, 160, 20)).IsEmpty);
        Assert.True(Square.Hosting.DesktopApplication.GetVisibleTextSelectionBounds(
            text, new Rect(36, 110, float.PositiveInfinity, 20)).IsEmpty);
    }

    [Fact]
    public void EmptyOrNonFiniteOverflowClipHidesTextSelection()
    {
        static Square.Controls.Text AddText(View owner)
        {
            owner.Style.Set("overflow", "hidden");
            var text = new Square.Controls.Text("hidden") { Geometry = new Rect(0, 0, 5, 5) };
            owner.Children.Add(text);
            return text;
        }

        var zeroWidth = new View { Geometry = new Rect(0, 0, 0, 10) };
        var zeroWidthText = AddText(zeroWidth);
        var infiniteWidth = new View { Geometry = new Rect(0, 0, float.PositiveInfinity, 10) };
        var infiniteWidthText = AddText(infiniteWidth);

        Assert.True(Square.Hosting.DesktopApplication.GetVisibleTextSelectionBounds(
            zeroWidthText, new Rect(0, 0, 5, 5)).IsEmpty);
        Assert.True(Square.Hosting.DesktopApplication.GetVisibleTextSelectionBounds(
            infiniteWidthText, new Rect(0, 0, 5, 5)).IsEmpty);
    }

    [Fact]
    public void ViewerFallsBackToContentWhenSourceDocumentIsCleared()
    {
        var viewer = new MarkdownViewer
        {
            Content = "# Content",
            SourceDocument = new MarkdownDocument([
                new MarkdownParagraph([new MarkdownText("Document")])
            ])
        };

        Assert.Equal("Document", viewer.Document.PlainText);

        viewer.SourceDocument = null;

        Assert.Equal("Content", viewer.Document.PlainText);
    }

    [Fact]
    public void EmptyInputReturnsEmptyDocument()
    {
        Assert.Empty(MarkdownDocument.Parse(null).Blocks);
        Assert.Empty(MarkdownDocument.Parse("  ").Blocks);
    }

    [Fact]
    public void MarkdownRegistrationRegistersViewerIndependently()
    {
        MarkdownRegistration.RegisterDefaults();

        var document = new UIDocument();
        Assert.IsType<MarkdownViewer>(document.CreateComponentElement("urn:square:markdown", "MarkdownViewer"));
    }

    private sealed class TextRecordingContext : IRenderContext
    {
        public List<(string Text, Color Color)> Text { get; } = [];
        public Size CanvasSize => new(700, 200);
        public float DpiScale => 1f;
        public void DrawText(TextLayout text, Point origin, Brush brush) =>
            Text.Add((text.Text, Assert.IsType<SolidColorBrush>(brush).Color));
        public void PushTransform(System.Numerics.Matrix3x2 matrix) { }
        public void PopTransform() { }
        public void PushClip(Rect rect) { }
        public void PushClip(Geometry geometry) { }
        public void PopClip() { }
        public void FillRect(Rect rect, Brush brush) { }
        public void DrawRect(Rect rect, Pen pen) { }
        public void FillPath(PathGeometry path, Brush brush) { }
        public void DrawPath(PathGeometry path, Pen pen) { }
        public void FillGeometry(Geometry geometry, Brush brush) { }
        public void DrawGeometry(Geometry geometry, Pen pen) { }
        public void DrawImage(Square.Graphics.Image image, Rect dest, Rect? source = null) { }
        public void PushLayer(Rect bounds, float opacity) { }
        public void PopLayer() { }
        public void Clear(Color color) { }
        public void Clear(Color color, Rect rect) { }
        public void Flush() { }
        public void Present() { }
        public void Present(IReadOnlyList<Rect>? dirtyRects) { }
        public void Dispose() { }
    }
}
