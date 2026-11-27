using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using OTPSoftware.Core.Caching;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Locates panel optical inspection image folders across dual-camera SMB network shares.
/// Includes SMB hang prevention via non-blocking TCP port 445 reachability probes, per-host circuit breaker,
/// 3-tier hierarchical search, and in-memory LRU caching to eliminate redundant SMB lookups.
/// </summary>
public sealed partial class CameraImageService : ICameraImageService
{
    private static readonly TimeSpan DefaultNegativeCacheTtl = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultHostCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultSearchTimeout = TimeSpan.FromSeconds(3);

    [GeneratedRegex(@"\.(\d+)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex HostLastOctetRegex();

    private readonly LruMemoryCache<string, string> _imageFolderCache = new(capacity: 100, StringComparer.OrdinalIgnoreCase);
    private readonly LruMemoryCache<string, DateTime> _missingFolderCache = new(capacity: 256, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _unreachableHostUntilTick = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _inFlightHostProbes = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _negativeCacheTtl;
    private readonly TimeSpan _hostCooldown;
    private readonly TimeProvider _timeProvider;
    private int _probeExecutionCount;

    internal int ProbeExecutionCount => Volatile.Read(ref _probeExecutionCount);

    internal Func<string, string, string, DateTime?, DateTime, CancellationToken, string?> SearchFolderCore { get; init; } =
        SearchImageFolderInternal;

    public CameraImageService(
        TimeSpan? negativeCacheTtl = null,
        TimeSpan? hostCooldown = null,
        TimeProvider? timeProvider = null)
    {
        _negativeCacheTtl = negativeCacheTtl is { } ttl && ttl > TimeSpan.Zero
            ? ttl
            : DefaultNegativeCacheTtl;
        _hostCooldown = hostCooldown is { } cooldown && cooldown > TimeSpan.Zero
            ? cooldown
            : DefaultHostCooldown;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public LruMemoryCache<string, string> ImageFolderCache => _imageFolderCache;

    public async Task<bool> TestHostReachableAsync(
        string? uncPath,
        int timeoutMs = 1200,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(uncPath))
            return false;

        cancellationToken.ThrowIfCancellationRequested();

        string hostName = SettingsService.GetUncServerName(uncPath);
        if (!string.IsNullOrEmpty(hostName))
        {
            if (_unreachableHostUntilTick.TryGetValue(hostName, out long blockedUntilTick) &&
                _timeProvider.GetUtcNow().UtcTicks < blockedUntilTick)
            {
                return false;
            }

            int effectiveTimeoutMs = Math.Max(1, timeoutMs);
            while (true)
            {
                if (_inFlightHostProbes.TryGetValue(hostName, out var existing))
                {
                    return await AwaitProbeWithCancellationAsync(existing.Value, cancellationToken).ConfigureAwait(false);
                }

                Lazy<Task<bool>>? created = null;
                created = new Lazy<Task<bool>>(
                    () => ExecuteCoalescedHostProbeAsync(hostName, effectiveTimeoutMs, created!),
                    LazyThreadSafetyMode.ExecutionAndPublication);

                if (_inFlightHostProbes.TryAdd(hostName, created))
                {
                    return await AwaitProbeWithCancellationAsync(created.Value, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // Prevent unrecognized UNC-like paths (e.g. //host without valid extractable host or \\.\pipe) from triggering SMB/NTLM auth
        if (SecurityPathValidator.IsUncLikePath(uncPath))
            return false;

        return Directory.Exists(uncPath) || File.Exists(uncPath);
    }

    private async Task<bool> ExecuteCoalescedHostProbeAsync(
        string hostName,
        int effectiveTimeoutMs,
        Lazy<Task<bool>> entry)
    {
        Interlocked.Increment(ref _probeExecutionCount);
        try
        {
            using var client = new TcpClient();
            using var timeoutCts = new CancellationTokenSource(effectiveTimeoutMs);
            await client.ConnectAsync(hostName, 445, timeoutCts.Token).ConfigureAwait(false);
            if (client.Connected)
            {
                _unreachableHostUntilTick.TryRemove(hostName, out _);
                return true;
            }

            MarkHostNameUnreachable(hostName);
            return false;
        }
        catch
        {
            MarkHostNameUnreachable(hostName);
            return false;
        }
        finally
        {
            _inFlightHostProbes.TryRemove(KeyValuePair.Create(hostName, entry));
        }
    }

    private static async Task<bool> AwaitProbeWithCancellationAsync(Task<bool> probeTask, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
            return await probeTask.ConfigureAwait(false);

        try
        {
            return await probeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveFaultedTask(probeTask);
            throw;
        }
    }

    private static void ObserveFaultedTask(Task task)
    {
        if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else if (task.IsFaulted)
        {
            _ = task.Exception;
        }
    }

    private void MarkHostNameUnreachable(string hostName)
    {
        long unblockAt = _timeProvider.GetUtcNow().UtcTicks + Math.Max(1L, _hostCooldown.Ticks);
        _unreachableHostUntilTick[hostName] = unblockAt;
    }

    private void MarkHostUnreachableFromPath(string path)
    {
        string hostName = SettingsService.GetUncServerName(path);
        if (!string.IsNullOrEmpty(hostName))
        {
            MarkHostNameUnreachable(hostName);
        }
    }

    internal bool IsHostBlockedForPath(string path) => IsHostBlocked(path);

    public bool IsHostCircuitOpen(string? path) =>
        !string.IsNullOrWhiteSpace(path) && IsHostBlocked(path);

    public void MarkHostUnreachable(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            MarkHostUnreachableFromPath(path);
        }
    }

    private bool IsHostBlocked(string path)
    {
        string hostName = SettingsService.GetUncServerName(path);
        return !string.IsNullOrEmpty(hostName) &&
               _unreachableHostUntilTick.TryGetValue(hostName, out long blockedUntilTick) &&
               _timeProvider.GetUtcNow().UtcTicks < blockedUntilTick;
    }

    public Task<string?> FindPanelImageFolderAsync(
        string rootPath,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        bool skipHostCheck = false,
        CancellationToken cancellationToken = default) =>
        FindPanelImageFolderAsync(
            rootPath,
            panelName,
            sideCode,
            timestamp,
            preferredFolderPath: null,
            skipHostCheck: skipHostCheck,
            cancellationToken: cancellationToken);

    public Task<string?> FindPanelImageFolderAsync(
        string rootPath,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        string? preferredFolderPath,
        bool skipHostCheck = false,
        CancellationToken cancellationToken = default) =>
        FindPanelImageFolderAsync(
            rootPath,
            panelName,
            sideCode,
            timestamp,
            preferredFolderPath,
            allowedRoots: null,
            skipHostCheck: skipHostCheck,
            cancellationToken: cancellationToken);

    public async Task<string?> FindPanelImageFolderAsync(
        string rootPath,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        string? preferredFolderPath,
        IReadOnlyList<string>? allowedRoots,
        bool skipHostCheck = false,
        CancellationToken cancellationToken = default)
    {
        bool hasPreferred = !string.IsNullOrWhiteSpace(preferredFolderPath);
        if ((!hasPreferred && string.IsNullOrWhiteSpace(rootPath)) ||
            (!hasPreferred && string.IsNullOrWhiteSpace(panelName)) ||
            (!string.IsNullOrWhiteSpace(panelName) && !SecurityPathValidator.IsSafeIdentifierToken(panelName)) ||
            (!string.IsNullOrWhiteSpace(sideCode) && !SecurityPathValidator.IsSafeIdentifierToken(sideCode)))
        {
            return null;
        }

        string safePanelName = string.IsNullOrWhiteSpace(panelName) ? string.Empty : panelName.Trim();
        string safeSideCode = string.IsNullOrWhiteSpace(sideCode) ? string.Empty : sideCode.Trim();

        cancellationToken.ThrowIfCancellationRequested();

        if (hasPreferred)
        {
            string? resolvedPreferred = await TryResolvePreferredFolderAsync(
                preferredFolderPath!,
                rootPath,
                allowedRoots,
                skipHostCheck,
                cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolvedPreferred))
            {
                if (!string.IsNullOrWhiteSpace(rootPath) && !string.IsNullOrWhiteSpace(safePanelName))
                {
                    string prefDateKey = timestamp.HasValue && timestamp.Value != DateTime.MinValue
                        ? timestamp.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                        : string.Empty;
                    string prefCacheKey = $"{rootPath}|{safePanelName}|{safeSideCode}|{prefDateKey}";
                    _missingFolderCache.Remove(prefCacheKey);
                    _imageFolderCache.Set(prefCacheKey, resolvedPreferred);
                }

                return resolvedPreferred;
            }
        }

        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(safePanelName))
        {
            return null;
        }

        if (!skipHostCheck)
        {
            bool reachable = await TestHostReachableAsync(rootPath, 1200, cancellationToken).ConfigureAwait(false);
            if (!reachable)
                return null;
        }
        else if (IsHostBlocked(rootPath) || (SecurityPathValidator.IsUncLikePath(rootPath) && string.IsNullOrEmpty(SettingsService.GetUncServerName(rootPath))))
        {
            return null;
        }

        string dateKey = timestamp.HasValue && timestamp.Value != DateTime.MinValue
            ? timestamp.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
            : string.Empty;
        string cacheKey = $"{rootPath}|{safePanelName}|{safeSideCode}|{dateKey}";
        if (_imageFolderCache.TryGetValue(cacheKey, out var cachedFolder))
        {
            bool isUnc = SecurityPathValidator.IsUncLikePath(cachedFolder);
            if (isUnc && IsHostBlocked(cachedFolder))
            {
                return null;
            }

            bool exists;
            try
            {
                exists = isUnc
                    ? await RunBoundedDirectoryOpAsync(() => Directory.Exists(cachedFolder), cachedFolder, cancellationToken).ConfigureAwait(false)
                    : Directory.Exists(cachedFolder);
            }
            catch (TimeoutException)
            {
                MarkHostUnreachableFromPath(cachedFolder);
                return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                MarkHostUnreachableFromPath(cachedFolder);
                return null;
            }
            catch (IOException)
            {
                MarkHostUnreachableFromPath(cachedFolder);
                return null;
            }

            if (exists)
            {
                return cachedFolder;
            }
            _imageFolderCache.Remove(cacheKey);
        }

        if (_missingFolderCache.TryGetValue(cacheKey, out var missingCachedUtc))
        {
            if (_timeProvider.GetUtcNow().UtcDateTime - missingCachedUtc < _negativeCacheTtl)
            {
                return null;
            }
            _missingFolderCache.Remove(cacheKey);
        }

        using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken searchToken = searchCts.Token;
        DateTime localNow = _timeProvider.GetLocalNow().DateTime;

        Task<string?> searchTask = Task.Run(
            () => SearchFolderCore(rootPath, safePanelName, safeSideCode, timestamp, localNow, searchToken),
            cancellationToken);

        string? found;
        try
        {
            found = await searchTask.WaitAsync(DefaultSearchTimeout, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            CancelSafe(searchCts);
            ObserveFaultedTask(searchTask);
            MarkHostUnreachableFromPath(rootPath);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CancelSafe(searchCts);
            ObserveFaultedTask(searchTask);
            MarkHostUnreachableFromPath(rootPath);
            return null;
        }
        catch (OperationCanceledException)
        {
            CancelSafe(searchCts);
            ObserveFaultedTask(searchTask);
            throw;
        }
        catch (IOException)
        {
            MarkHostUnreachableFromPath(rootPath);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(found))
        {
            _missingFolderCache.Remove(cacheKey);
            _imageFolderCache.Set(cacheKey, found);
        }
        else
        {
            _missingFolderCache.Set(cacheKey, _timeProvider.GetUtcNow().UtcDateTime);
        }
        return found;
    }

    private async Task<string?> TryResolvePreferredFolderAsync(
        string preferredFolderPath,
        string rootPath,
        IReadOnlyList<string>? allowedRoots,
        bool skipHostCheck,
        CancellationToken cancellationToken)
    {
        string candidate = preferredFolderPath.Trim();
        if (SecurityPathValidator.ContainsRelativeTraversalSegment(candidate))
            return null;

        IReadOnlyList<string>? effectiveRoots = BuildEffectiveAllowedRoots(rootPath, allowedRoots);
        if (!SecurityPathValidator.IsTrustedFactoryPath(candidate, effectiveRoots))
            return null;

        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            if (!SecurityPathValidator.IsPathWithinOrEqualRoot(rootPath, candidate))
                return null;
        }
        else if (effectiveRoots is { Count: > 0 } &&
                 !effectiveRoots.Any(r => SecurityPathValidator.IsPathWithinOrEqualRoot(r, candidate)))
        {
            return null;
        }

        bool isUnc = SecurityPathValidator.IsUncLikePath(candidate);
        if (!skipHostCheck)
        {
            bool reachable = await TestHostReachableAsync(candidate, 1200, cancellationToken).ConfigureAwait(false);
            if (!reachable)
                return null;
        }
        else if (isUnc && (IsHostBlocked(candidate) || string.IsNullOrEmpty(SettingsService.GetUncServerName(candidate))))
        {
            return null;
        }

        try
        {
            bool exists = isUnc
                ? await RunBoundedDirectoryOpAsync(() => Directory.Exists(candidate), candidate, cancellationToken).ConfigureAwait(false)
                : Directory.Exists(candidate);

            return exists ? candidate : null;
        }
        catch (TimeoutException)
        {
            MarkHostUnreachableFromPath(candidate);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            MarkHostUnreachableFromPath(candidate);
            return null;
        }
        catch (IOException)
        {
            MarkHostUnreachableFromPath(candidate);
            return null;
        }
    }

    private async Task<bool> RunBoundedDirectoryOpAsync(
        Func<bool> probe,
        string pathForCircuitBreaker,
        CancellationToken cancellationToken)
    {
        Task<bool> opTask = Task.Run(probe, cancellationToken);
        try
        {
            return await opTask.WaitAsync(DefaultSearchTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveFaultedTask(opTask);
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            ObserveFaultedTask(opTask);
            MarkHostUnreachableFromPath(pathForCircuitBreaker);
            throw;
        }
    }

    private static IReadOnlyList<string>? BuildEffectiveAllowedRoots(
        string rootPath,
        IReadOnlyList<string>? allowedRoots)
    {
        bool hasRoot = !string.IsNullOrWhiteSpace(rootPath);
        bool hasAllowed = allowedRoots is { Count: > 0 };
        if (!hasRoot && !hasAllowed)
            return null;

        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (hasRoot)
        {
            string trimmedRoot = rootPath.Trim();
            if (seen.Add(trimmedRoot))
                merged.Add(trimmedRoot);
        }

        if (hasAllowed)
        {
            foreach (string raw in allowedRoots!)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                string trimmed = raw.Trim();
                if (seen.Add(trimmed))
                    merged.Add(trimmed);
            }
        }

        return merged.Count > 0 ? merged : null;
    }

    private static void CancelSafe(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string? SearchImageFolderInternal(
        string rootPath,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        DateTime localNow,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(rootPath))
            return null;

        var strictSidePatterns = !string.IsNullOrWhiteSpace(sideCode)
            ? new List<string> { $"*{panelName}*{sideCode}*" }
            : new List<string> { $"*{panelName}*" };

        // Tier 1 Fast path: Exact probe if timestamp is known and sideCode is present
        // Format: <OK|NG>_<Panel>_<MMddHHmmss>_<Side>
        if (!string.IsNullOrWhiteSpace(sideCode) && timestamp.HasValue && timestamp.Value != DateTime.MinValue)
        {
            string stamp = timestamp.Value.ToString("MMddHHmmss", CultureInfo.InvariantCulture);
            string dayDir = Path.Combine(
                rootPath,
                timestamp.Value.ToString("yyyyMM", CultureInfo.InvariantCulture),
                timestamp.Value.ToString("dd", CultureInfo.InvariantCulture));
            string[] probeFolders = [dayDir, rootPath];
            string[] prefixes = ["NG", "OK"];

            foreach (var folder in probeFolders)
            {
                foreach (var prefix in prefixes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string exact = Path.Combine(folder, $"{prefix}_{panelName}_{stamp}_{sideCode}");
                    if (Directory.Exists(exact))
                        return exact;
                }
            }
        }

        // Tier 2: Prioritized candidate search folders
        var searchFolders = new List<string>();

        // a0. Standard structure: LOG\yyyyMM\dd
        if (timestamp.HasValue && timestamp.Value != DateTime.MinValue)
        {
            string stdPath = Path.Combine(
                rootPath,
                timestamp.Value.ToString("yyyyMM", CultureInfo.InvariantCulture),
                timestamp.Value.ToString("dd", CultureInfo.InvariantCulture));
            searchFolders.Add(stdPath);
        }

        // a. Date directories derived from record Timestamp
        if (timestamp.HasValue && timestamp.Value != DateTime.MinValue)
        {
            string[] formats = ["yyyy-MM", "yyyy-MM-dd", "yyyyMMdd", "yyyyMM", "yyyy_MM_dd", "yyyy_MM", "MMdd", "MM-dd"];
            foreach (var fmt in formats)
            {
                string candPath = Path.Combine(rootPath, timestamp.Value.ToString(fmt, CultureInfo.InvariantCulture));
                if (!searchFolders.Contains(candPath, StringComparer.OrdinalIgnoreCase))
                {
                    searchFolders.Add(candPath);
                }
            }
        }

        // b. Date directories derived from injected TimeProvider local time
        var now = localNow;
        string stdNow = Path.Combine(
            rootPath,
            now.ToString("yyyyMM", CultureInfo.InvariantCulture),
            now.ToString("dd", CultureInfo.InvariantCulture));
        if (!searchFolders.Contains(stdNow, StringComparer.OrdinalIgnoreCase))
        {
            searchFolders.Add(stdNow);
        }
        string[] nowFormats = ["yyyy-MM", "yyyy-MM-dd", "yyyyMMdd", "yyyyMM"];
        foreach (var fmt in nowFormats)
        {
            string candPath = Path.Combine(rootPath, now.ToString(fmt, CultureInfo.InvariantCulture));
            if (!searchFolders.Contains(candPath, StringComparer.OrdinalIgnoreCase))
            {
                searchFolders.Add(candPath);
            }
        }

        // c. Root path itself
        searchFolders.Add(rootPath);

        // Scan prioritized folder candidates
        foreach (var folder in searchFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder))
                continue;

            string? matched = TryFindFirstMatchingDirectory(folder, strictSidePatterns, cancellationToken);
            if (matched is not null)
                return matched;
        }

        // Tier 3: Scan level-1 container subdirectories (SKIP folders starting with OK_ or NG_)
        try
        {
            var containerDirs = GetRecentContainerSubdirectories(rootPath, maxCount: 15, cancellationToken);
            foreach (var cDir in containerDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!searchFolders.Contains(cDir, StringComparer.OrdinalIgnoreCase))
                {
                    string? matched = TryFindFirstMatchingDirectory(cDir, strictSidePatterns, cancellationToken);
                    if (matched is not null)
                        return matched;
                }

                // Inspect level-2 inside container (e.g. 2026-11\2026-11-06)
                try
                {
                    var l2Dirs = GetRecentContainerSubdirectories(cDir, maxCount: 10, cancellationToken);
                    foreach (var l2Dir in l2Dirs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (searchFolders.Contains(l2Dir, StringComparer.OrdinalIgnoreCase))
                            continue;

                        string? matched = TryFindFirstMatchingDirectory(l2Dir, strictSidePatterns, cancellationToken);
                        if (matched is not null)
                            return matched;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException)
        {
        }

        return null;
    }

    private static string? TryFindFirstMatchingDirectory(
        string folder,
        IReadOnlyList<string> patterns,
        CancellationToken cancellationToken)
    {
        foreach (var pat in patterns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(folder, pat))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return dir;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException)
            {
            }
        }

        return null;
    }

    private static List<string> GetRecentContainerSubdirectories(
        string parentDir,
        int maxCount,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Directory.EnumerateDirectories(parentDir)
            .Where(d =>
            {
                ReadOnlySpan<char> leaf = Path.GetFileName(d.AsSpan());
                return !leaf.StartsWith("OK_", StringComparison.OrdinalIgnoreCase) &&
                       !leaf.StartsWith("NG_", StringComparison.OrdinalIgnoreCase);
            })
            .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
    }

    public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings)
    {
        var list = new List<CameraEndpointDescriptor>();
        if (settings?.Machines == null)
            return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in settings.Machines)
        {
            if (m?.Images == null) continue;
            string mName = m.Name;

            foreach (var img in m.Images)
            {
                if (img == null || string.IsNullOrWhiteSpace(img.Root) || string.IsNullOrWhiteSpace(img.Code))
                    continue;

                string key = $"{img.Code}|{img.Root}";
                if (!seen.Add(key))
                    continue;

                string hostIp = SettingsService.GetUncServerName(img.Root);

                string shortIp;
                var dotMatch = HostLastOctetRegex().Match(hostIp);
                if (dotMatch.Success)
                    shortIp = $".{dotMatch.Groups[1].Value}";
                else if (!string.IsNullOrEmpty(hostIp))
                    shortIp = hostIp;
                else
                    shortIp = "Local";

                string label = $"{img.Code} ({shortIp})";

                list.Add(new CameraEndpointDescriptor(
                    img.Code,
                    mName,
                    img.Root,
                    hostIp,
                    shortIp,
                    label
                ));
            }
        }

        return list.OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(
        IReadOnlyList<CameraEndpointDescriptor> endpoints,
        int timeoutMs = 600,
        CancellationToken cancellationToken = default)
    {
        if (endpoints == null || endpoints.Count == 0)
            return [];

        var tasks = endpoints.Select(async ep =>
        {
            bool online = await TestHostReachableAsync(ep.Root, timeoutMs, cancellationToken).ConfigureAwait(false);
            return new CameraHealthStatus
            {
                Code = ep.Code,
                Machine = ep.Machine,
                Root = ep.Root,
                Host = ep.Host,
                Label = ep.Label,
                Online = online
            };
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
