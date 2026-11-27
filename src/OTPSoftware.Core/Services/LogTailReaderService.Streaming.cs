using System.Buffers;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

public sealed partial class LogTailReaderService
{
    public void ReadLogFamilyLinesFromStart(
        LogTailState state,
        Action<IReadOnlyList<string>, string> onChunkLines,
        long chunkBytes = 4 * 1024 * 1024,
        Action? onProgress = null,
        CancellationToken cancellationToken = default) =>
        ReadLogFamilyLinesFromStart(
            state,
            onChunkLines,
            chunkBytes,
            startTime: null,
            endTime: null,
            utf8LineContainsFilter: ReadOnlyMemory<byte>.Empty,
            onProgress: onProgress,
            cancellationToken: cancellationToken);

    public void ReadLogFamilyLinesFromStart(
        LogTailState state,
        Action<IReadOnlyList<string>, string> onChunkLines,
        long chunkBytes,
        DateTime? startTime,
        DateTime? endTime,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        Action? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(onChunkLines);
        cancellationToken.ThrowIfCancellationRequested();

        var workingState = new LogTailState
        {
            Path = state.Path,
            Source = state.Source,
            NextIndex = state.NextIndex
        };

        var family = LogFileFamilyHelper.ResolveLogFileFamily(
            workingState.Path,
            maxRotatedFiles: null,
            includeFirstTimestamps: true,
            cancellationToken: cancellationToken);
        if (family is not null && !string.IsNullOrEmpty(family.Identity.ActiveFilePath))
        {
            workingState.Path = family.Identity.ActiveFilePath;
        }

        var orderedEntries = family?.OldestToNewest ?? [];
        if (orderedEntries.Count == 0)
        {
            ReadSingleFileLinesFromStart(
                workingState,
                chunkBytes,
                flushIncompleteEofLine: false,
                onChunkLines,
                utf8LineContainsFilter,
                onProgress,
                pinnedStream: null,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (workingState.Initialized && string.IsNullOrEmpty(workingState.ErrorText))
            {
                workingState.LoadedTotalBytes += workingState.FileLength;
                workingState.LoadedFilesCount++;
                onProgress?.Invoke();
            }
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
                            ShouldReadEntryForTimeWindow(entries, idx, hasMonotonicTimestamps, startTime, endTime, UnloadPruneMargin);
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
                        Source = workingState.Source
                    };

                    ReadSingleFileLinesFromStart(
                        archiveState,
                        chunkBytes,
                        flushIncompleteEofLine: true,
                        onChunkLines,
                        utf8LineContainsFilter,
                        onProgress,
                        pinnedStream: pinned.Stream,
                        cancellationToken);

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

                        ReadSingleFileLinesFromStart(
                            workingState,
                            chunkBytes,
                            flushIncompleteEofLine: false,
                            onChunkLines,
                            utf8LineContainsFilter,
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
                    endTime.HasValue && activeFirstTs > endTime.Value + UnloadPruneMargin)
                {
                    AnchorStateAtActiveTail(workingState, cancellationToken);
                }
                else
                {
                    workingState.Offset = 0;
                    workingState.FileLength = 0;
                    workingState.Initialized = false;
                    workingState.PendingLineBuffer.Clear();
                    string? archiveError = workingState.ErrorText;

                    ReadSingleFileLinesFromStart(
                        workingState,
                        chunkBytes,
                        flushIncompleteEofLine: false,
                        onChunkLines,
                        utf8LineContainsFilter,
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
                AnchorMissingActiveStateAtZero(workingState);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        CommitTailState(state, workingState);
    }

    private static void ResetSafeCheckpoint(LogTailState state)
    {
        state.SafeCheckpointOffset = 0;
        state.SafeCheckpointTailSampleLength = 0;
        state.SafeCheckpointTailFingerprint = 0;
    }

    private static void AnchorMissingActiveStateAtZero(LogTailState state)
    {
        state.Offset = 0;
        state.FileLength = 0;
        state.HeadSampleLength = 0;
        state.HeadFingerprint = 0;
        state.FirstLineFingerprint = string.Empty;
        state.TailSampleLength = 0;
        state.TailFingerprint = 0;
        ResetSafeCheckpoint(state);
        state.CreationUtc = null;
        state.PendingLineBuffer.Clear();
        state.InBlock = false;
        state.BlockLines.Clear();
        state.Initialized = true;
    }

    private static List<PinnedFamilyEntry> OpenPinnedFamilyEntries(
        string logPath,
        LogFileFamily initialFamily,
        Func<IReadOnlyList<LogFileFamilyEntry>, bool[]> computeShouldRead,
        CancellationToken cancellationToken,
        out LogFileFamily? resolvedFamily)
    {
        resolvedFamily = initialFamily;
        var entries = initialFamily.OldestToNewest;

        if (entries.Count > MaxPinnedFamilyHandles)
        {
            bool[] flags = computeShouldRead(entries);
            var unpinned = new List<PinnedFamilyEntry>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                unpinned.Add(new PinnedFamilyEntry(entries[i], flags[i], Stream: null, OpenError: null));
            }
            return unpinned;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                var reResolved = LogFileFamilyHelper.ResolveLogFileFamily(
                    logPath,
                    includeFirstTimestamps: true,
                    cancellationToken: cancellationToken);
                if (reResolved is not null)
                {
                    resolvedFamily = reResolved;
                    entries = reResolved.OldestToNewest;
                }
            }

            bool[] shouldReadFlags = computeShouldRead(entries);
            var pinned = new PinnedFamilyEntry[entries.Count];
            var seenIdentities = new HashSet<(int HeadLen, ulong HeadFp, string FirstLine, DateTime CreationUtc)>();
            bool rotationCollisionDetected = false;

            try
            {
                // Open newest -> oldest so an active-to-.1 rename keeps existing handle pinned cleanly,
                // and any rename racing between two opens surfaces as a duplicate fingerprint to trigger 1 retry.
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = entries[i];
                    if (!shouldReadFlags[i])
                    {
                        pinned[i] = new PinnedFamilyEntry(entry, ShouldRead: false, Stream: null, OpenError: null);
                        continue;
                    }

                    FileStream? fs = null;
                    try
                    {
                        fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                            entry.Path,
                            FileShare.ReadWrite | FileShare.Delete,
                            4096,
                            FileOptions.SequentialScan,
                            cancellationToken: cancellationToken);

                        if (attempt == 0)
                        {
                            long len = fs.Length;
                            ProbeHeadSampleAndFirstLine(
                                fs,
                                len,
                                HeadFingerprintBytes,
                                includeFirstLine: true,
                                out int headLen,
                                out ulong headFp,
                                out string firstLine);
                            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
                            if (headLen > 0 && !seenIdentities.Add((headLen, headFp, firstLine, created)))
                            {
                                rotationCollisionDetected = true;
                                fs.Dispose();
                                fs = null;
                                break;
                            }
                            fs.Seek(0, SeekOrigin.Begin);
                        }

                        pinned[i] = new PinnedFamilyEntry(entry, ShouldRead: true, Stream: fs, OpenError: null);
                        fs = null;
                    }
                    catch (OperationCanceledException)
                    {
                        fs?.Dispose();
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        fs?.Dispose();
                        pinned[i] = new PinnedFamilyEntry(entry, ShouldRead: true, Stream: null, OpenError: ex.Message);
                    }
                }

                if (!rotationCollisionDetected)
                {
                    return [.. pinned];
                }

                DisposePinnedFamilyEntries(pinned);
            }
            catch
            {
                DisposePinnedFamilyEntries(pinned);
                throw;
            }
        }

        return [];
    }

    private static void DisposePinnedFamilyEntries(IEnumerable<PinnedFamilyEntry?>? entries)
    {
        if (entries is null)
            return;

        foreach (var entry in entries)
        {
            entry?.Stream?.Dispose();
        }
    }

    private static void CommitTailState(LogTailState target, LogTailState source) =>
        target.CopyFrom(source);

    private void ReadSingleFileUnitsFromStart(
        LogTailState state,
        List<UnitRecord> units,
        long chunkBytes,
        bool flushIncompleteEofLine,
        DateTime? startTime = null,
        DateTime? endTime = null,
        Action? onProgress = null,
        FileStream? pinnedStream = null,
        CancellationToken cancellationToken = default)
    {
        state.ErrorText = null;
        state.Rotated = false;
        state.DrainedFilesCount = 0;

        bool filterByTime = startTime.HasValue || endTime.HasValue;
        var lines = new List<string>();
        var unitFilter = Utf8UnitLineFilter.Create(_parser is LogParserService, state);
        var chunkUnits = filterByTime ? new List<UnitRecord>() : null;
        int unitsStartCount = units.Count;
        long lineBatchBytes = chunkBytes > 0 ? Math.Min(chunkBytes, 512L * 1024L) : 512L * 1024L;

        FileStream? ownedStream = null;
        try
        {
            FileStream fs = pinnedStream ?? (ownedStream = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                state.Path,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken));
            if (fs.Position != 0)
            {
                fs.Seek(0, SeekOrigin.Begin);
            }

            long initialLength = fs.Length;
            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
            long offset = 0;
            int guardHeadLen = (int)Math.Min(initialLength, (long)HeadFingerprintBytes);
            ulong guardHeadFp = guardHeadLen > 0 ? ComputeRegionFingerprint(fs, 0, guardHeadLen) : 0UL;
            long nextHeadGuardVerifyOffset = HeadGuardVerifyIntervalBytes;

            void ResetForTruncationOrOverwrite(long currentLen)
            {
                if (units.Count > unitsStartCount)
                {
                    units.RemoveRange(unitsStartCount, units.Count - unitsStartCount);
                }
                state.PendingLineBuffer.Clear();
                state.InBlock = false;
                state.BlockLines.Clear();
                unitFilter.ResetBlock();
                unitFilter.SafeOffset = 0;
                state.Offset = 0;
                ResetSafeCheckpoint(state);
                state.FileLength = currentLen;
                state.Initialized = false;
                state.ErrorText = "Log file was truncated or overwritten while reading.";
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                long currentLength = fs.Length;
                if (offset > 0)
                {
                    bool truncated = currentLength < offset;
                    bool headChanged = false;
                    if (!truncated && guardHeadLen > 0 && offset >= nextHeadGuardVerifyOffset)
                    {
                        headChanged = ComputeRegionFingerprint(fs, 0, guardHeadLen) != guardHeadFp;
                        nextHeadGuardVerifyOffset = offset + HeadGuardVerifyIntervalBytes;
                    }

                    if (truncated || headChanged)
                    {
                        ResetForTruncationOrOverwrite(currentLength);
                        return;
                    }
                }

                if (offset >= currentLength)
                {
                    break;
                }

                lines.Clear();
                long before = offset;
                offset = ReadStreamLines(
                    fs,
                    offset,
                    currentLength,
                    lineBatchBytes,
                    state.PendingLineBuffer,
                    lines,
                    ref unitFilter,
                    flushIncompleteEofLine: flushIncompleteEofLine,
                    cancellationToken: cancellationToken);

                if (lines.Count > 0)
                {
                    if (chunkUnits is not null)
                    {
                        chunkUnits.Clear();
                        ConvertLogLinesToUnitsCore(state, lines, chunkUnits, cancellationToken);
                        foreach (var u in chunkUnits)
                        {
                            if (MatchesLoadTimeWindow(u, startTime, endTime))
                            {
                                units.Add(u);
                            }
                        }
                    }
                    else
                    {
                        ConvertLogLinesToUnitsCore(state, lines, units, cancellationToken);
                    }
                }

                if (offset > before)
                {
                    onProgress?.Invoke();
                }
                else
                {
                    break;
                }
            }

            long finalLength = fs.Length;
            if (offset > 0 &&
                (finalLength < offset || (guardHeadLen > 0 && ComputeRegionFingerprint(fs, 0, guardHeadLen) != guardHeadFp)))
            {
                ResetForTruncationOrOverwrite(finalLength);
                return;
            }

            state.SafeCheckpointOffset = !flushIncompleteEofLine
                ? unitFilter.ResolveSafeCheckpointOffset(offset, state.PendingLineBuffer)
                : 0;
            CaptureFingerprints(fs, finalLength, offset, state);
            state.Offset = offset;
            state.FileLength = finalLength;
            state.CreationUtc = created;
            state.Initialized = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (units.Count > unitsStartCount)
            {
                units.RemoveRange(unitsStartCount, units.Count - unitsStartCount);
            }
            state.Initialized = false;
            state.ErrorText = ex.Message;
        }
        finally
        {
            ownedStream?.Dispose();
        }
    }

    private static void ReadSingleFileLinesFromStart(
        LogTailState state,
        long chunkBytes,
        bool flushIncompleteEofLine,
        Action<IReadOnlyList<string>, string> onChunkLines,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        Action? onProgress,
        FileStream? pinnedStream,
        CancellationToken cancellationToken)
    {
        state.ErrorText = null;
        state.Rotated = false;
        state.DrainedFilesCount = 0;

        var lines = new List<string>();
        var lineFilter = Utf8UnitLineFilter.CreateLineContainsFilter(utf8LineContainsFilter);
        long lineBatchBytes = chunkBytes > 0 ? chunkBytes : 4L * 1024L * 1024L;

        FileStream? ownedStream = null;
        try
        {
            FileStream fs = pinnedStream ?? (ownedStream = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                state.Path,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken));
            if (fs.Position != 0)
            {
                fs.Seek(0, SeekOrigin.Begin);
            }

            long initialLength = fs.Length;
            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
            long offset = 0;
            int guardHeadLen = (int)Math.Min(initialLength, (long)HeadFingerprintBytes);
            ulong guardHeadFp = guardHeadLen > 0 ? ComputeRegionFingerprint(fs, 0, guardHeadLen) : 0UL;
            long nextHeadGuardVerifyOffset = HeadGuardVerifyIntervalBytes;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                long currentLength = fs.Length;
                if (offset > 0)
                {
                    bool truncated = currentLength < offset;
                    bool headChanged = false;
                    if (!truncated && guardHeadLen > 0 && offset >= nextHeadGuardVerifyOffset)
                    {
                        headChanged = ComputeRegionFingerprint(fs, 0, guardHeadLen) != guardHeadFp;
                        nextHeadGuardVerifyOffset = offset + HeadGuardVerifyIntervalBytes;
                    }

                    if (truncated || headChanged)
                    {
                        state.PendingLineBuffer.Clear();
                        state.Offset = 0;
                        ResetSafeCheckpoint(state);
                        state.FileLength = currentLength;
                        state.Initialized = false;
                        state.ErrorText = "Log file was truncated or overwritten while reading.";
                        return;
                    }
                }

                if (offset >= currentLength)
                {
                    break;
                }

                lines.Clear();
                long before = offset;
                offset = ReadStreamLines(
                    fs,
                    offset,
                    currentLength,
                    lineBatchBytes,
                    state.PendingLineBuffer,
                    lines,
                    ref lineFilter,
                    flushIncompleteEofLine: flushIncompleteEofLine,
                    cancellationToken: cancellationToken);

                if (lines.Count > 0)
                {
                    onChunkLines(lines, state.Path);
                }

                if (offset > before)
                {
                    onProgress?.Invoke();
                }
                else
                {
                    break;
                }
            }

            long finalLength = fs.Length;
            if (offset > 0 &&
                (finalLength < offset || (guardHeadLen > 0 && ComputeRegionFingerprint(fs, 0, guardHeadLen) != guardHeadFp)))
            {
                state.PendingLineBuffer.Clear();
                state.Offset = 0;
                ResetSafeCheckpoint(state);
                state.FileLength = finalLength;
                state.Initialized = false;
                state.ErrorText = "Log file was truncated or overwritten while reading.";
                return;
            }

            state.SafeCheckpointOffset = !flushIncompleteEofLine
                ? lineFilter.ResolveSafeCheckpointOffset(offset, state.PendingLineBuffer)
                : 0;
            CaptureFingerprints(fs, finalLength, offset, state);
            state.Offset = offset;
            state.FileLength = finalLength;
            state.CreationUtc = created;
            state.Initialized = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            state.Initialized = false;
            state.ErrorText = ex.Message;
        }
        finally
        {
            ownedStream?.Dispose();
        }
    }

    private static bool MatchesLoadTimeWindow(UnitRecord unit, DateTime? startTime, DateTime? endTime)
    {
        if (!startTime.HasValue && !endTime.HasValue)
            return true;

        if (unit.Timestamp is not { } ts)
            return false;

        if (startTime.HasValue && ts < startTime.Value)
            return false;

        if (endTime.HasValue && ts > endTime.Value)
            return false;

        return true;
    }

    private static bool HasMonotonicFirstTimestamps(IReadOnlyList<LogFileFamilyEntry> orderedEntries)
    {
        DateTime? prev = null;
        int timestampedCount = 0;
        foreach (var entry in orderedEntries)
        {
            if (entry.FirstLogTimestamp is not { } ts)
            {
                // Require timestamps on all non-empty archives before relying on file-level skipping
                if (entry.RotationIndex > 0 && entry.Length > 0)
                    return false;
                continue;
            }

            timestampedCount++;
            if (prev.HasValue && ts < prev.Value)
                return false;

            prev = ts;
        }

        return timestampedCount > 0;
    }

    private static bool ShouldReadEntryForTimeWindow(
        IReadOnlyList<LogFileFamilyEntry> orderedEntries,
        int index,
        bool hasMonotonicTimestamps,
        DateTime? startTime,
        DateTime? endTime,
        TimeSpan? pruneMargin = null)
    {
        if (!hasMonotonicTimestamps)
            return true;

        TimeSpan effectiveMargin = pruneMargin ?? LoadPruneMargin;
        var entry = orderedEntries[index];
        if (endTime.HasValue &&
            entry.FirstLogTimestamp is { } firstTs &&
            firstTs > endTime.Value + effectiveMargin)
        {
            return false;
        }

        if (startTime.HasValue &&
            index + 1 < orderedEntries.Count &&
            orderedEntries[index + 1].FirstLogTimestamp is { } nextFirstTs &&
            nextFirstTs < startTime.Value - effectiveMargin)
        {
            return false;
        }

        return true;
    }

    private static void AnchorStateAtActiveTail(LogTailState state, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                state.Path,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken);
            long length = fs.Length;
            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
            long offset = AlignSkipOffsetToNewline(fs, length);
            state.SafeCheckpointOffset = offset;
            CaptureFingerprints(fs, length, offset, state);

            state.Offset = offset;
            state.FileLength = length;
            state.CreationUtc = created;
            state.PendingLineBuffer.Clear();
            state.Initialized = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            state.ErrorText = ex.Message;
        }
    }

    private static long AlignSkipOffsetToNewline(FileStream fs, long length)
    {
        long offset = length;
        int back = (int)Math.Min((long)AlignWindowBytes, length);
        if (back <= 0)
            return offset;

        fs.Seek(length - back, SeekOrigin.Begin);
        byte[] tailBuf = ArrayPool<byte>.Shared.Rent(back);
        try
        {
            int got = ReadExactUpTo(fs, tailBuf, back);
            if (got > 0)
            {
                int lf = Array.LastIndexOf(tailBuf, (byte)10, got - 1);
                if (lf >= 0)
                {
                    offset = (length - back) + lf + 1;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tailBuf);
        }

        return offset;
    }

    private static bool DetectFileRotated(FileStream fs, long length, DateTime created, LogTailState state)
    {
        long offset = state.Offset;
        if (length < offset)
            return true;

        if (state.CreationUtc.HasValue && created != state.CreationUtc.Value)
            return true;

        bool checkHeadFp = state.HeadSampleLength > 0 && length >= state.HeadSampleLength;
        bool checkFirstLine = !string.IsNullOrEmpty(state.FirstLineFingerprint);
        if (checkHeadFp || checkFirstLine)
        {
            int fpTargetLen = checkHeadFp ? state.HeadSampleLength : 0;
            ProbeHeadSampleAndFirstLine(
                fs,
                length,
                fpTargetLen,
                includeFirstLine: checkFirstLine,
                out int sampledLen,
                out ulong headFingerprint,
                out string currentFirstLine);

            if (checkHeadFp && sampledLen >= state.HeadSampleLength && headFingerprint != state.HeadFingerprint)
                return true;

            if (checkFirstLine &&
                !string.IsNullOrEmpty(currentFirstLine) &&
                !string.Equals(currentFirstLine, state.FirstLineFingerprint, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (state.TailSampleLength > 0 &&
            offset >= state.TailSampleLength &&
            length >= offset)
        {
            ulong tailFingerprint = ComputeRegionFingerprint(fs, offset - state.TailSampleLength, state.TailSampleLength);
            if (tailFingerprint != state.TailFingerprint)
                return true;
        }

        return false;
    }

    private static int DrainRotatedArchives(
        LogTailState state,
        List<string> lines,
        long previousOffset,
        int prevHeadLen,
        ulong prevHeadFp,
        string prevFirstLine,
        int prevTailLen,
        ulong prevTailFp,
        DateTime? prevCreationUtc,
        ref long remainingBytes,
        bool hasMaxBytes,
        ref Utf8UnitLineFilter unitFilter,
        CancellationToken cancellationToken,
        out bool drainCompleted,
        out bool hadTransientAccessError,
        out string? errorText)
    {
        drainCompleted = true;
        hadTransientAccessError = false;
        errorText = null;
        bool canMatchByCreationUtc = prevHeadLen <= 0 && previousOffset == 0 && prevCreationUtc.HasValue;
        if (prevHeadLen <= 0 && !canMatchByCreationUtc)
            return 0;

        cancellationToken.ThrowIfCancellationRequested();

        var family = LogFileFamilyHelper.ResolveLogFileFamily(
            state.Path,
            maxRotatedFiles: MaxPinnedFamilyHandles,
            includeFirstTimestamps: false,
            cancellationToken: cancellationToken);
        if (family is null || family.NewestToOldest.Count == 0)
            return 0;

        var archivedNewestFirst = family.NewestToOldest
            .Where(e => e.RotationIndex > 0)
            .ToList();

        if (archivedNewestFirst.Count == 0)
            return 0;

        var openedArchives = new List<(FileStream Stream, long Length, ulong HeadFp, int HeadLen, string FirstLine, DateTime CreationUtc)>();
        int matchedIdx = -1;
        string? probeError = null;

        try
        {
            for (int i = 0; i < archivedNewestFirst.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileStream? afs = null;
                try
                {
                    afs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                        archivedNewestFirst[i].Path,
                        FileShare.ReadWrite | FileShare.Delete,
                        4096,
                        FileOptions.SequentialScan,
                        cancellationToken: cancellationToken);

                    long archiveLength = afs.Length;
                    DateTime archiveCreatedUtc = File.GetCreationTimeUtc(afs.SafeFileHandle);
                    ProbeHeadSampleAndFirstLine(
                        afs,
                        archiveLength,
                        HeadFingerprintBytes,
                        includeFirstLine: true,
                        out int headLen,
                        out ulong headFp,
                        out string firstLine);

                    openedArchives.Add((afs, archiveLength, headFp, headLen, firstLine, archiveCreatedUtc));
                    afs = null; // Ownership transferred to openedArchives

                    var cur = openedArchives[^1];
                    if (MatchesOpenedRolloverSource(
                        cur.Stream,
                        cur.Length,
                        cur.HeadLen,
                        cur.HeadFp,
                        cur.FirstLine,
                        cur.CreationUtc,
                        previousOffset,
                        prevHeadLen,
                        prevHeadFp,
                        prevFirstLine,
                        prevTailLen,
                        prevTailFp,
                        prevCreationUtc))
                    {
                        matchedIdx = openedArchives.Count - 1;
                        break;
                    }
                }
                catch (FileNotFoundException)
                {
                    afs?.Dispose();
                }
                catch (DirectoryNotFoundException)
                {
                    afs?.Dispose();
                }
                catch (IOException ex)
                {
                    hadTransientAccessError = true;
                    probeError ??= ex.Message;
                    afs?.Dispose();
                }
                catch (UnauthorizedAccessException ex)
                {
                    hadTransientAccessError = true;
                    probeError ??= ex.Message;
                    afs?.Dispose();
                }
            }

            if (matchedIdx < 0)
            {
                errorText = probeError;
                if (hadTransientAccessError)
                {
                    drainCompleted = false;
                }
                return 0;
            }

            int drainedCount = 0;
            int linesBeforeDrain = lines.Count;
            int linesAfterCompleted = linesBeforeDrain;
            Utf8UnitLineFilter filterAfterCompleted = unitFilter;
            int lastCompletedIdx = -1;
            long lastCompletedLen = 0;
            var seenArchives = new HashSet<(int HeadLen, ulong HeadFp, string FirstLine, long Length)>();

            for (int idx = matchedIdx; idx >= 0; idx--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (archiveFs, initialLength, headFp, headLen, firstLine, archiveCreatedUtc) = openedArchives[idx];

                var identityKey = (headLen, headFp, firstLine, initialLength);
                if (!seenArchives.Add(identityKey))
                    continue;

                long startPos = idx == matchedIdx ? previousOffset : 0;
                if (idx != matchedIdx)
                {
                    state.PendingLineBuffer.Clear();
                }

                try
                {
                    long archiveLen = archiveFs.Length;
                    long endPos = startPos;
                    if (archiveLen > startPos)
                    {
                        long readLimit = hasMaxBytes ? remainingBytes : 0;
                        endPos = ReadStreamLines(
                            archiveFs,
                            startPos,
                            archiveLen,
                            readLimit,
                            state.PendingLineBuffer,
                            lines,
                            ref unitFilter,
                            flushIncompleteEofLine: true,
                            cancellationToken: cancellationToken);
                        if (hasMaxBytes)
                        {
                            remainingBytes = Math.Max(0, remainingBytes - Math.Max(0, endPos - startPos));
                        }
                    }

                    if (endPos < archiveLen || (idx > 0 && hasMaxBytes && remainingBytes <= 0))
                    {
                        drainedCount++;
                        // Mid-archive or multi-archive budget stop: anchor state here so next poll resumes cleanly.
                        ResetSafeCheckpoint(state);
                        CaptureFingerprints(archiveFs, archiveLen, endPos, state);
                        state.Offset = endPos;
                        state.FileLength = archiveLen;
                        state.CreationUtc = archiveCreatedUtc;
                        state.Initialized = true;
                        drainCompleted = false;
                        break;
                    }

                    drainedCount++;
                    lastCompletedIdx = idx;
                    lastCompletedLen = endPos;
                    linesAfterCompleted = lines.Count;
                    filterAfterCompleted = unitFilter;
                }
                catch (IOException ex)
                {
                    if (ex is not FileNotFoundException and not DirectoryNotFoundException)
                    {
                        hadTransientAccessError = true;
                    }
                    errorText ??= ex.Message;
                    drainCompleted = false;
                    if (drainedCount > 0 && lastCompletedIdx >= 0)
                    {
                        if (lines.Count > linesAfterCompleted)
                        {
                            lines.RemoveRange(linesAfterCompleted, lines.Count - linesAfterCompleted);
                        }
                        unitFilter = filterAfterCompleted;
                        state.PendingLineBuffer.Clear();
                        var completed = openedArchives[lastCompletedIdx];
                        ResetSafeCheckpoint(state);
                        CaptureFingerprints(completed.Stream, lastCompletedLen, lastCompletedLen, state);
                        state.Offset = lastCompletedLen;
                        state.FileLength = lastCompletedLen;
                        state.CreationUtc = completed.CreationUtc;
                        state.Initialized = true;
                    }
                    else if (lines.Count > linesBeforeDrain)
                    {
                        lines.RemoveRange(linesBeforeDrain, lines.Count - linesBeforeDrain);
                    }
                    break;
                }
                catch (UnauthorizedAccessException ex)
                {
                    hadTransientAccessError = true;
                    errorText ??= ex.Message;
                    drainCompleted = false;
                    if (drainedCount > 0 && lastCompletedIdx >= 0)
                    {
                        if (lines.Count > linesAfterCompleted)
                        {
                            lines.RemoveRange(linesAfterCompleted, lines.Count - linesAfterCompleted);
                        }
                        unitFilter = filterAfterCompleted;
                        state.PendingLineBuffer.Clear();
                        var completed = openedArchives[lastCompletedIdx];
                        ResetSafeCheckpoint(state);
                        CaptureFingerprints(completed.Stream, lastCompletedLen, lastCompletedLen, state);
                        state.Offset = lastCompletedLen;
                        state.FileLength = lastCompletedLen;
                        state.CreationUtc = completed.CreationUtc;
                        state.Initialized = true;
                    }
                    else if (lines.Count > linesBeforeDrain)
                    {
                        lines.RemoveRange(linesBeforeDrain, lines.Count - linesBeforeDrain);
                    }
                    break;
                }
            }

            return drainedCount;
        }
        finally
        {
            foreach (var item in openedArchives)
            {
                item.Stream.Dispose();
            }
        }
    }

    private static bool MatchesOpenedRolloverSource(
        FileStream afs,
        long archiveLength,
        int candidateHeadLen,
        ulong candidateHeadFp,
        string candidateFirstLine,
        DateTime archiveCreatedUtc,
        long previousOffset,
        int prevHeadLen,
        ulong prevHeadFp,
        string prevFirstLine,
        int prevTailLen,
        ulong prevTailFp,
        DateTime? prevCreationUtc)
    {
        if (prevHeadLen <= 0)
        {
            return previousOffset == 0 &&
                   prevCreationUtc.HasValue &&
                   archiveLength > 0 &&
                   archiveCreatedUtc == prevCreationUtc.Value;
        }

        if (archiveLength < previousOffset || archiveLength < prevHeadLen)
            return false;

        if (candidateHeadLen == prevHeadLen)
        {
            if (candidateHeadFp != prevHeadFp)
                return false;
        }
        else if (ComputeRegionFingerprint(afs, 0, prevHeadLen) != prevHeadFp)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(prevFirstLine) &&
            !string.Equals(candidateFirstLine, prevFirstLine, StringComparison.Ordinal))
        {
            return false;
        }

        if (prevTailLen > 0 && previousOffset >= prevTailLen)
        {
            if (ComputeRegionFingerprint(afs, previousOffset - prevTailLen, prevTailLen) != prevTailFp)
                return false;
        }

        return true;
    }
}
