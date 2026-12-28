namespace PadSync.Hub.Models;

public sealed class GameProfile
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string Description { get; set; }
    public required string PlatformTag { get; set; }
    public VirtualTargetMode MobileVirtualTarget { get; set; } = VirtualTargetMode.Xbox360;
    public int RecommendedPrePlugSlots { get; set; } = 0;
    public bool PhysicalDs4NativePassthrough { get; set; } = true;
    public bool SyncPhysicalDs4Lightbars { get; set; } = true;
    public bool SyncGameLightbarToMobile { get; set; } = true;
    public bool LowBatteryPulse { get; set; } = false;
    public string DefaultMobileSkin { get; set; } = "xbox";
    public string[] SlotColors { get; set; } =
    [
        "#0044FF", "#FF0000", "#00E600", "#FF00CC",
        "#00E5FF", "#FF6E00", "#FFD200", "#F0F4FF"
    ];

    public static List<GameProfile> CreateDefaults() =>
    [
        new GameProfile
        {
            Id = "custom-2bt-1usb-1mob",
            Name = "My FC 26 Setup (2 BT + 1 Wired + 1 Mobile)",
            Description = "Tuned for 2 wireless Bluetooth PS4s (4ms/250Hz) + 1 wired USB PS4 (P1–P3 stock PS4, Steam Input OFF) + 1 pre-plugged Xbox 360 mobile pad (P4 Pink).",
            PlatformTag = "My 4P Setup • FC 26",
            MobileVirtualTarget = VirtualTargetMode.Xbox360,
            RecommendedPrePlugSlots = 1,
            PhysicalDs4NativePassthrough = true,
            SyncPhysicalDs4Lightbars = true,
            SyncGameLightbarToMobile = false,
            LowBatteryPulse = false,
            DefaultMobileSkin = "xbox"
        },
        new GameProfile
        {
            Id = "fc26-steam-xbox",
            Name = "FC 26 (Steam, Steam Input OFF) • 2× Xbox Mobile",
            Description = "Physical PS4s run 100% untouched stock PS4 (no Steam Input, no HidHide). Pre-plugs 2 persistent Xbox 360 mobile slots BEFORE launching FC 26.",
            PlatformTag = "FC 26 • Steam Input OFF",
            MobileVirtualTarget = VirtualTargetMode.Xbox360,
            RecommendedPrePlugSlots = 2,
            PhysicalDs4NativePassthrough = true,
            SyncPhysicalDs4Lightbars = true,
            SyncGameLightbarToMobile = false,
            LowBatteryPulse = false,
            DefaultMobileSkin = "xbox"
        },
        new GameProfile
        {
            Id = "fc26-steam-ps4",
            Name = "FC 26 (Steam, Steam Input OFF) • Stock PS4 Mode",
            Description = "Pure PlayStation setup: physical PS4s run untouched natively, and mobile controllers pre-plug as persistent Stock DualShock 4 pads (PS buttons + lightbar colors).",
            PlatformTag = "FC 26 • Stock PS4",
            MobileVirtualTarget = VirtualTargetMode.DualShock4,
            RecommendedPrePlugSlots = 2,
            PhysicalDs4NativePassthrough = true,
            SyncPhysicalDs4Lightbars = true,
            SyncGameLightbarToMobile = true,
            LowBatteryPulse = false,
            DefaultMobileSkin = "ps4"
        },
        new GameProfile
        {
            Id = "four-ps4-couch",
            Name = "4× PS4 Couch Party (Zero-Lag BT)",
            Description = "Unplugs ALL virtual controllers (0 ViGEm overhead), throttles Bluetooth PS4 polling to 8ms (125Hz) to stop 4-pad radio lag, sets P1–P4 lightbars once, and silences HID polling.",
            PlatformTag = "4× PS4 • Anti-Lag",
            MobileVirtualTarget = VirtualTargetMode.Xbox360,
            RecommendedPrePlugSlots = 0,
            PhysicalDs4NativePassthrough = true,
            SyncPhysicalDs4Lightbars = true,
            SyncGameLightbarToMobile = false,
            LowBatteryPulse = false,
            DefaultMobileSkin = "ps4"
        },
        new GameProfile
        {
            Id = "universal-xinput",
            Name = "Steam / Epic / Local PC (Dynamic XInput)",
            Description = "Spawns virtual Xbox 360 controllers on-demand as phones scan the QR code. Works cleanly for local multiplayer, Steam, and Epic Games.",
            PlatformTag = "Steam / Epic / Local",
            MobileVirtualTarget = VirtualTargetMode.Xbox360,
            RecommendedPrePlugSlots = 0,
            PhysicalDs4NativePassthrough = true,
            SyncPhysicalDs4Lightbars = true,
            SyncGameLightbarToMobile = false,
            LowBatteryPulse = false,
            DefaultMobileSkin = "xbox"
        }
    ];
}
