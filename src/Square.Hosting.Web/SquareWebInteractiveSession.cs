using System.Collections.Concurrent;
using Square.Native.Html;
using Square.UI;

namespace Square.Hosting.Web;

internal sealed class SquareWebInteractiveSession : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HtmlPageSession _pageSession;
    private bool _disposed;
    private long _lastAccessTicks = DateTime.UtcNow.Ticks;

    internal SquareWebInteractiveSession(string token, Element page)
    {
        Token = token;
        _pageSession = new HtmlPageSession(page);
    }

    internal string Token { get; }
    internal Element Page => _pageSession.Page;
    internal long Revision => _pageSession.Revision;
    internal bool IsExpired(TimeSpan timeout) =>
        DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastAccessTicks), DateTimeKind.Utc) >= timeout;

    internal async Task<SquareWebInteractionResult?> DispatchAsync(
        SquareWebEventRequest request,
        HtmlExportOptions options,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_disposed || request.Revision != Revision) return null;
            Interlocked.Exchange(ref _lastAccessTicks, DateTime.UtcNow.Ticks);
            var update = _pageSession.Dispatch(new HtmlPageEvent(
                request.Revision, request.ElementId, request.Type, request.Value, request.Checked), options);
            return update == null ? null : new SquareWebInteractionResult(
                update.Export, update.Revision, update.DefaultPrevented);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _pageSession.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal sealed class SquareWebInteractiveSessionStore : IDisposable
{
    private readonly ConcurrentDictionary<string, SquareWebInteractiveSession> _sessions = new(StringComparer.Ordinal);
    private readonly object _addGate = new();
    private readonly TimeSpan _idleTimeout;
    private readonly int _maxSessions;
    private readonly Timer _cleanupTimer;
    private bool _disposed;

    internal SquareWebInteractiveSessionStore(TimeSpan idleTimeout, int maxSessions)
    {
        _idleTimeout = idleTimeout;
        _maxSessions = maxSessions;
        var interval = idleTimeout < TimeSpan.FromSeconds(1)
            ? TimeSpan.FromSeconds(1)
            : idleTimeout < TimeSpan.FromMinutes(1) ? idleTimeout : TimeSpan.FromMinutes(1);
        _cleanupTimer = new Timer(_ => RemoveExpired(), null, interval, interval);
    }

    internal bool TryAdd(SquareWebInteractiveSession session)
    {
        RemoveExpired();
        lock (_addGate)
        {
            if (_disposed || _sessions.Count >= _maxSessions) return false;
            return _sessions.TryAdd(session.Token, session);
        }
    }

    internal bool TryGet(string token, out SquareWebInteractiveSession session)
    {
        if (!_sessions.TryGetValue(token, out session!)) return false;
        if (!session.IsExpired(_idleTimeout)) return true;
        if (_sessions.TryRemove(token, out var expired)) expired.Dispose();
        session = null!;
        return false;
    }

    internal void Remove(string token)
    {
        if (_sessions.TryRemove(token, out var session)) session.Dispose();
    }

    public void Dispose()
    {
        lock (_addGate)
        {
            if (_disposed) return;
            _disposed = true;
            _cleanupTimer.Dispose();
        }
        foreach (var pair in _sessions.ToArray())
            if (_sessions.TryRemove(pair.Key, out var session)) session.Dispose();
    }

    private void RemoveExpired()
    {
        if (_disposed) return;
        foreach (var pair in _sessions.ToArray())
            if (pair.Value.IsExpired(_idleTimeout) && _sessions.TryRemove(pair.Key, out var session))
                session.Dispose();
    }
}

internal sealed record SquareWebEventRequest(
    string Token,
    long Revision,
    int ElementId,
    string Type,
    string? Value,
    bool? Checked);

internal sealed record SquareWebInteractionResult(
    HtmlExportResult Export,
    long Revision,
    bool DefaultPrevented);
