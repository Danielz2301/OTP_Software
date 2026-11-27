using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;

namespace OTPSoftware.App;

/// <summary>
/// Code-behind for <see cref="MainWindow"/> wiring <see cref="MainViewModel"/> to WPF view-specific
/// interactions (window lifecycle and DataGrid cell/row/context-menu/auto-scroll interactions).
/// </summary>
public partial class MainWindow : Window
{
    private MainViewModel? _attachedViewModel;
    private INotifyCollectionChanged? _attachedDisplayList;

    private bool _scrollPending;
    private string _rightClickColProp = string.Empty;
    private bool _hasRightClickColProp;
    private int _resultsMenuGeneration;

    public MainWindow()
    {
        InitializeComponent();
        RegisterViewEvents();
    }

    public MainWindow(MainViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    public MainViewModel? ViewModel => DataContext as MainViewModel;

    private void RegisterViewEvents()
    {
        DataContextChanged += OnDataContextChanged;
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        PreviewKeyDown += OnWindowPreviewKeyDown;

        if (icMachines is not null)
        {
            icMachines.KeyDown += OnMachinesKeyDown;
        }

        if (dgResults is not null)
        {
            dgResults.PreviewMouseRightButtonDown += OnResultsPreviewMouseRightButtonDown;
            dgResults.ContextMenuOpening += OnResultsContextMenuOpening;
            dgResults.MouseDoubleClick += OnResultsMouseDoubleClick;
            dgResults.PreviewKeyDown += OnResultsPreviewKeyDown;
        }

        if (cmResults is not null)
        {
            cmResults.Closed += OnResultsContextMenuClosed;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();

        if (e.NewValue is MainViewModel vm)
        {
            AttachViewModel(vm);
        }
    }

    private void AttachViewModel(MainViewModel vm)
    {
        _attachedViewModel = vm;

        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.AutoScrollRequested += OnViewModelAutoScrollRequested;
        vm.GridActions.SelectedRowsProvider = GetSelectedResultRows;

        AttachDisplayList(vm.DisplayList);
        SyncBluColumnVisibility(vm);

        AssignContextMenuDataContext(vm);
    }

    private void DetachViewModel()
    {
        DetachDisplayList();

        if (_attachedViewModel is not null)
        {
            _attachedViewModel.GridActions.SelectedRowsProvider = null;
            _attachedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _attachedViewModel.AutoScrollRequested -= OnViewModelAutoScrollRequested;
            _attachedViewModel = null;
        }

        AssignContextMenuDataContext(null);
    }

    private void AssignContextMenuDataContext(MainViewModel? vm)
    {
        if (cmResults is not null) cmResults.DataContext = vm;
    }

    private void AttachDisplayList(INotifyCollectionChanged? list)
    {
        if (ReferenceEquals(_attachedDisplayList, list)) return;
        DetachDisplayList();
        _attachedDisplayList = list;
        if (_attachedDisplayList is not null)
        {
            _attachedDisplayList.CollectionChanged += OnDisplayListCollectionChanged;
        }
    }

    private void DetachDisplayList()
    {
        if (_attachedDisplayList is not null)
        {
            _attachedDisplayList.CollectionChanged -= OnDisplayListCollectionChanged;
            _attachedDisplayList = null;
        }
    }

    // --- Window Lifecycle & Shortcuts ---

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;

        try
        {
            await vm.OnLoadedAsync();
        }
        catch (Exception ex)
        {
            vm.ReportUnexpectedUiError(ex, "MainWindow.OnWindowLoaded");
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        ViewModel?.OnWindowClosing();
        DetachViewModel();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (TryHandleWindowShortcut(
                ViewModel,
                key,
                Keyboard.Modifiers,
                Keyboard.FocusedElement,
                () =>
                {
                    txtSearchPanel.Focus();
                    txtSearchPanel.SelectAll();
                }))
        {
            e.Handled = true;
        }
    }

    internal static bool TryHandleWindowShortcut(
        MainViewModel? vm,
        Key key,
        ModifierKeys modifiers,
        object? focusedElement,
        Action? focusSearchPanel = null)
    {
        if (vm is null)
        {
            return false;
        }

        if (key == Key.F5 && modifiers == ModifierKeys.None)
        {
            if (vm.IsBusy || !vm.LoadLogCommand.CanExecute(null))
            {
                return false;
            }

            if (focusedElement is TextBox focusedTextBox)
            {
                focusedTextBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            }

            vm.LoadLogCommand.Execute(null);
            return true;
        }

        if (key == Key.F && modifiers == ModifierKeys.Control)
        {
            focusSearchPanel?.Invoke();
            return true;
        }

        if (key == Key.Space &&
            modifiers == ModifierKeys.None &&
            vm.IsAlertVisible &&
            focusedElement is not System.Windows.Controls.Primitives.TextBoxBase and not System.Windows.Controls.Primitives.ButtonBase and not ComboBox)
        {
            if (vm.DismissAlertCommand.CanExecute(null))
            {
                vm.DismissAlertCommand.Execute(null);
                return true;
            }
        }

        return false;
    }

    private void OnMachinesKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.OriginalSource is TextBox tb && ViewModel is { } vm)
        {
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (vm.LoadLogCommand.CanExecute(null))
            {
                vm.LoadLogCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    // --- ViewModel Notifications ---

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ViewModel is not { } vm) return;

        switch (e.PropertyName)
        {
            case nameof(MainViewModel.DisplayList):
                AttachDisplayList(vm.DisplayList);
                ScrollToLatestIfEnabled();
                break;

            case nameof(MainViewModel.CurrentLanguage):
                RefreshDataGridColumnHeaders(this);
                break;

            case nameof(MainViewModel.IsBluColumnVisible):
                SyncBluColumnVisibility(vm);
                break;
        }
    }

    private void SyncBluColumnVisibility(MainViewModel vm)
    {
        if (colBluName is not null)
        {
            colBluName.Visibility = vm.IsBluColumnVisible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void RefreshDataGridColumnHeaders(DependencyObject? root)
    {
        if (root is null) return;

        if (root is DataGrid dg)
        {
            foreach (var col in dg.Columns)
            {
                col.InvalidateProperty(DataGridColumn.HeaderProperty);
            }
            return;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject depChild)
            {
                RefreshDataGridColumnHeaders(depChild);
            }
        }
    }

    private void OnViewModelAutoScrollRequested(object? sender, DisplayRowViewModel row)
    {
        ScrollToLatestIfEnabled();
    }

    private void OnDisplayListCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset)
        {
            ScrollToLatestIfEnabled();
        }
    }

    private void ScrollToLatestIfEnabled()
    {
        if (dgResults is null || ViewModel is not { AutoScroll: true } || _scrollPending) return;
        _scrollPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _scrollPending = false;
            if (dgResults is null || ViewModel is not { AutoScroll: true } vm) return;
            if (vm.DisplayList.Count > 0)
            {
                try
                {
                    dgResults.ScrollIntoView(vm.DisplayList[^1]);
                }
                catch
                {
                    // Ignore virtualization layout race during rapid updates
                }
            }
        }));
    }

    // --- DataGrid Interactions (Right-Click, Double-Click, Ctrl+C) ---

    private List<DisplayRowViewModel> GetSelectedResultRows() =>
        dgResults?.SelectedItems.OfType<DisplayRowViewModel>().ToList() ?? [];

    private void OnResultsPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } vm || dgResults is null) return;

        var cell = FindVisualAncestor<DataGridCell>(e.OriginalSource as DependencyObject);
        if (cell is null) return;

        var row = DataGridRow.GetRowContainingElement(cell);
        if (row?.Item is not DisplayRowViewModel item) return;

        if (!dgResults.SelectedItems.Contains(item))
        {
            dgResults.SelectedItem = item;
        }

        _rightClickColProp = GridActionsViewModel.GetColumnProperty(cell.Column);
        _hasRightClickColProp = true;
    }

    private void OnResultsContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (ViewModel is not { } vm || dgResults is null)
        {
            e.Handled = true;
            return;
        }

        var item = dgResults.SelectedItem as DisplayRowViewModel;
        if (item is null)
        {
            _hasRightClickColProp = false;
            _rightClickColProp = string.Empty;
            e.Handled = true;
            return;
        }

        string colProp;
        if (_hasRightClickColProp)
        {
            colProp = _rightClickColProp;
            _hasRightClickColProp = false;
            _rightClickColProp = string.Empty;
        }
        else
        {
            colProp = GridActionsViewModel.GetColumnProperty(dgResults.CurrentCell.Column);
        }

        _resultsMenuGeneration++;
        int selectedCount = Math.Max(1, dgResults.SelectedItems.Count);
        vm.GridActions.UpdateContextMenuState(
            item,
            colProp,
            selectedCount,
            vm.Settings.MachinesByName);
    }

    private void OnResultsContextMenuClosed(object sender, RoutedEventArgs e)
    {
        int gen = _resultsMenuGeneration;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (gen == _resultsMenuGeneration && ViewModel is { } vm)
            {
                vm.GridActions.LastRightClickedItem = null;
            }
        }));
    }

    private void OnResultsMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } vm) return;

        var cell = FindVisualAncestor<DataGridCell>(e.OriginalSource as DependencyObject);
        if (cell?.DataContext is not DisplayRowViewModel item) return;

        string colHeader = cell.Column?.Header switch
        {
            TextBlock tb => tb.Text,
            string s => s,
            null => string.Empty,
            var other => other.ToString() ?? string.Empty
        };
        string colProp = GridActionsViewModel.GetColumnProperty(cell.Column);
        _ = vm.CopyDoubleClickedCellAsync(item, colProp, colHeader);
    }

    private void OnResultsPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (dgResults is null) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (TryHandleResultsShortcut(
                ViewModel,
                key,
                Keyboard.Modifiers,
                dgResults.SelectedItem as DisplayRowViewModel,
                GetSelectedResultRows))
        {
            e.Handled = true;
        }
    }

    internal static bool TryHandleResultsShortcut(
        MainViewModel? vm,
        Key key,
        ModifierKeys modifiers,
        DisplayRowViewModel? selectedRow,
        Func<IReadOnlyList<DisplayRowViewModel>>? getSelectedRows)
    {
        if (vm is null)
        {
            return false;
        }

        if (key == Key.Enter &&
            modifiers == ModifierKeys.None &&
            selectedRow is not null)
        {
            if (vm.ShowMesDetailCommand.CanExecute(selectedRow))
            {
                vm.ShowMesDetailCommand.Execute(selectedRow);
                return true;
            }

            return false;
        }

        if (key == Key.C && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            var selectedRows = getSelectedRows?.Invoke() ?? [];
            if (vm.CopyRowWithHeaderCommand.CanExecute(selectedRows))
            {
                vm.CopyRowWithHeaderCommand.Execute(selectedRows);
            }
            return true;
        }

        if (key == Key.C && modifiers == ModifierKeys.Control)
        {
            var selectedRows = getSelectedRows?.Invoke() ?? [];
            if (vm.CopyRowCommand.CanExecute(selectedRows))
            {
                vm.CopyRowCommand.Execute(selectedRows);
            }
            return true;
        }

        return false;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
