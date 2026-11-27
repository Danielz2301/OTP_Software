using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Display;

/// <summary>
/// Read-only virtualizing projection list backing <see cref="GuiDisplayState.DisplayList"/>.
/// Stores lightweight parallel backing vectors for visible rows and materializes
/// <see cref="DisplayRowViewModel"/> instances lazily inside a bounded LRU cache so 500k+ unit
/// scopes remain fast and memory-bounded while preserving WPF DataGrid virtualization semantics.
/// </summary>
public sealed class VirtualizingDisplayRowList :
    IList<DisplayRowViewModel>,
    IReadOnlyList<DisplayRowViewModel>,
    IList,
    INotifyCollectionChanged,
    INotifyPropertyChanged
{
    public const int DefaultRowCacheCapacity = 2_048;

    private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs = new(NotifyCollectionChangedAction.Reset);

    private readonly record struct CachedEntry(UnitRecord Unit, DisplayRowViewModel Row, string? Key);

    private readonly int _cacheCapacity;
    private readonly List<UnitRecord> _shownUnits = [];
    private readonly List<int> _shownPassCounts = [];
    private readonly List<int> _shownConsecutiveNgs = [];
    private readonly Dictionary<string, int> _scopeTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MachineVisualStyle> _styleCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CachedEntry> _lruList = new();
    private readonly object _syncRoot = new();

    private Dictionary<UnitRecord, LinkedListNode<CachedEntry>> _cache = new(ReferenceEqualityComparer.Instance);
    private Dictionary<UnitRecord, LinkedListNode<CachedEntry>> _reuseCache = new(ReferenceEqualityComparer.Instance);
    private IReadOnlyDictionary<string, MachineConfig>? _settings;
    private int _visibleCount;
    private int _projectionGeneration = 1;

    public VirtualizingDisplayRowList()
        : this(DefaultRowCacheCapacity)
    {
    }

    public VirtualizingDisplayRowList(int cacheCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cacheCapacity);
        _cacheCapacity = cacheCapacity;
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public int Count => _visibleCount;
    internal int CachedRowCount => _cache.Count;

    public bool IsReadOnly => true;
    bool IList.IsFixedSize => false;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => _syncRoot;

    public DisplayRowViewModel this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_visibleCount)
                throw new ArgumentOutOfRangeException(nameof(index));

            return GetOrMaterializeRow(index);
        }
    }

    DisplayRowViewModel IList<DisplayRowViewModel>.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException("DisplayList is read-only; mutate GuiDisplayState instead.");
    }

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException("DisplayList is read-only; mutate GuiDisplayState instead.");
    }

    public int IndexOf(DisplayRowViewModel? item)
    {
        if (item is not null &&
            item.ProjectionGeneration == _projectionGeneration &&
            (uint)(item.No - 1) < (uint)_visibleCount &&
            ReferenceEquals(_shownUnits[item.No - 1], item.SourceUnit))
        {
            return item.No - 1;
        }

        return -1;
    }

    int IList.IndexOf(object? value) => value is DisplayRowViewModel row ? IndexOf(row) : -1;

    public bool Contains(DisplayRowViewModel? item) => IndexOf(item) >= 0;

    bool IList.Contains(object? value) => value is DisplayRowViewModel row && Contains(row);

    public void CopyTo(DisplayRowViewModel[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
        if (array.Length - arrayIndex < _visibleCount)
            throw new ArgumentException("Destination array is not long enough.", nameof(array));

        for (int i = 0; i < _visibleCount; i++)
        {
            array[arrayIndex + i] = this[i];
        }
    }

    void ICollection.CopyTo(Array array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (array.Rank != 1)
            throw new ArgumentException("Only single dimensional arrays are supported.", nameof(array));
        if (array.GetLowerBound(0) != 0)
            throw new ArgumentException("Array must have zero-based indexing.", nameof(array));
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (array.Length - index < _visibleCount)
            throw new ArgumentException("Destination array is not long enough.", nameof(array));

        if (array is DisplayRowViewModel[] typedArray)
        {
            CopyTo(typedArray, index);
            return;
        }

        if (array is object?[] objectArray)
        {
            for (int i = 0; i < _visibleCount; i++)
            {
                objectArray[index + i] = this[i];
            }
            return;
        }

        try
        {
            for (int i = 0; i < _visibleCount; i++)
            {
                array.SetValue(this[i], index + i);
            }
        }
        catch (InvalidCastException ex)
        {
            throw new ArgumentException("Target array type is not compatible with the element type.", nameof(array), ex);
        }
    }

    public IEnumerator<DisplayRowViewModel> GetEnumerator()
    {
        int expectedGeneration = _projectionGeneration;
        int count = _visibleCount;
        for (int i = 0; i < count; i++)
        {
            if (expectedGeneration != _projectionGeneration || i >= _visibleCount)
                throw new InvalidOperationException("Collection was modified during enumeration.");

            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    void ICollection<DisplayRowViewModel>.Add(DisplayRowViewModel item) => throw new NotSupportedException("DisplayList is read-only.");
    void ICollection<DisplayRowViewModel>.Clear() => throw new NotSupportedException("DisplayList is read-only.");
    void IList<DisplayRowViewModel>.Insert(int index, DisplayRowViewModel item) => throw new NotSupportedException("DisplayList is read-only.");
    bool ICollection<DisplayRowViewModel>.Remove(DisplayRowViewModel item) => throw new NotSupportedException("DisplayList is read-only.");
    void IList<DisplayRowViewModel>.RemoveAt(int index) => throw new NotSupportedException("DisplayList is read-only.");

    int IList.Add(object? value) => throw new NotSupportedException("DisplayList is read-only.");
    void IList.Clear() => throw new NotSupportedException("DisplayList is read-only.");
    void IList.Insert(int index, object? value) => throw new NotSupportedException("DisplayList is read-only.");
    void IList.Remove(object? value) => throw new NotSupportedException("DisplayList is read-only.");
    void IList.RemoveAt(int index) => throw new NotSupportedException("DisplayList is read-only.");

    internal bool TryGetCachedRow(UnitRecord unit, out DisplayRowViewModel row)
    {
        if (unit is not null && _cache.TryGetValue(unit, out var node))
        {
            row = node.Value.Row;
            return true;
        }

        row = null!;
        return false;
    }

    internal void Reset(
        IReadOnlyList<UnitRecord> shownUnits,
        IReadOnlyList<int> shownPassCounts,
        IReadOnlyList<int> shownConsecutiveNgs,
        IReadOnlyDictionary<string, int> scopeTotals,
        IReadOnlyDictionary<string, MachineConfig>? settings)
    {
        ArgumentNullException.ThrowIfNull(shownUnits);
        ArgumentNullException.ThrowIfNull(shownPassCounts);
        ArgumentNullException.ThrowIfNull(shownConsecutiveNgs);
        ArgumentNullException.ThrowIfNull(scopeTotals);

        if (shownPassCounts.Count != shownUnits.Count || shownConsecutiveNgs.Count != shownUnits.Count)
            throw new ArgumentException("Projection backing lists must have matching lengths.");

        AdvanceProjectionGeneration();

        _shownUnits.Clear();
        _shownUnits.EnsureCapacity(shownUnits.Count);
        CopyRange(shownUnits, _shownUnits);

        _shownPassCounts.Clear();
        _shownPassCounts.EnsureCapacity(shownPassCounts.Count);
        CopyRange(shownPassCounts, _shownPassCounts);

        _shownConsecutiveNgs.Clear();
        _shownConsecutiveNgs.EnsureCapacity(shownConsecutiveNgs.Count);
        CopyRange(shownConsecutiveNgs, _shownConsecutiveNgs);

        _scopeTotals.Clear();
        _scopeTotals.EnsureCapacity(scopeTotals.Count);
        foreach (var kv in scopeTotals)
        {
            _scopeTotals[kv.Key] = kv.Value;
        }

        _settings = settings;
        _styleCache.Clear();
        _visibleCount = _shownUnits.Count;

        if (_visibleCount <= _cacheCapacity)
        {
            WarmSmallProjectionFromPreviousCache();
        }
        else
        {
            _cache.Clear();
            _lruList.Clear();
        }

        OnProjectionReset();
    }

    internal void AppendBatch(
        int previousShownCount,
        IReadOnlyList<UnitRecord> shownUnits,
        IReadOnlyList<int> shownPassCounts,
        IReadOnlyList<int> shownConsecutiveNgs,
        IReadOnlyDictionary<string, int> scopeTotals,
        IReadOnlyDictionary<string, MachineConfig>? settings)
    {
        ArgumentNullException.ThrowIfNull(shownUnits);
        ArgumentNullException.ThrowIfNull(shownPassCounts);
        ArgumentNullException.ThrowIfNull(shownConsecutiveNgs);
        ArgumentNullException.ThrowIfNull(scopeTotals);

        if (shownPassCounts.Count != shownUnits.Count || shownConsecutiveNgs.Count != shownUnits.Count)
            throw new ArgumentException("Projection backing lists must have matching lengths.");

        if ((uint)previousShownCount > (uint)shownUnits.Count)
            throw new ArgumentOutOfRangeException(nameof(previousShownCount));

        if (previousShownCount != _visibleCount || _shownUnits.Count != _visibleCount)
        {
            Reset(shownUnits, shownPassCounts, shownConsecutiveNgs, scopeTotals, settings);
            return;
        }

        if (!ReferenceEquals(_settings, settings))
        {
            _settings = settings;
            _styleCache.Clear();
        }

        int targetCount = shownUnits.Count;
        int newCount = targetCount - previousShownCount;
        if (newCount == 0)
            return;

        _shownUnits.EnsureCapacity(targetCount);
        _shownPassCounts.EnsureCapacity(targetCount);
        _shownConsecutiveNgs.EnsureCapacity(targetCount);

        for (int i = previousShownCount; i < targetCount; i++)
        {
            var unit = shownUnits[i];
            _shownUnits.Add(unit);
            _shownPassCounts.Add(shownPassCounts[i]);
            _shownConsecutiveNgs.Add(shownConsecutiveNgs[i]);

            if (!string.IsNullOrEmpty(unit.Pmnt))
            {
                string key = GuiDisplayState.Key(unit);
                if (scopeTotals.TryGetValue(key, out int total))
                {
                    _scopeTotals[key] = total;
                }
            }
        }

        if (newCount <= 32)
        {
            // WPF ListCollectionView crashes on multi-item Add ranges; emit one single-item Add per row.
            for (int i = previousShownCount; i < targetCount; i++)
            {
                _visibleCount = i + 1;
                var row = GetOrMaterializeRow(i);
                PropertyChanged?.Invoke(this, CountChangedArgs);
                PropertyChanged?.Invoke(this, IndexerChangedArgs);
                CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, row, i));
            }
        }
        else
        {
            _visibleCount = targetCount;
            if (targetCount <= _cacheCapacity)
            {
                for (int i = previousShownCount; i < targetCount; i++)
                {
                    _ = GetOrMaterializeRow(i);
                }
            }

            OnProjectionReset();
        }
    }

    internal void ClearItems()
    {
        AdvanceProjectionGeneration();
        _visibleCount = 0;
        _shownUnits.Clear();
        _shownPassCounts.Clear();
        _shownConsecutiveNgs.Clear();
        _scopeTotals.Clear();
        _styleCache.Clear();
        _settings = null;
        _cache.Clear();
        _lruList.Clear();
        OnProjectionReset();
    }

    internal void EvictUnits(IEnumerable<UnitRecord> units)
    {
        ArgumentNullException.ThrowIfNull(units);
        foreach (var unit in units)
        {
            if (unit is not null && _cache.Remove(unit, out var node))
            {
                _lruList.Remove(node);
            }
        }
    }

    internal bool RefreshRowForUnit(UnitRecord unit)
    {
        if (unit is null || !_cache.TryGetValue(unit, out var node))
            return false;

        return GuiDisplayState.PopulateUnloadFields(node.Value.Row, unit);
    }

    internal void RefreshTotalRunsForKey(string key, int newTotal)
    {
        if (string.IsNullOrEmpty(key))
            return;

        _scopeTotals[key] = newTotal;

        for (var node = _lruList.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            if (entry.Key is not null && string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                var row = entry.Row;
                if (row.TotalRuns != newTotal)
                {
                    row.TotalRuns = newTotal;
                    row.RunDisplay = GuiDisplayState.FormatRun(row.PassCount, newTotal);
                }
            }
        }
    }

    private void AdvanceProjectionGeneration()
    {
        unchecked
        {
            _projectionGeneration++;
            if (_projectionGeneration == 0)
            {
                _projectionGeneration = 1;
            }
        }
    }

    private void WarmSmallProjectionFromPreviousCache()
    {
        var previousCache = _cache;
        _cache = _reuseCache;
        _cache.Clear();
        _lruList.Clear();

        for (int i = 0; i < _visibleCount; i++)
        {
            var unit = _shownUnits[i];
            int passCount = _shownPassCounts[i];
            int consec = _shownConsecutiveNgs[i];
            string? unitKey = !string.IsNullOrEmpty(unit.Pmnt) ? GuiDisplayState.Key(unit) : null;
            int totalRuns = ResolveTotalRuns(unit, unitKey, passCount);

            if (_cache.TryGetValue(unit, out var alreadyInNew))
            {
                SyncRowFields(alreadyInNew.Value.Row, i, unit, passCount, totalRuns, consec);
                continue;
            }

            if (previousCache.Remove(unit, out var reusedNode))
            {
                var row = reusedNode.Value.Row;
                SyncRowFields(row, i, unit, passCount, totalRuns, consec);
                reusedNode.Value = new CachedEntry(unit, row, unitKey);
                _lruList.AddFirst(reusedNode);
                _cache[unit] = reusedNode;
            }
            else
            {
                var row = CreateMaterializedRow(i, unit, unitKey, passCount, totalRuns, consec);
                var newNode = new LinkedListNode<CachedEntry>(new CachedEntry(unit, row, unitKey));
                _lruList.AddFirst(newNode);
                _cache[unit] = newNode;
            }
        }

        previousCache.Clear();
        _reuseCache = previousCache;
    }

    private DisplayRowViewModel GetOrMaterializeRow(int index)
    {
        var unit = _shownUnits[index];
        int passCount = _shownPassCounts[index];
        int consec = _shownConsecutiveNgs[index];
        string? unitKey = !string.IsNullOrEmpty(unit.Pmnt) ? GuiDisplayState.Key(unit) : null;
        int totalRuns = ResolveTotalRuns(unit, unitKey, passCount);

        if (_cache.TryGetValue(unit, out var existingNode))
        {
            if (!ReferenceEquals(existingNode, _lruList.First))
            {
                _lruList.Remove(existingNode);
                _lruList.AddFirst(existingNode);
            }

            var cachedRow = existingNode.Value.Row;
            SyncRowFields(cachedRow, index, unit, passCount, totalRuns, consec);
            return cachedRow;
        }

        var row = CreateMaterializedRow(index, unit, unitKey, passCount, totalRuns, consec);
        var newNode = new LinkedListNode<CachedEntry>(new CachedEntry(unit, row, unitKey));
        _lruList.AddFirst(newNode);
        _cache[unit] = newNode;

        if (_cache.Count > _cacheCapacity && _lruList.Last is { } tail)
        {
            _lruList.RemoveLast();
            _cache.Remove(tail.Value.Unit);
        }

        return row;
    }

    private DisplayRowViewModel CreateMaterializedRow(
        int index,
        UnitRecord unit,
        string? unitKey,
        int passCount,
        int totalRuns,
        int consec)
    {
        var row = GuiDisplayState.NewDisplayItem(
            index + 1,
            unit,
            _settings,
            _styleCache,
            unitKey is not null ? passCount : null,
            unitKey is not null ? totalRuns : null,
            consec);
        row.ProjectionGeneration = _projectionGeneration;
        return row;
    }

    private void SyncRowFields(
        DisplayRowViewModel row,
        int index,
        UnitRecord unit,
        int passCount,
        int totalRuns,
        int consecutiveNg)
    {
        row.No = index + 1;
        row.ProjectionGeneration = _projectionGeneration;
        row.ConsecutiveNg = consecutiveNg;
        if (row.PassCount != passCount || row.TotalRuns != totalRuns)
        {
            row.PassCount = passCount;
            row.TotalRuns = totalRuns;
            row.RunDisplay = GuiDisplayState.FormatRun(passCount, totalRuns);
        }

        var style = GuiDisplayState.ResolveMachineVisualStyle(row.Source, _settings, _styleCache);
        row.SourceBg = style.Background;
        row.SourceFg = style.Foreground;
        GuiDisplayState.PopulateUnloadFields(row, unit);
    }

    private int ResolveTotalRuns(UnitRecord unit, string? unitKey, int passCount)
    {
        if (unitKey is not null && _scopeTotals.TryGetValue(unitKey, out int scopedTotal))
        {
            return scopedTotal;
        }

        return unit.TotalRuns > 0 ? unit.TotalRuns : passCount;
    }

    private void OnProjectionReset()
    {
        PropertyChanged?.Invoke(this, CountChangedArgs);
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        CollectionChanged?.Invoke(this, ResetChangedArgs);
    }

    private static void CopyRange<T>(IReadOnlyList<T> source, List<T> destination)
    {
        if (source is List<T> sourceList)
        {
            destination.AddRange(sourceList);
            return;
        }

        if (source is T[] sourceArray)
        {
            destination.AddRange(sourceArray);
            return;
        }

        for (int i = 0; i < source.Count; i++)
        {
            destination.Add(source[i]);
        }
    }
}
