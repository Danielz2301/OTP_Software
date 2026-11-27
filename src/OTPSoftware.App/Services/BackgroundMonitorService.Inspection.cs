using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.App.Services;

public sealed partial class BackgroundMonitorService
{
    private readonly Lock _cameraLifecycleLock = new();
    private long _cameraSessionId;

    /// <summary>
    /// Starts a PeriodicTimer loop (default 15000ms) that probes camera SMB endpoints in the background
    /// and marshals health statuses onto the UI thread via Application.Current.Dispatcher.InvokeAsync.
    /// </summary>
    public void StartCameraHealthPolling(
        Func<IReadOnlyList<CameraEndpointDescriptor>> endpointsProvider,
        Action<IReadOnlyList<CameraHealthStatus>> onHealthUpdated)
    {
        ArgumentNullException.ThrowIfNull(endpointsProvider);
        ArgumentNullException.ThrowIfNull(onHealthUpdated);

        lock (_cameraLifecycleLock)
        {
            if (_disposed) return;

            StopCameraHealthPollingLocked();

            long sessionId = Interlocked.Increment(ref _cameraSessionId);
            var cts = new CancellationTokenSource();
            var ct = cts.Token;
            int intervalMs = Math.Max(1000, _tuning.CameraHealthPollMs);
            var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
            _cameraLoopCts = cts;
            _cameraTimer = timer;

            _cameraLoopTask = RunCameraHealthLoopAsync(sessionId, cts, timer, endpointsProvider, onHealthUpdated, ct);
        }
    }

    private Task RunCameraHealthLoopAsync(
        long sessionId,
        CancellationTokenSource cts,
        PeriodicTimer timer,
        Func<IReadOnlyList<CameraEndpointDescriptor>> endpointsProvider,
        Action<IReadOnlyList<CameraHealthStatus>> onHealthUpdated,
        CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested &&
                       Volatile.Read(ref _cameraSessionId) == sessionId &&
                       await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _cameraSessionId) != sessionId)
                        break;

                    try
                    {
                        IReadOnlyList<CameraEndpointDescriptor> endpoints = [];
                        await InvokeOnUiThreadAsync(() =>
                        {
                            if (!ct.IsCancellationRequested && Volatile.Read(ref _cameraSessionId) == sessionId)
                            {
                                endpoints = endpointsProvider();
                            }
                        }).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || Volatile.Read(ref _cameraSessionId) != sessionId)
                            break;
                        if (endpoints.Count == 0) continue;

                        var statuses = await CheckCameraHealthAsync(endpoints, _tuning.CameraHealthTimeoutMs, ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || Volatile.Read(ref _cameraSessionId) != sessionId)
                            break;

                        await InvokeOnUiThreadAsync(() => onHealthUpdated(statuses)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _errorLogger.LogException(ex, "Periodic camera health probe failed");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Clean shutdown
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "CameraHealth PeriodicTimer loop faulted");
            }
            finally
            {
                lock (_cameraLifecycleLock)
                {
                    Interlocked.CompareExchange(ref _cameraTimer, null, timer);
                    Interlocked.CompareExchange(ref _cameraLoopCts, null, cts);
                }

                try { timer.Dispose(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        });
    }

    public void StopCameraHealthPolling()
    {
        lock (_cameraLifecycleLock)
        {
            try
            {
                StopCameraHealthPollingLocked();
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "StopCameraHealthPolling");
            }
        }
    }

    private void StopCameraHealthPollingLocked()
    {
        Interlocked.Increment(ref _cameraSessionId);
        CancelCtsOnly(ref _cameraLoopCts);
        Interlocked.Exchange(ref _cameraTimer, null);
        _cameraLoopTask = null;
    }

    /// <summary>
    /// Checks camera SMB endpoint reachability asynchronously without blocking the UI thread.
    /// </summary>
    public async Task<IReadOnlyList<CameraHealthStatus>> CheckCameraHealthAsync(
        IReadOnlyList<CameraEndpointDescriptor> endpoints,
        int timeoutMs = 0,
        CancellationToken cancellationToken = default)
    {
        if (endpoints is null || endpoints.Count == 0)
            return [];

        int effectiveTimeout = timeoutMs > 0 ? timeoutMs : _tuning.CameraHealthTimeoutMs;
        try
        {
            return await _cameraImageService
                .CheckCameraEndpointsHealthAsync(endpoints, effectiveTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "CheckCameraHealthAsync");
            return [];
        }
    }

    private FileSystemWatcher TryCreateWatcherBounded(string dir, string filter, CancellationToken sessionCt)
    {
        Task<FileSystemWatcher> createTask = Task.Run(() =>
            WatcherFactory is not null
                ? WatcherFactory(dir, filter)
                : new FileSystemWatcher(dir, filter)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                    InternalBufferSize = 65536,
                    EnableRaisingEvents = true
                });

        int timeoutMs = WatcherCreateTimeoutMs > 0
            ? WatcherCreateTimeoutMs
            : Math.Max(_tuning.LogHostTimeoutMs * 2, 2500);

        try
        {
            return createTask.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), sessionCt).GetAwaiter().GetResult();
        }
        catch
        {
            _ = createTask.ContinueWith(
                static t =>
                {
                    if (t.IsCompletedSuccessfully)
                    {
                        try { t.Result.Dispose(); } catch { }
                    }
                    else
                    {
                        _ = t.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>
    /// Searches configured camera SMB roots for a panel's inspection image folder with a timeout (default 30s),
    /// prioritizing an optional <paramref name="cameraLogPath"/> from UnLoad_1.log and falling back to date folders.
    /// </summary>
    public async Task<IReadOnlyList<PanelImageSearchResult>> FindPanelImagesAsync(
        IReadOnlyList<PanelImageSearchTarget> targets,
        string panelName,
        DateTime? timestamp,
        int timeoutSec = 0,
        CancellationToken cancellationToken = default,
        string? cameraLogPath = null)
    {
        if (targets is null || targets.Count == 0)
            return [];

        int effectiveTimeoutSec = timeoutSec > 0 ? timeoutSec : _tuning.ImageSearchTimeoutSec;
        using var cts = CreateLinkedCtsSafe(cancellationToken);
        if (effectiveTimeoutSec > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
        }
        var token = cts.Token;

        var tasks = targets.Select(async tgt =>
        {
            string root = tgt.Path;
            try
            {
                token.ThrowIfCancellationRequested();

                bool reachable = await _cameraImageService
                    .TestHostReachableAsync(root, _tuning.ImageHostTimeoutMs, token)
                    .ConfigureAwait(false);

                if (!reachable)
                {
                    return new PanelImageSearchResult(tgt.Side, root, Offline: true, DirectoryPath: null, IsFallback: false);
                }

                string? found = await FindPanelImageFolderWithTimeoutAsync(root, panelName, tgt.Code, timestamp, cameraLogPath, token)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(found))
                {
                    return new PanelImageSearchResult(tgt.Side, root, Offline: false, DirectoryPath: found, IsFallback: false);
                }

                string? fallbackDir = null;
                if (timestamp.HasValue && timestamp.Value != DateTime.MinValue)
                {
                    var ts = timestamp.Value;
                    string[] candidates =
                    [
                        Path.Combine(root, ts.ToString("yyyyMM", CultureInfo.InvariantCulture), ts.ToString("dd", CultureInfo.InvariantCulture)),
                        Path.Combine(root, ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                        Path.Combine(root, ts.ToString("yyyyMM", CultureInfo.InvariantCulture)),
                        Path.Combine(root, ts.ToString("yyyy-MM", CultureInfo.InvariantCulture))
                    ];

                    Task<string?> probeFallbackTask = Task.Run(() =>
                    {
                        foreach (var cand in candidates)
                        {
                            token.ThrowIfCancellationRequested();
                            if (SecurityPathValidator.IsPathWithinOrEqualRoot(root, cand) &&
                                (!SecurityPathValidator.IsUncLikePath(cand) || SecurityPathValidator.IsTrustedFactoryPath(cand, [root])) &&
                                Directory.Exists(cand))
                            {
                                return cand;
                            }
                        }

                        return null;
                    }, token);

                    try
                    {
                        fallbackDir = await probeFallbackTask.WaitAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        ObserveFaultedTask(probeFallbackTask);
                        if (SecurityPathValidator.IsUncLikePath(root))
                        {
                            _cameraImageService.MarkHostUnreachable(root);
                        }
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        ObserveFaultedTask(probeFallbackTask);
                        throw;
                    }
                }

                return new PanelImageSearchResult(
                    tgt.Side,
                    root,
                    Offline: false,
                    DirectoryPath: fallbackDir,
                    IsFallback: fallbackDir is not null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (SecurityPathValidator.IsUncLikePath(root))
                {
                    _cameraImageService.MarkHostUnreachable(root);
                }
                string timeoutMsg = $"Operation timed out ({effectiveTimeoutSec}s)";
                _errorLogger.LogDiagnostic($"Image search timed out for panel '{panelName}' side '{tgt.Side}' after {effectiveTimeoutSec}s.");
                return new PanelImageSearchResult(tgt.Side, root, Offline: false, DirectoryPath: null, IsFallback: false, Error: timeoutMsg);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, $"FindPanelImagesAsync[{tgt.Side}:{root}]");
                return new PanelImageSearchResult(tgt.Side, root, Offline: false, DirectoryPath: null, IsFallback: false, Error: ex.Message);
            }
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<string?> FindPanelImageFolderWithTimeoutAsync(
        string root,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        string? cameraLogPath,
        CancellationToken timeoutToken)
    {
        Task<string?> findTask = _cameraImageService.FindPanelImageFolderAsync(
            root,
            panelName,
            sideCode,
            timestamp,
            preferredFolderPath: cameraLogPath,
            skipHostCheck: true,
            cancellationToken: timeoutToken);

        try
        {
            return await findTask.WaitAsync(timeoutToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ObserveFaultedTask(findTask);
            throw;
        }
    }

    /// <summary>
    /// Searches cached UnLoad_1.log MES payloads first, then falls back to candidate MES_1.log paths in the background
    /// with reachability checks and timeout.
    /// </summary>
    public async Task<MesDetailSearchResult> FindMesDetailsAsync(
        IEnumerable<string> candidatePaths,
        string panelName,
        int timeoutSec = 0,
        CancellationToken cancellationToken = default,
        string? machine = null)
    {
        // Fast path: check cached UnLoad_1.log MES details first even when MES_1.log is unconfigured or offline
        if (!string.IsNullOrWhiteSpace(panelName))
        {
            var cachedUnload = _mesDetailService.GetCachedUnloadMesDetails(panelName, machine);
            if (cachedUnload.Count > 0)
            {
                string cachedSource = !string.IsNullOrWhiteSpace(cachedUnload[0].SourceFile)
                    ? cachedUnload[0].SourceFile
                    : "UnLoad_1.log";
                return new MesDetailSearchResult(
                    cachedSource,
                    FoundFile: true,
                    Unreachable: false,
                    Details: cachedUnload);
            }
        }

        int effectiveTimeoutSec = timeoutSec > 0 ? timeoutSec : _tuning.ImageSearchTimeoutSec;
        using var cts = CreateLinkedCtsSafe(cancellationToken);
        if (effectiveTimeoutSec > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
        }
        var token = cts.Token;

        var flatCandidates = new List<string>();
        if (candidatePaths is not null)
        {
            foreach (var cand in candidatePaths)
            {
                if (string.IsNullOrWhiteSpace(cand)) continue;
                var parts = JoinedPathSplitRegex().Split(cand);
                foreach (var p in parts)
                {
                    string trimmed = p.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed) &&
                        !flatCandidates.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    {
                        flatCandidates.Add(trimmed);
                    }
                }
            }
        }

        string? activeUncPath = null;
        Task<MesDetailSearchResult>? searchTask = null;
        try
        {
            searchTask = Task.Run(async () =>
            {
                string resolvedPath = string.Empty;
                bool unreachable = false;

                foreach (var c in flatCandidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(c)) continue;

                    if (!IsTrustedLogPathSafe(c))
                    {
                        _errorLogger.LogDiagnostic($"Rejected untrusted MES log path for panel '{panelName}': '{c}'.");
                        unreachable = true;
                        continue;
                    }

                    bool isUnc = SecurityPathValidator.IsUncLikePath(c);
                    Volatile.Write(ref activeUncPath, isUnc ? c : null);

                    if (isUnc)
                    {
                        bool reachable = await _cameraImageService
                            .TestHostReachableAsync(c, _tuning.LogHostTimeoutMs, token)
                            .ConfigureAwait(false);
                        if (!reachable)
                        {
                            unreachable = true;
                            continue;
                        }
                    }

                    if (File.Exists(c))
                    {
                        resolvedPath = c;
                        unreachable = false;
                        break;
                    }

                    var resolvedFamily = LogFileFamilyHelper.ResolveLogFileFamily(
                        c,
                        maxRotatedFiles: 5,
                        includeFirstTimestamps: false,
                        cancellationToken: token);
                    if (resolvedFamily is { NewestToOldest.Count: > 0 })
                    {
                        resolvedPath = c;
                        unreachable = false;
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(resolvedPath))
                {
                    return new MesDetailSearchResult(
                        string.Join("\n", flatCandidates),
                        FoundFile: false,
                        Unreachable: unreachable,
                        Details: []);
                }

                Volatile.Write(ref activeUncPath, SecurityPathValidator.IsUncLikePath(resolvedPath) ? resolvedPath : null);
                var details = _mesDetailService.FindMesPanelDetails(
                    resolvedPath,
                    panelName,
                    machine: machine,
                    cancellationToken: token);
                Volatile.Write(ref activeUncPath, null);
                string actualPath = details.Count > 0 && !string.IsNullOrWhiteSpace(details[0].SourceFile)
                    ? details[0].SourceFile
                    : resolvedPath;

                return new MesDetailSearchResult(
                    actualPath,
                    FoundFile: true,
                    Unreachable: false,
                    Details: details);
            }, token);

            return await searchTask.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (searchTask is not null) ObserveFaultedTask(searchTask);
            if (Volatile.Read(ref activeUncPath) is { } unc)
            {
                _cameraImageService.MarkHostUnreachable(unc);
            }
            string msg = $"Operation timed out ({effectiveTimeoutSec}s)";
            _errorLogger.LogDiagnostic($"MES search timed out for panel '{panelName}' after {effectiveTimeoutSec}s.");
            return new MesDetailSearchResult(
                string.Join("\n", flatCandidates),
                FoundFile: false,
                Unreachable: true,
                Details: [],
                Error: msg);
        }
        catch (OperationCanceledException)
        {
            if (searchTask is not null) ObserveFaultedTask(searchTask);
            throw;
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, $"FindMesDetailsAsync[{panelName}]");
            return new MesDetailSearchResult(
                string.Join("\n", flatCandidates),
                FoundFile: false,
                Unreachable: false,
                Details: [],
                Error: ex.Message);
        }
    }

    public Task<IReadOnlyList<MesPanelDetailRecord>> ExtractRecentMesRecordsAsync(
        IEnumerable<string> candidatePaths,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (candidatePaths is null)
        {
            return Task.FromResult<IReadOnlyList<MesPanelDetailRecord>>([]);
        }

        var groups = new List<IReadOnlyList<string>>();
        foreach (string path in candidatePaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                groups.Add([path]);
            }
        }

        return ExtractRecentMesRecordsAsync(groups, timeoutSec, maxBytes, cancellationToken);
    }

    public Task<IReadOnlyList<MesPanelDetailRecord>> ExtractRecentMesRecordsAsync(
        IEnumerable<IReadOnlyList<string>> candidateGroups,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        ExtractRecentMesRecordsAsync(
            candidateGroups,
            startTime: null,
            endTime: null,
            timeoutSec: timeoutSec,
            maxBytes: maxBytes,
            cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<MesPanelDetailRecord>> ExtractRecentMesRecordsAsync(
        IEnumerable<IReadOnlyList<string>> candidateGroups,
        DateTime? startTime,
        DateTime? endTime,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        var result = await ExtractRecentMesRecordsDetailedAsync(
            candidateGroups,
            startTime,
            endTime,
            timeoutSec,
            maxBytes,
            cancellationToken).ConfigureAwait(false);
        return result.Records;
    }

    internal Task<SpcMesExtractResult> ExtractRecentMesRecordsDetailedAsync(
        IEnumerable<IReadOnlyList<string>> candidateGroups,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        ExtractRecentMesRecordsDetailedAsync(
            candidateGroups,
            startTime: null,
            endTime: null,
            timeoutSec: timeoutSec,
            maxBytes: maxBytes,
            cancellationToken: cancellationToken);

    internal async Task<SpcMesExtractResult> ExtractRecentMesRecordsDetailedAsync(
        IEnumerable<IReadOnlyList<string>> candidateGroups,
        DateTime? startTime,
        DateTime? endTime,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested)
        {
            return new SpcMesExtractResult([], Completed: false);
        }

        if (candidateGroups is null)
        {
            return new SpcMesExtractResult([], Completed: true);
        }

        if (startTime.HasValue && endTime.HasValue && startTime.Value > endTime.Value)
        {
            return new SpcMesExtractResult([], Completed: true);
        }

        bool hasDateWindow = startTime.HasValue || endTime.HasValue;

        var normalizedGroups = new List<IReadOnlyList<string>>();
        foreach (var group in candidateGroups)
        {
            if (group is null || group.Count == 0) continue;

            var expanded = new List<string>();
            foreach (var cand in group)
            {
                if (string.IsNullOrWhiteSpace(cand)) continue;
                var parts = JoinedPathSplitRegex().Split(cand);
                foreach (var p in parts)
                {
                    string trimmed = p.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed) &&
                        !expanded.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    {
                        expanded.Add(trimmed);
                    }
                }
            }

            if (expanded.Count > 0)
            {
                normalizedGroups.Add(expanded);
            }
        }

        if (normalizedGroups.Count == 0)
        {
            return new SpcMesExtractResult([], Completed: true);
        }

        int effectiveTimeoutSec = timeoutSec > 0 ? timeoutSec : _tuning.ImageSearchTimeoutSec;
        using var cts = CreateLinkedCtsSafe(cancellationToken);
        if (effectiveTimeoutSec > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
        }
        var token = cts.Token;

        string? activeUncPath = null;
        Task<IReadOnlyList<MesPanelDetailRecord>>? extractTask = null;
        try
        {
            extractTask = Task.Run(async () =>
            {
                var records = new List<MesPanelDetailRecord>();
                var extractedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var checkedMissingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var group in normalizedGroups)
                {
                    token.ThrowIfCancellationRequested();

                    foreach (var c in group)
                    {
                        token.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(c)) continue;

                        if (extractedPaths.Contains(c))
                        {
                            break;
                        }

                        if (checkedMissingPaths.Contains(c))
                        {
                            continue;
                        }

                        if (!IsTrustedLogPathSafe(c))
                        {
                            _errorLogger.LogDiagnostic($"Rejected untrusted bulk MES log path: '{c}'.");
                            checkedMissingPaths.Add(c);
                            continue;
                        }

                        bool isUnc = SecurityPathValidator.IsUncLikePath(c);
                        Volatile.Write(ref activeUncPath, isUnc ? c : null);

                        if (isUnc)
                        {
                            bool reachable = await _cameraImageService
                                .TestHostReachableAsync(c, _tuning.LogHostTimeoutMs, token)
                                .ConfigureAwait(false);
                            if (!reachable)
                            {
                                checkedMissingPaths.Add(c);
                                continue;
                            }
                        }

                        string activeLookupPath = LogFileFamilyHelper.ResolveActiveLogPath(c);
                        if (extractedPaths.Contains(activeLookupPath))
                        {
                            extractedPaths.Add(c);
                            break;
                        }

                        bool exists = File.Exists(activeLookupPath) || File.Exists(c);
                        if (!exists && hasDateWindow)
                        {
                            var probeFamily = LogFileFamilyHelper.ResolveLogFileFamily(
                                c,
                                maxRotatedFiles: 1,
                                includeFirstTimestamps: false,
                                cancellationToken: token);
                            exists = probeFamily is { OldestToNewest.Count: > 0 };
                        }

                        if (!exists)
                        {
                            checkedMissingPaths.Add(c);
                            continue;
                        }

                        extractedPaths.Add(c);
                        extractedPaths.Add(activeLookupPath);

                        var extracted = hasDateWindow
                            ? _mesDetailService.ExtractPanelRecordsInWindow(
                                c,
                                startTime,
                                endTime,
                                maxRotatedFiles: 15,
                                maxBytes: maxBytes,
                                cancellationToken: token)
                            : _mesDetailService.ExtractRecentPanelRecords(c, maxBytes, token);
                        Volatile.Write(ref activeUncPath, null);
                        if (extracted.Count > 0)
                        {
                            records.AddRange(extracted);
                        }

                        break;
                    }
                }

                return (IReadOnlyList<MesPanelDetailRecord>)records;
            }, token);

            IReadOnlyList<MesPanelDetailRecord> combined = await extractTask.WaitAsync(token).ConfigureAwait(false);
            return new SpcMesExtractResult(combined, Completed: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AwaitCooperativeCancelAsync(extractTask).ConfigureAwait(false);
            return new SpcMesExtractResult([], Completed: false);
        }
        catch (OperationCanceledException)
        {
            if (extractTask is not null) ObserveFaultedTask(extractTask);
            if (Volatile.Read(ref activeUncPath) is { } unc)
            {
                _cameraImageService.MarkHostUnreachable(unc);
            }
            _errorLogger.LogDiagnostic($"Bulk MES extraction timed out after {effectiveTimeoutSec}s.");
            return new SpcMesExtractResult([], Completed: false);
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "ExtractRecentMesRecordsAsync");
            return new SpcMesExtractResult([], Completed: false);
        }
    }

    private static async Task AwaitCooperativeCancelAsync(Task? task)
    {
        if (task is null)
            return;

        if (!task.IsCompleted)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
            }
            catch
            {
                ObserveFaultedTask(task);
            }
        }
        else
        {
            ObserveFaultedTask(task);
        }
    }

    public void StopPendingTailJobs()
    {
        try
        {
            Interlocked.Increment(ref _unloadLoadGeneration);
            CancelCtsOnly(ref _tailJobCts);
            CancelCtsOnly(ref _unloadJobCts);
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "StopPendingTailJobs");
        }
    }

    private static CancellationTokenSource CreateLinkedCtsSafe(CancellationToken externalToken)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        }
        catch (ObjectDisposedException)
        {
            var canceled = new CancellationTokenSource();
            canceled.Cancel();
            return canceled;
        }
    }

    private static void CancelCtsOnly(ref CancellationTokenSource? cts)
    {
        var local = Interlocked.Exchange(ref cts, null);
        if (local is null)
            return;

        try
        {
            local.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static bool IsUncLikePath(string? path) =>
        SecurityPathValidator.IsUncLikePath(path);

    public static bool IsTrustedFactoryPath(string? path, IEnumerable<string>? allowedRoots = null) =>
        SecurityPathValidator.IsTrustedFactoryPath(path, allowedRoots);

    public static bool IsPathWithinOrEqualRoot(string? root, string? candidatePath) =>
        SecurityPathValidator.IsPathWithinOrEqualRoot(root, candidatePath);

    public void StopAll()
    {
        StopPendingTailJobs();
        StopRealtimePolling();
        StopCameraHealthPolling();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAll();
    }
}
