using System.Security.Cryptography;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Packory;

/// <summary>Short-lived ranking windows. Cursors identify positions, never permissions.</summary>
public sealed class McpSkillRankedWindows : IDisposable
{
    internal sealed record Hit(string Name, string Version, McpSkillSectionTools.SectionReference Reference, int Score);
    internal sealed record Window(Hit[] Hits, (string Name, string Version)? NextArchive, bool Truncated);
    private sealed record Entry(string Scope, Window Window, DateTimeOffset Expires);

    private const int Capacity = 64;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, Entry> _cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _scans = new(2);

    internal IDisposable Enter(CancellationToken cancellationToken)
    {
        if (!_scans.Wait(TimeSpan.FromSeconds(2), cancellationToken))
            throw new McpProtocolException("Skill catalog search is busy. Retry the same request.",
                McpErrorCode.InternalError);
        return new Slot(_scans);
    }

    internal string Remember(string scope, Window window)
    {
        var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            foreach (var key in _cache.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                _cache.Remove(key);
            if (_cache.Count == Capacity)
                _cache.Remove(_cache.MinBy(pair => pair.Value.Expires).Key);
            _cache.Add(id, new Entry(scope, window, now.AddMinutes(3)));
        }
        return id;
    }

    internal bool TryRead(string id, string scope, out Window? window)
    {
        lock (_sync)
        {
            if (_cache.TryGetValue(id, out var entry) && entry.Scope == scope && entry.Expires > DateTimeOffset.UtcNow)
            {
                window = entry.Window;
                return true;
            }
        }

        window = null;
        return false;
    }

    public void Dispose() => _scans.Dispose();

    private sealed class Slot(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }
}
