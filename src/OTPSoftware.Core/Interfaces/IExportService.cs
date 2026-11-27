using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Exports unit inspection data to UTF-8 CSV with OWASP formula injection protection
/// and computes shift time windows.
/// </summary>
public interface IExportService
{
    string ConvertToSafeCsvText(string? text);

    Task ExportUnitDataAsync(
        IReadOnlyList<UnitRecord> units,
        string path,
        bool append = false,
        bool includeMachine = false,
        CancellationToken cancellationToken = default);

    ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        int dayStartHour = 8,
        int nightStartHour = 20,
        bool completedShift = false);

    ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        int dayStartHour,
        int dayStartMinute,
        int nightStartHour,
        int nightStartMinute,
        bool completedShift = false);
}

