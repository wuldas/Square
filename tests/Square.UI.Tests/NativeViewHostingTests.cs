using Square.Controls;
using Square.Graphics;
using Square.Hosting;
using Square.Runtime;
using Square.UI;
using Xunit;

namespace Square.UI.Tests;

public sealed class NativeViewHostingTests
{
    [Fact]
    public void LoadedLifecycleInvokesLoadedCoreAfterMarkingElementLoaded()
    {
        var probe = new LoadedProbe();

        ((IComponentLifecycle)probe).OnLoaded();

        Assert.True(probe.IsLoaded);
        Assert.True(probe.LoadedCoreCalled);
        Assert.True(probe.WasLoadedWhenCoreRan);
    }

    [Fact]
    public void NativeViewSynchronizerVisitsVisibleNativeElements()
    {
        var root = new View();
        var probe = new NativeProbe();
        root.Children.Add(probe);
        root.Arrange(new Rect(0, 0, 800, 600));
        probe.Arrange(new Rect(12, 24, 320, 180));

        new NativeViewSynchronizer(root).Synchronize(1.25f);

        Assert.Equal(new NativeViewLayout(new Rect(12, 24, 320, 180), 1.25f, true), probe.Layout);
    }

    [Fact]
    public void NativeViewSynchronizerKeepsSynchronizingOnEveryCallWhileNativeViewsExist()
    {
        var root = new View();
        var probe = new NativeProbe();
        root.Children.Add(probe);
        root.Arrange(new Rect(0, 0, 800, 600));
        probe.Arrange(new Rect(10, 20, 30, 40));

        var nativeViews = new NativeViewSynchronizer(root);
        nativeViews.Synchronize(1f);

        probe.Arrange(new Rect(50, 60, 70, 80));
        nativeViews.Synchronize(1f);

        Assert.Equal(2, probe.SynchronizeCount);
        Assert.Equal(new NativeViewLayout(new Rect(50, 60, 70, 80), 1f, true), probe.Layout);
    }

    [Fact]
    public void NativeViewSynchronizerResumesWalkAfterStructureRevisionChange()
    {
        var root = new View();
        var plain = new View();

        var nativeViews = new NativeViewSynchronizer(root);
        nativeViews.Synchronize(1f);

        // 结构变化（增删子节点）必须解除跳过：新增的原生视图在下一帧收到几何。
        root.Children.Add(plain);
        var probe = new NativeProbe();
        plain.Children.Add(probe);
        plain.Arrange(new Rect(0, 0, 800, 600));
        probe.Arrange(new Rect(4, 5, 6, 7));

        nativeViews.Synchronize(1f);

        Assert.Equal(1, probe.SynchronizeCount);
        Assert.Equal(new NativeViewLayout(new Rect(4, 5, 6, 7), 1f, true), probe.Layout);

        plain.Children.Remove(probe);
        nativeViews.Synchronize(1f);
        Assert.Equal(1, probe.SynchronizeCount);
    }

    [Fact]
    public void NativeViewSynchronizerReportsHiddenAncestorStateToNestedNativeViews()
    {
        var root = new View();
        var hiddenByVisibility = new View();
        var hiddenByDisplay = new View();
        var probe = new NativeProbe();
        root.Children.Add(hiddenByVisibility);
        hiddenByVisibility.Children.Add(hiddenByDisplay);
        hiddenByDisplay.Children.Add(probe);
        root.Arrange(new Rect(0, 0, 800, 600));
        probe.Arrange(new Rect(1, 2, 3, 4));

        var nativeViews = new NativeViewSynchronizer(root);
        nativeViews.Synchronize(1f);
        Assert.True(probe.Layout.IsVisible);

        hiddenByVisibility.IsVisible = false;
        nativeViews.Synchronize(1f);
        Assert.False(probe.Layout.IsVisible);

        hiddenByVisibility.IsVisible = true;
        hiddenByDisplay.Style.Set("display", "none");
        nativeViews.Synchronize(1f);
        Assert.False(probe.Layout.IsVisible);

        hiddenByDisplay.Style.Remove("display");
        probe.IsVisible = false;
        nativeViews.Synchronize(1f);
        Assert.False(probe.Layout.IsVisible);

        probe.IsVisible = true;
        nativeViews.Synchronize(1f);
        Assert.True(probe.Layout.IsVisible);
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("collapse")]
    public void NativeViewSynchronizerRespectsInheritedCssVisibilityAndLocalOverride(string visibility)
    {
        var root = new View();
        var probe = new NativeProbe();
        root.Children.Add(probe);
        var nativeViews = new NativeViewSynchronizer(root);
        nativeViews.Synchronize(1f);
        Assert.True(probe.Layout.IsVisible);

        root.Style.Set("visibility", visibility);
        nativeViews.Synchronize(1f);
        Assert.False(probe.Layout.IsVisible);

        probe.Style.Set("visibility", "visible");
        nativeViews.Synchronize(1f);
        Assert.True(probe.Layout.IsVisible);

        root.Style.Set("display", "none");
        nativeViews.Synchronize(1f);
        Assert.False(probe.Layout.IsVisible);
    }

    private sealed class LoadedProbe : UIElement
    {
        public bool LoadedCoreCalled { get; private set; }
        public bool WasLoadedWhenCoreRan { get; private set; }

        protected override void OnLoadedCore()
        {
            LoadedCoreCalled = true;
            WasLoadedWhenCoreRan = IsLoaded;
        }
    }

    private sealed class NativeProbe : UIElement, INativeViewElement
    {
        public NativeViewLayout Layout { get; private set; }

        public int SynchronizeCount { get; private set; }

        public void SynchronizeNativeView(NativeViewLayout layout)
        {
            SynchronizeCount++;
            Layout = layout;
        }
    }
}
