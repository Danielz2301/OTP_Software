namespace OTPSoftware.App.ViewModels;

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

/// <summary>
/// ViewModel for the dark-mode MES Parameter Details &amp; single-panel AOI Defect Map dialog window.
/// Coordinates per-panel defect table inspection, async MES fallback loading, and camera folder launch.
/// Uses C# 14 <c>field</c> contextual keyword in property setters.
/// </summary>
public sealed class MesDetailViewModel : ViewModelBase, IDisposable
{
    public const double MinImageZoom = 1.0;
    public const double MaxImageZoom = 8.0;

    private readonly ILocalizationService _localization;
    private readonly IAoiDefectDictionaryService _defectDictionary;
    private readonly Func<DisplayRowViewModel, Task>? _openImageFolderAsync;
    private readonly Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? _mesFallbackLoaderAsync;

    private DisplayRowViewModel _item;
    private IReadOnlyList<MesPanelDetailRecord> _details;
    private long _loadGeneration;
    private List<MesParameterRow> _sortedParameters = [];
    private DispatcherTimer? _searchDebounceTimer;
    private CancellationTokenSource? _mesFallbackCts;
    private string _rawMesResult = string.Empty;
    private string _rawAoiResult = string.Empty;
    private string _rawAoiDefectCode = string.Empty;
    private string _rawAoiDefectGrade = string.Empty;
    private string _rawDefectCodes = string.Empty;
    private bool _defectCodesFromOtp;
    private bool _hasCopiedPanel;
    private bool _hasCopiedTable;
    private string _builtDefectCodeContext = string.Empty;
    private volatile bool _disposed;

    public MesDetailViewModel(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor = null,
        IReadOnlyList<CameraImageConfig>? cameraConfigs = null,
        ILocalizationService? localizationService = null,
        IAoiDefectDictionaryService? defectDictionary = null,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync = null,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(details);

        _item = item;
        _details = details;
        _ = backgroundMonitor;
        _ = cameraConfigs;
        _localization = localizationService ?? LocalizationService.Default;
        _defectDictionary = defectDictionary ?? AoiDefectDictionaryService.Default;
        _openImageFolderAsync = openImageFolderAsync;
        _mesFallbackLoaderAsync = mesFallbackLoaderAsync;

        CopyButtonText = _localization.Get("MesDetail_CopyTableBtn");
        CopyPanelButtonText = _localization.Get("MesDetail_CopyPanel");

        CopyCommand = new AsyncRelayCommand(
            CopyParameterTableAsync,
            onError: ex => CopyStatusMessage = _localization.Format("MesDetail_CopyErrorFormat", ex.Message));
        CopyPanelCommand = new AsyncRelayCommand(
            CopyPanelAsync,
            onError: ex => CopyStatusMessage = _localization.Format("MesDetail_CopyErrorFormat", ex.Message));
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        ClearParameterSearchCommand = new RelayCommand(() => ParameterSearchText = string.Empty);

        ZoomInImageCommand = new RelayCommand(() => ZoomImageBy(1.25));
        ZoomOutImageCommand = new RelayCommand(() => ZoomImageBy(1.0 / 1.25));
        ResetImageZoomCommand = new RelayCommand(ResetImageZoom);

        FocusDefectCommand = new RelayCommand(param => FocusDefect(param as AoiDefectRowViewModel));
        OpenImageFolderCommand = new AsyncRelayCommand(
            OpenImageFolderCoreAsync,
            () => CanOpenImageFolder,
            onError: ex => ErrorLoggerService.Default.LogException(ex, "MesDetailViewModel.OpenImageFolderCommand"));

        ApplyLoadedItemState(item, details, mesLogPath, allowMesFallback: true);

        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
    }

    public event Action? RequestClose;

    public event EventHandler? ImageZoomChanged;

    public event EventHandler<AoiDefectRowViewModel?>? FocusDefectRequested;

    public ILocalizationService Localization => _localization;

    internal IAoiDefectDictionaryService DefectDictionary => _defectDictionary;

    internal bool HasOpenImageFolderCallback => _openImageFolderAsync is not null;

    internal bool HasMesFallbackLoader => _mesFallbackLoaderAsync is not null;

    public string PanelName
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanOpenImageFolder));
                (OpenImageFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    } = string.Empty;

    public string Source
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string Pmnt
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string MesLogPath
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
    } = string.Empty;

    public string TimeFormatted
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string BluName
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public string RoiLocation
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public string DefectCodes
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public bool IsMultiRun
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public ObservableCollection<string> RunItems
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public int SelectedRunIndex
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                if (value >= 0 && value < _details.Count)
                {
                    ApplyEntry(_details[value]);
                }
            }
        }
    } = -1;

    public string LogTime
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string TestResultText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string TestResultForeground
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#10B981";

    public string OtpStatusText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "OK";

    public string OtpStatusForeground
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#10B981";

    public string AoiStatusText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string AoiStatusForeground
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#94A3B8";

    public string AoiWorkStation
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public string TaktTimeDisplay
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public ObservableCollection<MesParameterRow> Parameters
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public string ParameterSearchText
    {
        get => field;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(field, normalized, StringComparison.Ordinal))
            {
                field = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasParameterSearchText));
                if (normalized.Length == 0 || Application.Current?.Dispatcher is null)
                {
                    ApplyParameterFilter();
                }
                else
                {
                    ScheduleParameterFilter();
                }
            }
        }
    } = string.Empty;

    public bool ShowNgOnly
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                ApplyParameterFilter();
            }
        }
    }

    public int TotalParameterCount
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ParameterCountSummary));
            }
        }
    }

    public int NgParameterCount
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasNgParameters));
                OnPropertyChanged(nameof(NgFilterLabel));
            }
        }
    }

    public int FilteredParameterCount
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ParameterCountSummary));
            }
        }
    }

    public string CopyStatusMessage
    {
        get => field;
        private set
        {
            if (!string.Equals(field, value, StringComparison.Ordinal))
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCopyStatusMessage));
            }
        }
    } = string.Empty;

    public bool HasNgParameters => NgParameterCount > 0;

    public bool HasParameterSearchText => !string.IsNullOrEmpty(ParameterSearchText);

    public bool HasCopyStatusMessage => !string.IsNullOrEmpty(CopyStatusMessage);

    public string NgFilterLabel => _localization.Format("MesDetail_NgOnlyFormat", NgParameterCount);

    public string ParameterCountSummary =>
        FilteredParameterCount == TotalParameterCount
            ? _localization.Format("MesDetail_ParamCountFormat", TotalParameterCount)
            : _localization.Format("MesDetail_ParamFilteredCountFormat", FilteredParameterCount, TotalParameterCount);

    public string CopyButtonText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string CopyPanelButtonText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    // --- Panel Map Spatial Zoom ---

    public double ZoomFactor
    {
        get => ImageZoomFactor;
        set => ImageZoomFactor = value;
    }

    public double ImageZoomFactor
    {
        get => field;
        set
        {
            double clamped = Math.Clamp(value, MinImageZoom, MaxImageZoom);
            if (Math.Abs(field - clamped) > 0.0001)
            {
                field = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ZoomFactor));
                OnPropertyChanged(nameof(ImageZoomText));
                ImageZoomChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    } = MinImageZoom;

    public string ImageZoomText => $"{(int)Math.Round(ImageZoomFactor * 100)}%";

    public void ZoomImageBy(double multiplier)
    {
        ImageZoomFactor = Math.Clamp(ImageZoomFactor * multiplier, MinImageZoom, MaxImageZoom);
    }

    public void ResetImageZoom()
    {
        bool changed = Math.Abs(ImageZoomFactor - MinImageZoom) > 0.0001;
        ImageZoomFactor = MinImageZoom;
        if (!changed)
        {
            ImageZoomChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // --- Panel Map State ---

    public ObservableCollection<AoiDefectRowViewModel> DefectRows
    {
        get => field;
        private set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public AoiDefectRowViewModel? SelectedDefectRow
    {
        get => field;
        set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                OnPropertyChanged();
                FocusDefectRequested?.Invoke(this, value);
            }
        }
    }

    public AoiAbnormalKind ActiveAbnormalKind
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasPanelDefectPoints));
                OnPropertyChanged(nameof(HasSpatialEmptyOverlay));
                OnPropertyChanged(nameof(SpatialEmptyStateMessage));
            }
        }
    } = AoiAbnormalKind.None;

    public bool HasPanelDefectPoints => ActiveAbnormalKind == AoiAbnormalKind.None && DefectRows.Count > 0;

    public bool HasSpatialEmptyOverlay => !HasPanelDefectPoints;

    public string SpatialEmptyStateMessage
    {
        get
        {
            if (ActiveAbnormalKind == AoiAbnormalKind.PicAbnormal)
            {
                return _localization.Format("MesDetail_EmptyPicAbnormalFormat", _defectDictionary.GetPicAbnormalCode(Source));
            }

            if (ActiveAbnormalKind == AoiAbnormalKind.AlgAbnormal)
            {
                return _localization.Format("MesDetail_EmptyAlgAbnormalFormat", _defectDictionary.GetAlgAbnormalCode(Source));
            }

            if (DefectRows.Count > 0)
            {
                return string.Empty;
            }

            if (_item.IsAoiOk || IsRawOkResult(_rawAoiResult))
            {
                return _localization.Get("MesDetail_EmptyAoiOk");
            }

            return _localization.Get("MesDetail_EmptyNoSpatialData");
        }
    }

    public bool HasAbnormalBadges => ActiveAbnormalKind != AoiAbnormalKind.None;

    public string AbnormalBadgeText
    {
        get
        {
            if (ActiveAbnormalKind == AoiAbnormalKind.PicAbnormal)
            {
                return _localization.Format(
                    "MesDetail_AbnormalPanelBadgeFormat",
                    _defectDictionary.GetPicAbnormalCode(Source),
                    _localization.Get("MesDetail_PicAbnormalLabel"));
            }

            if (ActiveAbnormalKind == AoiAbnormalKind.AlgAbnormal)
            {
                return _localization.Format(
                    "MesDetail_AbnormalPanelBadgeFormat",
                    _defectDictionary.GetAlgAbnormalCode(Source),
                    _localization.Get("MesDetail_AlgAbnormalLabel"));
            }

            return string.Empty;
        }
    }

    // --- Async MES Fallback & Footer ---

    public bool IsMesLoading
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public bool CanOpenImageFolder =>
        !_disposed &&
        _openImageFolderAsync is not null &&
        !string.IsNullOrWhiteSpace(PanelName) &&
        !string.Equals(PanelName, "N/A", StringComparison.OrdinalIgnoreCase);

    public ICommand CopyCommand { get; }

    public ICommand CopyPanelCommand { get; }

    public ICommand CloseCommand { get; }

    public ICommand ClearParameterSearchCommand { get; }

    public ICommand ZoomInImageCommand { get; }

    public ICommand ZoomOutImageCommand { get; }

    public ICommand ResetImageZoomCommand { get; }

    public ICommand FocusDefectCommand { get; }

    public ICommand OpenImageFolderCommand { get; }

    private void ApplyLoadedItemState(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        bool allowMesFallback)
    {
        _item = item;
        _details = details;

        MesLogPath = mesLogPath ?? string.Empty;
        PanelName = item.PanelName ?? string.Empty;
        Source = item.Source ?? string.Empty;
        Pmnt = item.PMNT ?? string.Empty;
        TimeFormatted = item.TimeFormatted ?? string.Empty;
        BluName = !string.IsNullOrWhiteSpace(item.BluName) ? item.BluName : "-";
        RoiLocation = "-";

        _hasCopiedPanel = false;
        CopyPanelButtonText = _localization.Get("MesDetail_CopyPanel");
        _hasCopiedTable = false;
        CopyButtonText = _localization.Get("MesDetail_CopyTableBtn");
        CopyStatusMessage = string.Empty;

        ApplyDetailsCore(details);
        RefreshPanelSpatialState(resetSelection: true);

        if (allowMesFallback &&
            details.Count == 0 &&
            _mesFallbackLoaderAsync is not null &&
            !string.IsNullOrWhiteSpace(PanelName))
        {
            _ = LoadFallbackMesDetailsAsync(item, Volatile.Read(ref _loadGeneration));
        }
    }

    private void ApplyDetailsCore(IReadOnlyList<MesPanelDetailRecord> details)
    {
        SelectedRunIndex = -1;
        ApplyAoiMetadata(entry: null);

        if (details.Count > 1)
        {
            IsMultiRun = true;
            BuildRunItems();
            SelectedRunIndex = details.Count - 1;
        }
        else if (details.Count == 1)
        {
            IsMultiRun = false;
            RunItems = [];
            ApplyEntry(details[0]);
        }
        else
        {
            IsMultiRun = false;
            RunItems = [];
            LogTime = _item.TimeFormatted ?? string.Empty;
            _rawMesResult = _item.MesResult ?? string.Empty;
            TestResultText = LocalizeMesResultText(_rawMesResult);
            TestResultForeground = IsMesFailText(_rawMesResult) ? "#EF4444" : "#10B981";
            _sortedParameters = [];
            TotalParameterCount = 0;
            NgParameterCount = 0;
            ApplyParameterFilter();
            UpdateOtpStatusPresentation(entry: null);
            UpdateDefectCodesPresentation(entry: null);
        }
    }

    private void ApplyMesFallbackPayload(MesDetailLoadPayload payload)
    {
        string prevDefectCode = _builtDefectCodeContext;
        string prevAoiResult = _rawAoiResult;
        var prevAbnormal = ActiveAbnormalKind;

        _details = payload.Details;
        if (!string.IsNullOrWhiteSpace(payload.MesLogPath))
        {
            MesLogPath = payload.MesLogPath;
        }

        ApplyDetailsCore(payload.Details);

        string nextDefectCode = !string.IsNullOrWhiteSpace(_rawAoiDefectCode) ? _rawAoiDefectCode : _item.AoiDefectCode;
        var nextAbnormal = _item.AoiAbnormalKind != AoiAbnormalKind.None
            ? _item.AoiAbnormalKind
            : _defectDictionary.ResolveAbnormalKind(Source, nextDefectCode);

        if (nextAbnormal != prevAbnormal ||
            !string.Equals(nextDefectCode, prevDefectCode, StringComparison.OrdinalIgnoreCase))
        {
            RefreshPanelSpatialState(resetSelection: false);
        }
        else if (!string.Equals(_rawAoiResult, prevAoiResult, StringComparison.OrdinalIgnoreCase))
        {
            OnPropertyChanged(nameof(SpatialEmptyStateMessage));
        }
    }

    private async Task LoadFallbackMesDetailsAsync(DisplayRowViewModel targetItem, long expectedGen)
    {
        if (_disposed || _mesFallbackLoaderAsync is null)
            return;

        var cts = new CancellationTokenSource();
        CancelCtsOnly(Interlocked.Exchange(ref _mesFallbackCts, cts));

        if (_disposed || Volatile.Read(ref _loadGeneration) != expectedGen)
        {
            Interlocked.CompareExchange(ref _mesFallbackCts, null, cts);
            cts.Dispose();
            return;
        }

        IsMesLoading = true;
        var ct = cts.Token;

        try
        {
            MesDetailLoadPayload? payload = await _mesFallbackLoaderAsync(targetItem, ct);
            if (_disposed ||
                ct.IsCancellationRequested ||
                Volatile.Read(ref _loadGeneration) != expectedGen ||
                !ReferenceEquals(_item, targetItem))
            {
                return;
            }

            if (payload is not null && payload.Details.Count > 0)
            {
                await BackgroundMonitorService.InvokeOnUiThreadAsync(() =>
                {
                    if (_disposed ||
                        ct.IsCancellationRequested ||
                        Volatile.Read(ref _loadGeneration) != expectedGen ||
                        !ReferenceEquals(_item, targetItem))
                    {
                        return;
                    }

                    ApplyMesFallbackPayload(payload);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorLoggerService.Default.LogException(ex, "MesDetailViewModel.LoadFallbackMesDetailsAsync");
        }
        finally
        {
            if (!_disposed && Volatile.Read(ref _loadGeneration) == expectedGen)
            {
                await BackgroundMonitorService.InvokeOnUiThreadAsync(() =>
                {
                    if (!_disposed && Volatile.Read(ref _loadGeneration) == expectedGen)
                    {
                        IsMesLoading = false;
                    }
                });
            }

            Interlocked.CompareExchange(ref _mesFallbackCts, null, cts);
            cts.Dispose();
        }
    }

    private void RefreshPanelSpatialState(bool resetSelection)
    {
        string codeToCheck = !string.IsNullOrWhiteSpace(_rawAoiDefectCode) ? _rawAoiDefectCode : _item.AoiDefectCode;
        _builtDefectCodeContext = codeToCheck ?? string.Empty;

        var previousSelected = resetSelection ? null : SelectedDefectRow;
        if (resetSelection)
        {
            SelectedDefectRow = null;
        }

        var rebuilt = AoiSpatialPalette.BuildSortedDefectRows(
            _item,
            _builtDefectCodeContext,
            _defectDictionary,
            _localization,
            out var abnormal);
        DefectRows = rebuilt;
        ActiveAbnormalKind = abnormal;

        if (!resetSelection && previousSelected is not null)
        {
            AoiDefectRowViewModel? matching = null;
            foreach (var candidate in rebuilt)
            {
                if (candidate.Point.Equals(previousSelected.Point) ||
                    (candidate.Rank == previousSelected.Rank &&
                     string.Equals(candidate.DefectCodeDisplay, previousSelected.DefectCodeDisplay, StringComparison.Ordinal)))
                {
                    matching = candidate;
                    break;
                }
            }
            SelectedDefectRow = matching;
        }

        OnPropertyChanged(nameof(HasPanelDefectPoints));
        OnPropertyChanged(nameof(HasSpatialEmptyOverlay));
        OnPropertyChanged(nameof(SpatialEmptyStateMessage));
        NotifyAbnormalBadgeState();
    }

    private void FocusDefect(AoiDefectRowViewModel? row)
    {
        if (row is null)
            return;

        if (!ReferenceEquals(SelectedDefectRow, row))
        {
            SelectedDefectRow = row;
        }
        else
        {
            FocusDefectRequested?.Invoke(this, row);
        }
    }

    private Task OpenImageFolderCoreAsync()
    {
        if (_disposed || _openImageFolderAsync is null || !CanOpenImageFolder)
            return Task.CompletedTask;

        return _openImageFolderAsync(_item);
    }

    private void NotifyAbnormalBadgeState()
    {
        OnPropertyChanged(nameof(HasAbnormalBadges));
        OnPropertyChanged(nameof(AbnormalBadgeText));
    }

    private void ApplyEntry(MesPanelDetailRecord? entry)
    {
        if (entry is null) return;
        LogTime = !string.IsNullOrEmpty(entry.LogTime) ? entry.LogTime : (_item.TimeFormatted ?? string.Empty);
        RoiLocation = !string.IsNullOrWhiteSpace(entry.RoiLocation) ? entry.RoiLocation : "-";

        string entryMes = entry.MesResult ?? string.Empty;
        string itemMes = _item.MesResult ?? string.Empty;
        _rawMesResult = entryMes.Contains("Fail", StringComparison.OrdinalIgnoreCase) ? entryMes
            : !string.IsNullOrWhiteSpace(entryMes) ? entryMes
            : !string.IsNullOrWhiteSpace(itemMes) ? itemMes
            : "Successful";

        TestResultText = LocalizeMesResultText(_rawMesResult);
        TestResultForeground = IsMesFailText(_rawMesResult) ? "#EF4444" : "#10B981";

        ApplyAoiMetadata(entry);

        _sortedParameters = entry.Parameters
            .OrderByDescending(IsNgParameter)
            .ThenBy(static p => p.Index)
            .ToList();

        TotalParameterCount = _sortedParameters.Count;
        NgParameterCount = _sortedParameters.Count(IsNgParameter);
        ApplyParameterFilter();

        UpdateOtpStatusPresentation(entry);
        UpdateDefectCodesPresentation(entry);
    }

    private void UpdateOtpStatusPresentation(MesPanelDetailRecord? entry)
    {
        string otpError = ExtractOtpErrorText(entry);
        bool isOtpNg = _item.IsNG ||
                       otpError.Length > 0 ||
                       (entry is not null && entry.Parameters.Any(IsNgParameter));

        if (isOtpNg)
        {
            OtpStatusText = otpError.Length > 0 ? $"NG ({otpError})" : "NG";
            OtpStatusForeground = "#EF4444";
        }
        else
        {
            OtpStatusText = "OK";
            OtpStatusForeground = "#10B981";
        }
    }

    private string ExtractOtpErrorText(MesPanelDetailRecord? entry)
    {
        string fromItemErrors = FormatRawTokensDeduplicated(_item.Errors);
        if (fromItemErrors.Length > 0)
            return fromItemErrors;

        if (entry is not null && !string.IsNullOrWhiteSpace(entry.OtpDefectCode))
        {
            string[] segments = entry.OtpDefectCode.Split(
                ['|', ',', ';', '[', ']'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var ngGroups = new List<string>();
            var seenGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string seg in segments)
            {
                if (!seg.EndsWith("-NG", StringComparison.OrdinalIgnoreCase) || seg.Length <= 3)
                    continue;

                string token = seg[..^3].Trim();
                if (token.StartsWith("OTP-", StringComparison.OrdinalIgnoreCase) && token.Length > 4)
                {
                    token = token[4..].Trim();
                }

                if (token.Length > 0 && seenGroups.Add(token))
                {
                    ngGroups.Add(token);
                }
            }

            if (ngGroups.Count > 0)
                return string.Join(", ", ngGroups);
        }

        if (entry is { Parameters.Count: > 0 })
        {
            var allNgNames = new List<string>();
            var seenParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in entry.Parameters)
            {
                if (!IsNgParameter(p))
                    continue;

                string name = p.ParamName?.Trim() ?? string.Empty;
                if (name.Length == 0 ||
                    string.Equals(name, "-", StringComparison.Ordinal) ||
                    string.Equals(name, "(Empty)", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "(No parameters)", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "OTPDEFECTVALUE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seenParams.Add(name))
                {
                    allNgNames.Add(name);
                }
            }

            if (allNgNames.Count > 0)
            {
                var concreteNames = allNgNames
                    .Where(static n =>
                        !string.Equals(n, "result", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(n, "opticsresult", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(n, "afresult", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                return string.Join(", ", concreteNames.Count > 0 ? concreteNames : allNgNames);
            }
        }

        return string.Empty;
    }

    private void UpdateDefectCodesPresentation(MesPanelDetailRecord? entry)
    {
        // Prioritize OTP error names whenever the panel failed OTP, even if AOI also failed.
        string otpError = ExtractOtpErrorText(entry);
        if (otpError.Length > 0)
        {
            _defectCodesFromOtp = true;
            _rawDefectCodes = otpError;
            DefectCodes = otpError;
            return;
        }

        _defectCodesFromOtp = false;

        if (TryApplyDefectCodesSource(entry?.DefectCodes))
            return;

        if (IsRawNgAoi() && TryApplyDefectCodesSource(_rawAoiDefectCode))
            return;

        if ((_item.IsAoiNg || IsRawNgAoi()) && TryApplyDefectCodesSource(_item.AoiDefectCode))
            return;

        _rawDefectCodes = string.Empty;
        DefectCodes = "-";
    }

    private static string FormatRawTokensDeduplicated(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string[] tokens = raw.Split(
            ['|', ',', ';', '[', ']'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
            return string.Empty;

        var unique = new List<string>(tokens.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string token in tokens)
        {
            if (token.Length == 0 ||
                string.Equals(token, "-", StringComparison.Ordinal) ||
                string.Equals(token, "NONE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "N/A", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "NULL", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (seen.Add(token))
            {
                unique.Add(token);
            }
        }

        return unique.Count > 0 ? string.Join(", ", unique) : string.Empty;
    }

    private bool TryApplyDefectCodesSource(string? rawSource)
    {
        if (string.IsNullOrWhiteSpace(rawSource))
            return false;

        string formatted = FormatDefectNames(rawSource);
        if (string.Equals(formatted, "-", StringComparison.Ordinal))
            return false;

        _rawDefectCodes = rawSource;
        DefectCodes = formatted;
        return true;
    }

    private string FormatDefectNames(string? rawDefectCodes) =>
        FormatDefectNames(rawDefectCodes, _defectDictionary, _localization, Source);

    internal static string FormatDefectNames(
        string? rawDefectCodes,
        IAoiDefectDictionaryService defectDictionary,
        ILocalizationService localization,
        string? machine = null)
    {
        ArgumentNullException.ThrowIfNull(defectDictionary);
        ArgumentNullException.ThrowIfNull(localization);

        if (string.IsNullOrWhiteSpace(rawDefectCodes))
            return "-";

        string[] tokens = rawDefectCodes.Split(
            ['|', ',', ';', '[', ']'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
            return "-";

        var uniqueNames = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string token in tokens)
        {
            if (token.Length == 0 ||
                string.Equals(token, "-", StringComparison.Ordinal) ||
                string.Equals(token, "NONE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "N/A", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "NULL", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var meta = defectDictionary.Classify(machine, new AoiDefectPoint { DefectCode = token });
            string displayName = meta.AbnormalKind switch
            {
                AoiAbnormalKind.PicAbnormal => ResolveLocalizedOrFallback(
                    localization, "MesDetail_PicAbnormalLabel", !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name.Trim() : "PicAbnormal"),
                AoiAbnormalKind.AlgAbnormal => ResolveLocalizedOrFallback(
                    localization, "MesDetail_AlgAbnormalLabel", !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name.Trim() : "AlgAbnormal"),
                _ => !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name.Trim() : token
            };

            if (!string.IsNullOrWhiteSpace(displayName) && seen.Add(displayName))
            {
                uniqueNames.Add(displayName);
            }
        }

        return uniqueNames.Count > 0 ? string.Join(", ", uniqueNames) : "-";
    }

    private static string ResolveLocalizedOrFallback(
        ILocalizationService localization,
        string key,
        string fallback)
    {
        string value = localization.Get(key);
        return !string.IsNullOrWhiteSpace(value) && !string.Equals(value, key, StringComparison.Ordinal)
            ? value.Trim()
            : fallback;
    }

    private void ApplyAoiMetadata(MesPanelDetailRecord? entry)
    {
        string workStation = !string.IsNullOrWhiteSpace(entry?.WorkStation)
            ? entry.WorkStation.Trim()
            : (!string.IsNullOrWhiteSpace(_item.AoiWorkStation) ? _item.AoiWorkStation.Trim() : "-");
        AoiWorkStation = workStation;

        double? aoiTt = entry?.AoiTaktTime ?? _item.AoiTaktTime;
        double? otpMs = entry?.OtpTotalTimeMs ?? _item.OtpTotalTimeMs;
        if (aoiTt is { } tt && double.IsFinite(tt) && otpMs is { } ms && double.IsFinite(ms))
        {
            TaktTimeDisplay = $"{tt.ToString("0.##", CultureInfo.InvariantCulture)}s (OTP {ms.ToString("0", CultureInfo.InvariantCulture)} ms)";
        }
        else if (aoiTt is { } ttOnly && double.IsFinite(ttOnly))
        {
            TaktTimeDisplay = $"{ttOnly.ToString("0.##", CultureInfo.InvariantCulture)}s";
        }
        else if (otpMs is { } msOnly && double.IsFinite(msOnly))
        {
            TaktTimeDisplay = $"{msOnly.ToString("0", CultureInfo.InvariantCulture)} ms";
        }
        else if (!string.IsNullOrWhiteSpace(_item.TaktTimeText))
        {
            TaktTimeDisplay = _item.TaktTimeText.Trim();
        }
        else
        {
            TaktTimeDisplay = "-";
        }

        _rawAoiResult = !string.IsNullOrWhiteSpace(entry?.AoiResult)
            ? entry.AoiResult.Trim()
            : (_item.AoiResult?.Trim() ?? string.Empty);
        _rawAoiDefectCode = !string.IsNullOrWhiteSpace(entry?.AoiDefectCode)
            ? entry.AoiDefectCode.Trim()
            : (_item.AoiDefectCode?.Trim() ?? string.Empty);
        _rawAoiDefectGrade = !string.IsNullOrWhiteSpace(entry?.AoiDefectGrade)
            ? entry.AoiDefectGrade.Trim()
            : (_item.AoiDefectGrade?.Trim() ?? string.Empty);

        UpdateAoiStatusPresentation();
    }

    private void UpdateAoiStatusPresentation()
    {
        if (string.IsNullOrEmpty(_rawAoiResult) && string.IsNullOrEmpty(_rawAoiDefectCode))
        {
            if (!string.IsNullOrWhiteSpace(_item.AoiStatusText) &&
                !string.Equals(_item.AoiStatusText.Trim(), "-", StringComparison.Ordinal))
            {
                string rawItemStatus = _item.AoiStatusText.Trim();
                if (_item.IsAoiNg)
                {
                    int colonIdx = rawItemStatus.IndexOf(':');
                    if (colonIdx > 0 && colonIdx + 1 < rawItemStatus.Length)
                    {
                        string prefix = rawItemStatus[..colonIdx].Trim();
                        string suffix = rawItemStatus[(colonIdx + 1)..].Trim();
                        string translated = FormatDefectNames(suffix);
                        rawItemStatus = !string.Equals(translated, "-", StringComparison.Ordinal)
                            ? $"{prefix} ({translated})"
                            : suffix.Length > 0 ? $"{prefix} ({suffix})" : prefix;
                    }
                }

                AoiStatusText = rawItemStatus;
                AoiStatusForeground = _item.IsAoiNg ? "#EF4444" : (_item.IsAoiOk ? "#10B981" : "#94A3B8");
            }
            else
            {
                AoiStatusText = _localization.Get("MesDetail_AoiPending");
                AoiStatusForeground = "#94A3B8";
            }
            return;
        }

        bool isOk = IsRawOkResult(_rawAoiResult);
        bool isNg = IsRawNgAoi();

        string baseLabel = string.IsNullOrEmpty(_rawAoiResult) ? "NG" : _rawAoiResult;
        if (!string.IsNullOrEmpty(_rawAoiDefectCode))
        {
            string defectDisplay = FormatDefectNames(_rawAoiDefectCode);
            if (string.Equals(defectDisplay, "-", StringComparison.Ordinal))
            {
                defectDisplay = _rawAoiDefectCode;
            }

            string detail = !string.IsNullOrEmpty(_rawAoiDefectGrade)
                ? $"{defectDisplay} / {_rawAoiDefectGrade}"
                : defectDisplay;
            AoiStatusText = $"{baseLabel} ({detail})";
        }
        else
        {
            AoiStatusText = baseLabel;
        }

        AoiStatusForeground = isNg ? "#EF4444" : (isOk ? "#10B981" : "#94A3B8");
    }

    private bool IsRawNgAoi() =>
        (!string.IsNullOrEmpty(_rawAoiResult) &&
         !IsRawOkResult(_rawAoiResult) &&
         !_rawAoiResult.Equals("-", StringComparison.Ordinal) &&
         !_rawAoiResult.Equals("N/A", StringComparison.OrdinalIgnoreCase)) ||
        !string.IsNullOrEmpty(_rawAoiDefectCode);

    private static bool IsRawOkResult(string? rawResult) =>
        !string.IsNullOrWhiteSpace(rawResult) &&
        (rawResult.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase) ||
         rawResult.Trim().Equals("PASS", StringComparison.OrdinalIgnoreCase));

    private static bool IsMesFailText(string? rawResult) =>
        !string.IsNullOrWhiteSpace(rawResult) &&
        (rawResult.Contains("Fail", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(rawResult.Trim(), "NG", StringComparison.OrdinalIgnoreCase));

    private string LocalizeMesResultText(string? rawResult)
    {
        string trimmed = rawResult?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || string.Equals(trimmed, "Successful", StringComparison.OrdinalIgnoreCase))
        {
            return _localization.Get("MesDetail_Successful");
        }
        return trimmed;
    }

    private void BuildRunItems()
    {
        int prevIndex = SelectedRunIndex;
        var runs = new ObservableCollection<string>();
        for (int i = 0; i < _details.Count; i++)
        {
            var d = _details[i];
            runs.Add(_localization.Format("MesDetail_RunItemFormat", i + 1, d.LogTime, LocalizeMesResultText(d.MesResult)));
        }
        RunItems = runs;
        if (prevIndex >= 0 && prevIndex < runs.Count)
        {
            SelectedRunIndex = prevIndex;
        }
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => RefreshLocalization();

    public void RefreshLocalization()
    {
        if (IsMultiRun)
        {
            BuildRunItems();
        }
        TestResultText = LocalizeMesResultText(_rawMesResult);
        if (!_defectCodesFromOtp)
        {
            DefectCodes = FormatDefectNames(_rawDefectCodes);
        }
        UpdateAoiStatusPresentation();
        CopyButtonText = _hasCopiedTable
            ? _localization.Get("MesDetail_CopiedBtn")
            : _localization.Get("MesDetail_CopyTableBtn");
        CopyPanelButtonText = _hasCopiedPanel
            ? _localization.Get("MesDetail_CopiedBtn")
            : _localization.Get("MesDetail_CopyPanel");

        foreach (var defectRow in DefectRows)
        {
            defectRow.RefreshLocalization(_localization);
        }

        OnPropertyChanged(nameof(NgFilterLabel));
        OnPropertyChanged(nameof(ParameterCountSummary));
        OnPropertyChanged(nameof(SpatialEmptyStateMessage));
        NotifyAbnormalBadgeState();
    }

    private static bool IsNgParameter(MesParameterRow row) =>
        string.Equals(row.StatusText, "NG", StringComparison.OrdinalIgnoreCase);

    private void ScheduleParameterFilter()
    {
        if (_disposed) return;

        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _searchDebounceTimer.Tick += OnSearchDebounceTimerTick;
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnSearchDebounceTimerTick(object? sender, EventArgs e)
    {
        _searchDebounceTimer?.Stop();
        ApplyParameterFilter();
    }

    private void ApplyParameterFilter()
    {
        _searchDebounceTimer?.Stop();
        if (_disposed) return;

        string query = ParameterSearchText?.Trim() ?? string.Empty;
        bool hasQuery = query.Length > 0;

        IEnumerable<MesParameterRow> filtered = _sortedParameters;
        if (ShowNgOnly)
        {
            filtered = filtered.Where(IsNgParameter);
        }

        if (hasQuery)
        {
            filtered = filtered.Where(p =>
                (p.DefectCodeGroup?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.ParamName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.ParamValue?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.Spec?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.StatusText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        var list = filtered as IList<MesParameterRow> ?? filtered.ToList();
        Parameters = new ObservableCollection<MesParameterRow>(list);
        FilteredParameterCount = list.Count;
        _hasCopiedTable = false;
        CopyButtonText = _localization.Get("MesDetail_CopyTableBtn");
        CopyStatusMessage = string.Empty;
    }

    private async Task CopyPanelAsync()
    {
        if (string.IsNullOrWhiteSpace(PanelName)) return;
        if (await GridActionsViewModel.SetSafeClipboardAsync(PanelName))
        {
            _hasCopiedPanel = true;
            CopyPanelButtonText = _localization.Get("MesDetail_CopiedBtn");
        }
    }

    private async Task CopyParameterTableAsync()
    {
        int idx = _details.Count > 1 && SelectedRunIndex >= 0 ? SelectedRunIndex : 0;
        string logTime = (idx >= 0 && idx < _details.Count) ? _details[idx].LogTime : LogTime;
        var visibleRows = Parameters.ToList();

        var sb = new StringBuilder();
        sb.AppendLine(_localization.Format("MesDetail_CopyHeaderFormat", PanelName, Pmnt, Source, logTime));
        sb.Append("#\t")
          .Append(_localization.Get("MesDetail_Col_TestCode")).Append('\t')
          .Append(_localization.Get("MesDetail_Col_ParamName")).Append('\t')
          .Append(_localization.Get("MesDetail_Col_MeasuredValue")).Append('\t')
          .Append(_localization.Get("MesDetail_Col_StandardSpec")).Append('\t')
          .Append(_localization.Get("MesDetail_Col_Evaluation")).AppendLine();
        foreach (var p in visibleRows)
        {
            sb.Append(p.Index).Append('\t')
              .Append(p.DefectCodeGroup).Append('\t')
              .Append(p.ParamName).Append('\t')
              .Append(p.ParamValue).Append('\t')
              .Append(p.Spec).Append('\t')
              .Append(p.StatusText).AppendLine();
        }

        string tableText = sb.ToString().TrimEnd('\r', '\n');
        if (await GridActionsViewModel.SetSafeClipboardAsync(tableText))
        {
            _hasCopiedTable = true;
            CopyButtonText = _localization.Get("MesDetail_CopiedBtn");
            CopyStatusMessage = visibleRows.Count == 1
                ? _localization.Get("MesDetail_CopiedOneRow")
                : _localization.Format("MesDetail_CopiedRowsFormat", visibleRows.Count);
        }
    }

    private static void CancelCtsOnly(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);

        if (_searchDebounceTimer is not null)
        {
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Tick -= OnSearchDebounceTimerTick;
            _searchDebounceTimer = null;
        }

        Interlocked.Increment(ref _loadGeneration);
        CancelCtsOnly(Interlocked.Exchange(ref _mesFallbackCts, null));
    }
}
