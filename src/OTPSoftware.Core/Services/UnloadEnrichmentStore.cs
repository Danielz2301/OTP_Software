using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Thread-safe enrichment store keyed by <c>(Machine, PanelName)</c> (case-insensitive),
/// LRU-bounded when <c>capacity &gt; 0</c> or unbounded when <c>capacity &lt;= 0</c>.
/// </summary>
public sealed class UnloadEnrichmentStore : IUnloadEnrichmentStore
{
    public const int DefaultCapacity = 50_000;
    public const int MaxRunsPerPanel = 20;

    private readonly int _capacity;
    private readonly bool _isUnbounded;
    private readonly Lock _syncLock = new();
    private readonly Dictionary<MachinePanelKey, LinkedListNode<CacheEntry>> _map;
    private readonly LinkedList<CacheEntry> _lruList = new();
    private readonly Dictionary<string, List<MachinePanelKey>> _keysByPanel = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct MachinePanelKey(string Machine, string PanelName);

    private sealed record CacheEntry(MachinePanelKey Key, PanelRunBucket Bucket);

    private sealed class PanelRunBucket
    {
        private readonly List<UnloadRecordInfo> _runs = [];

        public void AddOrUpdate(UnloadRecordInfo info)
        {
            // Keep chronological ascending order capped at newest MaxRunsPerPanel runs.
            DateTime ts = info.Timestamp ?? DateTime.MinValue;
            for (int i = 0; i < _runs.Count; i++)
            {
                DateTime existingTs = _runs[i].Timestamp ?? DateTime.MinValue;
                if (existingTs == ts)
                {
                    _runs[i] = info;
                    return;
                }
            }

            int insertIdx = _runs.Count;
            while (insertIdx > 0 && (_runs[insertIdx - 1].Timestamp ?? DateTime.MinValue) > ts)
            {
                insertIdx--;
            }

            _runs.Insert(insertIdx, info);
            if (_runs.Count > MaxRunsPerPanel)
            {
                _runs.RemoveAt(0);
            }
        }

        public bool IsEmpty => _runs.Count == 0;

        public int PruneExpired(long cutoffTicks)
        {
            if (_runs.Count == 0)
                return 0;

            int removed = 0;
            for (int i = _runs.Count - 1; i >= 0; i--)
            {
                if (_runs[i].Timestamp is { } ts && ts.Ticks < cutoffTicks)
                {
                    _runs.RemoveAt(i);
                    removed++;
                }
            }

            return removed;
        }

        public UnloadRecordInfo[] GetAllRuns() => _runs.Count > 0 ? [.. _runs] : [];

        public UnloadRecordInfo? GetNewest() => _runs.Count > 0 ? _runs[^1] : null;

        public UnloadRecordInfo? GetClosest(DateTime targetTimestamp)
        {
            if (_runs.Count == 0)
                return null;

            if (_runs.Count == 1 || targetTimestamp == DateTime.MinValue)
                return _runs[^1];

            UnloadRecordInfo best = _runs[^1];
            long bestDelta = long.MaxValue;
            bool hasComparableRun = false;

            for (int i = _runs.Count - 1; i >= 0; i--)
            {
                var candidate = _runs[i];
                if (candidate.Timestamp is not { } candTs || candTs == DateTime.MinValue)
                    continue;

                long delta = Math.Abs(candTs.Ticks - targetTimestamp.Ticks);
                if (!hasComparableRun || delta < bestDelta)
                {
                    bestDelta = delta;
                    best = candidate;
                    hasComparableRun = true;
                }
            }

            return best;
        }
    }

    private sealed class MachinePanelKeyComparer : IEqualityComparer<MachinePanelKey>
    {
        internal static readonly MachinePanelKeyComparer Instance = new();

        public bool Equals(MachinePanelKey x, MachinePanelKey y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.PanelName, y.PanelName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(MachinePanelKey obj)
        {
            var hc = new HashCode();
            hc.Add(obj.Machine, StringComparer.OrdinalIgnoreCase);
            hc.Add(obj.PanelName, StringComparer.OrdinalIgnoreCase);
            return hc.ToHashCode();
        }
    }

    public UnloadEnrichmentStore(int capacity = DefaultCapacity)
    {
        _isUnbounded = capacity <= 0;
        _capacity = _isUnbounded ? 0 : capacity;
        _map = new Dictionary<MachinePanelKey, LinkedListNode<CacheEntry>>(
            _isUnbounded ? 256 : _capacity,
            MachinePanelKeyComparer.Instance);
    }

    public int Count
    {
        get
        {
            lock (_syncLock)
            {
                return _map.Count;
            }
        }
    }

    public void Upsert(UnloadRecordInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (string.IsNullOrWhiteSpace(info.PanelName))
            return;

        var key = CreateKey(info.Machine, info.PanelName);
        lock (_syncLock)
        {
            UpsertLocked(key, info);
        }
    }

    public void UpsertRange(IEnumerable<UnloadRecordInfo> infos)
    {
        if (infos is null)
            return;

        lock (_syncLock)
        {
            foreach (var info in infos)
            {
                if (info is null || string.IsNullOrWhiteSpace(info.PanelName))
                    continue;

                var key = CreateKey(info.Machine, info.PanelName);
                UpsertLocked(key, info);
            }
        }
    }

    public bool TryGet(string machine, string panelName, out UnloadRecordInfo? info) =>
        TryGet(machine, panelName, targetTimestamp: null, out info);

    public bool TryGet(string machine, string panelName, DateTime? targetTimestamp, out UnloadRecordInfo? info)
    {
        if (string.IsNullOrWhiteSpace(panelName))
        {
            info = null;
            return false;
        }

        var key = CreateKey(machine, panelName);
        lock (_syncLock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                TouchNodeLocked(node);
                var bucket = node.Value.Bucket;
                info = targetTimestamp is { } ts && ts != DateTime.MinValue
                    ? bucket.GetClosest(ts)
                    : bucket.GetNewest();
                return info is not null;
            }
        }

        info = null;
        return false;
    }

    public IReadOnlyList<UnloadRecordInfo> GetRuns(string? machine, string panelName)
    {
        if (string.IsNullOrWhiteSpace(panelName))
            return [];

        string targetPanel = panelName.Trim();
        lock (_syncLock)
        {
            if (!string.IsNullOrWhiteSpace(machine))
            {
                var key = CreateKey(machine, targetPanel);
                if (_map.TryGetValue(key, out var node))
                {
                    TouchNodeLocked(node);
                    return node.Value.Bucket.GetAllRuns();
                }

                return [];
            }

            if (!_keysByPanel.TryGetValue(targetPanel, out var keys) || keys.Count == 0)
                return [];

            if (keys.Count == 1)
            {
                if (_map.TryGetValue(keys[0], out var singleNode))
                {
                    TouchNodeLocked(singleNode);
                    return singleNode.Value.Bucket.GetAllRuns();
                }

                return [];
            }

            var combined = new List<UnloadRecordInfo>();
            for (int i = 0; i < keys.Count; i++)
            {
                if (_map.TryGetValue(keys[i], out var node))
                {
                    TouchNodeLocked(node);
                    combined.AddRange(node.Value.Bucket.GetAllRuns());
                }
            }

            if (combined.Count > 1)
            {
                combined.Sort(static (a, b) =>
                    (a.Timestamp ?? DateTime.MinValue).CompareTo(b.Timestamp ?? DateTime.MinValue));
            }

            return combined;
        }
    }

    public int EnrichUnits(IEnumerable<UnitRecord> units)
    {
        if (units is null)
            return 0;

        int updated = 0;
        foreach (var unit in units)
        {
            if (unit is null || string.IsNullOrWhiteSpace(unit.PanelName))
                continue;

            if (!TryGet(unit.Source, unit.PanelName, unit.Timestamp, out var info) || info is null)
                continue;

            if (Equals(unit.UnloadInfo, info))
                continue;

            unit.ApplyUnloadInfo(info);
            updated++;
        }

        return updated;
    }

    public int PruneExpired(long cutoffTicks)
    {
        if (cutoffTicks <= 0)
            return 0;

        lock (_syncLock)
        {
            if (_map.Count == 0)
                return 0;

            int totalRemoved = 0;
            List<LinkedListNode<CacheEntry>>? emptyNodes = null;

            foreach (var pair in _map)
            {
                var node = pair.Value;
                var entry = node.Value;
                int removed = entry.Bucket.PruneExpired(cutoffTicks);
                if (removed <= 0)
                    continue;

                totalRemoved += removed;
                if (entry.Bucket.IsEmpty)
                {
                    emptyNodes ??= [];
                    emptyNodes.Add(node);
                }
            }

            if (emptyNodes is not null)
            {
                for (int i = 0; i < emptyNodes.Count; i++)
                {
                    var node = emptyNodes[i];
                    var key = node.Value.Key;
                    _map.Remove(key);
                    if (!_isUnbounded && node.List is not null)
                    {
                        _lruList.Remove(node);
                    }
                    RemoveKeyFromPanelIndexLocked(key);
                }
            }

            return totalRemoved;
        }
    }

    public void Clear()
    {
        lock (_syncLock)
        {
            _map.Clear();
            _lruList.Clear();
            _keysByPanel.Clear();
        }
    }

    private void TouchNodeLocked(LinkedListNode<CacheEntry> node)
    {
        if (_isUnbounded)
            return;

        if (!ReferenceEquals(_lruList.First, node))
        {
            _lruList.Remove(node);
            _lruList.AddFirst(node);
        }
    }

    private void UpsertLocked(MachinePanelKey key, UnloadRecordInfo info)
    {
        if (_map.TryGetValue(key, out var existingNode))
        {
            TouchNodeLocked(existingNode);
            existingNode.Value.Bucket.AddOrUpdate(info);
            return;
        }

        if (!_isUnbounded && _map.Count >= _capacity && _lruList.Last is { } reusedNode)
        {
            MachinePanelKey evictedKey = reusedNode.Value.Key;
            _lruList.RemoveLast();
            _map.Remove(evictedKey);
            RemoveKeyFromPanelIndexLocked(evictedKey);

            var recycledBucket = new PanelRunBucket();
            recycledBucket.AddOrUpdate(info);
            reusedNode.Value = new CacheEntry(key, recycledBucket);
            _lruList.AddFirst(reusedNode);
            _map[key] = reusedNode;
            AddKeyToPanelIndexLocked(key);
            return;
        }

        var bucket = new PanelRunBucket();
        bucket.AddOrUpdate(info);
        var newNode = new LinkedListNode<CacheEntry>(new CacheEntry(key, bucket));
        if (!_isUnbounded)
        {
            _lruList.AddFirst(newNode);
        }
        _map[key] = newNode;
        AddKeyToPanelIndexLocked(key);
    }

    private void AddKeyToPanelIndexLocked(MachinePanelKey key)
    {
        if (!_keysByPanel.TryGetValue(key.PanelName, out var list))
        {
            list = new List<MachinePanelKey>(1);
            _keysByPanel[key.PanelName] = list;
        }

        list.Add(key);
    }

    private void RemoveKeyFromPanelIndexLocked(MachinePanelKey key)
    {
        if (!_keysByPanel.TryGetValue(key.PanelName, out var list))
            return;

        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (MachinePanelKeyComparer.Instance.Equals(list[i], key))
            {
                list.RemoveAt(i);
                break;
            }
        }

        if (list.Count == 0)
        {
            _keysByPanel.Remove(key.PanelName);
        }
    }

    private static MachinePanelKey CreateKey(string? machine, string panelName) =>
        new((machine ?? string.Empty).Trim(), panelName.Trim());
}
