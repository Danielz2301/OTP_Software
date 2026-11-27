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

/// <summary>
/// Manages asynchronous SMB file I/O, PeriodicTimer real-time log tail polling, camera health probing,
/// and image/MES lookups without blocking the WPF STA UI Dispatcher thread.
/// </summary>
public sealed partial class BackgroundMonitorService : IDisposable
{
    private readonly ILogTailReaderService _tailReader;
    private readonly ICameraImageService _cameraImageService;
    private readonly IMesDetailService _mesDetailService;
    private readonly IUnloadLogParserService _unloadLogParser;
    private readonly IUnloadEnrichmentStore _unloadEnrichmentStore;
    private readonly ErrorLoggerService _errorLogger;
    private readonly TuningOptions _tuning;
    private readonly TimeProvider _timeProvider;
    private IReadOnlyList<string>? _trustedLogRoots;
    private readonly ConcurrentDictionary<LogTailState, byte> _inFlightStates = new(ReferenceEqualityComparer.Instance);

    public const long RealtimeCatchUpMaxBytes = 16L * 1024 * 1024;
    private const int WatcherRetryCooldownSec = 30;
    private const int WatcherErrorRetryCooldownSec = 5;
    private static readonly byte[] UnloadLineMarkerUtf8 = "Send UI information:"u8.ToArray();

    internal int WatcherErrorRetryCooldownMs { get; set; } = WatcherErrorRetryCooldownSec * 1000;
    internal int UnloadRealtimeJoinTimeoutMs { get; set; } = 2000;
    internal int WatcherCreateTimeoutMs { get; set; } = -1;
    internal Func<string, string, FileSystemWatcher>? WatcherFactory { get; init; }

    private readonly Dictionary<string, FileSystemWatcher> _watchersByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _watcherRetryAfterUtc = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _watcherDebounceCts;
    private readonly Lock _watcherLock = new();
    private readonly Lock _realtimeLifecycleLock = new();
    private long _realtimeSessionId;
    private Func<Task>? _triggerPollAsync;

    private CancellationTokenSource? _tailJobCts;
    private CancellationTokenSource? _unloadJobCts;
    private long _unloadLoadGeneration;
    private CancellationTokenSource? _realtimeLoopCts;
    private PeriodicTimer? _realtimeTimer;
    private Task? _realtimeLoopTask;

    private CancellationTokenSource? _cameraLoopCts;
    private PeriodicTimer? _cameraTimer;
    private Task? _cameraLoopTask;

    private bool _disposed;

    public int ActiveLogWatchersCount
    {
        get
        {
            List<FileSystemWatcher>? staleWatchers;
            int count;
            lock (_watcherLock)
            {
                staleWatchers = CollectInactiveWatchersLocked();
                count = _watchersByKey.Count;
            }

            DisposeWatcherInstances(staleWatchers);
            return count;
        }
    }

    [GeneratedRegex(@"(?<=\.log|\.txt|\.json)\s+(?=[A-Za-z]:|\\\\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinedPathSplitRegex();

    public BackgroundMonitorService(
        ILogTailReaderService? tailReader = null,
        ICameraImageService? cameraImageService = null,
        IMesDetailService? mesDetailService = null,
        ErrorLoggerService? errorLogger = null,
        TuningOptions? tuning = null,
        IUnloadLogParserService? unloadLogParser = null,
        IUnloadEnrichmentStore? unloadEnrichmentStore = null,
        IEnumerable<string>? trustedLogRoots = null,
        TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tailReader = tailReader ?? new LogTailReaderService();
        _cameraImageService = cameraImageService ?? new CameraImageService(timeProvider: _timeProvider);
        _mesDetailService = mesDetailService ?? new MesDetailService();
        _unloadLogParser = unloadLogParser ?? new UnloadLogParserService();
        _unloadEnrichmentStore = unloadEnrichmentStore ?? new UnloadEnrichmentStore();
        _errorLogger = errorLogger ?? ErrorLoggerService.Default;
        _tuning = tuning ?? new TuningOptions();
        _trustedLogRoots = NormalizeTrustedLogRoots(trustedLogRoots);
    }

    public void UpdateTrustedLogRoots(IEnumerable<string>? trustedLogRoots) =>
        Volatile.Write(ref _trustedLogRoots, NormalizeTrustedLogRoots(trustedLogRoots));

    private static IReadOnlyList<string>? NormalizeTrustedLogRoots(IEnumerable<string>? trustedLogRoots) =>
        trustedLogRoots?
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private bool IsTrustedLogPathSafe(string? path) =>
        SecurityPathValidator.IsTrustedLogPath(path, Volatile.Read(ref _trustedLogRoots));

    private void UpsertUnloadRunsToStores(IReadOnlyList<UnloadRecordInfo> runs)
    {
        _unloadEnrichmentStore.UpsertRange(runs);
        if (_mesDetailService is not MesDetailService mds || !mds.SharesUnloadStore(_unloadEnrichmentStore))
        {
            _mesDetailService.RegisterUnloadRecords(runs);
        }
    }

    private static void ObserveFaultedTask(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public int RealtimePollMs => _tuning.RealtimePollMs;

    public int CameraHealthPollMs => _tuning.CameraHealthPollMs;

    public bool IsCameraHealthPolling => _cameraLoopCts is { IsCancellationRequested: false };

    /// <summary>
    /// Marshals an action onto the WPF UI Dispatcher thread using Application.Current.Dispatcher.InvokeAsync,
    /// or executes inline when running in a headless test environment without an active WPF Application.
    /// </summary>
    public static Task InvokeOnUiThreadAsync(Action action, DispatcherPriority priority = DispatcherPriority.Background) =>
        InvokeOnDispatcherAsync(Application.Current?.Dispatcher, action, priority);

    internal static async Task InvokeOnDispatcherAsync(
        Dispatcher? dispatcher,
        Action action,
        DispatcherPriority priority = DispatcherPriority.Background)
    {
        if (dispatcher is null)
        {
            action();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            try
            {
                await dispatcher.InvokeAsync(action, priority).Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Dispatcher shutting down before queued callback ran
            }
        }
    }

    /// <summary>
    /// Performs initial/full log loading across all enabled machines in parallel on background threads.
    /// </summary>
    public Task<IReadOnlyList<MachineTailReadResult>> LoadMachinesLogsAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 30,
        DateTime? startTime = null,
        DateTime? endTime = null,
        CancellationToken cancellationToken = default) =>
        RunTailJobAsync(
            states,
            isFullLoad: true,
            isIncrementalCatchUp: false,
            timeoutSec: timeoutSec,
            startTime: startTime,
            endTime: endTime,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Performs unbounded incremental catch-up tailing (including rollover drain) from persisted checkpoints across enabled machines.
    /// </summary>
    public Task<IReadOnlyList<MachineTailReadResult>> CatchUpMachinesLogsAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 30,
        CancellationToken cancellationToken = default) =>
        RunTailJobAsync(
            states,
            isFullLoad: false,
            isIncrementalCatchUp: true,
            timeoutSec: timeoutSec,
            startTime: null,
            endTime: null,
            cancellationToken: cancellationToken);

    private async Task<IReadOnlyList<MachineTailReadResult>> RunTailJobAsync(
        IEnumerable<LogTailState> states,
        bool isFullLoad,
        bool isIncrementalCatchUp,
        int timeoutSec,
        DateTime? startTime,
        DateTime? endTime,
        CancellationToken cancellationToken)
    {
        using var newCts = CreateLinkedCtsSafe(cancellationToken);
        var previousCts = Interlocked.Exchange(ref _tailJobCts, newCts);
        CancelCtsOnly(ref previousCts);
        var linkedToken = newCts.Token;

        try
        {
            if (_disposed || linkedToken.IsCancellationRequested)
                return [];

            var stateList = states?.Where(s => s is not null).ToList() ?? [];
            if (stateList.Count == 0)
                return [];

            var tasks = stateList.Select(st => ExecuteSingleMachineReadAsync(
                st,
                isFullLoad: isFullLoad,
                timeoutSec: timeoutSec,
                startTime: startTime,
                endTime: endTime,
                cancellationToken: linkedToken,
                isIncrementalCatchUp: isIncrementalCatchUp));
            return await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _tailJobCts, null, newCts);
        }
    }

    /// <summary>
    /// Performs incremental tail polling across all active machines in parallel on background threads.
    /// </summary>
    public async Task<IReadOnlyList<MachineTailReadResult>> PollMachinesTailAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 30,
        CancellationToken cancellationToken = default)
    {
        var stateList = states?.Where(s => s is not null).ToList() ?? [];
        if (stateList.Count == 0)
            return [];

        using var pollCts = CreateLinkedCtsSafe(cancellationToken);
        var tasks = stateList.Select(st => ExecuteSingleMachineReadAsync(st, isFullLoad: false, timeoutSec, startTime: null, endTime: null, pollCts.Token));
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs initial parallel loading of UnLoad_1.log files across enabled machines on background threads,
    /// populating the shared <see cref="IUnloadEnrichmentStore"/> and <see cref="IMesDetailService"/> UnLoad cache.
    /// Never throws on missing or unreachable optional UnLoad_1.log files.
    /// </summary>
    public Task<IReadOnlyList<MachineUnloadReadResult>> LoadUnloadLogsAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 20,
        CancellationToken cancellationToken = default) =>
        LoadUnloadLogsAsync(states, startTime: null, endTime: null, timeoutSec, cancellationToken);

    /// <summary>
    /// Performs initial parallel loading of UnLoad_1.log files across enabled machines on background threads
    /// within the optional <paramref name="startTime"/>..<paramref name="endTime"/> archive window,
    /// populating the shared <see cref="IUnloadEnrichmentStore"/> and <see cref="IMesDetailService"/> UnLoad cache.
    /// Never throws on missing or unreachable optional UnLoad_1.log files.
    /// </summary>
    public Task<IReadOnlyList<MachineUnloadReadResult>> LoadUnloadLogsAsync(
        IEnumerable<LogTailState> states,
        DateTime? startTime,
        DateTime? endTime,
        int timeoutSec = 20,
        CancellationToken cancellationToken = default) =>
        RunUnloadJobAsync(
            states,
            isFullLoad: true,
            isIncrementalCatchUp: false,
            startTime: startTime,
            endTime: endTime,
            timeoutSec: timeoutSec,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Performs unbounded incremental catch-up tailing (including rollover drain and UTF-8 marker filtering)
    /// across enabled machines' UnLoad_1.log streams from persisted checkpoints.
    /// </summary>
    public Task<IReadOnlyList<MachineUnloadReadResult>> CatchUpUnloadLogsAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 20,
        CancellationToken cancellationToken = default) =>
        RunUnloadJobAsync(
            states,
            isFullLoad: false,
            isIncrementalCatchUp: true,
            startTime: null,
            endTime: null,
            timeoutSec: timeoutSec,
            cancellationToken: cancellationToken);

    private async Task<IReadOnlyList<MachineUnloadReadResult>> RunUnloadJobAsync(
        IEnumerable<LogTailState> states,
        bool isFullLoad,
        bool isIncrementalCatchUp,
        DateTime? startTime,
        DateTime? endTime,
        int timeoutSec,
        CancellationToken cancellationToken)
    {
        using var newCts = CreateLinkedCtsSafe(cancellationToken);
        var previousCts = Interlocked.Exchange(ref _unloadJobCts, newCts);
        CancelCtsOnly(ref previousCts);
        var linkedToken = newCts.Token;
        long loadGeneration = Interlocked.Increment(ref _unloadLoadGeneration);

        try
        {
            if (_disposed || linkedToken.IsCancellationRequested)
                return [];

            var stateList = states?.Where(s => s is not null).ToList() ?? [];
            if (stateList.Count == 0)
                return [];

            var tasks = stateList.Select(st => ExecuteSingleUnloadReadAsync(
                st,
                isFullLoad: isFullLoad,
                timeoutSec: timeoutSec,
                cancellationToken: linkedToken,
                startTime: startTime,
                endTime: endTime,
                expectedLoadGeneration: loadGeneration,
                isIncrementalCatchUp: isIncrementalCatchUp));
            return await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _unloadJobCts, null, newCts);
        }
    }

    /// <summary>
    /// Performs incremental parallel tail polling of UnLoad_1.log files on background threads,
    /// updating <see cref="IUnloadEnrichmentStore"/> and <see cref="IMesDetailService"/> UnLoad cache.
    /// </summary>
    public async Task<IReadOnlyList<MachineUnloadReadResult>> PollUnloadTailAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 10,
        CancellationToken cancellationToken = default)
    {
        var stateList = states?.Where(s => s is not null).ToList() ?? [];
        if (stateList.Count == 0)
            return [];

        using var pollCts = CreateLinkedCtsSafe(cancellationToken);
        var tasks = stateList.Select(st => ExecuteSingleUnloadReadAsync(st, isFullLoad: false, timeoutSec, pollCts.Token));
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<MachineUnloadReadResult> ExecuteSingleUnloadReadAsync(
        LogTailState state,
        bool isFullLoad,
        int timeoutSec,
        CancellationToken cancellationToken,
        DateTime? startTime = null,
        DateTime? endTime = null,
        long? expectedLoadGeneration = null,
        bool isIncrementalCatchUp = false)
    {
        if (string.IsNullOrWhiteSpace(state.Path))
        {
            return new MachineUnloadReadResult(state, [], Unreachable: false);
        }

        if (!IsTrustedLogPathSafe(state.Path))
        {
            _errorLogger.LogDiagnostic($"Rejected untrusted UnLoad log path for {state.Source}: '{state.Path}'.");
            state.ErrorText = "Cannot connect to server";
            return new MachineUnloadReadResult(state, [], Unreachable: true, state.ErrorText);
        }

        bool isUnc = SecurityPathValidator.IsUncLikePath(state.Path);
        if (isUnc && _cameraImageService.IsHostCircuitOpen(state.Path))
        {
            state.ErrorText = "Cannot connect to server";
            return new MachineUnloadReadResult(state, [], Unreachable: true, state.ErrorText);
        }

        if (!_inFlightStates.TryAdd(state, 0))
        {
            return new MachineUnloadReadResult(
                state,
                [],
                Unreachable: false,
                ErrorMessage: "Previous UnLoad read still in flight",
                TimedOut: true);
        }

        CancellationTokenSource? timeoutCts = null;
        Task<MachineUnloadReadResult>? readTask = null;
        bool workerStarted = false;
        try
        {
            timeoutCts = CreateLinkedCtsSafe(cancellationToken);
            if (timeoutSec > 0)
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            }

            var token = timeoutCts.Token;
            Action? onProgress = isFullLoad && timeoutSec > 0
                ? () =>
                {
                    try
                    {
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
                : null;

            workerStarted = true;
            readTask = Task.Run(async () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();

                    if (isUnc)
                    {
                        bool reachable = _cameraImageService.IsHostCircuitOpen(state.Path)
                            ? false
                            : !state.Initialized || !string.IsNullOrEmpty(state.ErrorText)
                                ? await _cameraImageService
                                    .TestHostReachableAsync(state.Path, _tuning.LogHostTimeoutMs, token)
                                    .ConfigureAwait(false)
                                : true;
                        if (!reachable)
                        {
                            state.ErrorText = "Cannot connect to server";
                            return new MachineUnloadReadResult(state, [], Unreachable: true, state.ErrorText);
                        }
                    }

                    if (!isIncrementalCatchUp && (isFullLoad || !state.Initialized) && !state.SkipFirst)
                    {
                        var allRecords = new List<UnloadRecordInfo>();
                        _tailReader.ReadLogFamilyLinesFromStart(
                            state,
                            (chunkLines, sourceFile) =>
                            {
                                if (chunkLines.Count == 0)
                                    return;

                                var parsed = _unloadLogParser.ParseUnloadLines(chunkLines, state.Source, sourceFile);
                                if (parsed.Count > 0)
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (_disposed || (expectedLoadGeneration.HasValue && Volatile.Read(ref _unloadLoadGeneration) != expectedLoadGeneration.Value))
                                        return;

                                    UpsertUnloadRunsToStores(parsed);
                                    allRecords.AddRange(parsed);
                                }
                            },
                            chunkBytes: 4L * 1024 * 1024,
                            startTime: startTime,
                            endTime: endTime,
                            utf8LineContainsFilter: UnloadLineMarkerUtf8,
                            onProgress: onProgress,
                            cancellationToken: token);

                        if (!state.Initialized && state.LoadedFilesCount == 0 && !File.Exists(state.Path))
                        {
                            state.ErrorText = null;
                            return new MachineUnloadReadResult(state, [], Unreachable: false);
                        }

                        bool unreachable = !string.IsNullOrEmpty(state.ErrorText) && !state.Initialized;
                        return new MachineUnloadReadResult(state, allRecords, unreachable, state.ErrorText);
                    }
                    else
                    {
                        if (!File.Exists(state.Path))
                        {
                            return new MachineUnloadReadResult(state, [], Unreachable: false);
                        }

                        bool skipExisting = !isIncrementalCatchUp && state.SkipFirst && !state.Initialized;
                        long maxBytes = isIncrementalCatchUp ? 0 : RealtimeCatchUpMaxBytes;
                        var lines = new List<string>();
                        _tailReader.ReadLogTailLines(
                            state,
                            lines,
                            skipExisting: skipExisting,
                            maxBytes: maxBytes,
                            enableRolloverDrain: true,
                            utf8LineContainsFilter: UnloadLineMarkerUtf8,
                            cancellationToken: token);

                        IReadOnlyList<UnloadRecordInfo> parsed = [];
                        if (lines.Count > 0)
                        {
                            parsed = _unloadLogParser.ParseUnloadLines(lines, state.Source, state.Path);
                            if (parsed.Count > 0)
                            {
                                token.ThrowIfCancellationRequested();
                                if (_disposed || (expectedLoadGeneration.HasValue && Volatile.Read(ref _unloadLoadGeneration) != expectedLoadGeneration.Value))
                                {
                                    return new MachineUnloadReadResult(state, [], Unreachable: false, state.ErrorText);
                                }

                                UpsertUnloadRunsToStores(parsed);
                            }
                        }

                        bool unreachable = !string.IsNullOrEmpty(state.ErrorText) && !state.Initialized;
                        return new MachineUnloadReadResult(state, parsed, unreachable, state.ErrorText);
                    }
                }
                finally
                {
                    _inFlightStates.TryRemove(state, out _);
                }
            }, CancellationToken.None);

            return await readTask.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutSec > 0)
        {
            if (readTask is not null)
            {
                ObserveFaultedTask(readTask);
            }
            if (isUnc)
            {
                _cameraImageService.MarkHostUnreachable(state.Path);
            }

            string msg = $"UnLoad read timed out ({timeoutSec}s)";
            if (!_inFlightStates.ContainsKey(state))
            {
                state.ErrorText = msg;
            }
            _errorLogger.LogDiagnostic($"UnLoad tail read timed out for {state.Source} ({state.Path}) after {timeoutSec}s.");
            return new MachineUnloadReadResult(state, [], Unreachable: isUnc, ErrorMessage: msg, TimedOut: true);
        }
        catch (OperationCanceledException)
        {
            if (readTask is not null)
            {
                ObserveFaultedTask(readTask);
            }
            return new MachineUnloadReadResult(state, [], Unreachable: false, _inFlightStates.ContainsKey(state) ? null : state.ErrorText);
        }
        catch (Exception ex)
        {
            if (!workerStarted)
            {
                _inFlightStates.TryRemove(state, out _);
            }
            state.ErrorText = ex.Message;
            _errorLogger.LogDiagnostic($"UnLoad read error for {state.Source} ({state.Path}): {ex.Message}");
            return new MachineUnloadReadResult(state, [], Unreachable: true, ex.Message);
        }
        finally
        {
            timeoutCts?.Dispose();
        }
    }

    private async Task<MachineTailReadResult> ExecuteSingleMachineReadAsync(
        LogTailState state,
        bool isFullLoad,
        int timeoutSec,
        DateTime? startTime,
        DateTime? endTime,
        CancellationToken cancellationToken,
        bool isIncrementalCatchUp = false)
    {
        if (string.IsNullOrWhiteSpace(state.Path))
        {
            return new MachineTailReadResult(state, [], 0, Unreachable: false);
        }

        if (!IsTrustedLogPathSafe(state.Path))
        {
            _errorLogger.LogDiagnostic($"Rejected untrusted OTP log path for {state.Source}: '{state.Path}'.");
            state.ErrorText = "Cannot connect to server";
            return new MachineTailReadResult(state, [], 0, Unreachable: true, state.ErrorText);
        }

        bool isUnc = SecurityPathValidator.IsUncLikePath(state.Path);
        if (isUnc && _cameraImageService.IsHostCircuitOpen(state.Path))
        {
            state.ErrorText = "Cannot connect to server";
            return new MachineTailReadResult(state, [], 0, Unreachable: true, state.ErrorText);
        }

        if (!_inFlightStates.TryAdd(state, 0))
        {
            return new MachineTailReadResult(
                state,
                [],
                0,
                Unreachable: false,
                ErrorMessage: "Read timed out (previous read still in flight)",
                TimedOut: true);
        }

        CancellationTokenSource? timeoutCts = null;
        Task<MachineTailReadResult>? readTask = null;
        bool workerStarted = false;
        try
        {
            timeoutCts = CreateLinkedCtsSafe(cancellationToken);
            if (timeoutSec > 0)
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            }

            var token = timeoutCts.Token;
            Action? onProgress = isFullLoad && timeoutSec > 0
                ? () =>
                {
                    try
                    {
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
                : null;

            workerStarted = true;
            readTask = Task.Run(async () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();

                    bool reachable = true;
                    if (isUnc)
                    {
                        if (_cameraImageService.IsHostCircuitOpen(state.Path))
                        {
                            reachable = false;
                        }
                        else if (!state.Initialized || !string.IsNullOrEmpty(state.ErrorText))
                        {
                            reachable = await _cameraImageService
                                .TestHostReachableAsync(state.Path, _tuning.LogHostTimeoutMs, token)
                                .ConfigureAwait(false);
                        }
                    }

                    if (!reachable)
                    {
                        state.ErrorText = "Cannot connect to server";
                        return new MachineTailReadResult(state, [], 0, Unreachable: true, state.ErrorText);
                    }

                    var units = new List<UnitRecord>();
                    int droppedBefore = state.DroppedBlocks;

                    if (!isIncrementalCatchUp && (isFullLoad || !state.Initialized) && !state.SkipFirst)
                    {
                        _tailReader.ReadLogUnitsFromFile(
                            state,
                            units,
                            cancellationToken: token,
                            startTime: startTime,
                            endTime: endTime,
                            onProgress: onProgress);
                    }
                    else
                    {
                        bool skipExisting = !isIncrementalCatchUp && state.SkipFirst && !state.Initialized;
                        long maxBytes = isIncrementalCatchUp ? 0 : RealtimeCatchUpMaxBytes;
                        _tailReader.ReadLogTailUnits(state, units, skipExisting: skipExisting, maxBytes: maxBytes, cancellationToken: token);
                    }

                    int droppedNew = state.DroppedBlocks - droppedBefore;
                    bool unreachable = !string.IsNullOrEmpty(state.ErrorText) && !state.Initialized;
                    return new MachineTailReadResult(state, units, droppedNew, unreachable, state.ErrorText);
                }
                finally
                {
                    _inFlightStates.TryRemove(state, out _);
                }
            }, CancellationToken.None);

            return await readTask.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutSec > 0)
        {
            if (readTask is not null)
            {
                ObserveFaultedTask(readTask);
            }
            if (isUnc)
            {
                _cameraImageService.MarkHostUnreachable(state.Path);
            }

            string msg = isFullLoad
                ? $"Read timed out after {timeoutSec}s without progress"
                : $"Operation timed out ({timeoutSec}s)";
            if (!_inFlightStates.ContainsKey(state))
            {
                state.ErrorText = msg;
            }
            _errorLogger.LogDiagnostic($"Tail read timed out for {state.Source} ({state.Path}) after {timeoutSec}s.");
            return new MachineTailReadResult(state, [], 0, Unreachable: false, ErrorMessage: msg, TimedOut: true);
        }
        catch (OperationCanceledException)
        {
            if (readTask is not null)
            {
                ObserveFaultedTask(readTask);
            }
            return new MachineTailReadResult(state, [], 0, Unreachable: false, _inFlightStates.ContainsKey(state) ? null : state.ErrorText);
        }
        catch (Exception ex)
        {
            if (!workerStarted)
            {
                _inFlightStates.TryRemove(state, out _);
            }
            state.ErrorText = ex.Message;
            _errorLogger.LogException(ex, $"TailRead error for {state.Source} ({state.Path})");
            return new MachineTailReadResult(state, [], 0, Unreachable: true, ex.Message);
        }
        finally
        {
            timeoutCts?.Dispose();
        }
    }
}
