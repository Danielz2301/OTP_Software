using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.Core.Display;

/// <summary>
/// Pure state machine managing result grid filtering, fixture counters and display collections.
/// Four-tier scope hierarchy:
/// <list type="number">
/// <item><see cref="AllUnits"/>: every parsed unit.</item>
/// <item><see cref="BaseScopeUnits"/>: Source, Panel, Date/Time (EXCLUDES PMNT so the Faulty PMNT tab keeps its full ranking).</item>
/// <item><see cref="ScopeUnits"/>: BaseScope + PMNT search; fixture run totals are computed over this tier.</item>
/// <item><see cref="ShownUnits"/> / <see cref="DisplayList"/>: ScopeUnits + status filter (All / NG / OK).</item>
/// </list>
/// Presentation rows are lazily materialized and bounded in an LRU cache by <see cref="VirtualizingDisplayRowList"/>.
/// </summary>
public sealed class GuiDisplayState : IDisposable
{
    private readonly VirtualizingDisplayRowList _displayList = new();
    private List<UnitRecord> _baseScopeUnits = [];
    private List<UnitRecord> _scopeUnits = [];
    private List<int> _shownPassCounts = [];
    private List<int> _shownConsecutiveNgs = [];
    private readonly Dictionary<string, MachineVisualStyle> _styleCache = new(StringComparer.OrdinalIgnoreCase);

    public List<UnitRecord> AllUnits { get; } = [];
    public VirtualizingDisplayRowList DisplayList => _displayList;
    public IReadOnlyList<UnitRecord> BaseScopeUnits => _baseScopeUnits;
    public IReadOnlyList<UnitRecord> ScopeUnits => _scopeUnits;
    public List<UnitRecord> ShownUnits { get; } = [];
    public Dictionary<string, int> ScopeTotals { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> ConsecutiveNg { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised if asynchronous sliding-window archive writing fails.</summary>
    public event EventHandler<Exception>? ArchiveError;

    public string? BaseScopeSig { get; private set; }
    public string? ScopeSig { get; private set; }
    public string? FilterSig { get; private set; }
    public UnitRecord? LastUnitRef { get; private set; }
    private UnitRecord? _firstUnitRef;
    public int AppliedCount { get; private set; }
    public int MaxRetainedUnits { get; set; } = 0;
    public int TrimBatch { get; set; } = 2000;
    public int EvictedCount { get; private set; }

    private readonly object _archiveQueueGate = new();
    private readonly SemaphoreSlim _archiveLock = new(1, 1);
    private Dictionary<UnitRecord, int> _scopedPassCounts = new(ReferenceEqualityComparer.Instance);
    private Dictionary<UnitRecord, int> _unitConsecutiveNgs = new(ReferenceEqualityComparer.Instance);
    private Task _pendingArchiveTask = Task.CompletedTask;
    private bool _disposed;
    public Task PendingArchiveTask => _pendingArchiveTask;

    /// <summary>Raised whenever <see cref="DisplayList"/> undergoes a full rebuild or batch replacement.</summary>
    public event EventHandler? DisplayListReplaced;

    /// <summary>True while the unit still has a cached presentation row.</summary>
    public bool HasDisplayRow(UnitRecord unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return _displayList.TryGetCachedRow(unit, out _);
    }

    /// <summary>Gets the cached presentation row for <paramref name="unit"/> if present.</summary>
    public DisplayRowViewModel? GetCachedDisplayRow(UnitRecord unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return _displayList.TryGetCachedRow(unit, out var row) ? row : null;
    }

    /// <summary>Gets the latest scope-computed consecutive NG streak for <paramref name="unit"/> without mutating the record.</summary>
    public int GetUnitConsecutiveNg(UnitRecord? unit)
    {
        if (unit is null) return 0;
        if (_unitConsecutiveNgs.TryGetValue(unit, out int count))
        {
            return count;
        }
        return unit.IsNg ? 1 : 0;
    }

    internal static readonly MachineVisualStyle[] CorporatePalette =
    [
        new("#55EFC4", "#1E463A"),
        new("#FDCB6E", "#4D381E"),
        new("#FD79A8", "#4A233E"),
        new("#81ECEC", "#1E3F4D"),
        new("#FF7675", "#4D2222"),
        new("#A3CB38", "#2E3D19"),
        new("#F8A5C2", "#4B2639"),
        new("#63CDDA", "#1B3B44"),
        new("#F7D794", "#4A3D1D"),
        new("#778BEB", "#252B4D")
    ];

    private static uint ComputeStableOrdinalHash(string text)
    {
        uint hash = 2166136261u;
        foreach (char ch in text)
        {
            hash ^= char.ToUpperInvariant(ch);
            hash *= 16777619u;
        }
        return hash;
    }

    // Resolves machine badge colors from active settings or the fallback palette.
    public static MachineVisualStyle GetMachineVisualStyle(
        string? source,
        IReadOnlyDictionary<string, MachineConfig>? settings = null)
    {
        string src = string.IsNullOrWhiteSpace(source) ? "MMAPI120" : source;

        if (settings is not null && settings.TryGetValue(src, out var machine) &&
            !string.IsNullOrWhiteSpace(machine.BgColor) && !string.IsNullOrWhiteSpace(machine.Color))
        {
            return new MachineVisualStyle(machine.Color, machine.BgColor);
        }

        if (string.Equals(src, "MMAPI110", StringComparison.OrdinalIgnoreCase)) return new MachineVisualStyle("#A29BFE", "#3A2A54");
        if (string.Equals(src, "MMAPI120", StringComparison.OrdinalIgnoreCase)) return new MachineVisualStyle("#74B9FF", "#1B3B52");

        // Fallback palette for additional machines (3rd, 4th, ...) if not specified in settings.json.
        uint hash = ComputeStableOrdinalHash(src);
        return CorporatePalette[hash % (uint)CorporatePalette.Length];
    }

    internal static MachineVisualStyle ResolveMachineVisualStyle(
        string? source,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        Dictionary<string, MachineVisualStyle>? styleCache)
    {
        string src = string.IsNullOrWhiteSpace(source) ? "MMAPI120" : source;
        if (styleCache is null)
        {
            return GetMachineVisualStyle(src, settings);
        }

        if (!styleCache.TryGetValue(src, out var style))
        {
            style = GetMachineVisualStyle(src, settings);
            styleCache[src] = style;
        }
        return style;
    }

    public static MachineVisualStyle GetMachineVisualStyle(string? source, OtpSettings settings) =>
        GetMachineVisualStyle(source, settings?.MachinesByName);

    public static DisplayRowViewModel NewDisplayItem(
        int index,
        UnitRecord unit,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        Dictionary<string, MachineVisualStyle>? styleCache = null,
        int? scopedPassCount = null,
        int? scopedTotalRuns = null,
        int consecutiveNg = 0)
    {
        ArgumentNullException.ThrowIfNull(unit);

        int passCount = scopedPassCount ?? unit.PassCount;
        int total = scopedTotalRuns ?? (unit.TotalRuns > 0 ? unit.TotalRuns : passCount);
        bool isOk = !unit.IsNg;
        string errors = string.Join(" | ", unit.Errors);

        string src = string.IsNullOrWhiteSpace(unit.Source) ? "MMAPI120" : unit.Source;
        MachineVisualStyle style = ResolveMachineVisualStyle(src, settings, styleCache);

        var row = new DisplayRowViewModel
        {
            SourceUnit = unit,
            No = index,
            Source = src,
            SourceBg = style.Background,
            SourceFg = style.Foreground,
            Timestamp = unit.Timestamp,
            TimeFormatted = unit.Timestamp?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "Unknown",
            PMNT = unit.Pmnt,
            PassCount = passCount,
            TotalRuns = total,
            RunDisplay = FormatRun(passCount, total),
            PanelName = unit.PanelName,
            BluName = unit.BluName,
            MesResult = unit.MesResult ?? string.Empty,
            IsNG = !isOk,
            Errors = errors,
            StatusText = isOk ? "OK" : "NG",
            ConsecutiveNg = consecutiveNg
        };

        PopulateUnloadFields(row, unit);
        return row;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="unit"/> carries an explicit AOI OK/PASS result.
    /// Mutually exclusive with <see cref="UnitHasAoiNg"/>.
    /// </summary>
    public static bool UnitHasAoiOk(UnitRecord? unit) =>
        unit is not null && UnloadHasAoiOk(unit.UnloadInfo);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="unit"/> carries an AOI NG status,
    /// abnormal condition (<c>MFFFO</c>/<c>MFPTN</c>), or spatial defect points without an explicit OK/PASS result.
    /// </summary>
    public static bool UnitHasAoiNg(UnitRecord? unit) =>
        unit is not null && UnloadHasAoiNg(unit.UnloadInfo);

    private static bool UnloadHasAoiOk(UnloadRecordInfo? unload)
    {
        if (unload is null || string.IsNullOrWhiteSpace(unload.AoiResult))
            return false;

        ReadOnlySpan<char> aoiResult = unload.AoiResult.AsSpan().Trim();
        return aoiResult.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
            aoiResult.Equals("PASS", StringComparison.OrdinalIgnoreCase);
    }

    private static bool UnloadHasAoiNg(UnloadRecordInfo? unload)
    {
        if (unload is null || UnloadHasAoiOk(unload))
            return false;

        if (unload.AoiAbnormalKind != AoiAbnormalKind.None || unload.AoiDefects.Count > 0)
            return true;

        string aoiResult = string.IsNullOrWhiteSpace(unload.AoiResult) ? string.Empty : unload.AoiResult.Trim();
        return (aoiResult.Length > 0 &&
                !aoiResult.Equals("-", StringComparison.Ordinal) &&
                !aoiResult.Equals("N/A", StringComparison.OrdinalIgnoreCase)) ||
               (aoiResult.Length == 0 && !string.IsNullOrWhiteSpace(unload.AoiDefectCode));
    }

    /// <summary>
    /// Returns the cached presentation row for <paramref name="unit"/> (refreshing UnLoad/AOI fields in place),
    /// or materializes a standalone row with scope-computed run counts without mutating <see cref="DisplayList"/> or its LRU cache.
    /// </summary>
    public DisplayRowViewModel GetOrCreateDisplayRow(
        UnitRecord unit,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        int fallbackRowNumber = 0)
    {
        ArgumentNullException.ThrowIfNull(unit);

        string? unitKey = !string.IsNullOrEmpty(unit.Pmnt) ? Key(unit) : null;
        int? scopedPass = unitKey is not null && _scopedPassCounts.TryGetValue(unit, out int sp)
            ? sp
            : null;
        int? scopedTotal = unitKey is not null && ScopeTotals.TryGetValue(unitKey, out int st)
            ? st
            : null;
        int consec = _unitConsecutiveNgs.TryGetValue(unit, out int unitConsec) ? unitConsec : 0;

        if (_displayList.TryGetCachedRow(unit, out var cached))
        {
            cached.ConsecutiveNg = consec;
            if (scopedPass is int p && scopedTotal is int t && (cached.PassCount != p || cached.TotalRuns != t))
            {
                cached.PassCount = p;
                cached.TotalRuns = t;
                cached.RunDisplay = FormatRun(p, t);
            }
            PopulateUnloadFields(cached, unit);
            return cached;
        }

        int no = fallbackRowNumber > 0 ? fallbackRowNumber : Math.Max(1, unit.Index + 1);

        return NewDisplayItem(
            no,
            unit,
            settings,
            styleCache: settings is null ? _styleCache : null,
            scopedPass,
            scopedTotal,
            consec);
    }

    /// <summary>
    /// Refreshes the UnLoad/AOI fields on a cached <see cref="DisplayRowViewModel"/> for <paramref name="unit"/> in-place.
    /// Returns <see langword="true"/> if a cached row existed and at least one UnLoad property changed.
    /// </summary>
    public bool RefreshUnitUnloadRow(UnitRecord? unit) =>
        unit is not null && _displayList.RefreshRowForUnit(unit);

    internal static bool PopulateUnloadFields(DisplayRowViewModel row, UnitRecord unit)
    {
        var unload = unit.UnloadInfo;
        string aoiResult = string.IsNullOrWhiteSpace(unload?.AoiResult) ? string.Empty : unload!.AoiResult.Trim();
        string aoiDefectCode = unload?.AoiDefectCode ?? string.Empty;
        string aoiDefectGrade = unload?.AoiDefectGrade ?? string.Empty;
        string aoiWorkStation = unload?.AoiWorkStation ?? string.Empty;
        double? otpTotalTimeMs = unload?.OtpTotalTimeMs;
        double? aoiTaktTime = unload?.AoiTaktTime;
        string cameraLogPath = unload?.CameraLogPath ?? string.Empty;
        IReadOnlyList<AoiDefectPoint> aoiDefects = unload?.AoiDefects ?? [];
        AoiAbnormalKind aoiAbnormalKind = unload?.AoiAbnormalKind ?? AoiAbnormalKind.None;

        bool isAoiOk = UnloadHasAoiOk(unload);
        bool isAoiNg = !isAoiOk && UnloadHasAoiNg(unload);

        string aoiStatusText = isAoiOk
            ? "OK"
            : (isAoiNg ? "NG" : string.Empty);

        string taktTimeText = FormatTaktTime(aoiTaktTime, otpTotalTimeMs);

        bool changed =
            !string.Equals(row.AoiResult, aoiResult, StringComparison.Ordinal) ||
            !string.Equals(row.AoiDefectCode, aoiDefectCode, StringComparison.Ordinal) ||
            !string.Equals(row.AoiDefectGrade, aoiDefectGrade, StringComparison.Ordinal) ||
            !string.Equals(row.AoiStatusText, aoiStatusText, StringComparison.Ordinal) ||
            row.IsAoiNg != isAoiNg ||
            row.IsAoiOk != isAoiOk ||
            !string.Equals(row.AoiWorkStation, aoiWorkStation, StringComparison.Ordinal) ||
            !Nullable.Equals(row.OtpTotalTimeMs, otpTotalTimeMs) ||
            !Nullable.Equals(row.AoiTaktTime, aoiTaktTime) ||
            !string.Equals(row.TaktTimeText, taktTimeText, StringComparison.Ordinal) ||
            !string.Equals(row.CameraLogPath, cameraLogPath, StringComparison.Ordinal) ||
            row.AoiAbnormalKind != aoiAbnormalKind ||
            !ReferenceEquals(row.AoiDefects, aoiDefects);

        if (!changed)
            return false;

        row.AoiResult = aoiResult;
        row.AoiDefectCode = aoiDefectCode;
        row.AoiDefectGrade = aoiDefectGrade;
        row.AoiStatusText = aoiStatusText;
        row.IsAoiNg = isAoiNg;
        row.IsAoiOk = isAoiOk;
        row.AoiWorkStation = aoiWorkStation;
        row.OtpTotalTimeMs = otpTotalTimeMs;
        row.AoiTaktTime = aoiTaktTime;
        row.TaktTimeText = taktTimeText;
        row.CameraLogPath = cameraLogPath;
        row.AoiAbnormalKind = aoiAbnormalKind;
        row.AoiDefects = aoiDefects;
        return true;
    }

    private static string FormatTaktTime(double? aoiTaktTime, double? otpTotalTimeMs)
    {
        bool hasAoi = aoiTaktTime is { } tt && double.IsFinite(tt);
        bool hasOtp = otpTotalTimeMs is { } ms && double.IsFinite(ms);

        if (hasAoi && hasOtp)
            return $"{aoiTaktTime!.Value.ToString("0.##", CultureInfo.InvariantCulture)}s / {otpTotalTimeMs!.Value.ToString("0", CultureInfo.InvariantCulture)}ms";

        if (hasAoi)
            return $"{aoiTaktTime!.Value.ToString("0.##", CultureInfo.InvariantCulture)}s";

        if (hasOtp)
            return $"{otpTotalTimeMs!.Value.ToString("0", CultureInfo.InvariantCulture)}ms";

        return string.Empty;
    }

    internal static string FormatRun(int pass, int total) => $"{pass:D2}/{total:D2}";

    /// <summary>
    /// Clears the Stage-3 display projection signature so the next <see cref="Update"/> re-evaluates
    /// <see cref="ShownUnits"/> against current unit state (for example after UnLoad enrichment)
    /// without resetting Stage-1 or Stage-2 scope caches.
    /// </summary>
    public void InvalidateShownProjection() => FilterSig = null;

    public void Clear()
    {
        AllUnits.Clear();
        _displayList.ClearItems();
        _styleCache.Clear();
        _baseScopeUnits.Clear();
        _scopeUnits.Clear();
        ShownUnits.Clear();
        _shownPassCounts.Clear();
        _shownConsecutiveNgs.Clear();
        ScopeTotals.Clear();
        _scopedPassCounts.Clear();
        _unitConsecutiveNgs.Clear();
        ConsecutiveNg.Clear();
        BaseScopeSig = null;
        ScopeSig = null;
        FilterSig = null;
        _firstUnitRef = null;
        LastUnitRef = null;
        AppliedCount = 0;
        EvictedCount = 0;
    }

    public void RecordPreTrimmedEvicted(int count)
    {
        if (count > 0)
        {
            EvictedCount += count;
        }
    }

    /// <summary>
    /// Enforces the RAM sliding window cap on <see cref="AllUnits"/>: evicts the oldest records (optionally archiving
    /// them to CSV first), releases cached rows and invalidates scope signatures for a clean rebuild.
    /// Returns the number of evicted units.
    /// </summary>
    public int InvokeSlidingWindowTrim(
        int maxUnits = 0,
        int trimBatch = -1,
        string? archivePath = "",
        IExportService? exportService = null)
    {
        int limit = maxUnits > 0 ? maxUnits : MaxRetainedUnits > 0 ? MaxRetainedUnits : 0;
        if (limit <= 0 || AllUnits.Count <= limit) return 0;

        int batch = trimBatch >= 0 ? trimBatch : TrimBatch >= 0 ? TrimBatch : 0;
        int excess = AllUnits.Count - limit;
        int removeCount = excess + batch;
        if (AllUnits.Count - removeCount < 1) removeCount = excess;

        var evicted = AllUnits.GetRange(0, removeCount);
        if (!string.IsNullOrWhiteSpace(archivePath))
        {
            lock (_archiveQueueGate)
            {
                if (!_disposed)
                {
                    var exporter = exportService ?? new ExportService();
                    var previous = _pendingArchiveTask;
                    _pendingArchiveTask = ArchiveEvictedUnitsAsync(previous, exporter, evicted, archivePath);
                }
            }
        }

        for (int k = 0; k < removeCount; k++)
        {
            var evictedUnit = evicted[k];
            _unitConsecutiveNgs.Remove(evictedUnit);
            _scopedPassCounts.Remove(evictedUnit);
        }
        _displayList.EvictUnits(evicted);

        AllUnits.RemoveRange(0, removeCount);
        for (int i = 0; i < AllUnits.Count; i++) AllUnits[i].Index = i;

        EvictedCount += removeCount;
        AppliedCount = 0;
        BaseScopeSig = null;
        ScopeSig = null;
        FilterSig = null;
        _firstUnitRef = null;
        LastUnitRef = null;

        return removeCount;
    }

    /// <summary>
    /// Removes any units in <see cref="AllUnits"/> whose timestamp ticks are strictly less than <paramref name="cutoffTicks"/>
    /// in O(N) in-place without modifying <see cref="EvictedCount"/>, clearing per-unit caches and resetting scope
    /// signatures when at least one unit is removed.
    /// </summary>
    public int PruneExpiredUnits(long cutoffTicks)
    {
        int count = AllUnits.Count;
        if (count == 0 || cutoffTicks <= 0)
            return 0;

        int firstExpired = -1;
        for (int i = 0; i < count; i++)
        {
            if (AllUnits[i].Timestamp is { } ts && ts.Ticks < cutoffTicks)
            {
                firstExpired = i;
                break;
            }
        }

        if (firstExpired < 0)
            return 0;

        for (int i = 0; i < firstExpired; i++)
        {
            AllUnits[i].Index = i;
        }

        int writeIndex = firstExpired;
        int removed = 0;
        List<UnitRecord>? removedUnits = null;
        for (int i = firstExpired; i < count; i++)
        {
            var unit = AllUnits[i];
            if (unit.Timestamp is { } ts && ts.Ticks < cutoffTicks)
            {
                removedUnits ??= [];
                removedUnits.Add(unit);
                _unitConsecutiveNgs.Remove(unit);
                _scopedPassCounts.Remove(unit);
                removed++;
            }
            else
            {
                unit.Index = writeIndex;
                AllUnits[writeIndex++] = unit;
            }
        }

        if (removedUnits is { Count: > 0 })
        {
            _displayList.EvictUnits(removedUnits);
        }

        if (writeIndex == 0)
        {
            AllUnits.Clear();
        }
        else
        {
            AllUnits.RemoveRange(writeIndex, count - writeIndex);
        }

        AppliedCount = 0;
        BaseScopeSig = null;
        ScopeSig = null;
        FilterSig = null;
        _firstUnitRef = null;
        LastUnitRef = null;

        return removed;
    }

    private async Task ArchiveEvictedUnitsAsync(
        Task previousTask,
        IExportService exporter,
        IReadOnlyList<UnitRecord> evicted,
        string archivePath)
    {
        try
        {
            await previousTask.ConfigureAwait(false);
        }
        catch
        {
            // Keep subsequent archive batches running even if a prior batch failed.
        }

        await _archiveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await FileIoRetryHelper.ExecuteWithSharingRetryAsync(
                () => exporter.ExportUnitDataAsync(evicted, archivePath, append: true, includeMachine: true))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ArchiveError?.Invoke(this, ex);
        }
        finally
        {
            _archiveLock.Release();
        }
    }

    /// <summary>
    /// Waits for all previously queued sliding-window archive writes to finish.
    /// </summary>
    public async Task FlushArchiveAsync()
    {
        Task pending;
        lock (_archiveQueueGate)
        {
            pending = _pendingArchiveTask;
        }
        await pending.ConfigureAwait(false);
    }

    public void Dispose()
    {
        Task pending;
        lock (_archiveQueueGate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = _pendingArchiveTask;
        }

        if (pending.IsCompleted)
        {
            _archiveLock.Dispose();
            return;
        }

        _ = pending.ContinueWith(
            (t, state) =>
            {
                _ = t.Exception;
                ((SemaphoreSlim)state!).Dispose();
            },
            _archiveLock,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static string ResolveExpectedSource(
        UnitFilterSpec spec,
        IReadOnlyList<MachineConfig>? machines,
        IReadOnlyDictionary<string, MachineConfig>? machinesByName) =>
        UnitFilterService.ResolveExpectedSourceCore(spec.SourceName, machines, machinesByName);

    private static bool Contains(string? text, string pattern) =>
        !string.IsNullOrEmpty(text) && text.Contains(pattern, StringComparison.OrdinalIgnoreCase);

    internal static string Key(UnitRecord u) => $"{u.Source}_{u.Pmnt}";

    /// <summary>
    /// Captures an immutable snapshot of the current base scope when <see cref="AllUnits"/> and
    /// <see cref="BaseScopeUnits"/> are synchronized, enabling off-thread filter passes to skip rescanning
    /// <see cref="AllUnits"/> when only PMNT or Status filters change.
    /// </summary>
    public BaseScopeCache? CreateBaseScopeCacheSnapshot()
    {
        if (BaseScopeSig is null || AppliedCount != AllUnits.Count)
            return null;

        int count = AllUnits.Count;
        UnitRecord? first = count > 0 ? AllUnits[0] : null;
        UnitRecord? last = count > 0 ? AllUnits[count - 1] : null;
        if (!ReferenceEquals(_firstUnitRef, first) || !ReferenceEquals(LastUnitRef, last))
            return null;

        UnitRecord[] allUnitsCopy = count == 0 ? [] : AllUnits.ToArray();
        UnitRecord[] baseScopeCopy = _baseScopeUnits.Count == 0 ? [] : _baseScopeUnits.ToArray();
        return new BaseScopeCache(allUnitsCopy, baseScopeCopy, BaseScopeSig, first, last);
    }

    /// <summary>
    /// Pure, thread-safe filter projection pass intended for off-thread computation against an immutable
    /// <paramref name="allUnitsSnapshot"/>. Honors <paramref name="cancellationToken"/> every 4,096 items.
    /// </summary>
    public static DisplayFilterSnapshot ComputeFilterSnapshot(
        IReadOnlyList<UnitRecord> allUnitsSnapshot,
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines,
        BaseScopeCache? reusableBaseScope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(allUnitsSnapshot);
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        string expectedSrc = ResolveExpectedSource(spec, machines, settings);
        bool hasSrc = expectedSrc.Length > 0;
        string pmntPat = spec.PmntPattern ?? string.Empty;
        bool hasPmnt = pmntPat.Length > 0;
        string panelPat = spec.PanelPattern ?? string.Empty;
        bool hasPanel = panelPat.Length > 0;
        DateTime? startDt = spec.StartTime;
        DateTime? endDt = spec.EndTime;

        string baseScopeSig = BuildBaseScopeSig(expectedSrc, panelPat, startDt, endDt);
        string scopeSig = BuildScopeSig(baseScopeSig, pmntPat);
        string effectiveFilterSig = BuildEffectiveFilterSig(spec, expectedSrc);

        int sourceCount = allUnitsSnapshot.Count;
        UnitRecord? firstUnit = sourceCount > 0 ? allUnitsSnapshot[0] : null;
        UnitRecord? lastUnit = sourceCount > 0 ? allUnitsSnapshot[sourceCount - 1] : null;

        List<UnitRecord> baseScopeUnits;
        if (reusableBaseScope is not null &&
            reusableBaseScope.AllUnits.Count == sourceCount &&
            string.Equals(reusableBaseScope.BaseScopeSig, baseScopeSig, StringComparison.Ordinal) &&
            ReferenceEquals(reusableBaseScope.FirstUnitRef, firstUnit) &&
            ReferenceEquals(reusableBaseScope.LastUnitRef, lastUnit))
        {
            baseScopeUnits = new List<UnitRecord>(reusableBaseScope.BaseScopeUnits.Count);
            CopyReadOnlyList(reusableBaseScope.BaseScopeUnits, baseScopeUnits, cancellationToken);
        }
        else
        {
            baseScopeUnits = new List<UnitRecord>(sourceCount);
            PopulateBaseScope(allUnitsSnapshot, baseScopeUnits, hasSrc, expectedSrc, hasPanel, panelPat, startDt, endDt, cancellationToken);
        }

        int baseCount = baseScopeUnits.Count;
        var scopeUnits = new List<UnitRecord>(baseCount);
        var scopeTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var consecutiveNg = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var scopedPassCounts = new Dictionary<UnitRecord, int>(baseCount, ReferenceEqualityComparer.Instance);
        var unitConsecutiveNgs = new Dictionary<UnitRecord, int>(baseCount, ReferenceEqualityComparer.Instance);

        PopulateScopeAndCounters(
            baseScopeUnits,
            scopeUnits,
            scopeTotals,
            consecutiveNg,
            scopedPassCounts,
            unitConsecutiveNgs,
            hasPmnt,
            pmntPat,
            cancellationToken);

        int scopeCount = scopeUnits.Count;
        var shownUnits = new List<UnitRecord>(scopeCount);
        var shownPassCounts = new List<int>(scopeCount);
        var shownConsecutiveNgs = new List<int>(scopeCount);

        PopulateShownProjection(
            scopeUnits,
            scopedPassCounts,
            unitConsecutiveNgs,
            spec,
            shownUnits,
            shownPassCounts,
            shownConsecutiveNgs,
            cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();

        return new DisplayFilterSnapshot(
            spec,
            expectedSrc,
            baseScopeSig,
            scopeSig,
            effectiveFilterSig,
            firstUnit,
            lastUnit,
            sourceCount,
            baseScopeUnits,
            scopeUnits,
            scopeTotals,
            consecutiveNg,
            scopedPassCounts,
            unitConsecutiveNgs,
            shownUnits,
            shownPassCounts,
            shownConsecutiveNgs);
    }

    /// <summary>
    /// Applies a precomputed <see cref="DisplayFilterSnapshot"/> onto this UI-owned state machine if
    /// <see cref="AllUnits"/> still matches the snapshot's backing head and source boundary.
    /// </summary>
    public bool ApplyPrecomputedSnapshot(
        DisplayFilterSnapshot snapshot,
        IReadOnlyDictionary<string, MachineConfig>? settings = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        int count = AllUnits.Count;
        if (snapshot.SourceUnitCount > count)
            return false;

        if (snapshot.SourceUnitCount > 0 &&
            (!ReferenceEquals(AllUnits[0], snapshot.FirstUnitRef) ||
             !ReferenceEquals(AllUnits[snapshot.SourceUnitCount - 1], snapshot.LastUnitRef)))
        {
            return false;
        }

        _baseScopeUnits = snapshot.BaseScopeUnits;
        _scopeUnits = snapshot.ScopeUnits;
        _scopedPassCounts = snapshot.ScopedPassCounts;
        _unitConsecutiveNgs = snapshot.UnitConsecutiveNgs;
        _shownPassCounts = snapshot.ShownPassCounts;
        _shownConsecutiveNgs = snapshot.ShownConsecutiveNgs;

        ShownUnits.Clear();
        ShownUnits.EnsureCapacity(snapshot.ShownUnits.Count);
        ShownUnits.AddRange(snapshot.ShownUnits);

        ScopeTotals.Clear();
        ScopeTotals.EnsureCapacity(snapshot.ScopeTotals.Count);
        foreach (var kv in snapshot.ScopeTotals)
        {
            ScopeTotals[kv.Key] = kv.Value;
        }

        ConsecutiveNg.Clear();
        ConsecutiveNg.EnsureCapacity(snapshot.ConsecutiveNg.Count);
        foreach (var kv in snapshot.ConsecutiveNg)
        {
            ConsecutiveNg[kv.Key] = kv.Value;
        }

        AppliedCount = snapshot.SourceUnitCount;
        _firstUnitRef = snapshot.FirstUnitRef;
        LastUnitRef = snapshot.LastUnitRef;
        BaseScopeSig = snapshot.BaseScopeSig;
        ScopeSig = snapshot.ScopeSig;
        FilterSig = snapshot.EffectiveFilterSig;

        _displayList.Reset(ShownUnits, _shownPassCounts, _shownConsecutiveNgs, ScopeTotals, settings);
        DisplayListReplaced?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Rebuild(UnitFilterSpec spec, OtpSettings settings) =>
        RebuildCore(spec, settings?.MachinesByName, settings?.Machines);

    // Rebuild entire display table (on filter change or new log load), reusing cached rows and backing buffers.
    public void Rebuild(UnitFilterSpec spec, IReadOnlyDictionary<string, MachineConfig>? settings = null) =>
        RebuildCore(spec, settings, machines: null);

    private void RebuildCore(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines)
    {
        ArgumentNullException.ThrowIfNull(spec);

        string expectedSrc = ResolveExpectedSource(spec, machines, settings);
        bool hasSrc = expectedSrc.Length > 0;
        string pmntPat = spec.PmntPattern ?? string.Empty;
        bool hasPmnt = pmntPat.Length > 0;
        string panelPat = spec.PanelPattern ?? string.Empty;
        bool hasPanel = panelPat.Length > 0;
        DateTime? startDt = spec.StartTime;
        DateTime? endDt = spec.EndTime;

        string baseScopeSig = BuildBaseScopeSig(expectedSrc, panelPat, startDt, endDt);
        string scopeSig = BuildScopeSig(baseScopeSig, pmntPat);
        UnitRecord? firstUnit = AllUnits.Count > 0 ? AllUnits[0] : null;
        UnitRecord? lastUnit = AllUnits.Count > 0 ? AllUnits[^1] : null;
        bool dataChanged = AppliedCount != AllUnits.Count
            || !ReferenceEquals(_firstUnitRef, firstUnit)
            || !ReferenceEquals(LastUnitRef, lastUnit);

        // 1. Base scope (Machine, Panel, Time - excludes PMNT filter to retain faulty PMNT stats on Tab 2)
        bool baseRebuilt = false;
        if (dataChanged || BaseScopeSig != baseScopeSig)
        {
            baseRebuilt = true;
            PopulateBaseScope(AllUnits, _baseScopeUnits, hasSrc, expectedSrc, hasPanel, panelPat, startDt, endDt, CancellationToken.None);
            BaseScopeSig = baseScopeSig;
        }

        // 2. Full scope (adds PMNT filter) + total runs and consecutive NG streak per machine & PMNT
        if (baseRebuilt || ScopeSig != scopeSig)
        {
            PopulateScopeAndCounters(
                _baseScopeUnits,
                _scopeUnits,
                ScopeTotals,
                ConsecutiveNg,
                _scopedPassCounts,
                _unitConsecutiveNgs,
                hasPmnt,
                pmntPat,
                CancellationToken.None);
            ScopeSig = scopeSig;
        }

        // 3. Display projection from the Stage-3 filter spec (Status / API / DefectType / API Defect Code); row view-models are materialized lazily by DisplayList
        PopulateShownProjection(
            _scopeUnits,
            _scopedPassCounts,
            _unitConsecutiveNgs,
            spec,
            ShownUnits,
            _shownPassCounts,
            _shownConsecutiveNgs,
            CancellationToken.None);

        _displayList.Reset(ShownUnits, _shownPassCounts, _shownConsecutiveNgs, ScopeTotals, settings);

        AppliedCount = AllUnits.Count;
        _firstUnitRef = firstUnit;
        LastUnitRef = lastUnit;
        FilterSig = BuildEffectiveFilterSig(spec, expectedSrc);
        DisplayListReplaced?.Invoke(this, EventArgs.Empty);
    }

    private static string BuildBaseScopeSig(string expectedSrc, string panelPat, DateTime? startDt, DateTime? endDt) =>
        $"{expectedSrc}|{panelPat}|{startDt:O}|{endDt:O}";

    private static string BuildScopeSig(string baseScopeSig, string pmntPat) =>
        $"{baseScopeSig}|{pmntPat}";

    private static string BuildEffectiveFilterSig(UnitFilterSpec spec, string expectedSrc) =>
        $"{expectedSrc}|{spec.Signature}";

    private static void PopulateBaseScope(
        IReadOnlyList<UnitRecord> allUnits,
        List<UnitRecord> destination,
        bool hasSrc,
        string expectedSrc,
        bool hasPanel,
        string panelPat,
        DateTime? startDt,
        DateTime? endDt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        destination.Clear();
        int count = allUnits.Count;
        destination.EnsureCapacity(count);

        if (!hasSrc && !hasPanel && startDt is null && endDt is null)
        {
            CopyReadOnlyList(allUnits, destination, cancellationToken);
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var u = allUnits[i];
            if (PassesBase(u, hasSrc, expectedSrc, hasPanel, panelPat, startDt, endDt))
            {
                destination.Add(u);
            }
        }
    }

    private static void CopyReadOnlyList(
        IReadOnlyList<UnitRecord> source,
        List<UnitRecord> destination,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source is List<UnitRecord> list)
        {
            destination.AddRange(list);
            return;
        }

        if (source is UnitRecord[] array)
        {
            destination.AddRange(array);
            return;
        }

        int count = source.Count;
        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            destination.Add(source[i]);
        }
    }

    private static void PopulateScopeAndCounters(
        IReadOnlyList<UnitRecord> baseScopeUnits,
        List<UnitRecord> scopeUnits,
        Dictionary<string, int> scopeTotals,
        Dictionary<string, int> consecutiveNg,
        Dictionary<UnitRecord, int> scopedPassCounts,
        Dictionary<UnitRecord, int> unitConsecutiveNgs,
        bool hasPmnt,
        string pmntPat,
        CancellationToken cancellationToken)
    {
        int baseCount = baseScopeUnits.Count;
        scopeUnits.Clear();
        scopeUnits.EnsureCapacity(baseCount);
        scopeTotals.Clear();
        scopedPassCounts.Clear();
        scopedPassCounts.EnsureCapacity(baseCount);
        unitConsecutiveNgs.Clear();
        unitConsecutiveNgs.EnsureCapacity(baseCount);
        consecutiveNg.Clear();

        for (int i = 0; i < baseCount; i++)
        {
            if ((i & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var u = baseScopeUnits[i];
            if (hasPmnt && !Contains(u.Pmnt, pmntPat)) continue;

            scopeUnits.Add(u);
            if (!string.IsNullOrEmpty(u.Pmnt))
            {
                string key = Key(u);
                scopeTotals.TryGetValue(key, out int cnt);
                scopeTotals[key] = ++cnt;
                scopedPassCounts[u] = cnt;

                if (u.IsNg)
                {
                    consecutiveNg.TryGetValue(key, out int stCnt);
                    consecutiveNg[key] = ++stCnt;
                    unitConsecutiveNgs[u] = stCnt;
                }
                else
                {
                    consecutiveNg[key] = 0;
                    unitConsecutiveNgs[u] = 0;
                }
            }
            else
            {
                unitConsecutiveNgs[u] = 0;
            }
        }
    }

    private static void PopulateShownProjection(
        IReadOnlyList<UnitRecord> scopeUnits,
        Dictionary<UnitRecord, int> scopedPassCounts,
        Dictionary<UnitRecord, int> unitConsecutiveNgs,
        UnitFilterSpec spec,
        List<UnitRecord> shownUnits,
        List<int> shownPassCounts,
        List<int> shownConsecutiveNgs,
        CancellationToken cancellationToken)
    {
        int scopeCount = scopeUnits.Count;
        shownUnits.Clear();
        shownUnits.EnsureCapacity(scopeCount);
        shownPassCounts.Clear();
        shownPassCounts.EnsureCapacity(scopeCount);
        shownConsecutiveNgs.Clear();
        shownConsecutiveNgs.EnsureCapacity(scopeCount);

        for (int i = 0; i < scopeCount; i++)
        {
            if ((i & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var u = scopeUnits[i];
            if (!UnitFilterService.MatchesDisplayFilter(u, spec)) continue;

            shownUnits.Add(u);
            int pass = !string.IsNullOrEmpty(u.Pmnt) && scopedPassCounts.TryGetValue(u, out int scopedPass)
                ? scopedPass
                : u.PassCount;
            int consec = unitConsecutiveNgs.TryGetValue(u, out int unitConsec) ? unitConsec : 0;
            shownPassCounts.Add(pass);
            shownConsecutiveNgs.Add(consec);
        }
    }

    private static bool PassesBase(
        UnitRecord u, bool hasSrc, string expectedSrc, bool hasPanel, string panelPat, DateTime? startDt, DateTime? endDt)
    {
        if (hasSrc && !string.Equals(u.Source, expectedSrc, StringComparison.OrdinalIgnoreCase)) return false;
        if (hasPanel && !Contains(u.PanelName, panelPat)) return false;
        if ((startDt is not null || endDt is not null) && u.Timestamp is { } ts)
        {
            if (startDt is { } s && ts < s) return false;
            if (endDt is { } e && ts > e) return false;
        }
        return true;
    }

    public bool AddIncremental(UnitFilterSpec spec, OtpSettings settings) =>
        AddIncrementalCore(spec, settings?.MachinesByName, settings?.Machines);

    // Process NEW records only (AllUnits from AppliedCount onwards). Returns true if the filter scope changed.
    public bool AddIncremental(UnitFilterSpec spec, IReadOnlyDictionary<string, MachineConfig>? settings = null) =>
        AddIncrementalCore(spec, settings, machines: null);

    private bool AddIncrementalCore(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines)
    {
        ArgumentNullException.ThrowIfNull(spec);

        bool changed = false;
        var dirtyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string expectedSrc = ResolveExpectedSource(spec, machines, settings);
        bool hasSrc = expectedSrc.Length > 0;
        string pmntPat = spec.PmntPattern ?? string.Empty;
        bool hasPmnt = pmntPat.Length > 0;
        string panelPat = spec.PanelPattern ?? string.Empty;
        bool hasPanel = panelPat.Length > 0;
        int previousShownCount = ShownUnits.Count;

        for (int i = AppliedCount; i < AllUnits.Count; i++)
        {
            var u = AllUnits[i];
            if (!PassesBase(u, hasSrc, expectedSrc, hasPanel, panelPat, spec.StartTime, spec.EndTime)) continue;

            _baseScopeUnits.Add(u);
            changed = true;

            if (hasPmnt && !Contains(u.Pmnt, pmntPat)) continue;
            _scopeUnits.Add(u);

            int scopedPass = u.PassCount;
            int consec = 0;
            if (!string.IsNullOrEmpty(u.Pmnt))
            {
                string key = Key(u);
                ScopeTotals.TryGetValue(key, out int cnt);
                ScopeTotals[key] = ++cnt;
                scopedPass = cnt;
                _scopedPassCounts[u] = cnt;
                dirtyKeys.Add(key);

                if (u.IsNg)
                {
                    ConsecutiveNg.TryGetValue(key, out int stCnt);
                    ConsecutiveNg[key] = ++stCnt;
                    consec = stCnt;
                }
                else
                {
                    ConsecutiveNg[key] = 0;
                    consec = 0;
                }
            }
            _unitConsecutiveNgs[u] = consec;

            if (!UnitFilterService.MatchesDisplayFilter(u, spec)) continue;

            ShownUnits.Add(u);
            _shownPassCounts.Add(scopedPass);
            _shownConsecutiveNgs.Add(consec);
        }

        AppliedCount = AllUnits.Count;
        _firstUnitRef ??= AllUnits.Count > 0 ? AllUnits[0] : null;
        LastUnitRef = AllUnits.Count > 0 ? AllUnits[^1] : null;

        // "Run Count" column is n/TOTAL: when the total changes, cached rows and backing totals update in place.
        foreach (string key in dirtyKeys)
        {
            _displayList.RefreshTotalRunsForKey(key, ScopeTotals[key]);
        }

        if (ShownUnits.Count > previousShownCount)
        {
            _displayList.AppendBatch(
                previousShownCount,
                ShownUnits,
                _shownPassCounts,
                _shownConsecutiveNgs,
                ScopeTotals,
                settings);
        }

        return changed;
    }

    public bool CanApplyIncremental(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        int maxUnits = 0) =>
        CanApplyIncrementalCore(spec, settings, machines: null, maxUnits);

    public bool CanApplyIncremental(
        UnitFilterSpec spec,
        OtpSettings settings,
        int maxUnits = 0) =>
        CanApplyIncrementalCore(spec, settings?.MachinesByName, settings?.Machines, maxUnits);

    private bool CanApplyIncrementalCore(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines,
        int maxUnits)
    {
        ArgumentNullException.ThrowIfNull(spec);

        int limit = maxUnits > 0 ? maxUnits : MaxRetainedUnits > 0 ? MaxRetainedUnits : 0;
        if (limit > 0 && AllUnits.Count > limit)
            return false;

        if (FilterSig is null || AllUnits.Count < AppliedCount)
            return false;

        string expectedSrc = ResolveExpectedSource(spec, machines, settings);
        string effectiveFilterSig = BuildEffectiveFilterSig(spec, expectedSrc);
        if (!string.Equals(effectiveFilterSig, FilterSig, StringComparison.Ordinal))
            return false;

        bool sameHead = AppliedCount == 0 || (AllUnits.Count > 0 && ReferenceEquals(AllUnits[0], _firstUnitRef));
        bool sameTail = AppliedCount == 0 || (AppliedCount <= AllUnits.Count && ReferenceEquals(AllUnits[AppliedCount - 1], LastUnitRef));
        return sameHead && sameTail;
    }

    public bool Update(
        UnitFilterSpec spec,
        OtpSettings settings,
        int maxUnits = 0,
        int trimBatch = -1,
        string? archivePath = "",
        IExportService? exportService = null) =>
        UpdateCore(spec, settings?.MachinesByName, settings?.Machines, maxUnits, trimBatch, archivePath, exportService);

    public bool Update(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        int maxUnits = 0,
        int trimBatch = -1,
        string? archivePath = "",
        IExportService? exportService = null) =>
        UpdateCore(spec, settings, machines: null, maxUnits, trimBatch, archivePath, exportService);

    private bool UpdateCore(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines,
        int maxUnits,
        int trimBatch,
        string? archivePath,
        IExportService? exportService)
    {
        ArgumentNullException.ThrowIfNull(spec);

        InvokeSlidingWindowTrim(maxUnits, trimBatch, archivePath, exportService);
        if (CanApplyIncrementalCore(spec, settings, machines, maxUnits))
        {
            return AddIncrementalCore(spec, settings, machines);
        }
        RebuildCore(spec, settings, machines);
        return true;
    }
}
