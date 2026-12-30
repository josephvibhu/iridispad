using System.Text.Json.Serialization;

namespace PadSync.Hub.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ControllerKind
{
    PhysicalDs4,
    PhysicalXInput,
    MobileVirtual
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VirtualTargetMode
{
    Xbox360,
    DualShock4
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectionTransport
{
    Usb,
    Bluetooth,
    WiFi,
    Virtual,
    Unknown
}

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public string Hex => $"#{R:X2}{G:X2}{B:X2}";

    public static RgbColor FromHex(string hex, RgbColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        hex = hex.Trim().TrimStart('#');
        if (hex.Length != 6) return fallback;
        try
        {
            return new RgbColor(
                Convert.ToByte(hex[0..2], 16),
                Convert.ToByte(hex[2..4], 16),
                Convert.ToByte(hex[4..6], 16));
        }
        catch
        {
            return fallback;
        }
    }

    public static readonly RgbColor[] Ps4Defaults =
    [
        new(0, 68, 255),    // P1: Pure PlayStation Blue
        new(255, 0, 0),     // P2: Pure PlayStation Red (zero blue so never looks pink!)
        new(0, 230, 0),     // P3: Pure PlayStation Green
        new(255, 0, 204),   // P4: True PlayStation Pink/Magenta
        new(0, 229, 255),   // P5: Cyan
        new(255, 110, 0),   // P6: Pure Orange
        new(255, 210, 0),   // P7: Gold Yellow
        new(240, 244, 255)  // P8: Ice White
    ];

    public static RgbColor DefaultForSlot(int slotNumber)
    {
        int idx = Math.Clamp(slotNumber - 1, 0, Ps4Defaults.Length - 1);
        return Ps4Defaults[idx];
    }
}

public sealed class ControllerSlotDto
{
    public required string Id { get; init; }
    public int SlotNumber { get; set; }
    public required string Name { get; set; }
    public ControllerKind Kind { get; init; }
    public ConnectionTransport Transport { get; set; }
    public bool IsConnected { get; set; } = true;
    public bool IsDualSense { get; set; }
    public bool IsClone { get; set; }
    public bool CloneCompatMode { get; set; }
    public int? BatteryPercent { get; set; }
    public bool IsCharging { get; set; }
    public int? PingMs { get; set; }
    public double? JitterMs { get; set; }
    public List<int> PingHistory { get; set; } = [];
    public long DroppedPackets { get; set; }
    public int? InputHz { get; set; }
    public bool UsesWebRtcUdp { get; set; }
    public string ColorHex { get; set; } = "#0044FF";
    public bool IsManualColor { get; set; }
    public string? GameColorHex { get; set; }
    public byte RumbleSmall { get; set; }
    public byte RumbleLarge { get; set; }
    public VirtualTargetMode? VirtualTarget { get; set; }
    public bool PhysicalXInputBridge { get; set; }
    public string? DevicePath { get; set; }
    public string? BluetoothAddress { get; set; }
    public string? ClientIp { get; set; }
    public string MobileSkin { get; set; } = "ps4"; // "ps4" or "xbox"
    public DateTimeOffset ConnectedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class HubStateSnapshot
{
    public required string ActiveProfileId { get; init; }
    public required List<GameProfile> Profiles { get; init; }
    public required List<ControllerSlotDto> Slots { get; init; }
    public required SystemStatusDto System { get; init; }
    public required List<BluetoothDeviceDto> BluetoothDevices { get; init; }
    public required List<HubLogEntry> RecentLogs { get; init; }
}

public sealed class SystemStatusDto
{
    public bool ViGEmAvailable { get; init; }
    public string? ViGEmError { get; init; }
    public bool BluetoothRadioAvailable { get; init; }
    public bool AutoRepairWatcherEnabled { get; init; }
    public bool FastBlinkWatcherActive { get; init; }
    public bool ScanModeActive { get; init; }
    public int ScanSecondsRemaining { get; init; }
    public string? ScanStatusMessage { get; init; }
    public bool AutoLightbarSyncEnabled { get; init; }
    public bool AutoProfileMode { get; init; }
    public bool AutoGameModeOnLaunch { get; init; }
    public string? DetectedGameName { get; init; }
    public bool GameModeEnabled { get; init; }
    public bool ZeroOutputBtMode { get; init; }
    public bool AudioChimesEnabled { get; init; }
    public bool WindowsNotificationsEnabled { get; init; }
    public bool AdbInstalled { get; init; }
    public bool HighResTimerActive { get; init; }
    public int PrePluggedMobileSlots { get; init; }
    public int BtPollIntervalMs { get; init; } // 0=Auto (4ms for 1-2 BT, 8ms for 3-4 BT), 4=250Hz, 8=125Hz
    public int EffectiveBtPollMs { get; init; }
    public required BluetoothHealthDto BluetoothHealth { get; init; }
    public int PhysicalCount { get; init; }
    public int MobileCount { get; init; }
    public int MaxSlots { get; init; } = 8;
    public required string LanUrl { get; init; }
    public required string PadUrl { get; init; }
    public required string SessionPin { get; init; }
    public int QrVersion { get; init; }
    public bool PinRequired { get; init; }
    public bool SlotsLocked { get; init; }
    public string HostIp { get; init; } = "";
    public int Port { get; init; } = 7777;
}

public sealed class BluetoothDeviceDto
{
    public required string Address { get; init; }
    public required string Name { get; init; }
    public bool IsConnected { get; init; }
    public bool IsRemembered { get; init; }
    public bool IsAuthenticated { get; init; }
    public bool IsDs4Candidate { get; init; }
    public bool IsStaleZombie { get; init; }
    public uint ClassOfDevice { get; init; }
    public DateTimeOffset? LastSeen { get; init; }
}

public sealed record BluetoothHealthDto(
    string Rating,       // "Optimal" | "Moderate" | "Congested" | "Idle"
    int ConnectedBtCount,
    int WiredUsbCount,
    int EffectivePollHz,
    int StaleGhostCount,
    string Advice);

public sealed record HubLogEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Category,
    string Message);
