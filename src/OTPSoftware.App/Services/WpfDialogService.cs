namespace OTPSoftware.App.Services;

using System.IO;
using System.Windows;
using Microsoft.Win32;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

/// <summary>
/// Default WPF implementation of <see cref="IDialogService"/> for desktop UI dialogs and notifications.
/// </summary>
public sealed class WpfDialogService : IDialogService
{
    private ShiftHeatmapWindow? _activeShiftHeatmapWindow;
    private ErrorTrendChartWindow? _activeErrorTrendChartWindow;

    public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null)
    {
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = filter
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) &&
            !SecurityPathValidator.IsUncLikePath(initialDirectory) &&
            Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }

        bool? result = Application.Current?.MainWindow is { IsVisible: true } owner
            ? dlg.ShowDialog(owner)
            : dlg.ShowDialog();
        return result == true ? dlg.FileName : null;
    }

    public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null)
    {
        var dlg = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            DefaultExt = defaultExt,
            FileName = initialFileName
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) &&
            !SecurityPathValidator.IsUncLikePath(initialDirectory) &&
            Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }

        bool? result = Application.Current?.MainWindow is { IsVisible: true } owner
            ? dlg.ShowDialog(owner)
            : dlg.ShowDialog();
        return result == true ? dlg.FileName : null;
    }

    public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information)
    {
        if (Application.Current is null) return;

        MessageBoxImage icon = severity switch
        {
            DialogMessageSeverity.Error => MessageBoxImage.Error,
            DialogMessageSeverity.Warning => MessageBoxImage.Warning,
            _ => MessageBoxImage.Information
        };

        MessageBox.Show(message, title, MessageBoxButton.OK, icon);
    }

    public void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor = null,
        IReadOnlyList<CameraImageConfig>? cameraConfigs = null) =>
        ShowMesDetailDialog(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            defectDictionary: null,
            openImageFolderAsync: null,
            mesFallbackLoaderAsync: null);

    public void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor,
        IReadOnlyList<CameraImageConfig>? cameraConfigs,
        IAoiDefectDictionaryService? defectDictionary,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync) =>
        ShowMesDetailDialog(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            defectDictionary,
            openImageFolderAsync,
            mesFallbackLoaderAsync,
            null);

    public void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor,
        IReadOnlyList<CameraImageConfig>? cameraConfigs,
        IAoiDefectDictionaryService? defectDictionary,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync,
        ILocalizationService? localizationService)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(details);
        if ((details.Count == 0 && !item.HasAoiOrUnloadData) || Application.Current is null)
        {
            return;
        }

        using var vm = new MesDetailViewModel(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            localizationService: localizationService,
            defectDictionary: defectDictionary,
            openImageFolderAsync: openImageFolderAsync,
            mesFallbackLoaderAsync: mesFallbackLoaderAsync);
        var win = new MesDetailWindow(vm);
        if (_activeShiftHeatmapWindow is { IsVisible: true, IsActive: true } heatmapOwner)
        {
            win.Owner = heatmapOwner;
        }
        else if (Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            win.Owner = owner;
        }

        win.ShowDialog();
    }

    public void ShowShiftHeatmapWindow(ShiftHeatmapViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current is null || viewModel.IsDisposed)
            return;

        if (_activeShiftHeatmapWindow is { IsLoaded: true } existing &&
            ReferenceEquals(existing.DataContext, viewModel))
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }
            existing.Activate();
            return;
        }

        if (_activeShiftHeatmapWindow is { } previous)
        {
            previous.Close();
            _activeShiftHeatmapWindow = null;
        }

        var win = new ShiftHeatmapWindow(viewModel);
        if (Application.Current.MainWindow is { IsVisible: true } mainOwner)
        {
            win.Owner = mainOwner;
        }

        void OnClosed(object? sender, EventArgs e)
        {
            win.Closed -= OnClosed;
            if (ReferenceEquals(_activeShiftHeatmapWindow, win))
            {
                _activeShiftHeatmapWindow = null;
            }
        }

        win.Closed += OnClosed;
        _activeShiftHeatmapWindow = win;
        win.Show();
    }

    public void ShowErrorTrendChartWindow(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current is null)
            return;

        if (_activeErrorTrendChartWindow is { IsLoaded: true } existing &&
            ReferenceEquals(existing.DataContext, viewModel))
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }
            existing.Activate();
            return;
        }

        if (_activeErrorTrendChartWindow is { } previous)
        {
            previous.Close();
            _activeErrorTrendChartWindow = null;
        }

        var win = new ErrorTrendChartWindow(viewModel);
        if (Application.Current.MainWindow is { IsVisible: true } mainOwner)
        {
            win.Owner = mainOwner;
        }

        void OnClosed(object? sender, EventArgs e)
        {
            win.Closed -= OnClosed;
            if (ReferenceEquals(_activeErrorTrendChartWindow, win))
            {
                _activeErrorTrendChartWindow = null;
            }
        }

        win.Closed += OnClosed;
        _activeErrorTrendChartWindow = win;
        win.Show();
    }
}
