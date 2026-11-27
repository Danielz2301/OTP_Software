using System.Text.Json;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Manages system machine/path configuration (config/settings.json) and persisted UI session state (config/user-state.json).
/// Supports Tier 1 defaults, Tier 2 JSON Array and legacy JSON Object overrides, path fallback heuristics, and corporate visual palettes.
/// </summary>
public sealed class SettingsService : ISettingsService
{
    public OtpSettings GetDefaultSettings()
    {
        var m120 = new MachineConfig
        {
            Name = "MMAPI120",
            Enabled = true,
            Color = "#74B9FF",
            BgColor = "#1B3B52",
            LogPath = @"\\192.168.3.206\c\GoArms\logs\OTP_1.log",
            MesLogPath = @"\\192.168.3.206\c\GoArms\logs\MES_1.log",
            UnloadLogPath = @"\\192.168.3.206\c\GoArms\logs\UnLoad_1.log",
            Images =
            [
                new CameraImageConfig(@"\\192.168.3.203\e\LOG", "B1"),
                new CameraImageConfig(@"\\192.168.3.204\e\LOG", "B2")
            ]
        };

        var m110 = new MachineConfig
        {
            Name = "MMAPI110",
            Enabled = true,
            Color = "#A29BFE",
            BgColor = "#3A2A54",
            LogPath = @"\\192.168.3.205\c\GoArms\logs\OTP_1.log",
            MesLogPath = @"\\192.168.3.205\c\GoArms\logs\MES_1.log",
            UnloadLogPath = @"\\192.168.3.205\c\GoArms\logs\UnLoad_1.log",
            Images =
            [
                new CameraImageConfig(@"\\192.168.3.201\e\LOG", "A1"),
                new CameraImageConfig(@"\\192.168.3.202\e\LOG", "A2")
            ]
        };

        var machines = new List<MachineConfig> { m120, m110 };
        var dict = new Dictionary<string, MachineConfig>(StringComparer.OrdinalIgnoreCase)
        {
            [m120.Name] = m120,
            [m110.Name] = m110
        };

        return new OtpSettings
        {
            Machines = machines,
            MachinesByName = dict
        };
    }

    public static string GetUncServerName(string? uncPath) =>
        SecurityPathValidator.ExtractUncServerName(uncPath);

    /// <summary>
    /// Resolves the UnLoad_1.log path from an explicit configuration override or by deriving it from the parent directory of <paramref name="otpLogPath"/>.
    /// </summary>
    public static string ResolveUnloadLogPath(string? otpLogPath, string? explicitUnloadLogPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitUnloadLogPath))
            return explicitUnloadLogPath.Trim();

        if (string.IsNullOrWhiteSpace(otpLogPath))
            return string.Empty;

        string? dir = Path.GetDirectoryName(otpLogPath.Trim());
        return !string.IsNullOrWhiteSpace(dir)
            ? Path.Combine(dir, "UnLoad_1.log")
            : string.Empty;
    }

    public MachineVisualStyle GetMachineVisualStyle(string? sourceName, OtpSettings? settings = null) =>
        GuiDisplayState.GetMachineVisualStyle(sourceName, settings?.MachinesByName);

    public OtpSettings LoadSettings(string rootDir)
    {
        var defaults = GetDefaultSettings();
        if (string.IsNullOrWhiteSpace(rootDir))
            return defaults;

        string settingsFile = Path.Combine(rootDir, "config", "settings.json");
        if (!File.Exists(settingsFile))
            return defaults;

        try
        {
            using var fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(settingsFile);
            using var doc = JsonDocument.Parse(fs, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return defaults with
                {
                    LoadError = $"Failed to read '{settingsFile}' (Root JSON value must be an object) - using default configuration."
                };
            }

            var warnings = new List<string>();

            IReadOnlyDictionary<string, MesParameterSpec>? mesSpecs = defaults.MesSpecs;
            if (TryGetPropertyIgnoreCase(root, "mesSpecs", out var mesProp))
            {
                if (mesProp.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        var parsedMes = JsonSerializer.Deserialize(mesProp, OtpJsonContext.Default.DictionaryStringMesParameterSpec);
                        if (parsedMes is not null)
                        {
                            mesSpecs = new Dictionary<string, MesParameterSpec>(parsedMes, StringComparer.OrdinalIgnoreCase);
                        }
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"mesSpecs section invalid ({ex.Message})");
                    }
                }
                else
                {
                    warnings.Add("mesSpecs section is not a JSON object");
                }
            }

            string? sectionError = warnings.Count > 0 ? string.Join("; ", warnings) : null;

            if (!TryGetPropertyIgnoreCase(root, "machines", out var machinesElement))
                return defaults with { MesSpecs = mesSpecs, LoadError = sectionError };

            var existingByName = new Dictionary<string, MachineConfig>(defaults.MachinesByName, StringComparer.OrdinalIgnoreCase);

            if (machinesElement.ValueKind == JsonValueKind.Array)
            {
                var ordered = new List<MachineConfig>();
                var orderedIndexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var customByName = new Dictionary<string, MachineConfig>(StringComparer.OrdinalIgnoreCase);
                int idx = 0;
                int itemIndex = -1;
                foreach (var item in machinesElement.EnumerateArray())
                {
                    itemIndex++;
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        warnings.Add($"machines[{itemIndex}] is not a JSON object");
                        continue;
                    }

                    if (!TryGetPropertyIgnoreCase(item, "name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
                    {
                        warnings.Add($"machines[{itemIndex}] missing valid string 'name'");
                        continue;
                    }

                    string name = nameProp.GetString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        warnings.Add($"machines[{itemIndex}] has empty 'name'");
                        continue;
                    }

                    try
                    {
                        existingByName.TryGetValue(name, out var existing);
                        var merged = ParseMachineConfig(name, item, idx++, existing, warnings);
                        customByName[name] = merged;
                        if (orderedIndexByName.TryGetValue(name, out int replaceAt))
                        {
                            ordered[replaceAt] = merged;
                        }
                        else
                        {
                            orderedIndexByName[name] = ordered.Count;
                            ordered.Add(merged);
                        }
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"machine '{name}' invalid ({ex.Message})");
                    }
                }

                return new OtpSettings
                {
                    Machines = ordered.Count > 0 ? ordered : defaults.Machines,
                    MachinesByName = ordered.Count > 0 ? customByName : defaults.MachinesByName,
                    MesSpecs = mesSpecs,
                    LoadError = warnings.Count > 0 ? $"Partial settings warning in '{settingsFile}': {string.Join("; ", warnings)}" : null
                };
            }
            else if (machinesElement.ValueKind == JsonValueKind.Object)
            {
                var machineList = new List<MachineConfig>(defaults.Machines);
                int idx = machineList.Count;

                foreach (var prop in machinesElement.EnumerateObject())
                {
                    string name = prop.Name.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    if (prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        warnings.Add($"machine '{name}' is not a JSON object");
                        continue;
                    }

                    try
                    {
                        existingByName.TryGetValue(name, out var existing);
                        var merged = ParseMachineConfig(name, prop.Value, idx, existing, warnings);
                        existingByName[name] = merged;

                        int existingIdx = machineList.FindIndex(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                        if (existingIdx >= 0)
                        {
                            machineList[existingIdx] = merged;
                        }
                        else
                        {
                            machineList.Add(merged);
                            idx++;
                        }
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"machine '{name}' invalid ({ex.Message})");
                    }
                }

                return new OtpSettings
                {
                    Machines = machineList,
                    MachinesByName = existingByName,
                    MesSpecs = mesSpecs,
                    LoadError = warnings.Count > 0 ? $"Partial settings warning in '{settingsFile}': {string.Join("; ", warnings)}" : null
                };
            }

            warnings.Add("'machines' must be a JSON array or object");
            return defaults with
            {
                MesSpecs = mesSpecs,
                LoadError = $"Partial settings warning in '{settingsFile}': {string.Join("; ", warnings)}"
            };
        }
        catch (Exception ex)
        {
            return defaults with
            {
                LoadError = $"Failed to read '{settingsFile}' ({ex.Message}) - using default configuration."
            };
        }
    }

    private static MachineVisualStyle GetDefaultStyle(int index, string name)
    {
        if (string.Equals(name, "MMAPI120", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "MMAPI110", StringComparison.OrdinalIgnoreCase))
        {
            return GuiDisplayState.GetMachineVisualStyle(name);
        }

        return GuiDisplayState.CorporatePalette[Math.Abs(index) % GuiDisplayState.CorporatePalette.Length];
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(propertyName, out value))
                return true;

            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static MachineConfig ParseMachineConfig(
        string name,
        JsonElement element,
        int index,
        MachineConfig? existing,
        List<string> warnings)
    {
        var style = GetDefaultStyle(index, name);
        bool enabled = existing?.Enabled ?? true;
        string color = existing?.Color ?? style.Foreground;
        string bgColor = existing?.BgColor ?? style.Background;
        string logPath = existing?.LogPath ?? string.Empty;
        string mesLogPath = existing?.MesLogPath ?? string.Empty;
        string unloadLogPath = existing?.UnloadLogPath ?? string.Empty;
        var images = existing?.Images != null ? new List<CameraImageConfig>(existing.Images) : [];

        if (TryGetPropertyIgnoreCase(element, "enabled", out var enabledProp))
        {
            if (enabledProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                enabled = enabledProp.GetBoolean();
            }
            else
            {
                warnings.Add($"machine '{name}.enabled' must be a boolean");
            }
        }

        if (TryGetPropertyIgnoreCase(element, "color", out var colorProp))
        {
            if (colorProp.ValueKind == JsonValueKind.String)
            {
                string? c = colorProp.GetString();
                if (!string.IsNullOrWhiteSpace(c)) color = c;
            }
            else if (colorProp.ValueKind != JsonValueKind.Null)
            {
                warnings.Add($"machine '{name}.color' must be a string");
            }
        }

        if (TryGetPropertyIgnoreCase(element, "bgColor", out var bgColorProp))
        {
            if (bgColorProp.ValueKind == JsonValueKind.String)
            {
                string? bg = bgColorProp.GetString();
                if (!string.IsNullOrWhiteSpace(bg)) bgColor = bg;
            }
            else if (bgColorProp.ValueKind != JsonValueKind.Null)
            {
                warnings.Add($"machine '{name}.bgColor' must be a string");
            }
        }

        if (TryGetPropertyIgnoreCase(element, "logPath", out var logPathProp))
        {
            if (logPathProp.ValueKind == JsonValueKind.String)
            {
                string? lp = logPathProp.GetString();
                if (!string.IsNullOrWhiteSpace(lp))
                {
                    logPath = lp;
                    // Fallback heuristic: if mesLogPath not explicitly provided in json, infer from parent directory of logPath
                    bool hasExplicitMes = TryGetPropertyIgnoreCase(element, "mesLogPath", out var checkMes) &&
                                          checkMes.ValueKind == JsonValueKind.String &&
                                          !string.IsNullOrWhiteSpace(checkMes.GetString());
                    if (!hasExplicitMes)
                    {
                        string? dir = Path.GetDirectoryName(lp);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            mesLogPath = Path.Combine(dir, "MES_1.log");
                        }
                    }

                    bool hasExplicitUnload = TryGetPropertyIgnoreCase(element, "unloadLogPath", out var checkUnload) &&
                                             checkUnload.ValueKind == JsonValueKind.String &&
                                             !string.IsNullOrWhiteSpace(checkUnload.GetString());
                    if (!hasExplicitUnload)
                    {
                        string resolvedUnload = ResolveUnloadLogPath(lp);
                        if (!string.IsNullOrWhiteSpace(resolvedUnload))
                        {
                            unloadLogPath = resolvedUnload;
                        }
                    }
                }
            }
            else if (logPathProp.ValueKind != JsonValueKind.Null)
            {
                warnings.Add($"machine '{name}.logPath' must be a string");
            }
        }

        if (TryGetPropertyIgnoreCase(element, "mesLogPath", out var mesLogPathProp))
        {
            if (mesLogPathProp.ValueKind == JsonValueKind.String)
            {
                string? mlp = mesLogPathProp.GetString();
                if (!string.IsNullOrWhiteSpace(mlp))
                {
                    mesLogPath = mlp;
                }
            }
            else if (mesLogPathProp.ValueKind != JsonValueKind.Null)
            {
                warnings.Add($"machine '{name}.mesLogPath' must be a string");
            }
        }

        if (TryGetPropertyIgnoreCase(element, "unloadLogPath", out var unloadLogPathProp))
        {
            if (unloadLogPathProp.ValueKind == JsonValueKind.String)
            {
                string? ulp = unloadLogPathProp.GetString();
                if (!string.IsNullOrWhiteSpace(ulp))
                {
                    unloadLogPath = ulp;
                }
            }
            else if (unloadLogPathProp.ValueKind != JsonValueKind.Null)
            {
                warnings.Add($"machine '{name}.unloadLogPath' must be a string");
            }
        }

        if (TryGetPropertyIgnoreCase(element, "images", out var imagesProp))
        {
            if (imagesProp.ValueKind == JsonValueKind.Array)
            {
                var parsedImages = new List<CameraImageConfig>();
                foreach (var img in imagesProp.EnumerateArray())
                {
                    if (img.ValueKind != JsonValueKind.Object)
                        continue;

                    string root = TryGetPropertyIgnoreCase(img, "root", out var r) && r.ValueKind == JsonValueKind.String
                        ? r.GetString() ?? ""
                        : "";
                    string code = TryGetPropertyIgnoreCase(img, "code", out var c) && c.ValueKind == JsonValueKind.String
                        ? c.GetString() ?? ""
                        : "";
                    if (!string.IsNullOrWhiteSpace(root) && !string.IsNullOrWhiteSpace(code))
                    {
                        parsedImages.Add(new CameraImageConfig(root, code));
                    }
                }
                images = parsedImages;
            }
            else if (imagesProp.ValueKind != JsonValueKind.Null)
            {
                warnings.Add($"machine '{name}.images' must be an array");
            }
        }

        return new MachineConfig
        {
            Name = name,
            Enabled = enabled,
            Color = color,
            BgColor = bgColor,
            LogPath = logPath,
            MesLogPath = mesLogPath,
            UnloadLogPath = unloadLogPath,
            Images = images
        };
    }

    public UserState LoadUserState(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            return new UserState();

        string path = Path.Combine(rootDir, "config", "user-state.json");
        if (!File.Exists(path))
            return new UserState();

        try
        {
            using var fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(path);
            var state = JsonSerializer.Deserialize(fs, OtpJsonContext.Default.UserState);
            if (state is null)
                return new UserState();

            var sanitizedMachines = new List<UserMachineState>();
            if (state.Machines is { Count: > 0 })
            {
                var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in state.Machines)
                {
                    if (m is null || string.IsNullOrWhiteSpace(m.Name))
                        continue;

                    string trimmedName = m.Name.Trim();
                    var normalized = m with
                    {
                        Name = trimmedName,
                        LogPath = m.LogPath ?? string.Empty,
                        MesLogPath = m.MesLogPath ?? string.Empty,
                        UnloadLogPath = m.UnloadLogPath ?? string.Empty
                    };

                    if (indexByName.TryGetValue(trimmedName, out int existingIdx))
                    {
                        sanitizedMachines[existingIdx] = normalized;
                    }
                    else
                    {
                        indexByName[trimmedName] = sanitizedMachines.Count;
                        sanitizedMachines.Add(normalized);
                    }
                }
            }

            return state with
            {
                Language = string.IsNullOrWhiteSpace(state.Language) ? "en" : state.Language,
                Machines = sanitizedMachines
            };
        }
        catch
        {
            return new UserState();
        }
    }

    public void SaveUserState(string rootDir, UserState state)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            return;

        string path = Path.Combine(rootDir, "config", "user-state.json");
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.SequentialScan))
            {
                JsonSerializer.Serialize(fs, state, OtpJsonContext.Default.UserState);
            }

            _ = FileIoRetryHelper.ExecuteWithSharingRetry(() =>
            {
                File.Move(tempPath, path, overwrite: true);
                return true;
            });
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
            }
        }
    }
}
