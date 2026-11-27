using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.Core.Display;

/// <summary>
/// Presentation row bound to the result DataGrid. Every property raises <see cref="PropertyChanged"/>
/// so cached rows can be updated in place (e.g. when a fixture's total run count grows).
/// </summary>
public sealed class DisplayRowViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    internal UnitRecord? SourceUnit { get; init; }
    internal int ProjectionGeneration { get; set; }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public int No
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public int PassCount
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public int TotalRuns
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string RunDisplay
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string Source
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string SourceBg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string SourceFg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public DateTime? Timestamp
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string TimeFormatted
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string PMNT
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string PanelName
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string BluName
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string MesResult
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public bool IsNG
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string Errors
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string StatusText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public int ConsecutiveNg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string AoiResult
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    } = string.Empty;

    public string AoiDefectCode
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    } = string.Empty;

    public string AoiDefectGrade
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string AoiStatusText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public bool IsAoiNg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    }

    public bool IsAoiOk
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string AoiWorkStation
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public double? OtpTotalTimeMs
    {
        get => field;
        set { if (!Nullable.Equals(field, value)) { field = value; OnPropertyChanged(); } }
    }

    public double? AoiTaktTime
    {
        get => field;
        set { if (!Nullable.Equals(field, value)) { field = value; OnPropertyChanged(); } }
    }

    public string TaktTimeText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string CameraLogPath
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public IReadOnlyList<AoiDefectPoint> AoiDefects
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    } = [];

    public AoiAbnormalKind AoiAbnormalKind
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    }

    public bool HasAoiOrUnloadData =>
        IsAoiNg ||
        AoiDefects.Count > 0 ||
        AoiAbnormalKind != AoiAbnormalKind.None ||
        !string.IsNullOrWhiteSpace(AoiDefectCode) ||
        (!string.IsNullOrWhiteSpace(AoiResult) &&
         !AoiResult.Trim().Equals("-", StringComparison.Ordinal) &&
         !AoiResult.Trim().Equals("N/A", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Immutable base-scope snapshot reused across off-thread filter passes when source/panel/time and backing units match.
/// </summary>
public sealed record BaseScopeCache(
    IReadOnlyList<UnitRecord> AllUnits,
    IReadOnlyList<UnitRecord> BaseScopeUnits,
    string BaseScopeSig,
    UnitRecord? FirstUnitRef,
    UnitRecord? LastUnitRef);

/// <summary>
/// Thread-safe precomputed filter projection produced by <see cref="GuiDisplayState.ComputeFilterSnapshot"/>
/// and atomically applied on the UI thread via <see cref="GuiDisplayState.ApplyPrecomputedSnapshot"/>.
/// </summary>
public sealed record DisplayFilterSnapshot(
    UnitFilterSpec Spec,
    string ExpectedSource,
    string BaseScopeSig,
    string ScopeSig,
    string EffectiveFilterSig,
    UnitRecord? FirstUnitRef,
    UnitRecord? LastUnitRef,
    int SourceUnitCount,
    List<UnitRecord> BaseScopeUnits,
    List<UnitRecord> ScopeUnits,
    Dictionary<string, int> ScopeTotals,
    Dictionary<string, int> ConsecutiveNg,
    Dictionary<UnitRecord, int> ScopedPassCounts,
    Dictionary<UnitRecord, int> UnitConsecutiveNgs,
    List<UnitRecord> ShownUnits,
    List<int> ShownPassCounts,
    List<int> ShownConsecutiveNgs);

