using System.IO;
using System.Text.Json;

namespace LinkDesk.Models;

/// <summary>
/// Persisted user configuration stored in %AppData%\LinkDesk\settings.json.
/// </summary>
public sealed class AppSettings
{
    private static readonly string SettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LinkDesk");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// Friendly name assigned to this PC on first run (e.g., "My Desktop").
    /// </summary>
    public string MachineName { get; set; } = string.Empty;

    /// <summary>
    /// TCP port used for encrypted LinkDesk connections.
    /// </summary>
    public int ListenPort { get; set; } = 48721;

    /// <summary>
    /// UDP port used for local LAN machine name discovery.
    /// </summary>
    public int DiscoveryPort { get; set; } = 48722;

    /// <summary>
    /// Relative position of the remote machine from this machine's perspective.
    /// </summary>
    public RelativePosition RemotePosition { get; set; } = RelativePosition.Right;

    /// <summary>
    /// Last connected peer name or IP for convenience.
    /// </summary>
    public string LastPeerTarget { get; set; } = string.Empty;

    /// <summary>
    /// True if the user has completed the first-run machine naming prompt.
    /// </summary>
    public bool IsInitialized => !string.IsNullOrWhiteSpace(MachineName);

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
        }
        catch
        {
            // Fall back to defaults if settings file is corrupted.
        }

        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(SettingsDir);
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(SettingsPath, json);
    }
}
