using System.Text;
using System.Text.Json.Serialization;

namespace OTPSoftware.Core.Models;

/// <summary>
/// Enrichment payload parsed from a GoArms <c>UnLoad_1.log</c> <c>Send UI information:{...}</c> line.
/// </summary>
public sealed record UnloadRecordInfo
{
    public string Machine { get; init; } = string.Empty;
    public string PanelName { get; init; } = string.Empty;
    public string CameraLogPath { get; init; } = string.Empty;
    public double? OtpTotalTimeMs { get; init; }
    public string AoiResult { get; init; } = string.Empty;
    public string AoiDefectCode { get; init; } = string.Empty;
    public string AoiDefectGrade { get; init; } = string.Empty;
    public string AoiWorkStation { get; init; } = string.Empty;
    public double? AoiTaktTime { get; init; }
    public string OtpDefectCode { get; init; } = string.Empty;
    public string OtpDefectValue { get; init; } = string.Empty;
    public string TestResult { get; init; } = string.Empty;
    public string RoiLocation { get; init; } = string.Empty;
    public string DefectCodes { get; init; } = string.Empty;
    public string MesResult { get; init; } = string.Empty;
    public string MesTransactionTime { get; init; } = string.Empty;
    public DateTime? Timestamp { get; init; }
    public string SourceFile { get; init; } = string.Empty;
    public IReadOnlyList<AoiDefectPoint> AoiDefects { get; init; } = [];
    public AoiAbnormalKind AoiAbnormalKind { get; init; } = AoiAbnormalKind.None;
}

/// <summary>
/// Represents a single panel inspection cycle parsed from a START*** to END*** log block.
/// Payload fields are immutable (<c>init</c>) for safe handoff from background readers to UI/statistics threads;
/// <see cref="Index"/> is the sole mutable sequence coordinate, managed on the UI thread by <c>GuiDisplayState</c>,
/// while <see cref="UnloadInfo"/> is atomically attached via <c>Volatile</c> semantics when <c>UnLoad_1.log</c> arrives.
/// </summary>
public sealed class UnitRecord
{
    private int _index;
    private UnloadRecordInfo? _unloadInfo;

    /// <summary>
    /// Sequential position assigned and updated on the UI thread upon ingestion or eviction.
    /// Uses Volatile acquire/release semantics so concurrent background analytics/exports observe consistent values.
    /// </summary>
    public int Index
    {
        get => Volatile.Read(ref _index);
        set => Volatile.Write(ref _index, value);
    }
    public string Source { get; init; } = string.Empty;
    public string Pmnt { get; init; } = string.Empty;
    public int PassCount { get; init; }
    public int TotalRuns { get; init; }
    public string PanelName { get; init; } = string.Empty;
    public string BluName { get; init; } = string.Empty;
    public IReadOnlyList<string> Errors { get; init; } = [];
    public DateTime? Timestamp { get; init; }
    public string MesResult { get; init; } = string.Empty;

    public UnloadRecordInfo? UnloadInfo
    {
        get => Volatile.Read(ref _unloadInfo);
        init => Volatile.Write(ref _unloadInfo, value);
    }

    /// <summary>Atomically attaches or updates enrichment data from <c>UnLoad_1.log</c>.</summary>
    public void ApplyUnloadInfo(UnloadRecordInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        Volatile.Write(ref _unloadInfo, info);
    }

    [JsonIgnore]
    public string CameraLogPath => UnloadInfo?.CameraLogPath ?? string.Empty;

    [JsonIgnore]
    public double? OtpTotalTimeMs => UnloadInfo?.OtpTotalTimeMs;

    [JsonIgnore]
    public string AoiResult => UnloadInfo?.AoiResult ?? string.Empty;

    [JsonIgnore]
    public string AoiDefectCode => UnloadInfo?.AoiDefectCode ?? string.Empty;

    [JsonIgnore]
    public string AoiDefectGrade => UnloadInfo?.AoiDefectGrade ?? string.Empty;

    [JsonIgnore]
    public string AoiWorkStation => UnloadInfo?.AoiWorkStation ?? string.Empty;

    [JsonIgnore]
    public double? AoiTaktTime => UnloadInfo?.AoiTaktTime;

    [JsonIgnore]
    public IReadOnlyList<AoiDefectPoint> AoiDefects => UnloadInfo?.AoiDefects ?? [];

    [JsonIgnore]
    public AoiAbnormalKind AoiAbnormalKind => UnloadInfo?.AoiAbnormalKind ?? AoiAbnormalKind.None;

    [JsonIgnore]
    public bool HasUnloadInfo => UnloadInfo is not null;

    [JsonIgnore]
    public bool HasAoiOrUnloadData
    {
        get
        {
            var unload = UnloadInfo;
            if (unload is null)
                return false;

            string? aoiResult = unload.AoiResult?.Trim();
            return unload.AoiDefects.Count > 0 ||
                   unload.AoiAbnormalKind != AoiAbnormalKind.None ||
                   !string.IsNullOrWhiteSpace(unload.AoiDefectCode) ||
                   (!string.IsNullOrEmpty(aoiResult) &&
                    !aoiResult.Equals("-", StringComparison.Ordinal) &&
                    !aoiResult.Equals("N/A", StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool IsNg => Errors.Count > 0;

    /// <summary>Returns a copy with <see cref="Source"/> populated when an <c>ILogParserService</c> implementation omits it.</summary>
    public UnitRecord WithSource(string source) => new()
    {
        Index = Index,
        Source = source,
        Pmnt = Pmnt,
        PassCount = PassCount,
        TotalRuns = TotalRuns,
        PanelName = PanelName,
        BluName = BluName,
        Errors = Errors,
        Timestamp = Timestamp,
        MesResult = MesResult,
        UnloadInfo = UnloadInfo
    };
}

/// <summary>
/// Immutable two-stage filter specification for evaluating base scope, PMNT scope, and status presentation.
/// </summary>
public sealed record UnitFilterSpec
{
    private string? _baseScopeSignature;
    private string? _scopeSignature;
    private string? _signature;

    public UnitFilterSpec()
    {
    }

    private UnitFilterSpec(UnitFilterSpec original)
    {
        SourceName = original.SourceName;
        PmntPattern = original.PmntPattern;
        PanelPattern = original.PanelPattern;
        StartTime = original.StartTime;
        EndTime = original.EndTime;
        Status = original.Status;
        ApiFilter = original.ApiFilter;
        DefectType = original.DefectType;
        ApiDefectCodePattern = original.ApiDefectCodePattern;
    }

    public string SourceName { get; init; } = string.Empty;
    public string PmntPattern { get; init; } = string.Empty;
    public string PanelPattern { get; init; } = string.Empty;
    public DateTime? StartTime { get; init; }
    public DateTime? EndTime { get; init; }
    public UnitStatusFilter Status { get; init; } = UnitStatusFilter.All;
    public ApiResultFilter ApiFilter { get; init; } = ApiResultFilter.All;
    public DefectFilterType DefectType { get; init; } = DefectFilterType.All;
    public string ApiDefectCodePattern { get; init; } = string.Empty;

    public string BaseScopeSignature => _baseScopeSignature ??= $"{SourceName}|{PanelPattern}|{StartTime:O}|{EndTime:O}";
    public string ScopeSignature => _scopeSignature ??= $"{BaseScopeSignature}|{PmntPattern}";
    public string Signature => _signature ??= $"{ScopeSignature}|{(int)Status}|{(int)ApiFilter}|{(int)DefectType}|{ApiDefectCodePattern}";

    public bool Equals(UnitFilterSpec? other) =>
        other is not null &&
        string.Equals(SourceName, other.SourceName, StringComparison.Ordinal) &&
        string.Equals(PmntPattern, other.PmntPattern, StringComparison.Ordinal) &&
        string.Equals(PanelPattern, other.PanelPattern, StringComparison.Ordinal) &&
        Nullable.Equals(StartTime, other.StartTime) &&
        Nullable.Equals(EndTime, other.EndTime) &&
        Status == other.Status &&
        ApiFilter == other.ApiFilter &&
        DefectType == other.DefectType &&
        string.Equals(ApiDefectCodePattern, other.ApiDefectCodePattern, StringComparison.Ordinal);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(SourceName);
        hc.Add(PmntPattern);
        hc.Add(PanelPattern);
        hc.Add(StartTime);
        hc.Add(EndTime);
        hc.Add(Status);
        hc.Add(ApiFilter);
        hc.Add(DefectType);
        hc.Add(ApiDefectCodePattern);
        return hc.ToHashCode();
    }
}

/// <summary>
/// Stateful tracker for non-locking SMB tail reading of an active OTP_1.log file.
/// </summary>
public sealed class LogTailState
{
    private TailIoState _io = new() { Path = string.Empty };
    private TailFingerprintState _fingerprints = new() { FirstLineFingerprint = string.Empty };
    private TailMetricsState _metrics;

    private struct TailIoState
    {
        public string Path;
        public long Offset;
        public long SafeCheckpointOffset;
        public long FileLength;
        public DateTime? CreationUtc;
        public bool Initialized;
        public bool SkipFirst;
        public bool InBlock;
        public bool Rotated;
        public string? ErrorText;
    }

    private struct TailFingerprintState
    {
        public int HeadSampleLength;
        public ulong HeadFingerprint;
        public string FirstLineFingerprint;
        public int TailSampleLength;
        public ulong TailFingerprint;
        public int SafeCheckpointTailSampleLength;
        public ulong SafeCheckpointTailFingerprint;
    }

    private struct TailMetricsState
    {
        public int DroppedBlocks;
        public int NextIndex;
        public int LoadedFilesCount;
        public long LoadedTotalBytes;
        public int DrainedFilesCount;
        public int RolloverDrainRetryCount;
    }

    public required string Path { get => _io.Path; set => _io.Path = value; }
    public string Source { get; init; } = string.Empty;
    public long Offset { get => _io.Offset; set => _io.Offset = value; }
    public long SafeCheckpointOffset { get => _io.SafeCheckpointOffset; set => _io.SafeCheckpointOffset = value; }
    public long FileLength { get => _io.FileLength; set => _io.FileLength = value; }
    public DateTime? CreationUtc { get => _io.CreationUtc; set => _io.CreationUtc = value; }
    public bool Initialized { get => _io.Initialized; set => _io.Initialized = value; }
    public bool SkipFirst { get => _io.SkipFirst; set => _io.SkipFirst = value; }
    public bool InBlock { get => _io.InBlock; set => _io.InBlock = value; }
    public List<string> BlockLines { get; } = [];
    public bool Rotated { get => _io.Rotated; set => _io.Rotated = value; }
    public string? ErrorText { get => _io.ErrorText; set => _io.ErrorText = value; }
    public int DroppedBlocks { get => _metrics.DroppedBlocks; set => _metrics.DroppedBlocks = value; }
    public int NextIndex { get => _metrics.NextIndex; set => _metrics.NextIndex = value; }
    public int HeadSampleLength { get => _fingerprints.HeadSampleLength; set => _fingerprints.HeadSampleLength = value; }
    public ulong HeadFingerprint { get => _fingerprints.HeadFingerprint; set => _fingerprints.HeadFingerprint = value; }
    public string FirstLineFingerprint { get => _fingerprints.FirstLineFingerprint; set => _fingerprints.FirstLineFingerprint = value; }
    public int TailSampleLength { get => _fingerprints.TailSampleLength; set => _fingerprints.TailSampleLength = value; }
    public ulong TailFingerprint { get => _fingerprints.TailFingerprint; set => _fingerprints.TailFingerprint = value; }
    public int SafeCheckpointTailSampleLength { get => _fingerprints.SafeCheckpointTailSampleLength; set => _fingerprints.SafeCheckpointTailSampleLength = value; }
    public ulong SafeCheckpointTailFingerprint { get => _fingerprints.SafeCheckpointTailFingerprint; set => _fingerprints.SafeCheckpointTailFingerprint = value; }
    public int LoadedFilesCount { get => _metrics.LoadedFilesCount; set => _metrics.LoadedFilesCount = value; }
    public long LoadedTotalBytes { get => _metrics.LoadedTotalBytes; set => _metrics.LoadedTotalBytes = value; }
    public int DrainedFilesCount { get => _metrics.DrainedFilesCount; set => _metrics.DrainedFilesCount = value; }
    public int RolloverDrainRetryCount { get => _metrics.RolloverDrainRetryCount; set => _metrics.RolloverDrainRetryCount = value; }
    public StringBuilder PendingLineBuffer { get; } = new();

    /// <summary>Atomically copies all I/O cursor, fingerprint, metric, and partial-line state from <paramref name="source"/>.</summary>
    public void CopyFrom(LogTailState source)
    {
        ArgumentNullException.ThrowIfNull(source);

        _io = source._io;
        _fingerprints = source._fingerprints;
        _metrics = source._metrics;

        BlockLines.Clear();
        if (source.BlockLines.Count > 0)
        {
            BlockLines.AddRange(source.BlockLines);
        }

        PendingLineBuffer.Clear();
        if (source.PendingLineBuffer.Length > 0)
        {
            PendingLineBuffer.Append(source.PendingLineBuffer);
        }
    }
}

