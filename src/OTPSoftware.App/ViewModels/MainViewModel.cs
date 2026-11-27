namespace OTPSoftware.App.ViewModels;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

/// <summary>
/// Primary MVVM coordinator for MainWindow.
/// Coordinates DisplayStateViewModel, ChartViewModel, GridActionsViewModel, BackgroundMonitorService,
/// and core domain services. Uses C# 14 <c>field</c> contextual keyword in all property setters.
/// Split into partial classes by functional domain (Filtering, Polling).
/// </summary>
public sealed partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly ISettingsService _settingsService;
    private readonly IStatisticsService _statisticsService;
    private readonly IExportService _exportService;
    private readonly IMesDetailService _mesDetailService;
    private readonly ICameraImageService _cameraImageService;
    private readonly ILogTailReaderService _logTailReaderService;
    private readonly IAoiDefectDictionaryService _aoiDefectDictionary;
    private readonly IUnloadLogParserService _unloadLogParser;
    private readonly IUnloadEnrichmentStore _unloadEnrichmentStore;
    private readonly IHistoryStore? _historyStore;
    private readonly TimeProvider _timeProvider;
    private readonly HistoryPersistenceCoordinator _historyCoordinator;
    private readonly ErrorLoggerService _errorLogger;
    private readonly TuningOptions _tuning;
    private readonly BackgroundMonitorService _backgroundMonitor;
    private readonly IDialogService _dialogService;
    private readonly ILocalizationService _localization;
    private readonly bool _hasCustomLocalizationService;
    private readonly bool _hasCustomDialogService;
    private OtpSettings _settings;
    private volatile bool _disposed;
    private int _disposeState;
    private readonly CancellationTokenSource _shutdownCts = new();
    private int _busyRefCount;
    private int _isOpeningMesDetail;
    private string? _lastStatusKey = "Status_ReadyShort";
    private string _lastStatusColor = "#38BDF8";
    private object?[]? _lastStatusArgs;
    private string? _latestAlertPanelName;
    private string? _latestAlertSource;
    private int _latestAlertSeverityTier;
    private int _latestAlertStreak;
    private readonly Dictionary<(string Source, string Pmnt), int> _unfilteredConsecutiveNg = new(MachinePanelKeyComparer.Instance);
    private readonly SpcMesCacheCoordinator _spcMesCache;
    private ShiftHeatmapViewModel? _activeShiftHeatmapVm;
    private DispatcherTimer? _heatmapSyncTimer;
    private readonly Dictionary<(string Machine, string StreamKind), string> _checkpointEligibleStreams = new(OrdinalIgnoreCaseTupleComparer.Instance);
    private readonly Dictionary<(string Machine, string StreamKind), long> _lastObservedStreamOffsets = new(OrdinalIgnoreCaseTupleComparer.Instance);
    private readonly Dictionary<(string Machine, string StreamKind), long> _lastCheckpointMaxTimestampTicks = new(OrdinalIgnoreCaseTupleComparer.Instance);
    private long _syncedDbGeneration;
    private readonly Dictionary<(string Machine, string PanelName), List<UnitRecord>> _unitsByMachinePanel = new(MachinePanelKeyComparer.Instance);

    internal Dispatcher? UiDispatcherOverride { get; set; }
    internal Func<string, Task<bool>>? ClipboardWriterOverride { get; set; }
    internal bool PersistUserStateOnClose { get; set; } = true;

    private sealed class BusyScope(MainViewModel owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseBusyScope();
            }
        }
    }

    internal IDisposable EnterBusyScope()
    {
        if (Interlocked.Increment(ref _busyRefCount) == 1)
        {
            IsBusy = true;
        }
        return new BusyScope(this);
    }

    private void ReleaseBusyScope()
    {
        if (Interlocked.Decrement(ref _busyRefCount) <= 0)
        {
            Interlocked.Exchange(ref _busyRefCount, 0);
            IsBusy = false;
        }
    }

    private void CancelShutdownCtsSafe()
    {
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private CancellationToken TryCaptureShutdownToken()
    {
        if (_disposed)
            return new CancellationToken(canceled: true);

        try
        {
            return _shutdownCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return new CancellationToken(canceled: true);
        }
    }

    public MainViewModel(
        string? appRootDir = null,
        string? initialLogFile = null,
        string? initialLogFile2 = null,
        ISettingsService? settingsService = null,
        IStatisticsService? statisticsService = null,
        IExportService? exportService = null,
        IMesDetailService? mesDetailService = null,
        ICameraImageService? cameraImageService = null,
        ILogTailReaderService? logTailReaderService = null,
        BackgroundMonitorService? backgroundMonitor = null,
        ErrorLoggerService? errorLogger = null,
        TuningOptions? tuning = null,
        IDialogService? dialogService = null,
        ILocalizationService? localizationService = null,
        IUnloadLogParserService? unloadLogParser = null,
        IUnloadEnrichmentStore? unloadEnrichmentStore = null,
        IAoiDefectDictionaryService? aoiDefectDictionary = null,
        IHistoryStore? historyStore = null,
        TimeProvider? timeProvider = null,
        bool enableHistoryPersistence = true)
    {
        AppRootDir = string.IsNullOrWhiteSpace(appRootDir)
            ? App.ResolveAppRootDir()
            : appRootDir;

        _tuning = tuning ?? new TuningOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _errorLogger = errorLogger ?? new ErrorLoggerService(AppRootDir);
        _hasCustomDialogService = dialogService is not null;
        _dialogService = dialogService ?? new WpfDialogService();
        _hasCustomLocalizationService = localizationService is not null;
        _localization = localizationService ?? new LocalizationService();
        _settingsService = settingsService ?? new SettingsService();
        _settings = _settingsService.LoadSettings(AppRootDir);
        _statisticsService = statisticsService ?? new StatisticsService(_settings.MesSpecs);
        _exportService = exportService ?? new ExportService();
        _cameraImageService = cameraImageService ?? new CameraImageService(timeProvider: _timeProvider);
        _logTailReaderService = logTailReaderService ?? new LogTailReaderService();
        var trustedRoots = CollectTrustedRoots(_settings.Machines);
        var dictionaryTrustedRoots = BuildDictionaryTrustedRoots(_settings.Machines, machineRows: null, trustedRoots);
        _aoiDefectDictionary = aoiDefectDictionary ?? new AoiDefectDictionaryService(
            _cameraImageService,
            trustedRoots: dictionaryTrustedRoots);
        _unloadLogParser = unloadLogParser ?? new UnloadLogParserService(_aoiDefectDictionary);
        _unloadEnrichmentStore = unloadEnrichmentStore ?? new UnloadEnrichmentStore(capacity: 0);
        _lastRamRetentionCutoffTicks = ComputeHistoryCutoffTicks();
        if (enableHistoryPersistence)
        {
            if (historyStore is not null)
            {
                _historyStore = historyStore;
            }
            else
            {
                string dbPath = SqliteHistoryStore.ResolveDatabasePath(AppRootDir, out bool redirectedToLocalAppData);
                if (redirectedToLocalAppData)
                {
                    _errorLogger.LogDiagnostic(
                        $"Redirected SQLite history database outside network/UNC root '{AppRootDir}' to '{dbPath}'.");
                }
                _historyStore = new SqliteHistoryStore(
                    dbPath,
                    retentionDays: _tuning.ResolveClampedRetentionDays(),
                    timeProvider: _timeProvider,
                    diagnosticLogger: _errorLogger.LogDiagnostic);
            }
        }
        _historyCoordinator = new HistoryPersistenceCoordinator(
            _historyStore,
            _errorLogger,
            timeProvider: _timeProvider);
        _mesDetailService = mesDetailService ?? new MesDetailService(
            _settings.MesSpecs,
            unloadStore: _unloadEnrichmentStore,
            historyStore: _historyStore);
        _backgroundMonitor = backgroundMonitor ?? new BackgroundMonitorService(
            _logTailReaderService,
            _cameraImageService,
            _mesDetailService,
            _errorLogger,
            _tuning,
            _unloadLogParser,
            _unloadEnrichmentStore,
            trustedRoots,
            _timeProvider);

        var guiState = new GuiDisplayState
        {
            MaxRetainedUnits = _tuning.MaxRetainedUnits,
            TrimBatch = _tuning.SlidingWindowTrimBatch
        };
        DisplayState = new DisplayStateViewModel(guiState);
        DisplayList = DisplayState.DisplayList;
        DisplayState.Cleared += OnDisplayStateCleared;
        guiState.DisplayListReplaced += OnDisplayListReplaced;
        guiState.ArchiveError += (_, ex) => _errorLogger.LogException(ex, "GuiDisplayState.Archive");

        Chart = new ChartViewModel(_statisticsService, _localization, _timeProvider)
        {
            ChartVisualThreshold = _tuning.ChartVisualThreshold,
            MesRecordsProvider = ResolveMesRecordsForChartScope,
            ShiftBoundariesProvider = GetConfiguredShiftBoundaries
        };
        Chart.FilterChanged += OnChartFilterChanged;

        _spcMesCache = new SpcMesCacheCoordinator(
            _backgroundMonitor,
            _errorLogger,
            _tuning,
            AppRootDir,
            GetMachineMesLogCandidates,
            () => MachineRows.Select(r => (r.Name, r.Enabled)).ToArray(),
            () => SelectedSourceIndex,
            GetActiveFilterStartTime,
            GetActiveFilterEndTime,
            () => DisplayState.ScopeUnits,
            () => DisplayState.ScopeSig,
            () => DisplayState.AllUnits.Count,
            IsSpcHistogramViewActive,
            () => Chart.MesRecords is not null || Chart.SpcSampleValues is { Count: > 0 },
            RequestChartRefresh,
            IsUnloadHealthyForMachine,
            OnSpcLoadingStateChanged);

        GridActions = new GridActionsViewModel(_localization);

        // Commands
        SetLanguageCommand = new RelayCommand(ExecuteSetLanguage);
        ToggleMachineConfigCommand = new RelayCommand(() => IsMachineConfigExpanded = !IsMachineConfigExpanded);
        SetStatusFilterCommand = new RelayCommand(ExecuteSetStatusFilter);
        ApplyCurrentShiftFilterCommand = new RelayCommand(ApplyCurrentShiftFilter);
        ApplyTodayFilterCommand = new RelayCommand(ApplyTodayFilter);
        LoadLogCommand = new AsyncRelayCommand(LoadLogsAsync, onError: ex => _errorLogger.LogException(ex, "LoadLogCommand"));
        DismissAlertCommand = new RelayCommand(() =>
        {
            IsAlertVisible = false;
            _latestAlertSeverityTier = 0;
            _latestAlertStreak = 0;
        });
        InspectLatestNgCommand = new AsyncRelayCommand(InspectLatestNgAsync, onError: ex => _errorLogger.LogException(ex, "InspectLatestNgCommand"));
        ToggleAdvancedFiltersCommand = new RelayCommand(() => IsAdvancedFiltersExpanded = !IsAdvancedFiltersExpanded);
        ClearFilterCommand = new RelayCommand(ClearFilter);
        ToggleRealtimeCommand = new RelayCommand(ToggleRealtime);

        CopyCellCommand = new AsyncRelayCommand(ExecuteCopyCellAsync, onError: ex => _errorLogger.LogException(ex, "CopyCellCommand"));
        CopyRowCommand = new AsyncRelayCommand(param => CopySelectedRowsAsync(param as IEnumerable<DisplayRowViewModel>, includeHeader: false), onError: ex => _errorLogger.LogException(ex, "CopyRowCommand"));
        CopyRowWithHeaderCommand = new AsyncRelayCommand(param => CopySelectedRowsAsync(param as IEnumerable<DisplayRowViewModel>, includeHeader: true), onError: ex => _errorLogger.LogException(ex, "CopyRowWithHeaderCommand"));
        CopyPanelCommand = new AsyncRelayCommand(ExecuteCopyPanelAsync, onError: ex => _errorLogger.LogException(ex, "CopyPanelCommand"));
        CopyBluCommand = new AsyncRelayCommand(ExecuteCopyBluAsync, onError: ex => _errorLogger.LogException(ex, "CopyBluCommand"));
        CopyPmntCommand = new AsyncRelayCommand(ExecuteCopyCurrentPmntAsync, onError: ex => _errorLogger.LogException(ex, "CopyPmntCommand"));
        FilterCurrentPmntCommand = new RelayCommand(ExecuteFilterCurrentPmnt);
        FilterCurrentPanelCommand = new RelayCommand(ExecuteFilterCurrentPanel);
        OpenImagesBothCommand = new AsyncRelayCommand(() => OpenPanelImagesAsync(), onError: ex => _errorLogger.LogException(ex, "OpenImagesBothCommand"));
        ShowMesDetailCommand = new AsyncRelayCommand(
            param => ShowMesDetailsForItemAsync(param as DisplayRowViewModel ?? SelectedResultItem),
            canExecute: param => Volatile.Read(ref _isOpeningMesDetail) == 0 && (param is DisplayRowViewModel || SelectedResultItem is not null),
            onError: ex => _errorLogger.LogException(ex, "ShowMesDetailCommand"));
        RefreshCameraHealthCommand = new AsyncRelayCommand(() => UpdateCameraHealthAsync(force: true), onError: ex => _errorLogger.LogException(ex, "RefreshCameraHealthCommand"));
        OpenShiftHeatmapCommand = new RelayCommand(OpenShiftHeatmap);
        OpenErrorTrendChartCommand = new RelayCommand(OpenErrorTrendChart);

        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
        InitializeMachinesAndUserState(initialLogFile, initialLogFile2);
        RefreshLocalizedPropertiesOnLanguageChange();
    }

    public event EventHandler? ChartRefreshRequested;
    public event EventHandler<DisplayRowViewModel>? AutoScrollRequested;

    public ICommand OpenShiftHeatmapCommand { get; }

    public ICommand OpenErrorTrendChartCommand { get; }

    public bool IsErrorTrendChartOpen
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    }

    public string AppRootDir { get; }

    public OtpSettings Settings => _settings;

    public TuningOptions Tuning => _tuning;

    public BackgroundMonitorService BackgroundMonitor => _backgroundMonitor;

    public IUnloadEnrichmentStore UnloadEnrichmentStore => _unloadEnrichmentStore;

    public DisplayStateViewModel DisplayState { get; }

    public GuiDisplayState State => DisplayState.State;

    public IReadOnlyList<UnitRecord> ScopeUnits => DisplayState.ScopeUnits;

    public ChartViewModel Chart { get; }

    public GridActionsViewModel GridActions { get; }

    public ILocalizationService Localization => _localization;

    public string CurrentLanguage => _localization.CurrentLanguage;

    public bool IsLanguageEn => string.Equals(_localization.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);

    public bool IsLanguageZh => string.Equals(_localization.CurrentLanguage, "zh", StringComparison.OrdinalIgnoreCase);

    public bool IsLanguageVi => string.Equals(_localization.CurrentLanguage, "vi", StringComparison.OrdinalIgnoreCase);

    public ICommand SetLanguageCommand { get; }

    private void ExecuteSetLanguage(object? parameter)
    {
        if (parameter is string code && _localization.SetLanguage(code))
        {
            ScheduleUserStateSave();
        }
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CurrentLanguage));
        OnPropertyChanged(nameof(IsLanguageEn));
        OnPropertyChanged(nameof(IsLanguageZh));
        OnPropertyChanged(nameof(IsLanguageVi));
        OnPropertyChanged(nameof(DefectRateText));

        RefreshLocalizedPropertiesOnLanguageChange();
    }

    private void RefreshLocalizedPropertiesOnLanguageChange()
    {
        // 1. Subtitle & SourceFilterItems
        if (MachineRows.Count > 0)
        {
            string namesStr = string.Join(" + ", MachineRows.Select(m => m.Name));
            AppSubtitle = _localization.Format("Header_SubtitleMachines", MachineRows.Count, namesStr);
        }
        else
        {
            AppSubtitle = _localization.Get("Header_SubtitleDefault");
        }

        int prevSourceIdx = SelectedSourceIndex;
        _suppressFilterEvents = true;
        try
        {
            var newSourceItems = new ObservableCollection<string> { _localization.Get("Filter_AllMachines") };
            foreach (var row in MachineRows)
            {
                row.RefreshLocalization();
                newSourceItems.Add(_localization.Format("Filter_OnlyMachineFormat", row.Name));
            }
            SourceFilterItems = newSourceItems;
            SelectedSourceIndex = Math.Clamp(prevSourceIdx, 0, Math.Max(0, newSourceItems.Count - 1));
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        // 2. Realtime button & status + advanced filter button label
        RealtimeButtonText = _localization.Get(IsRealtimeActive ? "Filter_StopRealtime" : "Filter_StartRealtime");
        RealtimeStatusText = _localization.Get(IsRealtimeActive ? "Footer_RtRunning" : "Footer_RtStopped");
        OnPropertyChanged(nameof(AdvancedFilterButtonText));

        // 3. Footer filtered count
        RefreshFilteredCountText();

        // 4. Default alert strings when not actively showing a custom unit alert
        if (!IsAlertVisible)
        {
            AlertTitle = _localization.Get("Alert_NewDefectTitle");
            AlertMessage = _localization.Get("Alert_NewDefectDefault");
        }

        // 5. Sub-ViewModels
        GridActions.RefreshLocalization(_settings.MachinesByName);
        Chart.RefreshLocalization();
        RequestChartRefresh();

        // 6. Re-evaluate metrics strings (ShiftTargetText, KpiAlertLevel, etc.)
        UpdateMetrics(DisplayState.ScopeUnits);

        // 8. Re-apply last localized status indicator
        if (!string.IsNullOrEmpty(_lastStatusKey))
        {
            StatusIndicatorText = _lastStatusArgs is { Length: > 0 }
                ? _localization.Format(_lastStatusKey, _lastStatusArgs)
                : _localization.Get(_lastStatusKey);
            StatusIndicatorColor = _lastStatusColor;
        }
    }

    // --- Header & Machines ---

    public string AppSubtitle
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Multi-Machine Parallel Monitoring";

    public ObservableCollection<MachineRowViewModel> MachineRows
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public bool IsMachineConfigExpanded
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public ICommand ToggleMachineConfigCommand { get; }

    public string StatusIndicatorText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "● Ready";

    public string StatusIndicatorColor
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#38BDF8";

    // --- Alert Banner Properties & Commands ---

    public bool IsAlertVisible
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string AlertTitle
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "NEW DEFECT ALERT:";

    public string AlertMessage
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Defect NG detected...";

    public string AlertTitleColor
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#F87171";

    public string AlertBackground
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#241218";

    public string AlertBorderBrush
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#EF4444";

    public ICommand DismissAlertCommand { get; }
    public ICommand InspectLatestNgCommand { get; }

    private Task InspectLatestNgAsync()
    {
        DisplayRowViewModel? targetRow = null;
        var shownUnits = DisplayState.ShownUnits;
        if (!string.IsNullOrWhiteSpace(_latestAlertPanelName))
        {
            for (int i = shownUnits.Count - 1; i >= 0; i--)
            {
                var u = shownUnits[i];
                if ((u.IsNg || GuiDisplayState.UnitHasAoiNg(u)) &&
                    string.Equals(u.PanelName, _latestAlertPanelName, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(_latestAlertSource) ||
                     string.Equals(u.Source, _latestAlertSource, StringComparison.OrdinalIgnoreCase)))
                {
                    targetRow = (uint)i < (uint)DisplayList.Count
                        ? DisplayList[i]
                        : DisplayState.State.GetOrCreateDisplayRow(u, _settings.MachinesByName);
                    break;
                }
            }

            if (targetRow is null)
            {
                var allUnits = DisplayState.AllUnits;
                for (int i = allUnits.Count - 1; i >= 0; i--)
                {
                    var u = allUnits[i];
                    if ((u.IsNg || GuiDisplayState.UnitHasAoiNg(u)) &&
                        string.Equals(u.PanelName, _latestAlertPanelName, StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrWhiteSpace(_latestAlertSource) ||
                         string.Equals(u.Source, _latestAlertSource, StringComparison.OrdinalIgnoreCase)))
                    {
                        targetRow = DisplayState.State.GetOrCreateDisplayRow(u, _settings.MachinesByName);
                        break;
                    }
                }
            }
        }

        if (targetRow is null)
        {
            for (int i = shownUnits.Count - 1; i >= 0; i--)
            {
                var u = shownUnits[i];
                if (u.IsNg || GuiDisplayState.UnitHasAoiNg(u))
                {
                    targetRow = (uint)i < (uint)DisplayList.Count
                        ? DisplayList[i]
                        : DisplayState.State.GetOrCreateDisplayRow(u, _settings.MachinesByName);
                    break;
                }
            }

            if (targetRow is null)
            {
                var allUnits = DisplayState.AllUnits;
                for (int i = allUnits.Count - 1; i >= 0; i--)
                {
                    var u = allUnits[i];
                    if (u.IsNg || GuiDisplayState.UnitHasAoiNg(u))
                    {
                        targetRow = DisplayState.State.GetOrCreateDisplayRow(u, _settings.MachinesByName);
                        break;
                    }
                }
            }
        }

        return targetRow is not null ? ShowMesDetailsForItemAsync(targetRow) : Task.CompletedTask;
    }

    // --- Context Menu / Cell Actions ---

    public ICommand CopyCellCommand { get; }
    public ICommand CopyRowCommand { get; }
    public ICommand CopyRowWithHeaderCommand { get; }
    public ICommand CopyPanelCommand { get; }
    public ICommand CopyBluCommand { get; }
    public ICommand CopyPmntCommand { get; }
    public ICommand FilterCurrentPmntCommand { get; }
    public ICommand FilterCurrentPanelCommand { get; }
    public ICommand OpenImagesBothCommand { get; }
    public ICommand ShowMesDetailCommand { get; }

    private Task<bool> WriteClipboardAsync(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Task.FromResult(false);
        return ClipboardWriterOverride is not null
            ? ClipboardWriterOverride(text)
            : GridActionsViewModel.SetSafeClipboardAsync(text, _tuning.ClipboardRetries, _tuning.ClipboardRetryDelayMs);
    }

    private async Task CopyTextToClipboardAsync(string? text, string prefixKey, string? customColumnLabel = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (await WriteClipboardAsync(text).ConfigureAwait(true))
        {
            string prefix = !string.IsNullOrEmpty(customColumnLabel)
                ? _localization.Format(prefixKey, customColumnLabel)
                : _localization.Get(prefixKey);
            SetStatus($"{prefix}: {text}", "#10B981");
        }
    }

    public Task CopyDoubleClickedCellAsync(DisplayRowViewModel? item, string? colProp, string? colHeader = null)
    {
        if (item is null || string.IsNullOrEmpty(colProp)) return Task.CompletedTask;
        string val = GridActionsViewModel.GetCellValueByProperty(item, colProp);
        return CopyTextToClipboardAsync(val, "Status_CopiedColFormat", colHeader ?? colProp);
    }

    private Task ExecuteCopyCellAsync()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        string prop = GridActions.LastRightClickedColProp;
        if (item is null || string.IsNullOrEmpty(prop)) return Task.CompletedTask;

        string val = GridActionsViewModel.GetCellValueByProperty(item, prop);
        return CopyTextToClipboardAsync(val, "Status_CopiedPrefix");
    }

    public async Task CopySelectedRowsAsync(IEnumerable<DisplayRowViewModel>? rows, bool includeHeader = false)
    {
        var list = (rows ?? GridActions.SelectedRowsProvider?.Invoke())?.Where(r => r is not null).ToList() ?? [];
        if (list.Count == 0)
        {
            var fallback = GridActions.LastRightClickedItem ?? SelectedResultItem;
            if (fallback is not null) list.Add(fallback);
        }
        if (list.Count == 0) return;

        string clipText = GridActionsViewModel.FormatSelectedRows(list, includeHeader, _localization);
        if (await WriteClipboardAsync(clipText).ConfigureAwait(true))
        {
            if (list.Count == 1)
            {
                SetStatusLoc("Status_CopiedOneRow", "#10B981");
            }
            else
            {
                SetStatusLoc("Status_CopiedRowsFormat", "#10B981", list.Count);
            }
        }
    }

    private Task ExecuteCopyPanelAsync()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        return CopyTextToClipboardAsync(item?.PanelName, "Status_CopiedPanel");
    }

    private Task ExecuteCopyBluAsync()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        return CopyTextToClipboardAsync(item?.BluName, "Status_CopiedBlu");
    }

    private Task ExecuteCopyCurrentPmntAsync()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        return CopyTextToClipboardAsync(item?.PMNT, "Status_CopiedPmnt");
    }

    private void ExecuteFilterCurrentPmnt()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        if (item is not null && !string.IsNullOrEmpty(item.PMNT))
        {
            _suppressFilterEvents = true;
            try { SearchPmnt = item.PMNT; }
            finally { _suppressFilterEvents = false; }
            ApplyFilter();
        }
    }

    private void ExecuteFilterCurrentPanel()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        if (item is not null && !string.IsNullOrEmpty(item.PanelName))
        {
            _suppressFilterEvents = true;
            try { SearchPanel = item.PanelName; }
            finally { _suppressFilterEvents = false; }
            ApplyFilter();
        }
    }

    public Task OpenPanelImagesAsync(CameraTargetSide targetSide = CameraTargetSide.Both) =>
        OpenPanelImagesForRowAsync(GridActions.LastRightClickedItem ?? SelectedResultItem, targetSide);

    private void RefreshTrustedRoots()
    {
        var trustedRoots = CollectTrustedRoots(_settings.Machines, MachineRows);
        var dictionaryTrustedRoots = BuildDictionaryTrustedRoots(_settings.Machines, MachineRows, trustedRoots);
        _aoiDefectDictionary.UpdateTrustedRoots(dictionaryTrustedRoots);
        _backgroundMonitor.UpdateTrustedLogRoots(trustedRoots);
    }

    private static List<string> CollectTrustedRoots(
        IReadOnlyList<MachineConfig> settingsMachines,
        IEnumerable<MachineRowViewModel>? machineRows = null)
    {
        var roots = new List<string>(settingsMachines.Count * 4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            string trimmed = path.Trim();
            if (seen.Add(trimmed))
                roots.Add(trimmed);
        }

        foreach (var m in settingsMachines)
        {
            if (m is null)
                continue;

            AddCandidate(m.LogPath);
            AddCandidate(m.MesLogPath);
            AddCandidate(m.UnloadLogPath);
            if (m.Images is not null)
            {
                foreach (var img in m.Images)
                {
                    AddCandidate(img?.Root);
                }
            }
        }

        if (machineRows is not null)
        {
            foreach (var row in machineRows)
            {
                if (row is null)
                    continue;

                AddCandidate(row.LogPath);
                AddCandidate(row.MesLogPath);
                AddCandidate(row.UnloadLogPath);
            }
        }

        return roots;
    }

    private static IReadOnlyList<string> BuildDictionaryTrustedRoots(
        IReadOnlyList<MachineConfig> machines,
        IEnumerable<MachineRowViewModel>? machineRows,
        IReadOnlyList<string> baseRoots)
    {
        var roots = new List<string>(baseRoots.Count + machines.Count * 2 + 4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string r in baseRoots)
        {
            string trimmed = r.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                roots.Add(trimmed);
        }

        foreach (var machine in machines)
        {
            if (machine is null)
                continue;

            AddGoArmsRootCandidates(machine.LogPath, roots, seen);
            AddGoArmsRootCandidates(machine.UnloadLogPath, roots, seen);
        }

        if (machineRows is not null)
        {
            foreach (var row in machineRows)
            {
                if (row is null)
                    continue;

                AddGoArmsRootCandidates(row.LogPath, roots, seen);
                AddGoArmsRootCandidates(row.UnloadLogPath, roots, seen);
            }
        }

        return roots;
    }

    private static void AddGoArmsRootCandidates(string? logPath, List<string> roots, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(logPath))
            return;

        string? logsDir = Path.GetDirectoryName(logPath.Trim());
        string? goArmsRoot = !string.IsNullOrWhiteSpace(logsDir) ? Path.GetDirectoryName(logsDir) : null;
        if (string.IsNullOrWhiteSpace(goArmsRoot))
            return;

        if (seen.Add(goArmsRoot))
            roots.Add(goArmsRoot);

        string generalCfg = Path.Combine(goArmsRoot, "GeneralCfg");
        if (seen.Add(generalCfg))
            roots.Add(generalCfg);
    }

    private static IReadOnlyList<string>? BuildMachineImageAllowedRoots(
        MachineConfig? machine,
        MachineRowViewModel? machineRow,
        IReadOnlyList<MachineConfig> allMachines,
        IReadOnlyList<MachineRowViewModel> allMachineRows)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectLogDirs(string? logPath, string? unloadLogPath)
        {
            if (!string.IsNullOrWhiteSpace(logPath))
            {
                string? logDir = Path.GetDirectoryName(logPath.Trim());
                if (!string.IsNullOrWhiteSpace(logDir) && seen.Add(logDir))
                    roots.Add(logDir);
            }

            if (!string.IsNullOrWhiteSpace(unloadLogPath))
            {
                string? unloadDir = Path.GetDirectoryName(unloadLogPath.Trim());
                if (!string.IsNullOrWhiteSpace(unloadDir) && seen.Add(unloadDir))
                    roots.Add(unloadDir);
            }
        }

        void CollectFromMachine(MachineConfig cfg)
        {
            if (cfg.Images is not null)
            {
                foreach (var img in cfg.Images)
                {
                    if (img is not null && !string.IsNullOrWhiteSpace(img.Root))
                    {
                        string trimmed = img.Root.Trim();
                        if (seen.Add(trimmed))
                            roots.Add(trimmed);
                    }
                }
            }

            CollectLogDirs(cfg.LogPath, cfg.UnloadLogPath);
        }

        void CollectFromRow(MachineRowViewModel row) =>
            CollectLogDirs(row.LogPath, row.UnloadLogPath);

        if (machine is not null || machineRow is not null)
        {
            if (machine is not null)
                CollectFromMachine(machine);
            if (machineRow is not null)
                CollectFromRow(machineRow);
        }
        else
        {
            if (allMachines is not null)
            {
                foreach (var m in allMachines)
                {
                    if (m is not null)
                        CollectFromMachine(m);
                }
            }

            if (allMachineRows is not null)
            {
                foreach (var r in allMachineRows)
                {
                    if (r is not null)
                        CollectFromRow(r);
                }
            }
        }

        return roots.Count > 0 ? roots : null;
    }

    public async Task OpenPanelImagesForRowAsync(DisplayRowViewModel? item, CameraTargetSide targetSide = CameraTargetSide.Both)
    {
        if (item is null) return;

        string panel = item.PanelName;
        if (string.IsNullOrWhiteSpace(panel))
        {
            SetStatusLoc("Status_NoPanelForImages", "#EF4444");
            return;
        }

        string source = item.Source;
        string? cameraLogPath = item.CameraLogPath;

        MachineConfig? machineConfig = null;
        MachineRowViewModel? machineRow = null;
        if (!string.IsNullOrWhiteSpace(source))
        {
            _settings.MachinesByName.TryGetValue(source, out machineConfig);
            machineRow = MachineRows.FirstOrDefault(r => string.Equals(r.Name, source, StringComparison.OrdinalIgnoreCase));
        }

        CancellationToken shutdownToken = TryCaptureShutdownToken();
        if (_disposed || shutdownToken.IsCancellationRequested)
            return;

        IReadOnlyList<CameraImageConfig> images = machineConfig?.Images ?? [];
        IReadOnlyList<string>? allowedRoots = BuildMachineImageAllowedRoots(machineConfig, machineRow, _settings.Machines, MachineRows);

        // 1. Prioritize direct UnLoad_1.log camera folder path when available
        if (!string.IsNullOrWhiteSpace(cameraLogPath))
        {
            SetStatusLoc("Status_SearchingImagesFormat", "#F59E0B", panel, source);
            string? resolvedDirect;
            try
            {
                resolvedDirect = await _cameraImageService.FindPanelImageFolderAsync(
                    rootPath: string.Empty,
                    panelName: panel,
                    sideCode: string.Empty,
                    timestamp: item.Timestamp,
                    preferredFolderPath: cameraLogPath,
                    allowedRoots: allowedRoots,
                    cancellationToken: shutdownToken);
            }
            catch (OperationCanceledException) when (_disposed || shutdownToken.IsCancellationRequested)
            {
                return;
            }

            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            if (!string.IsNullOrWhiteSpace(resolvedDirect))
            {
                try
                {
                    if (SecurityPathValidator.IsTrustedFactoryPath(resolvedDirect, allowedRoots))
                    {
                        LaunchExplorerFolder(Path.GetFullPath(resolvedDirect.Trim()));
                        SetStatusLoc("Status_OpenedImagesFormat", "#38BDF8", panel, source, 1);
                        return;
                    }

                    _errorLogger.LogDiagnostic(
                        $"Blocked untrusted direct UnLoad image directory open request: '{resolvedDirect}'.");
                }
                catch (Exception ex)
                {
                    _errorLogger.LogException(ex, "OpenPanelImagesForRowAsync.DirectUnload");
                }
            }
        }

        var targets = new List<PanelImageSearchTarget>(images.Count);
        if (targetSide == CameraTargetSide.Left)
        {
            if (images.Count >= 1)
                targets.Add(new PanelImageSearchTarget(images[0].Root, images[0].Code, images[0].Code));
        }
        else if (targetSide == CameraTargetSide.Right)
        {
            if (images.Count >= 2)
                targets.Add(new PanelImageSearchTarget(images[1].Root, images[1].Code, images[1].Code));
        }
        else
        {
            string station = item.AoiWorkStation?.Trim() ?? string.Empty;
            var orderedImages = !string.IsNullOrWhiteSpace(station)
                ? images.OrderByDescending(c =>
                      !string.IsNullOrWhiteSpace(c.Code) &&
                      station.StartsWith(c.Code, StringComparison.OrdinalIgnoreCase))
                  .ToList()
                : images;

            foreach (var img in orderedImages)
            {
                targets.Add(new PanelImageSearchTarget(img.Root, img.Code, img.Code));
            }
        }

        if (targets.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(cameraLogPath))
            {
                SetStatusLoc("Status_ImageFolderNotFoundFormat", "#EF4444", panel, source);
            }
            else
            {
                SetStatusLoc("Status_ImagesNotConfiguredFormat", "#EF4444", source);
            }
            return;
        }

        SetStatusLoc("Status_SearchingImagesFormat", "#F59E0B", panel, source);

        IReadOnlyList<PanelImageSearchResult> searchResults;
        try
        {
            searchResults = await _backgroundMonitor.FindPanelImagesAsync(
                targets,
                panel,
                item.Timestamp,
                _tuning.ImageSearchTimeoutSec,
                cancellationToken: shutdownToken,
                cameraLogPath: cameraLogPath);
        }
        catch (OperationCanceledException) when (_disposed || shutdownToken.IsCancellationRequested)
        {
            return;
        }

        if (_disposed || shutdownToken.IsCancellationRequested)
            return;

        int openedCount = 0;
        var openedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offlineList = new List<string>();
        string? errText = null;

        // Prefer exact panel matches (!IsFallback) before date-level fallback folders
        var orderedResults = searchResults
            .OrderBy(r => r.IsFallback ? 1 : 0)
            .ToList();

        foreach (var r in orderedResults)
        {
            if (r.Offline)
            {
                offlineList.Add($"{r.Side} ({r.Root})");
                continue;
            }
            if (!string.IsNullOrEmpty(r.Error) && string.IsNullOrEmpty(errText))
            {
                errText = r.Error;
            }
            if (!string.IsNullOrWhiteSpace(r.DirectoryPath))
            {
                try
                {
                    string[]? trustedNetBiosRoots =
                        !string.IsNullOrWhiteSpace(r.Root) &&
                        !SecurityPathValidator.ExtractUncServerName(r.Root).Contains('.')
                            ? [r.Root]
                            : null;

                    if (!SecurityPathValidator.IsTrustedFactoryPath(r.DirectoryPath, trustedNetBiosRoots) ||
                        (!string.IsNullOrWhiteSpace(r.Root) &&
                         !SecurityPathValidator.IsPathWithinOrEqualRoot(r.Root, r.DirectoryPath)))
                    {
                        _errorLogger.LogDiagnostic(
                            $"Blocked untrusted panel image directory open request: '{r.DirectoryPath}' (root: '{r.Root}').");
                        errText = $"Blocked untrusted path: {r.DirectoryPath}";
                        continue;
                    }

                    string fullDirPath = Path.GetFullPath(r.DirectoryPath.Trim());
                    if (!openedDirs.Add(fullDirPath))
                        continue;

                    LaunchExplorerFolder(fullDirPath);
                    openedCount++;
                    if (!r.IsFallback)
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    errText = ex.Message;
                }
            }
        }

        if (openedCount > 0)
        {
            SetStatusLoc("Status_OpenedImagesFormat", "#38BDF8", panel, source, openedCount);
        }
        else if (offlineList.Count > 0)
        {
            SetStatusLoc("Status_ImageHostOfflineFormat", "#EF4444", string.Join(", ", offlineList));
        }
        else if (!string.IsNullOrEmpty(errText))
        {
            SetStatusLoc("Status_ImageSearchErrorFormat", "#EF4444", errText);
        }
        else
        {
            SetStatusLoc("Status_ImageFolderNotFoundFormat", "#EF4444", panel, source);
        }
    }

    private static void LaunchExplorerFolder(string fullDirectoryPath)
    {
        var psi = new ProcessStartInfo("explorer.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(fullDirectoryPath);
        Process.Start(psi);
    }

    public IReadOnlyList<string> GetMachineMesLogCandidates(string source)
    {
        var candidates = new List<string>();
        var mRow = MachineRows.FirstOrDefault(r => string.Equals(r.Name, source, StringComparison.OrdinalIgnoreCase));

        void AddIfUnique(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            string trimmed = candidate.Trim();
            if (!candidates.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(trimmed);
            }
        }

        if (mRow is not null)
        {
            AddIfUnique(mRow.MesLogPath);
            if (!string.IsNullOrWhiteSpace(mRow.LogPath))
            {
                string? otpDir = Path.GetDirectoryName(mRow.LogPath.Trim());
                if (!string.IsNullOrWhiteSpace(otpDir))
                {
                    AddIfUnique(Path.Combine(otpDir, "MES_1.log"));
                }
            }
        }

        if (_settings.MachinesByName.TryGetValue(source, out var cfg))
        {
            AddIfUnique(cfg.MesLogPath);
            if (!string.IsNullOrWhiteSpace(cfg.LogPath))
            {
                string? otpDir = Path.GetDirectoryName(cfg.LogPath.Trim());
                if (!string.IsNullOrWhiteSpace(otpDir))
                {
                    AddIfUnique(Path.Combine(otpDir, "MES_1.log"));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(AppRootDir))
        {
            AddIfUnique(Path.Combine(AppRootDir, "logs", "MES_1.log"));
        }

        return candidates;
    }

    private IReadOnlyList<MesPanelDetailRecord> ResolveMesRecordsForChartScope(IReadOnlyList<UnitRecord> scopeUnits) =>
        _disposed ? [] : _spcMesCache.ResolveForChartScope(scopeUnits);

    private bool IsErrorTrendChartActive() =>
        IsErrorTrendChartOpen || SelectedTabIndex == 1;

    private bool IsSpcHistogramViewActive() =>
        Chart.DisplayMode == ChartDisplayMode.SpcHistogram && IsErrorTrendChartActive();

    internal bool IsSpcMesCacheStale() => _spcMesCache.IsCacheStale();

    internal void InvalidateSpcMesCache(bool clearRecords) => _spcMesCache.Invalidate(clearRecords);

    internal void TriggerSpcMesLoadIfNeeded(IReadOnlyList<UnitRecord>? scopeUnits = null)
    {
        if (!_disposed)
        {
            _spcMesCache.TriggerLoadIfNeeded(scopeUnits);
        }
    }

    internal Task WaitForActiveSpcMesLoadAsync() => _spcMesCache.WaitForActiveLoadAsync();

    internal Task RefreshSpcMesRecordsAsync(IReadOnlyList<UnitRecord>? scopeUnits = null, bool forceRefresh = false) =>
        _disposed ? Task.CompletedTask : _spcMesCache.RefreshAsync(scopeUnits, forceRefresh);

    private void CancelActiveSpcMesLoad() => _spcMesCache.CancelActiveLoad();

    private void OnSpcLoadingStateChanged(bool isLoading)
    {
        _ = isLoading;
        if (_disposed)
            return;

        var dispatcher = ResolveUiDispatcher();
        if (dispatcher is null)
        {
            if (!_disposed)
            {
                Chart.IsSpcLoading = _spcMesCache.IsLoading;
            }
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (dispatcher.CheckAccess())
        {
            if (!_disposed)
            {
                Chart.IsSpcLoading = _spcMesCache.IsLoading;
            }
            return;
        }

        try
        {
            _ = dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
            {
                if (_disposed || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                Chart.IsSpcLoading = _spcMesCache.IsLoading;
            }));
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    internal void ReportUnexpectedUiError(Exception ex, string context) =>
        _errorLogger.LogException(ex, context);

    public async Task ShowMesDetailsForItemAsync(DisplayRowViewModel? item)
    {
        if (item is null || Interlocked.CompareExchange(ref _isOpeningMesDetail, 1, 0) != 0) return;

        CancellationToken shutdownToken = TryCaptureShutdownToken();
        (ShowMesDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        try
        {
            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            string panelName = item.PanelName;
            if (string.IsNullOrWhiteSpace(panelName) || string.Equals(panelName, "N/A", StringComparison.OrdinalIgnoreCase))
            {
                SetStatusLoc("Status_NoValidPanelForMes", "#F59E0B");
                ShowNotificationIfInteractive(
                    _localization.Get("Dlg_NoValidPanelForMesMsg"),
                    _localization.Get("Dlg_NotificationTitle"),
                    DialogMessageSeverity.Warning);
                return;
            }

            string source = item.Source;
            var candidates = GetMachineMesLogCandidates(source);
            var cachedUnloadDetails = _mesDetailService.GetCachedUnloadMesDetails(panelName, source);
            if (cachedUnloadDetails.Count > 0 || item.HasAoiOrUnloadData)
            {
                string fastMesPath = cachedUnloadDetails.Count > 0 && !string.IsNullOrWhiteSpace(cachedUnloadDetails[0].SourceFile)
                    ? cachedUnloadDetails[0].SourceFile
                    : (candidates.Count > 0 ? candidates[0] : string.Empty);
                SetStatusLoc("Status_LoadedMesDetailsFormat", "#38BDF8", panelName, cachedUnloadDetails.Count);
                OpenMesDetailDialogForItem(item, cachedUnloadDetails, fastMesPath);
                return;
            }

            var historyDetails = await TryLoadHistoryMesDetailsAsync(source, panelName, shutdownToken);
            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            if (historyDetails.Count > 0)
            {
                string historyMesPath = !string.IsNullOrWhiteSpace(historyDetails[0].SourceFile)
                    ? historyDetails[0].SourceFile
                    : (candidates.Count > 0 ? candidates[0] : string.Empty);
                SetStatusLoc("Status_LoadedMesDetailsFormat", "#38BDF8", panelName, historyDetails.Count);
                OpenMesDetailDialogForItem(item, historyDetails, historyMesPath);
                return;
            }

            if (candidates.Count == 0)
            {
                SetStatusLoc("Status_MesNotConfiguredFormat", "#F59E0B", source);
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_MesNotConfiguredMsgFormat", source),
                    _localization.Get("Dlg_MesNotFoundTitle"),
                    DialogMessageSeverity.Warning);
                return;
            }

            using var busyScope = EnterBusyScope();
            SetStatusLoc("Status_LookingUpMesFormat", "#F59E0B", panelName, source);

            var res = await _backgroundMonitor.FindMesDetailsAsync(
                candidates,
                panelName,
                _tuning.ImageSearchTimeoutSec,
                cancellationToken: shutdownToken,
                machine: source);

            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            if (!string.IsNullOrEmpty(res.Error))
            {
                SetStatusLoc("Status_MesReadErrorFormat", "#EF4444", res.Error);
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_MesReadErrorMsgFormat", res.Error),
                    _localization.Get("Dlg_ErrorTitle"),
                    DialogMessageSeverity.Error);
                return;
            }

            if (!res.FoundFile)
            {
                SetStatusLoc("Status_MesNotFoundOrLostFormat", "#EF4444", source);
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_MesNotFoundMsgFormat", source, res.MesPath),
                    _localization.Get("Dlg_MesNotFoundTitle"),
                    DialogMessageSeverity.Warning);
                return;
            }

            if (res.Details.Count == 0)
            {
                SetStatusLoc("Status_NoMesDataFormat", "#F59E0B", panelName);
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_NoMesBodyMsgFormat", panelName, res.MesPath),
                    _localization.Get("Dlg_NoMesDataTitle"),
                    DialogMessageSeverity.Information);
                return;
            }

            SetStatusLoc("Status_LoadedMesDetailsFormat", "#38BDF8", panelName, res.Details.Count);
            OpenMesDetailDialogForItem(item, res.Details, res.MesPath);
        }
        catch (OperationCanceledException) when (_disposed || shutdownToken.IsCancellationRequested)
        {
        }
        finally
        {
            Volatile.Write(ref _isOpeningMesDetail, 0);
            (ShowMesDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    private void OpenShiftHeatmap()
    {
        if (_disposed) return;

        var ngItems = BuildAllScopeNgItems();
        if (_activeShiftHeatmapVm is { IsDisposed: false } existing)
        {
            existing.UiDispatcherOverride = UiDispatcherOverride;
            existing.UpdateScopeItems(ngItems);
            _dialogService.ShowShiftHeatmapWindow(existing);
            return;
        }

        var vm = new ShiftHeatmapViewModel(
            ngItems,
            _aoiDefectDictionary,
            _localization,
            InspectPanelFromHeatmapAsync,
            UiDispatcherOverride);
        vm.Disposed += OnShiftHeatmapDisposed;
        _activeShiftHeatmapVm = vm;
        _dialogService.ShowShiftHeatmapWindow(vm);
    }

    private void OpenErrorTrendChart()
    {
        if (_disposed) return;

        SetErrorTrendChartOpen(true);
        _dialogService.ShowErrorTrendChartWindow(this);
    }

    internal void SetErrorTrendChartOpen(bool isOpen)
    {
        if (_disposed)
        {
            IsErrorTrendChartOpen = false;
            return;
        }

        bool wasOpen = IsErrorTrendChartOpen;
        IsErrorTrendChartOpen = isOpen;

        if (!isOpen)
            return;

        if (!wasOpen)
        {
            if (IsSpcHistogramViewActive())
            {
                TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
            }

            RequestChartRefresh();
            return;
        }

        if (IsSpcHistogramViewActive() && IsSpcMesCacheStale())
        {
            TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
        }

        if (_chartDirty)
        {
            RequestChartRefresh();
        }
    }

    private Dispatcher? ResolveUiDispatcher() => UiDispatcherOverride ?? Application.Current?.Dispatcher;

    private void OnDisplayStateCleared(object? sender, EventArgs e)
    {
        CancelPendingFilterRebuild();
        _unitsByMachinePanel.Clear();
    }

    private void RequestThrottledShiftHeatmapSync()
    {
        if (_disposed || _activeShiftHeatmapVm is null || _activeShiftHeatmapVm.IsDisposed)
            return;

        var dispatcher = ResolveUiDispatcher();
        if (dispatcher is null || !IsRealtimeActive)
        {
            _heatmapSyncTimer?.Stop();
            SyncActiveShiftHeatmapScope();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (_heatmapSyncTimer is null)
        {
            _heatmapSyncTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(750)
            };
            _heatmapSyncTimer.Tick += OnHeatmapSyncTimerTick;
        }

        if (!_heatmapSyncTimer.IsEnabled)
        {
            _heatmapSyncTimer.Start();
        }
    }

    private void OnHeatmapSyncTimerTick(object? sender, EventArgs e)
    {
        _heatmapSyncTimer?.Stop();
        SyncActiveShiftHeatmapScope();
    }

    private void SyncActiveShiftHeatmapScope()
    {
        if (_disposed || _activeShiftHeatmapVm is null || _activeShiftHeatmapVm.IsDisposed)
            return;

        _activeShiftHeatmapVm.UpdateScopeItems(BuildAllScopeNgItems());
    }

    private void OnShiftHeatmapDisposed(object? sender, EventArgs e)
    {
        if (sender is ShiftHeatmapViewModel vm)
        {
            vm.Disposed -= OnShiftHeatmapDisposed;
            if (ReferenceEquals(_activeShiftHeatmapVm, vm))
            {
                _heatmapSyncTimer?.Stop();
                _activeShiftHeatmapVm = null;
            }
        }
    }

    private Task InspectPanelFromHeatmapAsync(DisplayRowViewModel selectedRow) =>
        ShowMesDetailsForItemAsync(selectedRow);

    private void OpenMesDetailDialogForItem(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesPath)
    {
        IReadOnlyList<CameraImageConfig>? cameras = _settings.MachinesByName.TryGetValue(item.Source, out var mCfg)
            ? mCfg.Images
            : null;
        _dialogService.ShowMesDetailDialog(
            item,
            details,
            mesPath,
            _backgroundMonitor,
            cameras,
            _aoiDefectDictionary,
            row => OpenPanelImagesForRowAsync(row),
            LoadMesDetailPayloadForRowAsync,
            _localization);
    }

    private List<DisplayRowViewModel> BuildAllScopeNgItems()
    {
        var scopeUnits = DisplayState.ScopeUnits;
        var items = new List<DisplayRowViewModel>();
        int rowNum = 0;

        foreach (var unit in scopeUnits)
        {
            if (!unit.IsNg && !GuiDisplayState.UnitHasAoiNg(unit))
                continue;

            rowNum++;
            items.Add(DisplayState.State.GetOrCreateDisplayRow(unit, _settings.MachinesByName, rowNum));
        }

        return items;
    }

    private void UpsertUnloadRunsToStores(IReadOnlyList<UnloadRecordInfo> runs)
    {
        _unloadEnrichmentStore.UpsertRange(runs);
        if (_mesDetailService is not MesDetailService mds || !mds.SharesUnloadStore(_unloadEnrichmentStore))
        {
            _mesDetailService.RegisterUnloadRecords(runs);
        }
    }

    private async Task<IReadOnlyList<MesPanelDetailRecord>> TryLoadHistoryMesDetailsAsync(
        string source,
        string panelName,
        CancellationToken ct)
    {
        if (_historyStore is null || _disposed || ct.IsCancellationRequested)
            return [];

        try
        {
            string? machine = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
            var runs = await _historyStore
                .QueryUnloadRunsByPanelAsync(machine, panelName.Trim(), OTPSoftware.Core.Services.UnloadEnrichmentStore.MaxRunsPerPanel, ct)
                .ConfigureAwait(false);
            if (runs.Count == 0 || _disposed || ct.IsCancellationRequested)
                return [];

            UpsertUnloadRunsToStores(runs);
            return _mesDetailService.GetCachedUnloadMesDetails(panelName, source);
        }
        catch (OperationCanceledException) when (_disposed || ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (_disposed || ct.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            _errorLogger.LogDiagnostic($"SQLite MES history lookup skipped for '{panelName}': {ex.Message}");
            return [];
        }
    }

    private async Task<MesDetailLoadPayload?> LoadMesDetailPayloadForRowAsync(DisplayRowViewModel row, CancellationToken ct)
    {
        if (row is null ||
            string.IsNullOrWhiteSpace(row.PanelName) ||
            string.Equals(row.PanelName, "N/A", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();

        string source = row.Source;
        IReadOnlyList<CameraImageConfig>? cameras = _settings.MachinesByName.TryGetValue(source, out var mCfg)
            ? mCfg.Images
            : null;
        var candidates = GetMachineMesLogCandidates(source);

        var cachedOrHistoryDetails = _mesDetailService.GetCachedUnloadMesDetails(row.PanelName, source);
        if (cachedOrHistoryDetails.Count == 0)
        {
            cachedOrHistoryDetails = await TryLoadHistoryMesDetailsAsync(source, row.PanelName, ct).ConfigureAwait(false);
        }

        if (cachedOrHistoryDetails.Count > 0)
        {
            string historyMesPath = !string.IsNullOrWhiteSpace(cachedOrHistoryDetails[0].SourceFile)
                ? cachedOrHistoryDetails[0].SourceFile
                : (candidates.Count > 0 ? candidates[0] : string.Empty);
            return new MesDetailLoadPayload(row, cachedOrHistoryDetails, historyMesPath, cameras);
        }

        var res = await _backgroundMonitor.FindMesDetailsAsync(
            candidates,
            row.PanelName,
            _tuning.ImageSearchTimeoutSec,
            cancellationToken: ct,
            machine: source).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        if (res.Details.Count == 0 && !row.HasAoiOrUnloadData)
        {
            return null;
        }

        return new MesDetailLoadPayload(row, res.Details, res.MesPath, cameras);
    }

    public void SetStatus(string text, string color = "#38BDF8")
    {
        _lastStatusKey = null;
        _lastStatusArgs = null;
        _lastStatusColor = color;
        StatusIndicatorText = text;
        StatusIndicatorColor = color;
    }

    public void SetStatusLoc(string key, string color = "#38BDF8", params object?[] args)
    {
        _lastStatusKey = key;
        _lastStatusColor = color;
        _lastStatusArgs = args;
        StatusIndicatorText = args is { Length: > 0 }
            ? _localization.Format(key, args)
            : _localization.Get(key);
        StatusIndicatorColor = color;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        _disposed = true;

        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);
        DisplayState.Cleared -= OnDisplayStateCleared;
        State.DisplayListReplaced -= OnDisplayListReplaced;
        Chart.FilterChanged -= OnChartFilterChanged;
        CancelPendingFilterRebuild();

        if (_heatmapSyncTimer is not null)
        {
            _heatmapSyncTimer.Stop();
            _heatmapSyncTimer.Tick -= OnHeatmapSyncTimerTick;
            _heatmapSyncTimer = null;
        }

        if (_filterDebounceTimer is not null)
        {
            _filterDebounceTimer.Stop();
            _filterDebounceTimer.Tick -= OnFilterDebounceTimerTick;
            _filterDebounceTimer = null;
        }

        if (_hasPendingStateSave && !_suppressStateSave)
        {
            SaveCurrentUserState();
        }

        if (_stateSaveDebounceTimer is not null)
        {
            _stateSaveDebounceTimer.Stop();
            _stateSaveDebounceTimer.Tick -= OnStateSaveDebounceTimerTick;
            _stateSaveDebounceTimer = null;
        }

        foreach (var row in MachineRows)
        {
            row.PropertyChanged -= OnMachineRowPropertyChanged;
        }

        StopBackgroundActivities();
        CancelShutdownCtsSafe();
        if (_activeShiftHeatmapVm is { } heatmapVm)
        {
            heatmapVm.Disposed -= OnShiftHeatmapDisposed;
            heatmapVm.Dispose();
            _activeShiftHeatmapVm = null;
        }
        _spcMesCache.Dispose();
        _backgroundMonitor.Dispose();
        try
        {
            _historyCoordinator.FlushAndDisposeAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "MainViewModel.Dispose.HistoryCoordinator");
        }
        DisplayState.Dispose();
        DisplayState.State.Dispose();
        _unitsByMachinePanel.Clear();
        _checkpointEligibleStreams.Clear();
        _lastObservedStreamOffsets.Clear();
        _lastCheckpointMaxTimestampTicks.Clear();
        _shutdownCts.Dispose();
    }
}
