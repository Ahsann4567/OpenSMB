using System.Collections.Concurrent;
using OpenSMB.Core.Models;

namespace OpenSMB.Service.Engine;

/// <summary>
/// Tracks per-session accessed files and folders so Session Details retains recently accessed paths
/// (with the latest access always pinned at the top) even after short-lived SMB handles close.
/// </summary>
public sealed class SessionAccessTracker
{
    private const int MaxEntriesPerSession = 100;

    private sealed class TrackedAccessEntry
    {
        public string Path { get; set; } = string.Empty;
        public string Access { get; set; } = "Read";
        public bool IsOpen { get; set; }
        public int HandleCount { get; set; }
        public int LastSeenOpenHandles { get; set; }
        public DateTimeOffset FirstOpenedUtc { get; set; }
        public DateTimeOffset LastAccessedUtc { get; set; }
    }

    private readonly ConcurrentDictionary<string, Dictionary<string, TrackedAccessEntry>> _sessions = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public void RecordImmediateAccess(
        string sessionKey,
        string path,
        string access,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var cleanPath = path.Trim();
        var cleanAccess = string.IsNullOrWhiteSpace(access) ? "Read" : access.Trim();
        var entryKey = MakeEntryKey(cleanPath, cleanAccess);

        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionKey, out var map))
            {
                map = new Dictionary<string, TrackedAccessEntry>(StringComparer.OrdinalIgnoreCase);
                _sessions[sessionKey] = map;
            }

            if (map.TryGetValue(entryKey, out var existing))
            {
                existing.Path = cleanPath;
                existing.LastAccessedUtc = now;
                if (!existing.IsOpen)
                {
                    existing.FirstOpenedUtc = now;
                }
            }
            else
            {
                map[entryKey] = new TrackedAccessEntry
                {
                    Path = cleanPath,
                    Access = cleanAccess,
                    IsOpen = false,
                    HandleCount = 0,
                    LastSeenOpenHandles = 0,
                    FirstOpenedUtc = now,
                    LastAccessedUtc = now
                };
            }

            TrimLocked(map);
        }
    }

    public List<SessionFileAccessDto> ReconcileAndSnapshot(
        string sessionKey,
        IEnumerable<(string Path, string Access, DateTimeOffset OpenedUtc)> liveHandles,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var groupedLive = new Dictionary<string, (string Path, string Access, int Count, DateTimeOffset EarliestOpened)>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in liveHandles)
        {
            if (string.IsNullOrWhiteSpace(item.Path)) continue;
            var cleanPath = item.Path.Trim();
            var cleanAccess = string.IsNullOrWhiteSpace(item.Access) ? "Read" : item.Access.Trim();
            var key = MakeEntryKey(cleanPath, cleanAccess);

            if (groupedLive.TryGetValue(key, out var prev))
            {
                var earliest = item.OpenedUtc < prev.EarliestOpened ? item.OpenedUtc : prev.EarliestOpened;
                groupedLive[key] = (prev.Path, prev.Access, prev.Count + 1, earliest);
            }
            else
            {
                groupedLive[key] = (cleanPath, cleanAccess, 1, item.OpenedUtc);
            }
        }

        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionKey, out var map))
            {
                map = new Dictionary<string, TrackedAccessEntry>(StringComparer.OrdinalIgnoreCase);
                _sessions[sessionKey] = map;
            }

            // Mark closed entries first without deleting them
            foreach (var kv in map)
            {
                if (!groupedLive.ContainsKey(kv.Key))
                {
                    kv.Value.IsOpen = false;
                    kv.Value.HandleCount = 0;
                    kv.Value.LastSeenOpenHandles = 0;
                }
            }

            // Update or insert live open handles
            foreach (var (key, live) in groupedLive)
            {
                if (map.TryGetValue(key, out var existing))
                {
                    bool newlyOpenedOrAdded = !existing.IsOpen || live.Count > existing.LastSeenOpenHandles;
                    existing.Path = live.Path;
                    existing.IsOpen = true;
                    existing.HandleCount = live.Count;
                    existing.LastSeenOpenHandles = live.Count;
                    existing.FirstOpenedUtc = live.EarliestOpened;
                    if (newlyOpenedOrAdded)
                    {
                        existing.LastAccessedUtc = now;
                    }
                }
                else
                {
                    map[key] = new TrackedAccessEntry
                    {
                        Path = live.Path,
                        Access = live.Access,
                        IsOpen = true,
                        HandleCount = live.Count,
                        LastSeenOpenHandles = live.Count,
                        FirstOpenedUtc = live.EarliestOpened,
                        LastAccessedUtc = now
                    };
                }
            }

            TrimLocked(map);

            return map.Values
                .OrderByDescending(e => e.LastAccessedUtc)
                .ThenByDescending(e => e.IsOpen)
                .Select(e => new SessionFileAccessDto
                {
                    Path = e.Path,
                    Access = e.Access,
                    HandleCount = e.HandleCount,
                    IsOpen = e.IsOpen,
                    FirstOpenedUtc = e.FirstOpenedUtc,
                    LastAccessedUtc = e.LastAccessedUtc
                })
                .ToList();
        }
    }

    public void PruneDisconnectedSessions(IEnumerable<string> activeSessionKeys)
    {
        var active = activeSessionKeys as HashSet<string> ?? new HashSet<string>(activeSessionKeys, StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var key in _sessions.Keys.ToArray())
            {
                if (!active.Contains(key))
                {
                    _sessions.TryRemove(key, out _);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _sessions.Clear();
        }
    }

    private static string MakeEntryKey(string path, string access) =>
        $"{path.ToUpperInvariant()}|{access.ToUpperInvariant()}";

    private static void TrimLocked(Dictionary<string, TrackedAccessEntry> map)
    {
        if (map.Count <= MaxEntriesPerSession) return;

        var toRemove = map
            .OrderByDescending(kv => kv.Value.IsOpen)
            .ThenByDescending(kv => kv.Value.LastAccessedUtc)
            .Skip(MaxEntriesPerSession)
            .Select(kv => kv.Key)
            .ToArray();

        foreach (var k in toRemove)
        {
            map.Remove(k);
        }
    }
}
