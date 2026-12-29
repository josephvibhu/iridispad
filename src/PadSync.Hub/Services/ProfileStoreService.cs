using System.Text.Json;
using PadSync.Hub.Models;

namespace PadSync.Hub.Services;

public sealed class PersistedConfig
{
    public string ActiveProfileId { get; set; } = "custom-2bt-1usb-1mob";
    public bool AutoProfileMode { get; set; } = true;
    public bool AutoGameModeOnLaunch { get; set; } = true;
    public bool AutoRepairWatcherEnabled { get; set; } = false; // Explicit Scan Mode only — never auto-pairs behind your back!
    public bool AutoLightbarSyncEnabled { get; set; } = true;
    public bool GameModeEnabled { get; set; } = false;
    public bool ZeroOutputBtMode { get; set; } = false;
    public bool AudioChimesEnabled { get; set; } = true;
    public bool WindowsNotificationsEnabled { get; set; } = true;
    public int PrePluggedMobileSlots { get; set; } = 1;
    public int BtPollIntervalMs { get; set; } = 0; // 0 = Auto (4ms for 1-2 BT, 8ms for 3-4 BT)
    public bool PinRequired { get; set; } = true;
    public string? SavedSessionPin { get; set; }
    public Dictionary<string, string> CustomSlotColors { get; set; } = new();
    public Dictionary<string, string> DeviceNicknames { get; set; } = new();
    public Dictionary<string, string> MacUsernames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<GameProfile> Profiles { get; set; } = GameProfile.CreateDefaults();
}

public sealed class ProfileStoreService
{
    private readonly string _configPath;
    private readonly JsonSerializerOptions _jsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
    private readonly object _lock = new();

    public PersistedConfig Config { get; private set; }

    public ProfileStoreService()
    {
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dir = Path.Combine(localApp, "IridisPad");
        Directory.CreateDirectory(dir);
        _configPath = Path.Combine(dir, "config.json");

        // Seamlessly migrate existing config from earlier PadSync builds if present
        string legacyConfig = Path.Combine(localApp, "PadSync", "config.json");
        if (!File.Exists(_configPath) && File.Exists(legacyConfig))
        {
            try { File.Copy(legacyConfig, _configPath, overwrite: false); } catch { }
        }

        Config = Load();
    }

    private PersistedConfig Load()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                string json = File.ReadAllText(_configPath);
                var cfg = JsonSerializer.Deserialize<PersistedConfig>(json, _jsonOpts);
                if (cfg is not null)
                {
                    cfg.MacUsernames ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    // Force explicit Scan Mode only (no always-on background BT auto-pairing)
                    cfg.AutoRepairWatcherEnabled = false;
                    // Upgrade older profile list cleanly to include custom 2BT+1USB+1Mobile FC 26 setup
                    if (cfg.Profiles is null ||
                        !cfg.Profiles.Any(p => p.Id == "custom-2bt-1usb-1mob") ||
                        cfg.Profiles.Any(p => p.SlotColors.Length > 1 && p.SlotColors[1] == "#FF2442"))
                    {
                        cfg.Profiles = GameProfile.CreateDefaults();
                        cfg.ActiveProfileId = "custom-2bt-1usb-1mob";
                        cfg.PrePluggedMobileSlots = 1;
                    }
                    return cfg;
                }
            }
        }
        catch { }

        return new PersistedConfig();
    }

    public string GetOrCreateMacUsername(string macAddress)
    {
        string? norm = ControllerIdentity.NormalizeMac(macAddress);
        if (norm is null) return "Wireless Controller";

        lock (_lock)
        {
            if (Config.MacUsernames.TryGetValue(norm, out var existing) && !string.IsNullOrWhiteSpace(existing))
                return existing;

            string generated = ControllerIdentity.GenerateGamerTag(norm);
            // Guarantee uniqueness across all remembered controllers on this PC
            if (Config.MacUsernames.Values.Any(v => v.Equals(generated, StringComparison.OrdinalIgnoreCase)))
                generated = $"{generated}-{norm[^2..]}";

            Config.MacUsernames[norm] = generated;
            Save();
            return generated;
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                string json = JsonSerializer.Serialize(Config, _jsonOpts);
                File.WriteAllText(_configPath, json);
            }
            catch { }
        }
    }
}
