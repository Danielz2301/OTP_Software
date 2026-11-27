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
    /// <summary>
    /// Starts a PeriodicTimer loop (default 2000ms) that polls machine OTP_1.log and optional UnLoad_1.log tails
    /// in parallel in the background and marshals completion callbacks onto the UI thread.
    /// </summary>
    public void StartRealtimePolling(
        Func<IReadOnlyList<LogTailState>> statesProvider,
        Action<IReadOnlyList<MachineTailReadResult>> onPollCompleted,
        Action? onSlowServerWarning = null,
        Action<Exception>? onPollError = null,
        Func<IReadOnlyList<LogTailState>>? unloadStatesProvider = null,
        Action<IReadOnlyList<MachineUnloadReadResult>>? onUnloadPollCompleted = null)
    {
        lock (_realtimeLifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            Task? priorLoopTask = StopRealtimePollingLocked();
            long sessionId = Interlocked.Increment(ref _realtimeSessionId);

            var cts = new CancellationTokenSource();
            var ct = cts.Token;
            int intervalMs = Math.Max(100, _tuning.RealtimePollMs);
            var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
            _realtimeLoopCts = cts;
            _realtimeTimer = timer;

            int pollBusyFlag = 0;
            int unloadPollBusyFlag = 0;
            long pollStartedUtcTicks = _timeProvider.GetUtcNow().UtcTicks;

            bool IsSessionActive() => !ct.IsCancellationRequested && Volatile.Read(ref _realtimeSessionId) == sessionId;

            async Task<IReadOnlyList<MachineUnloadReadResult>> RunUnloadPollGuardedAsync(IReadOnlyList<LogTailState> targetUnloadStates)
            {
                try
                {
                    return await PollUnloadTailSafeAsync(targetUnloadStates, ct).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Exchange(ref unloadPollBusyFlag, 0);
                }
            }

            async Task ExecutePollCycleAsync()
            {
                if (!IsSessionActive()) return;

                if (Interlocked.CompareExchange(ref pollBusyFlag, 1, 0) != 0)
                {
                    long startedTicks = Interlocked.Read(ref pollStartedUtcTicks);
                    double waitedSec = (_timeProvider.GetUtcNow().UtcDateTime - new DateTime(startedTicks, DateTimeKind.Utc)).TotalSeconds;
                    if (waitedSec > _tuning.SlowServerWarnSec && onSlowServerWarning is not null && IsSessionActive())
                    {
                        await InvokeOnUiThreadAsync(() =>
                        {
                            if (IsSessionActive())
                            {
                                onSlowServerWarning();
                            }
                        }).ConfigureAwait(false);
                    }
                    return;
                }

                Interlocked.Exchange(ref pollStartedUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
                try
                {
                    IReadOnlyList<LogTailState> states = [];
                    IReadOnlyList<LogTailState> unloadStates = [];
                    await InvokeOnUiThreadAsync(() =>
                    {
                        if (IsSessionActive())
                        {
                            states = statesProvider();
                            if (unloadStatesProvider is not null)
                            {
                                unloadStates = unloadStatesProvider();
                            }
                        }
                    }).ConfigureAwait(false);

                    if ((states.Count == 0 && unloadStates.Count == 0) || !IsSessionActive())
                        return;

                    IReadOnlyList<LogTailState> watcherStates = unloadStates.Count > 0
                        ? [.. states, .. unloadStates]
                        : states;
                    await SetupHybridWatchersAsync(watcherStates, ct).ConfigureAwait(false);
                    if (!IsSessionActive())
                        return;

                    Task<IReadOnlyList<MachineTailReadResult>> otpPollTask = states.Count > 0
                        ? PollMachinesTailAsync(states, timeoutSec: 30, ct)
                        : Task.FromResult<IReadOnlyList<MachineTailReadResult>>([]);

                    Task<IReadOnlyList<MachineUnloadReadResult>>? unloadPollTask = null;
                    if (unloadStates.Count > 0 && Interlocked.CompareExchange(ref unloadPollBusyFlag, 1, 0) == 0)
                    {
                        unloadPollTask = RunUnloadPollGuardedAsync(unloadStates);
                    }

                    var results = await otpPollTask.ConfigureAwait(false);
                    if (!IsSessionActive())
                        return;

                    IReadOnlyList<MachineUnloadReadResult> unloadResults = [];
                    if (unloadPollTask is not null)
                    {
                        int joinTimeoutMs = Math.Max(50, UnloadRealtimeJoinTimeoutMs);
                        try
                        {
                            unloadResults = await unloadPollTask
                                .WaitAsync(TimeSpan.FromMilliseconds(joinTimeoutMs), ct)
                                .ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            _errorLogger.LogDiagnostic($"Realtime UnLoad poll exceeded {joinTimeoutMs}ms join window; delivering OTP results without blocking.");
                            _ = unloadPollTask.ContinueWith(async t =>
                            {
                                try
                                {
                                    var lateResults = await t.ConfigureAwait(false);
                                    if (lateResults.Count > 0 && onUnloadPollCompleted is not null && IsSessionActive())
                                    {
                                        await InvokeOnUiThreadAsync(() =>
                                        {
                                            if (IsSessionActive())
                                            {
                                                onUnloadPollCompleted(lateResults);
                                            }
                                        }).ConfigureAwait(false);
                                    }
                                }
                                catch
                                {
                                }
                            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                    }

                    if (!IsSessionActive())
                        return;

                    await InvokeOnUiThreadAsync(() =>
                    {
                        if (IsSessionActive())
                        {
                            if (results.Count > 0)
                            {
                                onPollCompleted(results);
                            }
                            if (unloadResults.Count > 0 && onUnloadPollCompleted is not null)
                            {
                                onUnloadPollCompleted(unloadResults);
                            }
                        }
                    }).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected when stopping real-time mode
                }
                catch (Exception ex)
                {
                    _errorLogger.LogException(ex, "Realtime poll cycle failed");
                    if (onPollError is not null && IsSessionActive())
                    {
                        await InvokeOnUiThreadAsync(() =>
                        {
                            if (IsSessionActive())
                            {
                                onPollError(ex);
                            }
                        }).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref pollBusyFlag, 0);
                }
            }

            _triggerPollAsync = ExecutePollCycleAsync;

            try
            {
                var initialStates = statesProvider();
                var initialUnloadStates = unloadStatesProvider?.Invoke() ?? [];
                IReadOnlyList<LogTailState> initialWatchStates = initialUnloadStates.Count > 0
                    ? [.. initialStates, .. initialUnloadStates]
                    : initialStates;
                SetupHybridWatchers(initialWatchStates, allowRemoteOrUnc: false);
            }
            catch (Exception ex)
            {
                _errorLogger.LogDiagnostic($"Initial hybrid watcher setup failed: {ex.Message}");
            }

            _realtimeLoopTask = Task.Run(async () =>
            {
                try
                {
                    if (priorLoopTask is not null && !priorLoopTask.IsCompleted)
                    {
                        try
                        {
                            await priorLoopTask.WaitAsync(ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (priorLoopTask.IsCanceled || ct.IsCancellationRequested)
                        {
                            // Expected when stopping previous loop or restarting rapidly
                        }
                        catch (Exception ex)
                        {
                            _errorLogger.LogDiagnostic($"Previous realtime polling loop terminated with fault: {ex.Message}");
                        }
                    }

                    if (!IsSessionActive()) return;
                    await ExecutePollCycleAsync().ConfigureAwait(false);

                    while (IsSessionActive() && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    {
                        if (!IsSessionActive()) break;
                        await ExecutePollCycleAsync().ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Clean shutdown
                }
                catch (Exception ex)
                {
                    _errorLogger.LogException(ex, "Realtime PeriodicTimer loop faulted");
                }
                finally
                {
                    Interlocked.CompareExchange(ref _realtimeTimer, null, timer);
                    Interlocked.CompareExchange(ref _realtimeLoopCts, null, cts);
                    timer.Dispose();
                    cts.Dispose();
                }
            });
        }
    }

    private async Task<IReadOnlyList<MachineUnloadReadResult>> PollUnloadTailSafeAsync(
        IReadOnlyList<LogTailState> unloadStates,
        CancellationToken ct)
    {
        try
        {
            return await PollUnloadTailAsync(unloadStates, timeoutSec: 10, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception ex)
        {
            _errorLogger.LogDiagnostic($"Background UnLoad poll skipped: {ex.Message}");
            return [];
        }
    }

    private static (string Directory, string Filter)? ResolveWatcherTarget(string? statePath)
    {
        var identity = LogFileFamilyHelper.ParseFileFamilyIdentity(statePath);
        if (identity is null || string.IsNullOrWhiteSpace(identity.Directory))
            return null;

        return (identity.Directory, identity.WatcherFilter);
    }

    private async Task SetupHybridWatchersAsync(IReadOnlyList<LogTailState> states, CancellationToken cancellationToken)
    {
        if (states == null || states.Count == 0)
            return;

        var pending = new Dictionary<string, (string Directory, string Filter, string ProbePath)>(StringComparer.OrdinalIgnoreCase);
        DateTime nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        List<FileSystemWatcher>? staleWatchers;

        lock (_watcherLock)
        {
            if (_realtimeLoopCts is not { IsCancellationRequested: false })
                return;

            staleWatchers = CollectInactiveWatchersLocked();

            foreach (var state in states)
            {
                if (!IsTrustedLogPathSafe(state?.Path))
                    continue;

                var target = ResolveWatcherTarget(state?.Path);
                if (target is not var (dir, filter))
                    continue;

                string key = $"{dir}|{filter}";
                if (_watchersByKey.ContainsKey(key) || pending.ContainsKey(key))
                    continue;

                if (_watcherRetryAfterUtc.TryGetValue(key, out var retryAfter) && nowUtc < retryAfter)
                    continue;

                pending[key] = (dir, filter, state!.Path);
            }
        }

        DisposeWatcherInstances(staleWatchers);

        if (pending.Count == 0)
            return;

        var probeTasks = pending.Select(async kv =>
        {
            string key = kv.Key;
            var (dir, filter, probePath) = kv.Value;
            try
            {
                bool isUnc = SecurityPathValidator.IsUncLikePath(dir);
                if (isUnc)
                {
                    bool reachable = await _cameraImageService
                        .TestHostReachableAsync(probePath, _tuning.LogHostTimeoutMs, cancellationToken)
                        .ConfigureAwait(false);
                    if (!reachable)
                    {
                        return (Key: key, Directory: dir, Filter: filter, Ready: false, Canceled: false);
                    }
                }

                bool exists;
                if (isUnc)
                {
                    int timeoutMs = Math.Max(1500, _tuning.LogHostTimeoutMs);
                    var existsTask = Task.Run(() => Directory.Exists(dir), CancellationToken.None);
                    try
                    {
                        exists = await existsTask
                            .WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        ObserveFaultedTask(existsTask);
                        _cameraImageService.MarkHostUnreachable(probePath);
                        exists = false;
                    }
                    catch (OperationCanceledException)
                    {
                        ObserveFaultedTask(existsTask);
                        throw;
                    }
                }
                else
                {
                    exists = Directory.Exists(dir);
                }

                return (Key: key, Directory: dir, Filter: filter, Ready: exists, Canceled: false);
            }
            catch (OperationCanceledException)
            {
                return (Key: key, Directory: dir, Filter: filter, Ready: false, Canceled: true);
            }
            catch
            {
                return (Key: key, Directory: dir, Filter: filter, Ready: false, Canceled: false);
            }
        });

        var probeResults = await Task.WhenAll(probeTasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var candidates = new List<(string Directory, string Filter)>(probeResults.Length);
        DateTime nextRetryUtc = _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(WatcherRetryCooldownSec);

        lock (_watcherLock)
        {
            foreach (var res in probeResults)
            {
                if (res.Canceled)
                    continue;

                if (res.Ready)
                {
                    _watcherRetryAfterUtc.Remove(res.Key);
                    candidates.Add((res.Directory, res.Filter));
                }
                else
                {
                    _watcherRetryAfterUtc[res.Key] = nextRetryUtc;
                }
            }
        }

        RegisterWatchers(candidates);
    }

    internal static bool IsLocalFastDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || SecurityPathValidator.IsUncLikePath(dir))
            return false;

        string? root = Path.GetPathRoot(dir);
        if (string.IsNullOrWhiteSpace(root))
            return false;

        try
        {
            var driveType = new DriveInfo(root).DriveType;
            return driveType is DriveType.Fixed or DriveType.Ram;
        }
        catch
        {
            return false;
        }
    }

    private void SetupHybridWatchers(IReadOnlyList<LogTailState> states, bool allowRemoteOrUnc)
    {
        if (states == null || states.Count == 0)
            return;

        var candidates = new List<(string Directory, string Filter)>(states.Count);
        foreach (var state in states)
        {
            if (!IsTrustedLogPathSafe(state?.Path))
                continue;

            var target = ResolveWatcherTarget(state?.Path);
            if (target is not var (dir, filter))
                continue;

            try
            {
                if (!allowRemoteOrUnc && !IsLocalFastDirectory(dir))
                    continue;

                string key = $"{dir}|{filter}";
                lock (_watcherLock)
                {
                    if (_watchersByKey.ContainsKey(key))
                        continue;
                }

                if (Directory.Exists(dir))
                {
                    candidates.Add((dir, filter));
                }
            }
            catch
            {
                // Invalid path format
            }
        }

        RegisterWatchers(candidates);
    }

    internal void RegisterWatchers(List<(string Directory, string Filter)> candidates)
    {
        if (candidates.Count == 0)
            return;

        long sessionId;
        CancellationToken sessionCt;
        var toCreate = new List<(string Key, string Directory, string Filter)>(candidates.Count);

        lock (_watcherLock)
        {
            if (_realtimeLoopCts is not { IsCancellationRequested: false })
                return;

            sessionId = Volatile.Read(ref _realtimeSessionId);
            sessionCt = _realtimeLoopCts.Token;
            foreach (var (dir, filter) in candidates)
            {
                string key = $"{dir}|{filter}";
                if (_watchersByKey.ContainsKey(key))
                    continue;

                toCreate.Add((key, dir, filter));
            }
        }

        if (toCreate.Count == 0)
            return;

        var created = new List<(string Key, FileSystemWatcher Watcher)>(toCreate.Count);
        var failed = new List<string>();

        // Construct and enable watchers OUTSIDE _watcherLock with a bounded timeout so hung SMB calls never stall polling or StopRealtimePolling.
        foreach (var (key, dir, filter) in toCreate)
        {
            if (Volatile.Read(ref _realtimeSessionId) != sessionId || sessionCt.IsCancellationRequested)
                break;

            try
            {
                var watcher = TryCreateWatcherBounded(dir, filter, sessionCt);

                watcher.Changed += OnLogFileChanged;
                watcher.Created += OnLogFileChanged;
                watcher.Renamed += OnLogFileChanged;
                watcher.Error += OnWatcherError;

                created.Add((key, watcher));
            }
            catch (OperationCanceledException) when (sessionCt.IsCancellationRequested || Volatile.Read(ref _realtimeSessionId) != sessionId)
            {
                break;
            }
            catch (Exception ex)
            {
                failed.Add(key);
                _errorLogger.LogDiagnostic($"FileSystemWatcher initialization skipped for '{dir}' ({filter}): {ex.Message}");
            }
        }

        List<FileSystemWatcher>? surplusWatchers = null;
        lock (_watcherLock)
        {
            bool sessionAlive = _realtimeLoopCts is { IsCancellationRequested: false } &&
                                Volatile.Read(ref _realtimeSessionId) == sessionId;

            if (sessionAlive)
            {
                DateTime retryAt = _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(WatcherRetryCooldownSec);
                foreach (string key in failed)
                {
                    _watcherRetryAfterUtc[key] = retryAt;
                }

                foreach (var (key, watcher) in created)
                {
                    if (_watchersByKey.TryAdd(key, watcher))
                        continue;

                    surplusWatchers ??= [];
                    surplusWatchers.Add(watcher);
                }
            }
            else if (created.Count > 0)
            {
                surplusWatchers = new List<FileSystemWatcher>(created.Count);
                foreach (var (_, watcher) in created)
                {
                    surplusWatchers.Add(watcher);
                }
            }
        }

        DisposeWatcherInstances(surplusWatchers);
    }

    private void OnLogFileChanged(object sender, FileSystemEventArgs e)
    {
        lock (_watcherLock)
        {
            if (_realtimeLoopCts is not { IsCancellationRequested: false }) return;

            var newDebounce = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref _watcherDebounceCts, newDebounce);
            CancelCtsOnly(ref previous);
            var token = newDebounce.Token;

            _ = Task.Delay(200, token).ContinueWith(t =>
            {
                try
                {
                    if (!t.IsCanceled && !token.IsCancellationRequested)
                    {
                        _ = _triggerPollAsync?.Invoke();
                    }
                }
                finally
                {
                    Interlocked.CompareExchange(ref _watcherDebounceCts, null, newDebounce);
                    newDebounce.Dispose();
                }
            }, TaskScheduler.Default);
        }
    }

    internal void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _errorLogger.LogDiagnostic($"Log FileSystemWatcher encountered network issue: {e.GetException()?.Message}");

        if (sender is not FileSystemWatcher failedWatcher)
            return;

        lock (_watcherLock)
        {
            string? failedKey = null;
            foreach (var kv in _watchersByKey)
            {
                if (ReferenceEquals(kv.Value, failedWatcher))
                {
                    failedKey = kv.Key;
                    break;
                }
            }

            if (failedKey is not null)
            {
                _watchersByKey.Remove(failedKey);
                _watcherRetryAfterUtc[failedKey] = _timeProvider.GetUtcNow().UtcDateTime.AddMilliseconds(Math.Max(0, WatcherErrorRetryCooldownMs));
            }
        }

        DisposeWatcherInstance(failedWatcher);
    }

    internal FileSystemWatcher? GetRegisteredWatcherForDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        lock (_watcherLock)
        {
            foreach (var kv in _watchersByKey)
            {
                if (string.Equals(kv.Value.Path, directory, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value;
                }
            }
        }

        return null;
    }

    private List<FileSystemWatcher>? CollectInactiveWatchersLocked()
    {
        if (_watchersByKey.Count == 0)
            return null;

        List<(string Key, FileSystemWatcher Watcher)>? stale = null;
        foreach (var kv in _watchersByKey)
        {
            if (!IsWatcherHealthy(kv.Value))
            {
                stale ??= [];
                stale.Add((kv.Key, kv.Value));
            }
        }

        if (stale is null)
            return null;

        var removedWatchers = new List<FileSystemWatcher>(stale.Count);
        foreach (var (key, watcher) in stale)
        {
            _watchersByKey.Remove(key);
            _watcherRetryAfterUtc.Remove(key);
            removedWatchers.Add(watcher);
            _errorLogger.LogDiagnostic($"Pruned inactive FileSystemWatcher for '{key}'; scheduling re-registration.");
        }

        return removedWatchers;
    }

    private static bool IsWatcherHealthy(FileSystemWatcher watcher)
    {
        try
        {
            return watcher.EnableRaisingEvents;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void DisposeWatcherInstances(List<FileSystemWatcher>? watchers)
    {
        if (watchers is null || watchers.Count == 0)
            return;

        foreach (var watcher in watchers)
        {
            DisposeWatcherInstance(watcher);
        }
    }

    private void DisposeWatcherInstance(FileSystemWatcher watcher)
    {
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnLogFileChanged;
            watcher.Created -= OnLogFileChanged;
            watcher.Renamed -= OnLogFileChanged;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        catch
        {
        }
    }

    private void DisposeWatchersInternal()
    {
        List<FileSystemWatcher>? toDispose = null;
        lock (_watcherLock)
        {
            CancelCtsOnly(ref _watcherDebounceCts);

            if (_watchersByKey.Count > 0)
            {
                toDispose = [.. _watchersByKey.Values];
            }
            _watchersByKey.Clear();
            _watcherRetryAfterUtc.Clear();
            _triggerPollAsync = null;
        }

        DisposeWatcherInstances(toDispose);
    }

    private Task? StopRealtimePollingLocked()
    {
        Interlocked.Increment(ref _realtimeSessionId);
        DisposeWatchersInternal();
        CancelCtsOnly(ref _realtimeLoopCts);
        Interlocked.Exchange(ref _realtimeTimer, null);
        return _realtimeLoopTask;
    }

    public void StopRealtimePolling()
    {
        lock (_realtimeLifecycleLock)
        {
            try
            {
                _ = StopRealtimePollingLocked();
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "StopRealtimePolling");
            }
        }
    }
}
