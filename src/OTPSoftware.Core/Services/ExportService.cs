using System.Buffers;
using System.Globalization;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Exports unit inspection data to UTF-8 CSV and resolves production shift windows.
/// Neutralizes spreadsheet formula injection risks according to OWASP guidelines.
/// </summary>
public sealed class ExportService : IExportService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string ConvertToSafeCsvText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;

        if (text[0] is '=' or '+' or '-' or '@' or '|' or '\t' or '\r' or '\n')
        {
            return "'" + text;
        }

        ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty)
        {
            return text;
        }

        if (trimmed[0] is '=' or '+' or '-' or '@' or '|' or '\t' or '\r' or '\n')
        {
            return "'" + text;
        }

        if (text[0] != '\'' && text.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] is '\r' or '\n')
                {
                    int j = i + 1;
                    while (j < text.Length && text[j] is not ('\r' or '\n') && char.IsWhiteSpace(text[j]))
                    {
                        j++;
                    }

                    if (j < text.Length && text[j] is '=' or '+' or '-' or '@' or '|')
                    {
                        return "'" + text;
                    }
                }
            }
        }

        return text;
    }

    private static string EscapeCsv(string? value)
    {
        value ??= string.Empty;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static string CreateTempSiblingPath(string targetPath)
    {
        string fileName = Path.GetFileName(targetPath);
        string? dir = Path.GetDirectoryName(targetPath);
        string tempName = $".{fileName}.{Guid.NewGuid():N}.tmp";
        return string.IsNullOrEmpty(dir) ? tempName : Path.Combine(dir, tempName);
    }

    private static void CleanupTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class MachinePmntComparer : IEqualityComparer<(string Machine, string Pmnt)>
    {
        internal static readonly MachinePmntComparer Instance = new();

        public bool Equals((string Machine, string Pmnt) x, (string Machine, string Pmnt) y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Pmnt, y.Pmnt, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Machine, string Pmnt) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Pmnt));
    }

    private static void PopulateUnitRunCounts(IReadOnlyList<UnitRecord> units, int[] runIndices, int[] totalRuns)
    {
        int count = units.Count;
        Array.Clear(runIndices, 0, count);
        Array.Clear(totalRuns, 0, count);

        var counters = new Dictionary<(string Machine, string Pmnt), int>(MachinePmntComparer.Instance);

        for (int i = 0; i < count; i++)
        {
            var u = units[i];
            if (u is null || u.PassCount > 0 || u.TotalRuns > 0 || string.IsNullOrEmpty(u.Pmnt))
                continue;

            string machine = !string.IsNullOrEmpty(u.Source) ? u.Source : "MMAPI120";
            var key = (machine, u.Pmnt);
            counters.TryGetValue(key, out int run);
            counters[key] = ++run;
            runIndices[i] = run;
        }

        for (int i = 0; i < count; i++)
        {
            if (runIndices[i] > 0)
            {
                var u = units[i]!;
                string machine = !string.IsNullOrEmpty(u.Source) ? u.Source : "MMAPI120";
                totalRuns[i] = counters[(machine, u.Pmnt)];
            }
        }
    }

    private string FormatUnitCsvLine(UnitRecord unit, int computedRunIndex, int computedTotalRuns, bool includeMachine)
    {
        int runIndex = unit.PassCount > 0 ? unit.PassCount : computedRunIndex;
        int total = unit.TotalRuns > 0
            ? unit.TotalRuns
            : (computedTotalRuns > 0 ? computedTotalRuns : runIndex);

        string tsStr = unit.Timestamp.HasValue
            ? unit.Timestamp.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : string.Empty;

        string statusStr = unit.IsNg
            ? "NG: " + string.Join(" | ", unit.Errors)
            : "OK";

        if (includeMachine)
        {
            string machine = !string.IsNullOrEmpty(unit.Source) ? unit.Source : "MMAPI120";
            return string.Join(",",
                EscapeCsv(ConvertToSafeCsvText(machine)),
                EscapeCsv(tsStr),
                EscapeCsv(ConvertToSafeCsvText(unit.Pmnt)),
                EscapeCsv(runIndex.ToString(CultureInfo.InvariantCulture)),
                EscapeCsv(total.ToString(CultureInfo.InvariantCulture)),
                EscapeCsv(ConvertToSafeCsvText(unit.PanelName)),
                EscapeCsv(ConvertToSafeCsvText(unit.BluName)),
                EscapeCsv(ConvertToSafeCsvText(statusStr))
            );
        }

        return string.Join(",",
            EscapeCsv(tsStr),
            EscapeCsv(ConvertToSafeCsvText(unit.Pmnt)),
            EscapeCsv(runIndex.ToString(CultureInfo.InvariantCulture)),
            EscapeCsv(total.ToString(CultureInfo.InvariantCulture)),
            EscapeCsv(ConvertToSafeCsvText(unit.PanelName)),
            EscapeCsv(ConvertToSafeCsvText(unit.BluName)),
            EscapeCsv(ConvertToSafeCsvText(statusStr))
        );
    }

    public async Task ExportUnitDataAsync(
        IReadOnlyList<UnitRecord> units,
        string path,
        bool append = false,
        bool includeMachine = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (units == null || units.Count == 0)
            return;

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string writePath = append ? path : CreateTempSiblingPath(path);
        int count = units.Count;
        int[] computedRuns = ArrayPool<int>.Shared.Rent(count);
        int[] computedTotals = ArrayPool<int>.Shared.Rent(count);

        try
        {
            PopulateUnitRunCounts(units, computedRuns, computedTotals);

            var fs = await FileIoRetryHelper.ExecuteWithSharingRetryAsync(
                () => new FileStream(
                    writePath,
                    append ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    useAsync: true),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await using (fs.ConfigureAwait(false))
            {
                var writer = new StreamWriter(fs, Utf8NoBom);
                await using (writer.ConfigureAwait(false))
                {
                    bool writeHeader = !append || fs.Length == 0;
                    if (writeHeader)
                    {
                        string header = includeMachine
                            ? "\"Machine\",\"Timestamp\",\"PMNT\",\"RunIndex\",\"TotalRuns\",\"PanelName\",\"BluName\",\"Status\""
                            : "\"Timestamp\",\"PMNT\",\"RunIndex\",\"TotalRuns\",\"PanelName\",\"BluName\",\"Status\"";
                        await writer.WriteLineAsync(header.AsMemory(), cancellationToken).ConfigureAwait(false);
                    }

                    for (int i = 0; i < count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var unit = units[i];
                        if (unit == null) continue;

                        string line = FormatUnitCsvLine(unit, computedRuns[i], computedTotals[i], includeMachine);
                        await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                    }

                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (!append)
            {
                _ = await FileIoRetryHelper.ExecuteWithSharingRetryAsync(
                    () =>
                    {
                        File.Move(writePath, path, overwrite: true);
                        return true;
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            if (!append)
            {
                CleanupTempFile(writePath);
            }
            throw;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(computedRuns);
            ArrayPool<int>.Shared.Return(computedTotals);
        }
    }

    public ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        int dayStartHour = 8,
        int nightStartHour = 20,
        bool completedShift = false) =>
        GetShiftWindow(referenceTime, dayStartHour, 0, nightStartHour, 0, completedShift);

    public ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        int dayStartHour,
        int dayStartMinute,
        int nightStartHour,
        int nightStartMinute,
        bool completedShift = false)
    {
        bool validTimes =
            dayStartHour is >= 0 and <= 23 &&
            dayStartMinute is >= 0 and <= 59 &&
            nightStartHour is >= 0 and <= 23 &&
            nightStartMinute is >= 0 and <= 59;

        var dayStartOffset = validTimes ? new TimeSpan(dayStartHour, dayStartMinute, 0) : new TimeSpan(8, 0, 0);
        var nightStartOffset = validTimes ? new TimeSpan(nightStartHour, nightStartMinute, 0) : new TimeSpan(20, 0, 0);

        if (dayStartOffset >= nightStartOffset)
        {
            dayStartHour = 8;
            dayStartMinute = 0;
            nightStartHour = 20;
            nightStartMinute = 0;
            dayStartOffset = new TimeSpan(8, 0, 0);
            nightStartOffset = new TimeSpan(20, 0, 0);
        }

        var timeOfDay = referenceTime.TimeOfDay;

        string shiftName;
        DateTime startTime;
        DateTime endTime;

        if (timeOfDay >= dayStartOffset && timeOfDay < nightStartOffset)
        {
            shiftName = "DAY";
            startTime = referenceTime.Date + dayStartOffset;
            endTime = (referenceTime.Date + nightStartOffset).AddTicks(-1);
        }
        else if (timeOfDay >= nightStartOffset)
        {
            shiftName = "NIGHT";
            startTime = referenceTime.Date + nightStartOffset;
            endTime = (referenceTime.Date.AddDays(1) + dayStartOffset).AddTicks(-1);
        }
        else
        {
            shiftName = "NIGHT";
            startTime = referenceTime.Date.AddDays(-1) + nightStartOffset;
            endTime = (referenceTime.Date + dayStartOffset).AddTicks(-1);
        }

        if (completedShift)
        {
            return GetShiftWindow(
                startTime.AddSeconds(-1),
                dayStartHour,
                dayStartMinute,
                nightStartHour,
                nightStartMinute,
                completedShift: false);
        }

        string shiftDate = startTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string shiftKey = $"{shiftDate}_{shiftName}";
        return new ShiftWindow(shiftName, shiftDate, shiftKey, startTime, endTime);
    }
}
