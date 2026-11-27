using System.Buffers;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

public sealed partial class LogTailReaderService(ILogParserService? parser = null) : ILogTailReaderService
{
    private const int AlignWindowBytes = 64 * 1024;
    private const int MaxChunkBytes = 4 * 1024 * 1024;
    private const int HeadFingerprintBytes = 4096;
    private const int TailFingerprintBytes = 256;
    private const int MaxFirstLineFingerprintChars = 512;
    private const int MaxPendingLineChars = 2 * 1024 * 1024;
    internal const int MaxRolloverDrainRetries = 3;
    private const int MaxPinnedFamilyHandles = 32;
    private const long HeadGuardVerifyIntervalBytes = 8L * 1024L * 1024L;

    private readonly ILogParserService _parser = parser ?? new LogParserService();

    public LogTailState CreateTailState(string path, string source = "")
    {
        return new LogTailState
        {
            Path = LogFileFamilyHelper.ResolveActiveLogPath(path),
            Source = source
        };
    }

    public void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting = false,
        long maxBytes = 0,
        bool enableRolloverDrain = true)
    {
        Utf8UnitLineFilter noFilter = default;
        ReadLogTailLinesCore(state, lines, skipExisting, maxBytes, enableRolloverDrain, ref noFilter, CancellationToken.None);
    }

    public void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        CancellationToken cancellationToken)
    {
        Utf8UnitLineFilter noFilter = default;
        ReadLogTailLinesCore(state, lines, skipExisting, maxBytes, enableRolloverDrain, ref noFilter, cancellationToken);
    }

    public void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        CancellationToken cancellationToken = default)
    {
        var lineFilter = Utf8UnitLineFilter.CreateLineContainsFilter(utf8LineContainsFilter);
        ReadLogTailLinesCore(state, lines, skipExisting, maxBytes, enableRolloverDrain, ref lineFilter, cancellationToken);
    }

    private static void ReadLogTailLinesCore(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        ref Utf8UnitLineFilter unitFilter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(lines);

        cancellationToken.ThrowIfCancellationRequested();

        state.Rotated = false;
        state.DrainedFilesCount = 0;
        state.ErrorText = null;
        int startCount = lines.Count;
        int savedPendingLen = state.PendingLineBuffer.Length;
        char[]? savedPendingBuf = savedPendingLen > 0 ? ArrayPool<char>.Shared.Rent(savedPendingLen) : null;
        if (savedPendingBuf is not null)
        {
            state.PendingLineBuffer.CopyTo(0, savedPendingBuf, 0, savedPendingLen);
        }
        Utf8UnitLineFilter savedUnitFilter = unitFilter;
        FileStream? fs = null;

        try
        {
            fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                state.Path,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken);
            long length = fs.Length;
            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
            long previousOffset = state.Offset;
            long offset = previousOffset;
            bool wasInitialized = state.Initialized;
            bool rotated = false;

            if (!wasInitialized)
            {
                offset = 0;
                if (skipExisting)
                {
                    offset = AlignSkipOffsetToNewline(fs, length);
                }
                unitFilter.SafeOffset = offset;
            }
            else if (DetectFileRotated(fs, length, created, state))
            {
                rotated = true;
                offset = 0;
                unitFilter.SafeOffset = 0;
            }
            else
            {
                unitFilter.SafeOffset = (!unitFilter.InBlock && state.PendingLineBuffer.Length == 0)
                    ? offset
                    : state.SafeCheckpointOffset;
            }

            bool hasMaxBytes = maxBytes > 0;
            long remainingBytes = maxBytes;
            string? drainError = null;
            bool drainCompleted = true;
            bool hadTransientAccessError = false;

            if (rotated)
            {
                state.Rotated = true;
                int prevHeadLen = state.HeadSampleLength;
                ulong prevHeadFp = state.HeadFingerprint;
                string prevFirstLine = state.FirstLineFingerprint;
                int prevTailLen = state.TailSampleLength;
                ulong prevTailFp = state.TailFingerprint;
                DateTime? prevCreationUtc = state.CreationUtc;

                int drainedCount = enableRolloverDrain && !skipExisting
                    ? DrainRotatedArchives(
                        state,
                        lines,
                        previousOffset,
                        prevHeadLen,
                        prevHeadFp,
                        prevFirstLine,
                        prevTailLen,
                        prevTailFp,
                        prevCreationUtc,
                        ref remainingBytes,
                        hasMaxBytes,
                        ref unitFilter,
                        cancellationToken,
                        out drainCompleted,
                        out hadTransientAccessError,
                        out drainError)
                    : 0;

                state.DrainedFilesCount = drainedCount;

                if (!drainCompleted)
                {
                    if (hadTransientAccessError)
                    {
                        int nextRetry = state.RolloverDrainRetryCount + 1;
                        if (nextRetry < MaxRolloverDrainRetries)
                        {
                            state.RolloverDrainRetryCount = nextRetry;
                            if (drainedCount == 0)
                            {
                                RestorePendingBuffer(state.PendingLineBuffer, savedPendingBuf, savedPendingLen);
                                unitFilter = savedUnitFilter;
                            }
                            if (!string.IsNullOrEmpty(drainError))
                            {
                                state.ErrorText = drainError;
                            }
                            return;
                        }

                        // Bounded retries exhausted: fall forward to new active log while surfacing the error.
                        state.RolloverDrainRetryCount = 0;
                        if (drainedCount > 0)
                        {
                            state.PendingLineBuffer.Clear();
                        }
                        else
                        {
                            state.InBlock = false;
                            state.BlockLines.Clear();
                            state.PendingLineBuffer.Clear();
                            unitFilter.ResetBlock();
                        }
                    }
                    else
                    {
                        state.RolloverDrainRetryCount = 0;
                        if (!string.IsNullOrEmpty(drainError))
                        {
                            state.ErrorText = drainError;
                        }
                        return;
                    }
                }
                else
                {
                    state.RolloverDrainRetryCount = 0;
                    if (drainedCount > 0)
                    {
                        // Avoid gluing an unterminated trailing archive fragment onto line 1 of the new active log
                        state.PendingLineBuffer.Clear();
                    }
                    else
                    {
                        state.InBlock = false;
                        state.BlockLines.Clear();
                        state.PendingLineBuffer.Clear();
                        unitFilter.ResetBlock();
                    }
                }
            }
            else
            {
                state.RolloverDrainRetryCount = 0;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (rotated)
            {
                // Archive draining may have updated SafeOffset to an archive offset; anchor fresh active read at 0.
                unitFilter.SafeOffset = 0;
            }

            if (offset < length && (!hasMaxBytes || remainingBytes > 0))
            {
                offset = ReadStreamLines(fs, offset, length, hasMaxBytes ? remainingBytes : 0, state.PendingLineBuffer, lines, ref unitFilter, cancellationToken: cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (rotated || offset != previousOffset || !wasInitialized)
            {
                state.SafeCheckpointOffset = unitFilter.ResolveSafeCheckpointOffset(offset, state.PendingLineBuffer);
                CaptureFingerprints(fs, length, offset, state);
            }

            cancellationToken.ThrowIfCancellationRequested();

            state.Offset = offset;
            state.FileLength = length;
            state.CreationUtc = created;
            state.Initialized = true;
            if (!string.IsNullOrEmpty(drainError))
            {
                state.ErrorText = drainError;
            }
        }
        catch (OperationCanceledException)
        {
            if (lines.Count > startCount)
            {
                lines.RemoveRange(startCount, lines.Count - startCount);
            }
            RestorePendingBuffer(state.PendingLineBuffer, savedPendingBuf, savedPendingLen);
            unitFilter = savedUnitFilter;
            throw;
        }
        catch (Exception ex)
        {
            state.ErrorText = ex.Message;
            if (lines.Count > startCount)
            {
                lines.RemoveRange(startCount, lines.Count - startCount);
            }
            RestorePendingBuffer(state.PendingLineBuffer, savedPendingBuf, savedPendingLen);
            unitFilter = savedUnitFilter;
        }
        finally
        {
            if (savedPendingBuf is not null)
            {
                ArrayPool<char>.Shared.Return(savedPendingBuf);
            }
            fs?.Dispose();
        }
    }

    private static void RestorePendingBuffer(StringBuilder buffer, char[]? savedBuf, int savedLen)
    {
        buffer.Clear();
        if (savedLen > 0 && savedBuf is not null)
        {
            buffer.Append(savedBuf, 0, savedLen);
        }
    }

    public int ReadLogTailUnits(
        LogTailState state,
        List<UnitRecord> units,
        bool skipExisting = false,
        long maxBytes = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(units);

        cancellationToken.ThrowIfCancellationRequested();

        int before = units.Count;
        var lines = new List<string>();
        var unitFilter = Utf8UnitLineFilter.Create(_parser is LogParserService, state);
        ReadLogTailLinesCore(state, lines, skipExisting: skipExisting, maxBytes: maxBytes, enableRolloverDrain: true, ref unitFilter, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (lines.Count > 0)
        {
            ConvertLogLinesToUnitsCore(state, lines, units, cancellationToken);
        }
        return units.Count - before;
    }

    public void ConvertLogLinesToUnits(LogTailState state, IReadOnlyList<string> lines, List<UnitRecord> units) =>
        ConvertLogLinesToUnitsCore(state, lines, units, CancellationToken.None);

    private void ConvertLogLinesToUnitsCore(
        LogTailState state,
        IReadOnlyList<string> lines,
        List<UnitRecord> units,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(units);

        if (lines.Count >= 64)
        {
            units.EnsureCapacity(units.Count + Math.Clamp(lines.Count / 16, 4, 4096));
        }

        for (int i = 0; i < lines.Count; i++)
        {
            if ((i & 0xFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.Contains("START*", StringComparison.Ordinal))
            {
                if (state.InBlock)
                {
                    state.DroppedBlocks++;
                }
                state.InBlock = true;
                state.BlockLines.Clear();
                continue;
            }

            if (state.InBlock && line.Contains("END*", StringComparison.Ordinal))
            {
                var unit = _parser.ConvertLogBlockToUnit(state.BlockLines, state.NextIndex++, state.Source);
                if (!string.IsNullOrEmpty(state.Source) && string.IsNullOrEmpty(unit.Source))
                {
                    unit = unit.WithSource(state.Source);
                }
                units.Add(unit);
                state.InBlock = false;
                continue;
            }

            if (state.InBlock)
            {
                state.BlockLines.Add(line);
            }
        }
    }

    private static readonly TimeSpan LoadPruneMargin = TimeSpan.FromHours(12);
    private static readonly TimeSpan UnloadPruneMargin = TimeSpan.FromMinutes(5);

    private sealed record PinnedFamilyEntry(
        LogFileFamilyEntry Entry,
        bool ShouldRead,
        FileStream? Stream,
        string? OpenError);

    public void ReadLogUnitsFromFile(
        LogTailState state,
        List<UnitRecord> units,
        long chunkBytes = 16 * 1024 * 1024,
        DateTime? startTime = null,
        DateTime? endTime = null,
        Action? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(units);

        var workingState = new LogTailState
        {
            Path = state.Path,
            Source = state.Source,
            NextIndex = state.NextIndex
        };
        var parsedUnits = new List<UnitRecord>();

        var family = LogFileFamilyHelper.ResolveLogFileFamily(
            workingState.Path,
            includeFirstTimestamps: true,
            cancellationToken: cancellationToken);
        if (family is not null && !string.IsNullOrEmpty(family.Identity.ActiveFilePath))
        {
            workingState.Path = family.Identity.ActiveFilePath;
        }

        var orderedEntries = family?.OldestToNewest ?? [];
        if (orderedEntries.Count == 0)
        {
            ReadSingleFileUnitsFromStart(
                workingState,
                parsedUnits,
                chunkBytes,
                flushIncompleteEofLine: false,
                startTime,
                endTime,
                onProgress,
                pinnedStream: null,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            units.AddRange(parsedUnits);
            CommitTailState(state, workingState);
            return;
        }

        bool hasDateFilter = startTime.HasValue || endTime.HasValue;
        bool hasMonotonicTimestamps = false;
        bool activeHandled = false;
        List<PinnedFamilyEntry>? pinnedEntries = null;

        try
        {
            pinnedEntries = OpenPinnedFamilyEntries(
                workingState.Path,
                family!,
                entries =>
                {
                    hasMonotonicTimestamps = hasDateFilter && HasMonotonicFirstTimestamps(entries);
                    var flags = new bool[entries.Count];
                    for (int idx = 0; idx < entries.Count; idx++)
                    {
                        flags[idx] = !hasDateFilter ||
                            ShouldReadEntryForTimeWindow(entries, idx, hasMonotonicTimestamps, startTime, endTime);
                    }
                    return flags;
                },
                cancellationToken,
                out family);

            if (family is not null && !string.IsNullOrEmpty(family.Identity.ActiveFilePath))
            {
                workingState.Path = family.Identity.ActiveFilePath;
            }

            foreach (var pinned in pinnedEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = pinned.Entry;

                if (entry.RotationIndex > 0)
                {
                    if (!pinned.ShouldRead)
                    {
                        workingState.InBlock = false;
                        workingState.BlockLines.Clear();
                        continue;
                    }

                    if (!string.IsNullOrEmpty(pinned.OpenError))
                    {
                        workingState.ErrorText ??= pinned.OpenError;
                        continue;
                    }

                    var archiveState = new LogTailState
                    {
                        Path = entry.Path,
                        Source = workingState.Source,
                        NextIndex = workingState.NextIndex,
                        InBlock = workingState.InBlock
                    };
                    if (workingState.BlockLines.Count > 0)
                    {
                        archiveState.BlockLines.AddRange(workingState.BlockLines);
                    }

                    ReadSingleFileUnitsFromStart(
                        archiveState,
                        parsedUnits,
                        chunkBytes,
                        flushIncompleteEofLine: true,
                        startTime,
                        endTime,
                        onProgress,
                        pinnedStream: pinned.Stream,
                        cancellationToken);

                    workingState.NextIndex = archiveState.NextIndex;
                    workingState.DroppedBlocks += archiveState.DroppedBlocks;
                    workingState.InBlock = archiveState.InBlock;
                    workingState.BlockLines.Clear();
                    if (archiveState.BlockLines.Count > 0)
                    {
                        workingState.BlockLines.AddRange(archiveState.BlockLines);
                    }

                    if (string.IsNullOrEmpty(archiveState.ErrorText) && archiveState.Initialized)
                    {
                        workingState.LoadedTotalBytes += archiveState.FileLength;
                        workingState.LoadedFilesCount++;
                        onProgress?.Invoke();
                    }
                    else if (!string.IsNullOrEmpty(archiveState.ErrorText))
                    {
                        workingState.ErrorText ??= archiveState.ErrorText;
                    }
                }
                else
                {
                    activeHandled = true;
                    if (pinned.ShouldRead)
                    {
                        if (!string.IsNullOrEmpty(pinned.OpenError))
                        {
                            workingState.ErrorText ??= pinned.OpenError;
                            continue;
                        }

                        workingState.Offset = 0;
                        workingState.FileLength = 0;
                        workingState.Initialized = false;
                        workingState.PendingLineBuffer.Clear();
                        string? archiveError = workingState.ErrorText;

                        ReadSingleFileUnitsFromStart(
                            workingState,
                            parsedUnits,
                            chunkBytes,
                            flushIncompleteEofLine: false,
                            startTime,
                            endTime,
                            onProgress,
                            pinnedStream: pinned.Stream,
                            cancellationToken);
                        bool activeReadOk = string.IsNullOrEmpty(workingState.ErrorText) && workingState.Initialized;
                        workingState.ErrorText ??= archiveError;
                        if (activeReadOk)
                        {
                            workingState.LoadedTotalBytes += workingState.FileLength;
                            workingState.LoadedFilesCount++;
                            onProgress?.Invoke();
                        }
                    }
                    else
                    {
                        workingState.InBlock = false;
                        workingState.BlockLines.Clear();
                        AnchorStateAtActiveTail(workingState, cancellationToken);
                    }
                }
            }
        }
        finally
        {
            DisposePinnedFamilyEntries(pinnedEntries);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!activeHandled)
        {
            if (File.Exists(workingState.Path))
            {
                if (hasDateFilter && hasMonotonicTimestamps &&
                    LogFileFamilyHelper.TryReadFirstLogTimestamp(workingState.Path, cancellationToken) is { } activeFirstTs &&
                    endTime.HasValue && activeFirstTs > endTime.Value + LoadPruneMargin)
                {
                    workingState.InBlock = false;
                    workingState.BlockLines.Clear();
                    AnchorStateAtActiveTail(workingState, cancellationToken);
                }
                else
                {
                    workingState.Offset = 0;
                    workingState.FileLength = 0;
                    workingState.Initialized = false;
                    workingState.PendingLineBuffer.Clear();
                    string? archiveError = workingState.ErrorText;

                    ReadSingleFileUnitsFromStart(
                        workingState,
                        parsedUnits,
                        chunkBytes,
                        flushIncompleteEofLine: false,
                        startTime,
                        endTime,
                        onProgress,
                        pinnedStream: null,
                        cancellationToken);
                    workingState.ErrorText ??= archiveError;
                    if (workingState.Initialized)
                    {
                        workingState.LoadedTotalBytes += workingState.FileLength;
                        workingState.LoadedFilesCount++;
                        onProgress?.Invoke();
                    }
                }
            }
            else if (workingState.LoadedFilesCount > 0 || (hasDateFilter && orderedEntries.Count > 0))
            {
                // Rotated backups exist while active file has not been recreated yet: anchor state to active file start
                AnchorMissingActiveStateAtZero(workingState);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        units.AddRange(parsedUnits);
        CommitTailState(state, workingState);
    }

}
