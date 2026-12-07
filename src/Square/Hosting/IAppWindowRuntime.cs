using Square.Graphics;

namespace Square.Hosting;

internal sealed record PresentedFrame(Bitmap Image, Size Viewport, long Number);

internal interface IAppWindowRuntime
{
    bool IsRunning { get; }
    void RequestRender();
    Task InjectPointerAsync(DevToolsPointerInput input);
    Task InjectKeyAsync(DevToolsKeyInput input);
    Task InjectTextAsync(string text);
    Task InjectWheelAsync(DevToolsWheelInput input);
    Task InjectPreviewPointerAsync(DevToolsPointerInput input, long owner, CancellationToken token) => InjectPointerAsync(input);
    void ReleasePreviewPointer(long owner) { }
    async Task<bool> InjectPreviewKeyAsync(DevToolsKeyInput key, bool repeat, CancellationToken token)
    {
        await InjectKeyAsync(key);
        return true;
    }
    Task<Bitmap> CaptureRendererBitmapAsync();
    Task<PresentedFrame?> CapturePresentedFrameAsync(CancellationToken token, long? excludeOverlayOwner = null) => Task.FromResult<PresentedFrame?>(null);
    async Task<int?> HitTestElementIdAsync(Point point, CancellationToken token) =>
        (await HitTestInspectionAsync(point, false, false).WaitAsync(token))?.Id;
    async Task<ElementInspectionBoxModel?> InspectClientBoxAsync(int id, CancellationToken token) =>
        (await InspectElementAsync(id, false, false).WaitAsync(token))?.BoxModel;
    Task<ElementInspectionSnapshot> CaptureInspectionSnapshotAsync(bool includeSourcePaths, bool includeTextContent);
    Task<ElementInspectionNode?> InspectElementAsync(int debugId, bool includeSourcePaths, bool includeTextContent);
    Task<ElementInspectionStyleSnapshot?> InspectElementStylesAsync(int debugId, bool includeStyleText = false,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ElementInspectionStyleText>> CaptureInspectionStyleSheetsAsync(
        CancellationToken cancellationToken = default);
    Task<ElementInspectionStyleText?> InspectStyleSheetAsync(string styleSheetId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ElementInspectionStyleText>> ApplyInspectionStyleEditsAsync(
        IReadOnlyList<ElementInspectionStyleTextEdit> edits, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ElementInspectionComputedStyleSnapshot>> InspectComputedStylesAsync(
        IReadOnlyList<int> debugIds, IReadOnlyList<string>? propertyNames = null,
        CancellationToken cancellationToken = default);
    Task<bool> SetInspectorHighlightAsync(int debugId, ElementInspectionHighlightOptions? options = null,
        long ownerId = 0, CancellationToken cancellationToken = default);
    Task ClearInspectorHighlightAsync(long ownerId = 0, CancellationToken cancellationToken = default);
    Task SetInspectorModeAsync(bool enabled, ElementInspectionHighlightOptions? options = null,
        long ownerId = 0, CancellationToken cancellationToken = default);
    void ReleaseInspectorSession(long ownerId);
    Task<ElementInspectionNode?> HitTestInspectionAsync(Point point, bool includeSourcePaths, bool includeTextContent);
}
