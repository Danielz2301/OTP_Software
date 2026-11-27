namespace OTPSoftware.Core.Services;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

public sealed partial class StatisticsService
{
    private const double SqrtTwoPi = 2.506628274631000502415765284811;

    /// <summary>
    /// Evaluates the probability density function of the Gaussian normal distribution
    /// f(x) = (1 / (sigma * sqrt(2 * pi))) * exp(-0.5 * ((x - mu) / sigma)^2).
    /// </summary>
    public static double EvaluateGaussianPdf(double x, double mean, double stdDev)
    {
        if (stdDev <= 1e-12 || !double.IsFinite(x) || !double.IsFinite(mean) || !double.IsFinite(stdDev))
        {
            return 0.0;
        }

        double z = (x - mean) / stdDev;
        return Math.Exp(-0.5 * z * z) / (stdDev * SqrtTwoPi);
    }

    /// <summary>
    /// Resolves canonical optical parameter name and any alternate MES log alias without heap allocation for known keys.
    /// </summary>
    internal static string TryCanonicalizeOpticalKey(ReadOnlySpan<char> rawName) =>
        TryCanonicalizeOpticalKey(rawName, out _);

    internal static string TryCanonicalizeOpticalKey(ReadOnlySpan<char> rawName, out string alias)
    {
        ReadOnlySpan<char> trimmed = rawName.Trim();
        if (trimmed.IsEmpty)
        {
            alias = string.Empty;
            return string.Empty;
        }

        if (EqualsIgnoringSeparators(trimmed, "whitelv") ||
            EqualsIgnoringSeparators(trimmed, "lv"))
        {
            alias = "whitelv";
            return "White_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "blacklv"))
        {
            alias = "blacklv";
            return "Black_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "greenlv"))
        {
            alias = "greenlv";
            return "Green_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "redlv"))
        {
            alias = "redlv";
            return "Red_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "bluelv"))
        {
            alias = "bluelv";
            return "Blue_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "l0lv"))
        {
            alias = "l0lv";
            return "L0_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "measuredarea"))
        {
            alias = string.Empty;
            return "measured_area";
        }

        if (EqualsIgnoringSeparators(trimmed, "contrast") ||
            EqualsIgnoringSeparators(trimmed, "cr"))
        {
            alias = string.Empty;
            return "contrast";
        }

        if (EqualsIgnoringSeparators(trimmed, "ntsc"))
        {
            alias = string.Empty;
            return "ntsc";
        }

        if (EqualsIgnoringSeparators(trimmed, "cct") ||
            EqualsIgnoringSeparators(trimmed, "colortemp") ||
            EqualsIgnoringSeparators(trimmed, "tc"))
        {
            alias = "colortemp";
            return "cct";
        }

        if (EqualsIgnoringSeparators(trimmed, "flk") ||
            EqualsIgnoringSeparators(trimmed, "flicker"))
        {
            alias = "flicker";
            return "Flk";
        }

        if (EqualsIgnoringSeparators(trimmed, "whitex"))
        {
            alias = "white_x";
            return "whitex";
        }

        if (EqualsIgnoringSeparators(trimmed, "whitey"))
        {
            alias = "white_y";
            return "whitey";
        }

        if (EqualsIgnoringSeparators(trimmed, "redx"))
        {
            alias = "red_x";
            return "redx";
        }

        if (EqualsIgnoringSeparators(trimmed, "redy"))
        {
            alias = "red_y";
            return "redy";
        }

        if (EqualsIgnoringSeparators(trimmed, "greenx"))
        {
            alias = "green_x";
            return "greenx";
        }

        if (EqualsIgnoringSeparators(trimmed, "greeny"))
        {
            alias = "green_y";
            return "greeny";
        }

        if (EqualsIgnoringSeparators(trimmed, "bluex"))
        {
            alias = "blue_x";
            return "bluex";
        }

        if (EqualsIgnoringSeparators(trimmed, "bluey"))
        {
            alias = "blue_y";
            return "bluey";
        }

        if (EqualsIgnoringSeparators(trimmed, "opticsresult"))
        {
            alias = string.Empty;
            return "opticsresult";
        }

        if (EqualsIgnoringSeparators(trimmed, "afresult"))
        {
            alias = string.Empty;
            return "afresult";
        }

        if (EqualsIgnoringSeparators(trimmed, "result"))
        {
            alias = string.Empty;
            return "result";
        }

        if (EqualsIgnoringSeparators(trimmed, "testresult"))
        {
            alias = string.Empty;
            return "testresult";
        }

        alias = string.Empty;
        return string.Empty;
    }

    /// <summary>
    /// Resolves canonical optical parameter name and any alternate MES log alias.
    /// </summary>
    public static string CanonicalizeSpcParameterName(string? parameterName, out string alias)
    {
        ReadOnlySpan<char> trimmed = parameterName is null ? default : parameterName.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            alias = "whitelv";
            return "White_Lv";
        }

        string canonical = TryCanonicalizeOpticalKey(trimmed, out alias);
        return canonical.Length > 0 ? canonical : trimmed.ToString();
    }

    /// <summary>
    /// Resolves default optical specification limits (LSL, USL), merging single-sided caller overrides with built-in defaults.
    /// </summary>
    public static void ResolveDefaultSpcSpecLimits(
        string canonicalParam,
        ReadOnlySpan<double> values,
        double? explicitLsl,
        double? explicitUsl,
        out double? resolvedLsl,
        out double? resolvedUsl,
        out string specDisplay)
    {
        GetBuiltInSpcSpecLimits(canonicalParam, values, out double? defaultLsl, out double? defaultUsl, out string defaultDisplay);

        double? cleanLsl = (explicitLsl.HasValue && double.IsFinite(explicitLsl.Value)) ? explicitLsl.Value : null;
        double? cleanUsl = (explicitUsl.HasValue && double.IsFinite(explicitUsl.Value)) ? explicitUsl.Value : null;

        if (cleanLsl.HasValue || cleanUsl.HasValue)
        {
            resolvedLsl = cleanLsl ?? defaultLsl;
            resolvedUsl = cleanUsl ?? defaultUsl;
            specDisplay = FormatSpcSpecDisplay(resolvedLsl, resolvedUsl);
            return;
        }

        resolvedLsl = defaultLsl;
        resolvedUsl = defaultUsl;
        specDisplay = defaultDisplay;
    }

    private static bool IsPercentScaleValues(ReadOnlySpan<double> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (double.IsFinite(values[i]) && values[i] > 1.5)
            {
                return true;
            }
        }

        return false;
    }

    private static void GetBuiltInSpcSpecLimits(
        string canonicalParam,
        ReadOnlySpan<double> values,
        out double? resolvedLsl,
        out double? resolvedUsl,
        out string specDisplay)
    {
        if (string.Equals(canonicalParam, "White_Lv", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 300.0;
            resolvedUsl = null;
            specDisplay = ">= 300.000";
            return;
        }

        if (string.Equals(canonicalParam, "contrast", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 1050.0;
            resolvedUsl = null;
            specDisplay = ">= 1050";
            return;
        }

        if (string.Equals(canonicalParam, "ntsc", StringComparison.OrdinalIgnoreCase))
        {
            bool isPercentScale = IsPercentScaleValues(values);
            resolvedLsl = isPercentScale ? 42.0 : 0.42;
            resolvedUsl = null;
            specDisplay = isPercentScale ? ">= 42%" : ">= 0.42";
            return;
        }

        if (string.Equals(canonicalParam, "cct", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 5500.0;
            resolvedUsl = 8000.0;
            specDisplay = "5500 ~ 8000";
            return;
        }

        if (string.Equals(canonicalParam, "Flk", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.0;
            resolvedUsl = 30.0;
            specDisplay = "0.0 ~ 30.0";
            return;
        }

        if (string.Equals(canonicalParam, "whitex", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.288;
            resolvedUsl = 0.338;
            specDisplay = "0.288 ~ 0.338";
            return;
        }

        if (string.Equals(canonicalParam, "whitey", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.304;
            resolvedUsl = 0.354;
            specDisplay = "0.304 ~ 0.354";
            return;
        }

        if (string.Equals(canonicalParam, "redx", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.645;
            resolvedUsl = 0.695;
            specDisplay = "0.645 ~ 0.695";
            return;
        }

        if (string.Equals(canonicalParam, "redy", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.292;
            resolvedUsl = 0.342;
            specDisplay = "0.292 ~ 0.342";
            return;
        }

        if (string.Equals(canonicalParam, "greenx", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.272;
            resolvedUsl = 0.322;
            specDisplay = "0.272 ~ 0.322";
            return;
        }

        if (string.Equals(canonicalParam, "greeny", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.585;
            resolvedUsl = 0.635;
            specDisplay = "0.585 ~ 0.635";
            return;
        }

        if (string.Equals(canonicalParam, "bluex", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.116;
            resolvedUsl = 0.166;
            specDisplay = "0.116 ~ 0.166";
            return;
        }

        if (string.Equals(canonicalParam, "bluey", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.035;
            resolvedUsl = 0.085;
            specDisplay = "0.035 ~ 0.085";
            return;
        }

        resolvedLsl = null;
        resolvedUsl = null;
        specDisplay = "-";
    }

    private static string FormatSpcSpecDisplay(double? lsl, double? usl)
    {
        if (lsl.HasValue && usl.HasValue)
        {
            return $"{lsl.Value.ToString("G6", CultureInfo.InvariantCulture)} ~ {usl.Value.ToString("G6", CultureInfo.InvariantCulture)}";
        }

        if (lsl.HasValue)
        {
            return $">= {lsl.Value.ToString("G6", CultureInfo.InvariantCulture)}";
        }

        if (usl.HasValue)
        {
            return $"<= {usl.Value.ToString("G6", CultureInfo.InvariantCulture)}";
        }

        return "-";
    }

    /// <summary>
    /// Single-pass, zero-allocation Welford online statistical calculation of Mean (mu), StdDev (sigma),
    /// Min, Max, TotalCount, and process capability indices Cp / Cpk over a <see cref="ReadOnlySpan{Double}"/>.
    /// Does not use LINQ or heap allocations.
    /// </summary>
    public SpcMetrics ComputeSpcMetrics(
        ReadOnlySpan<double> values,
        double? lsl = null,
        double? usl = null,
        bool useSampleStdDev = true)
    {
        double? cleanLsl = (lsl.HasValue && double.IsFinite(lsl.Value)) ? lsl.Value : null;
        double? cleanUsl = (usl.HasValue && double.IsFinite(usl.Value)) ? usl.Value : null;

        int count = 0;
        double mean = 0.0;
        double m2 = 0.0;
        double min = double.MaxValue;
        double max = double.MinValue;
        int inSpec = 0;
        int outOfSpec = 0;

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            if (!double.IsFinite(x))
            {
                continue;
            }

            count++;
            double delta = x - mean;
            mean += delta / count;
            double delta2 = x - mean;
            m2 += delta * delta2;

            if (x < min) min = x;
            if (x > max) max = x;

            bool withinSpec = (!cleanLsl.HasValue || x >= cleanLsl.Value) &&
                              (!cleanUsl.HasValue || x <= cleanUsl.Value);
            if (withinSpec)
            {
                inSpec++;
            }
            else
            {
                outOfSpec++;
            }
        }

        if (count == 0)
        {
            return new SpcMetrics
            {
                Lsl = cleanLsl,
                Usl = cleanUsl
            };
        }

        double stdDev = 0.0;
        if (count > 1)
        {
            int denom = useSampleStdDev ? (count - 1) : count;
            double variance = m2 / denom;
            if (variance > 0.0)
            {
                stdDev = Math.Sqrt(variance);
            }
        }

        double? cp = null;
        double? cpk = null;

        if (stdDev > 1e-12)
        {
            double threeSigma = 3.0 * stdDev;
            if (cleanLsl.HasValue && cleanUsl.HasValue)
            {
                if (cleanUsl.Value > cleanLsl.Value)
                {
                    cp = (cleanUsl.Value - cleanLsl.Value) / (6.0 * stdDev);
                    double cpu = (cleanUsl.Value - mean) / threeSigma;
                    double cpl = (mean - cleanLsl.Value) / threeSigma;
                    cpk = Math.Min(cpu, cpl);
                }
            }
            else if (cleanLsl.HasValue)
            {
                cpk = (mean - cleanLsl.Value) / threeSigma;
            }
            else if (cleanUsl.HasValue)
            {
                cpk = (cleanUsl.Value - mean) / threeSigma;
            }
        }

        return new SpcMetrics
        {
            Mean = mean,
            StdDev = stdDev,
            Min = min,
            Max = max,
            TotalCount = count,
            Lsl = cleanLsl,
            Usl = cleanUsl,
            Cp = cp,
            Cpk = cpk,
            InSpecCount = inSpec,
            OutOfSpecCount = outOfSpec
        };
    }

    /// <summary>
    /// Matches parameter names with case-insensitivity, aliases, and hyphen/underscore normalization.
    /// Zero-allocation parameter name matcher (case-insensitive, ignoring '_' and '-' separators and stackalloc-free).
    /// </summary>
    public static bool IsParamNameMatch(
        ReadOnlySpan<char> key,
        ReadOnlySpan<char> canonicalParam,
        ReadOnlySpan<char> aliasParam)
    {
        if (key.Equals(canonicalParam, StringComparison.OrdinalIgnoreCase) ||
            (!aliasParam.IsEmpty && key.Equals(aliasParam, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (EqualsIgnoringSeparators(key, canonicalParam))
        {
            return true;
        }

        if (!aliasParam.IsEmpty && EqualsIgnoringSeparators(key, aliasParam))
        {
            return true;
        }

        if (EqualsIgnoringSeparators(canonicalParam, "whitelv") &&
            EqualsIgnoringSeparators(key, "lv"))
        {
            return true;
        }

        if (EqualsIgnoringSeparators(canonicalParam, "contrast") &&
            EqualsIgnoringSeparators(key, "cr"))
        {
            return true;
        }

        if (EqualsIgnoringSeparators(canonicalParam, "cct") &&
            (EqualsIgnoringSeparators(key, "tc") ||
             EqualsIgnoringSeparators(key, "colortemp")))
        {
            return true;
        }

        return false;
    }

    private static bool EqualsIgnoringSeparators(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.IsEmpty || b.IsEmpty)
        {
            return false;
        }

        int ia = 0;
        int ib = 0;
        while (true)
        {
            while (ia < a.Length && (a[ia] == '_' || a[ia] == '-')) ia++;
            while (ib < b.Length && (b[ib] == '_' || b[ib] == '-')) ib++;

            bool aDone = ia >= a.Length;
            bool bDone = ib >= b.Length;
            if (aDone || bDone)
            {
                return aDone && bDone;
            }

            if (!a.Slice(ia, 1).Equals(b.Slice(ib, 1), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            ia++;
            ib++;
        }
    }

    /// <summary>
    /// Parses numeric parameter values with optional trailing unit suffixes (e.g. 320.5nit, 6500K, 1280:1, 2.4dB, cd/m2).
    /// Zero heap allocations using Span scanner.
    /// </summary>
    public static bool TryParseOpticalNumericValue(
        ReadOnlySpan<char> rawSpan,
        bool requirePositive,
        out double value)
    {
        value = 0.0;
        ReadOnlySpan<char> valSpan = rawSpan.Trim("[] \t\r\n");
        if (valSpan.IsEmpty)
        {
            return false;
        }

        if (valSpan.EndsWith('%'))
        {
            valSpan = valSpan[..^1].Trim();
        }

        if (double.TryParse(valSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed) &&
            (!requirePositive || parsed > 0.0))
        {
            value = parsed;
            return true;
        }

        // Fallback: strip trailing optical engineering units without misconsuming unit prefixes (e.g. eV, ea, +/-)
        int numLen = 0;
        while (numLen < valSpan.Length)
        {
            char c = valSpan[numLen];
            if (char.IsAsciiDigit(c) || c == '.')
            {
                numLen++;
            }
            else if (c is '+' or '-')
            {
                bool allowSign = numLen == 0 ||
                    (valSpan[numLen - 1] is 'e' or 'E' &&
                     numLen + 1 < valSpan.Length &&
                     char.IsAsciiDigit(valSpan[numLen + 1]));
                if (!allowSign)
                    break;

                numLen++;
            }
            else if (c is 'e' or 'E')
            {
                bool hasMantissaDigit = numLen > 0 &&
                    (char.IsAsciiDigit(valSpan[numLen - 1]) ||
                     (numLen >= 2 && valSpan[numLen - 1] == '.' && char.IsAsciiDigit(valSpan[numLen - 2])));
                bool hasValidExponent = hasMantissaDigit &&
                    numLen + 1 < valSpan.Length &&
                    (char.IsAsciiDigit(valSpan[numLen + 1]) ||
                     (valSpan[numLen + 1] is '+' or '-' && numLen + 2 < valSpan.Length && char.IsAsciiDigit(valSpan[numLen + 2])));
                if (!hasValidExponent)
                    break;

                numLen++;
            }
            else
            {
                break;
            }
        }

        if (numLen > 0 && numLen < valSpan.Length)
        {
            ReadOnlySpan<char> candidate = valSpan[..numLen].Trim();
            if (double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out double unitStripped) &&
                double.IsFinite(unitStripped) &&
                (!requirePositive || unitStripped > 0.0))
            {
                value = unitStripped;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Zero-allocation span scanner extracting a numeric parameter value from an MES OTPDEFECTVALUE string.
    /// Supports both '=' and ':' key-value separators and optical engineering units.
    /// </summary>
    public static bool TryExtractParameterFromDefectValue(
        ReadOnlySpan<char> rawText,
        ReadOnlySpan<char> canonicalParam,
        ReadOnlySpan<char> aliasParam,
        bool requirePositive,
        out double value)
    {
        value = 0.0;
        ReadOnlySpan<char> span = rawText.Trim();
        if (span.IsEmpty)
        {
            return false;
        }

        int openTag = span.IndexOf("<OTPDEFECTVALUE>", StringComparison.OrdinalIgnoreCase);
        if (openTag >= 0)
        {
            span = span[(openTag + "<OTPDEFECTVALUE>".Length)..];
            int closeTag = span.IndexOf("</OTPDEFECTVALUE>", StringComparison.OrdinalIgnoreCase);
            if (closeTag >= 0)
            {
                span = span[..closeTag];
            }
            span = span.Trim();
        }

        span = span.Trim("[]").Trim();
        if (span.IsEmpty)
        {
            return false;
        }

        while (!span.IsEmpty)
        {
            int sepIdx = span.IndexOfAny(DefectParamSeparators);
            ReadOnlySpan<char> token;
            if (sepIdx < 0)
            {
                token = span;
                span = default;
            }
            else
            {
                token = span[..sepIdx];
                span = span[(sepIdx + 1)..];
            }

            token = TrimDefectTokenSpan(token);
            if (token.IsEmpty)
            {
                continue;
            }

            int eqIdx = token.IndexOfAny(DefectKeyValueDelimiters);
            if (eqIdx <= 0)
            {
                continue;
            }

            ReadOnlySpan<char> key = TrimDefectTokenSpan(token[..eqIdx]);
            if (!IsParamNameMatch(key, canonicalParam, aliasParam))
            {
                continue;
            }

            ReadOnlySpan<char> valSpan = token[(eqIdx + 1)..].Trim();
            if (TryParseOpticalNumericValue(valSpan, requirePositive, out value))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> TrimDefectTokenSpan(ReadOnlySpan<char> span)
    {
        int start = span.IndexOfAnyExcept(DefectTokenTrimChars);
        if (start < 0)
        {
            return ReadOnlySpan<char>.Empty;
        }

        int end = span.LastIndexOfAnyExcept(DefectTokenTrimChars);
        return span[start..(end + 1)];
    }

    public double[] ExtractMesParameterValues(
        IReadOnlyList<MesPanelDetailRecord> mesRecords,
        string parameterName)
    {
        if (mesRecords is null || mesRecords.Count == 0)
        {
            return [];
        }

        string canonical = CanonicalizeSpcParameterName(parameterName, out string alias);
        ReadOnlySpan<char> canonicalSpan = canonical.AsSpan();
        ReadOnlySpan<char> aliasSpan = alias.AsSpan();
        bool requirePositive = string.Equals(canonical, "contrast", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase);

        double[] buffer = ArrayPool<double>.Shared.Rent(mesRecords.Count);
        int count = 0;
        try
        {
            for (int i = 0; i < mesRecords.Count; i++)
            {
                var record = mesRecords[i];
                if (record is null)
                {
                    continue;
                }

                if (TryExtractParameterFromMesRecord(record, canonicalSpan, aliasSpan, requirePositive, out double extracted))
                {
                    buffer[count++] = extracted;
                }
            }

            if (count == 0)
            {
                return [];
            }

            var result = new double[count];
            buffer.AsSpan(0, count).CopyTo(result);
            return result;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
        }
    }

    private static bool TryExtractParameterFromMesRecord(
        MesPanelDetailRecord record,
        ReadOnlySpan<char> canonicalSpan,
        ReadOnlySpan<char> aliasSpan,
        bool requirePositive,
        out double value)
    {
        if (!string.IsNullOrEmpty(record.OtpDefectValue) &&
            TryExtractParameterFromDefectValue(record.OtpDefectValue.AsSpan(), canonicalSpan, aliasSpan, requirePositive, out value))
        {
            return true;
        }

        var parameters = record.Parameters;
        if (parameters is { Count: > 0 })
        {
            for (int p = 0; p < parameters.Count; p++)
            {
                var row = parameters[p];
                if (row is null || string.IsNullOrEmpty(row.ParamName) || string.IsNullOrEmpty(row.ParamValue))
                {
                    continue;
                }

                ReadOnlySpan<char> pName = row.ParamName.AsSpan().Trim();
                if (!IsParamNameMatch(pName, canonicalSpan, aliasSpan))
                {
                    continue;
                }

                ReadOnlySpan<char> pVal = row.ParamValue.AsSpan();
                if (TryParseOpticalNumericValue(pVal, requirePositive, out value))
                {
                    return true;
                }
            }
        }

        value = 0.0;
        return false;
    }

    public double[] ExtractMesParameterValues(
        IReadOnlyList<string> otpDefectValues,
        string parameterName)
    {
        if (otpDefectValues is null || otpDefectValues.Count == 0)
        {
            return [];
        }

        string canonical = CanonicalizeSpcParameterName(parameterName, out string alias);
        ReadOnlySpan<char> canonicalSpan = canonical.AsSpan();
        ReadOnlySpan<char> aliasSpan = alias.AsSpan();
        bool requirePositive = string.Equals(canonical, "contrast", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase);

        double[] buffer = ArrayPool<double>.Shared.Rent(otpDefectValues.Count);
        int count = 0;
        try
        {
            for (int i = 0; i < otpDefectValues.Count; i++)
            {
                string? raw = otpDefectValues[i];
                if (!string.IsNullOrEmpty(raw) &&
                    TryExtractParameterFromDefectValue(raw.AsSpan(), canonicalSpan, aliasSpan, requirePositive, out double val))
                {
                    buffer[count++] = val;
                }
            }

            if (count == 0)
            {
                return [];
            }

            var result = new double[count];
            buffer.AsSpan(0, count).CopyTo(result);
            return result;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
        }
    }

    public SpcHistogramData GetSpcHistogramData(
        IReadOnlyList<double> values,
        string parameterName = "White_Lv",
        double? lsl = null,
        double? usl = null,
        int binCount = 0)
    {
        if (values is null || values.Count == 0)
        {
            return GetSpcHistogramData(ReadOnlySpan<double>.Empty, parameterName, lsl, usl, binCount);
        }

        if (values is double[] arr)
        {
            return GetSpcHistogramData(arr.AsSpan(), parameterName, lsl, usl, binCount);
        }

        if (values is List<double> list)
        {
            return GetSpcHistogramData(CollectionsMarshal.AsSpan(list), parameterName, lsl, usl, binCount);
        }

        double[] rented = ArrayPool<double>.Shared.Rent(values.Count);
        try
        {
            for (int i = 0; i < values.Count; i++)
            {
                rented[i] = values[i];
            }
            return GetSpcHistogramData(rented.AsSpan(0, values.Count), parameterName, lsl, usl, binCount);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }

    public SpcHistogramData GetSpcHistogramData(
        IReadOnlyList<MesPanelDetailRecord> mesRecords,
        string parameterName = "White_Lv",
        double? lsl = null,
        double? usl = null,
        int binCount = 0)
    {
        double[] values = ExtractMesParameterValues(mesRecords, parameterName);
        return GetSpcHistogramData(values.AsSpan(), parameterName, lsl, usl, binCount);
    }

    public SpcHistogramData GetSpcHistogramData(
        IReadOnlyList<UnitRecord> units,
        string parameterName = "White_Lv",
        IReadOnlyList<MesPanelDetailRecord>? mesRecords = null,
        double? lsl = null,
        double? usl = null,
        int binCount = 0)
    {
        if (units is null || units.Count == 0)
        {
            return mesRecords is { Count: > 0 }
                ? GetSpcHistogramData(mesRecords, parameterName, lsl, usl, binCount)
                : GetSpcHistogramData(ReadOnlySpan<double>.Empty, parameterName, lsl, usl, binCount);
        }

        string canonical = CanonicalizeSpcParameterName(parameterName, out string alias);
        ReadOnlySpan<char> canonicalSpan = canonical.AsSpan();
        ReadOnlySpan<char> aliasSpan = alias.AsSpan();
        bool requirePositive = string.Equals(canonical, "contrast", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase);

        bool mesLookupBuilt = false;
        Dictionary<(string Machine, string PanelName), double>? byMachineAndPanel = null;
        Dictionary<string, double>? byPanelFallback = null;
        Dictionary<string, double>? byAnyMachinePanelFallback = null;

        double[] buffer = ArrayPool<double>.Shared.Rent(units.Count);
        int count = 0;
        try
        {
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u is null)
                {
                    continue;
                }

                string? unloadOtp = u.UnloadInfo?.OtpDefectValue;
                if (!string.IsNullOrWhiteSpace(unloadOtp) &&
                    TryExtractParameterFromDefectValue(unloadOtp.AsSpan(), canonicalSpan, aliasSpan, requirePositive, out double unloadVal))
                {
                    buffer[count++] = unloadVal;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(u.MesResult) &&
                    TryExtractParameterFromDefectValue(u.MesResult.AsSpan(), canonicalSpan, aliasSpan, requirePositive, out double mesResultVal))
                {
                    buffer[count++] = mesResultVal;
                    continue;
                }

                if (mesRecords is not { Count: > 0 } || string.IsNullOrWhiteSpace(u.PanelName))
                {
                    continue;
                }

                if (!mesLookupBuilt)
                {
                    (byMachineAndPanel, byPanelFallback, byAnyMachinePanelFallback) = BuildMesParameterLookup(
                        mesRecords, canonicalSpan, aliasSpan, requirePositive);
                    mesLookupBuilt = true;
                }

                string panel = u.PanelName.Trim();
                string source = string.IsNullOrWhiteSpace(u.Source) ? string.Empty : u.Source.Trim();

                if (source.Length > 0 &&
                    byMachineAndPanel is not null &&
                    byMachineAndPanel.TryGetValue((source, panel), out double machineMesVal))
                {
                    buffer[count++] = machineMesVal;
                }
                else if (byPanelFallback is not null &&
                         byPanelFallback.TryGetValue(panel, out double fallbackMesVal))
                {
                    buffer[count++] = fallbackMesVal;
                }
                else if (source.Length == 0 &&
                         byAnyMachinePanelFallback is not null &&
                         byAnyMachinePanelFallback.TryGetValue(panel, out double emptySourceFallbackVal))
                {
                    buffer[count++] = emptySourceFallbackVal;
                }
            }

            return GetSpcHistogramData(buffer.AsSpan(0, count), parameterName, lsl, usl, binCount);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
        }
    }

    private static (Dictionary<(string Machine, string PanelName), double>? ByMachineAndPanel,
                    Dictionary<string, double>? ByPanelFallback,
                    Dictionary<string, double>? ByAnyMachinePanelFallback) BuildMesParameterLookup(
        IReadOnlyList<MesPanelDetailRecord> mesRecords,
        ReadOnlySpan<char> canonicalSpan,
        ReadOnlySpan<char> aliasSpan,
        bool requirePositive)
    {
        Dictionary<(string Machine, string PanelName), double>? byMachineAndPanel = null;
        Dictionary<string, double>? byPanelFallback = null;
        Dictionary<string, double>? byAnyMachinePanelFallback = null;

        for (int i = 0; i < mesRecords.Count; i++)
        {
            var r = mesRecords[i];
            if (r is null || string.IsNullOrWhiteSpace(r.PanelName))
            {
                continue;
            }

            if (!TryExtractParameterFromMesRecord(r, canonicalSpan, aliasSpan, requirePositive, out double val))
            {
                continue;
            }

            string panel = r.PanelName.Trim();
            string machine = string.IsNullOrWhiteSpace(r.Machine) ? string.Empty : r.Machine.Trim();

            if (machine.Length > 0)
            {
                byMachineAndPanel ??= new Dictionary<(string Machine, string PanelName), double>(
                    MachinePanelKeyComparer.Instance);
                byMachineAndPanel[(machine, panel)] = val;
            }
            else
            {
                byPanelFallback ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                byPanelFallback[panel] = val;
            }

            byAnyMachinePanelFallback ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            byAnyMachinePanelFallback[panel] = val;
        }

        return (byMachineAndPanel, byPanelFallback, byAnyMachinePanelFallback);
    }

    private sealed class MachinePanelKeyComparer : IEqualityComparer<(string Machine, string PanelName)>
    {
        public static readonly MachinePanelKeyComparer Instance = new();

        public bool Equals((string Machine, string PanelName) x, (string Machine, string PanelName) y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.PanelName, y.PanelName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Machine, string PanelName) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PanelName));
    }

    public SpcHistogramData GetSpcHistogramData(
        ReadOnlySpan<double> values,
        string parameterName = "White_Lv",
        double? lsl = null,
        double? usl = null,
        int binCount = 0)
    {
        string canonical = CanonicalizeSpcParameterName(parameterName, out _);
        bool hasCallerBounds = (lsl.HasValue && double.IsFinite(lsl.Value)) || (usl.HasValue && double.IsFinite(usl.Value));
        double? effectiveLsl = lsl;
        double? effectiveUsl = usl;
        string? customSpecDisplay = null;

        if (_customSpecs is not null && _customSpecs.TryGetValue(canonical, out var customSpec))
        {
            if ((!effectiveLsl.HasValue || !double.IsFinite(effectiveLsl.Value)) &&
                customSpec.Min is { } customMin && double.IsFinite(customMin))
            {
                if (string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase) && customMin > 0.0)
                {
                    bool isPctScale = IsPercentScaleValues(values);
                    effectiveLsl = isPctScale
                        ? (customMin > 1.0 ? customMin : customMin * 100.0)
                        : (customMin > 1.0 ? customMin / 100.0 : customMin);
                }
                else
                {
                    effectiveLsl = customMin;
                }
            }

            if ((!effectiveUsl.HasValue || !double.IsFinite(effectiveUsl.Value)) &&
                !string.Equals(canonical, "contrast", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase) &&
                customSpec.Max is { } customMax && double.IsFinite(customMax))
            {
                effectiveUsl = customMax;
            }

            if (!hasCallerBounds && !string.IsNullOrWhiteSpace(customSpec.SpecDisplay))
            {
                customSpecDisplay = customSpec.SpecDisplay;
            }
        }

        ResolveDefaultSpcSpecLimits(canonical, values, effectiveLsl, effectiveUsl, out double? resolvedLsl, out double? resolvedUsl, out string specDisplay);
        if (customSpecDisplay is not null)
        {
            specDisplay = customSpecDisplay;
        }

        SpcMetrics metrics = ComputeSpcMetrics(values, resolvedLsl, resolvedUsl, useSampleStdDev: true);
        if (metrics.TotalCount == 0)
        {
            return new SpcHistogramData
            {
                ParameterName = canonical,
                SpecDisplay = specDisplay,
                Metrics = metrics
            };
        }

        // Auto-select between 20 and 30 frequency bins when binCount <= 0
        int targetBins = binCount > 0
            ? Math.Clamp(binCount, 1, 200)
            : Math.Clamp((int)Math.Ceiling(Math.Sqrt(metrics.TotalCount)), 20, 30);

        double min = metrics.Min;
        double max = metrics.Max;
        double dataSpan = max - min;

        double histMin;
        double histMax;
        bool degenerateSpan = dataSpan <= Math.Max(1e-12, targetBins * 1e-12);
        if (degenerateSpan)
        {
            double halfPad = Math.Max(Math.Abs(min) * 0.02, 0.5);
            histMin = min - halfPad;
            histMax = max + halfPad;
        }
        else
        {
            histMin = min;
            histMax = max;
        }

        double binWidth = (histMax - histMin) / targetBins;
        if (binWidth <= 1e-12 || !double.IsFinite(binWidth))
        {
            degenerateSpan = true;
            double halfPad = Math.Max(Math.Abs(min) * 0.02, 0.5);
            histMin = min - halfPad;
            histMax = max + halfPad;
            binWidth = (histMax - histMin) / targetBins;
        }

        int[]? rentedCounts = targetBins > 128 ? ArrayPool<int>.Shared.Rent(targetBins) : null;
        int[]? rentedOutCounts = targetBins > 128 ? ArrayPool<int>.Shared.Rent(targetBins) : null;
        Span<int> binCounts = rentedCounts is not null ? rentedCounts.AsSpan(0, targetBins) : stackalloc int[targetBins];
        Span<int> binOutCounts = rentedOutCounts is not null ? rentedOutCounts.AsSpan(0, targetBins) : stackalloc int[targetBins];
        binCounts.Clear();
        binOutCounts.Clear();

        try
        {
            if (degenerateSpan)
            {
                int midBin = targetBins / 2;
                binCounts[midBin] = metrics.TotalCount;
                binOutCounts[midBin] = metrics.OutOfSpecCount;
            }
            else
            {
                double invBinWidth = 1.0 / binWidth;
                for (int i = 0; i < values.Length; i++)
                {
                    double x = values[i];
                    if (!double.IsFinite(x))
                    {
                        continue;
                    }

                    int idx = (int)((x - histMin) * invBinWidth);
                    if (idx < 0)
                    {
                        idx = 0;
                    }
                    else if (idx >= targetBins)
                    {
                        idx = targetBins - 1;
                    }

                    binCounts[idx]++;
                    bool inSpec = (!resolvedLsl.HasValue || x >= resolvedLsl.Value) &&
                                  (!resolvedUsl.HasValue || x <= resolvedUsl.Value);
                    if (!inSpec)
                    {
                        binOutCounts[idx]++;
                    }
                }
            }

            string numFormat = DetermineValueFormat(canonical, histMax - histMin);
            var bins = new List<HistogramBin>(targetBins);
            int maxBinCount = 0;
            double invTotalPct = 100.0 / metrics.TotalCount;

            for (int b = 0; b < targetBins; b++)
            {
                double startVal = histMin + (b * binWidth);
                double endVal = (b == targetBins - 1) ? histMax : (histMin + ((b + 1) * binWidth));
                double centerVal = (startVal + endVal) * 0.5;
                int cnt = binCounts[b];
                if (cnt > maxBinCount)
                {
                    maxBinCount = cnt;
                }

                bool binWithinSpec = cnt > 0
                    ? (binOutCounts[b] == 0)
                    : ((!resolvedLsl.HasValue || startVal >= resolvedLsl.Value) &&
                       (!resolvedUsl.HasValue || endVal <= resolvedUsl.Value));

                string rangeLabel = $"{startVal.ToString(numFormat, CultureInfo.InvariantCulture)} ~ {endVal.ToString(numFormat, CultureInfo.InvariantCulture)}";

                bins.Add(new HistogramBin
                {
                    BinIndex = b,
                    StartValue = startVal,
                    EndValue = endVal,
                    CenterValue = centerVal,
                    Count = cnt,
                    Percentage = Math.Round(cnt * invTotalPct, 2),
                    IsWithinSpec = binWithinSpec,
                    RangeLabel = rangeLabel
                });
            }

            // Compute X plot range covering histogram bins, Gaussian +/- 3.2 sigma, and LSL/USL limits
            double rawPlotMin = histMin;
            double rawPlotMax = histMax;
            if (metrics.StdDev > 1e-12)
            {
                rawPlotMin = Math.Min(rawPlotMin, metrics.Mean - (3.2 * metrics.StdDev));
                rawPlotMax = Math.Max(rawPlotMax, metrics.Mean + (3.2 * metrics.StdDev));
            }

            if (resolvedLsl.HasValue)
            {
                rawPlotMin = Math.Min(rawPlotMin, resolvedLsl.Value);
                rawPlotMax = Math.Max(rawPlotMax, resolvedLsl.Value);
            }

            if (resolvedUsl.HasValue)
            {
                rawPlotMin = Math.Min(rawPlotMin, resolvedUsl.Value);
                rawPlotMax = Math.Max(rawPlotMax, resolvedUsl.Value);
            }

            double rawSpan = Math.Max(1e-6, rawPlotMax - rawPlotMin);
            double plotMinX = rawPlotMin - (rawSpan * 0.04);
            double plotMaxX = rawPlotMax + (rawSpan * 0.04);

            // Compute smooth Gaussian bell curve coordinate points across [plotMinX, plotMaxX]
            var gaussianPoints = new List<GaussianCurvePoint>();
            double maxGaussScaled = 0.0;

            if (metrics.StdDev > 1e-12)
            {
                const int curveSamples = 80;
                double curveSpan = plotMaxX - plotMinX;
                double stepX = curveSpan / curveSamples;
                double scaleFactor = metrics.TotalCount * binWidth;
                bool insertedMean = false;

                for (int s = 0; s <= curveSamples; s++)
                {
                    double x = plotMinX + (s * stepX);
                    if (!insertedMean && x > metrics.Mean)
                    {
                        double meanPdf = EvaluateGaussianPdf(metrics.Mean, metrics.Mean, metrics.StdDev);
                        double meanScaled = meanPdf * scaleFactor;
                        if (meanScaled > maxGaussScaled) maxGaussScaled = meanScaled;
                        gaussianPoints.Add(new GaussianCurvePoint(metrics.Mean, meanPdf, meanScaled));
                        insertedMean = true;
                    }

                    if (Math.Abs(x - metrics.Mean) <= stepX * 0.01)
                    {
                        insertedMean = true;
                    }

                    double pdf = EvaluateGaussianPdf(x, metrics.Mean, metrics.StdDev);
                    double scaled = pdf * scaleFactor;
                    if (scaled > maxGaussScaled)
                    {
                        maxGaussScaled = scaled;
                    }

                    gaussianPoints.Add(new GaussianCurvePoint(x, pdf, scaled));
                }
            }

            return new SpcHistogramData
            {
                ParameterName = canonical,
                SpecDisplay = specDisplay,
                Metrics = metrics,
                Bins = bins,
                GaussianPoints = gaussianPoints,
                MaxBinCount = maxBinCount,
                MaxGaussianScaledCount = maxGaussScaled,
                BinWidth = binWidth,
                PlotMinX = plotMinX,
                PlotMaxX = plotMaxX
            };
        }
        finally
        {
            if (rentedCounts is not null) ArrayPool<int>.Shared.Return(rentedCounts);
            if (rentedOutCounts is not null) ArrayPool<int>.Shared.Return(rentedOutCounts);
        }
    }

    private static string DetermineValueFormat(string canonicalParam, double span)
    {
        if (string.Equals(canonicalParam, "whitex", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(canonicalParam, "whitey", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(canonicalParam, "redx", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(canonicalParam, "redy", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(canonicalParam, "greenx", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(canonicalParam, "greeny", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(canonicalParam, "bluex", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(canonicalParam, "bluey", StringComparison.OrdinalIgnoreCase))
        {
            return "F4";
        }

        if (span < 0.1) return "F4";
        if (span < 2.0) return "F3";
        if (span < 50.0) return "F2";
        if (span < 500.0) return "F1";
        return "F0";
    }
}
