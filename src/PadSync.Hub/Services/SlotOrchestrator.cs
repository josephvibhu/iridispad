using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime;
using System.Runtime.InteropServices;
using HidSharp;
using PadSync.Hub.Models;

namespace PadSync.Hub.Services;

public sealed class MobileSession
{
    public required string Id { get; init; }
    public required string VirtualHandleId { get; set; } // Either persistent "vslot-k" or dynamic session Id
    public bool UsesPersistentSlot { get; set; }
    public required string Name { get; set; }
    public required string ClientIp { get; init; }
    public required WebSocket Socket { get; init; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public int SlotNumber { get; set; }
    public string Skin { get; set; } = "xbox";
    public VirtualTargetMode VirtualTarget { get; set; } = VirtualTargetMode.Xbox360;
    public int? PingMs { get; set; }
    public double? JitterMs { get; set; }
    public Queue<int> PingSamples { get; } = new();
    public bool UsesWebRtcUdp { get; set; }
    public long LastInputTick { get; set; } = Environment.TickCount64;
    public bool NeutralizedByWatchdog { get; set; }
    public RgbColor? GameColorOverride { get; set; }
    public byte RumbleSmall { get; set; }
    public byte RumbleLarge { get; set; }
    public DateTimeOffset ConnectedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Central brain of PadSync.
/// Tracks physical PS4 (HidSharp), physical Xbox/XInput, and Mobile Virtual Controllers.
/// Supports Persistent Pre-Plugged Virtual Slots (so EA FC 26 detects mobile pads at launch and
/// phone reconnects never drop slots), Auto BT Poll-Rate Throttling (125Hz for 3-4 BT PS4s to stop lag),
/// and Zero-Overhead Game Mode (silences background HID/BT polling during gameplay).
/// </summary>
public sealed class SlotOrchestrator : IHostedService, IDisposable
{
    private readonly DualShock4HidService _ds4Hid;
    private readonly XInputMonitorService _xinput;
    private readonly ViGEmBridgeService _vigem;
    private readonly BluetoothRepairService _bluetooth;
    private readonly NetworkDiscoveryService _network;
    private readonly ProfileStoreService _store;
    private readonly TimerResolutionService _timerRes;
    private readonly WebRtcPadService _webrtc;
    private readonly SoundFeedbackService _sound;
    private readonly AdbUsbBridgeService _adbUsb;
    private readonly HubLoggerService _logger;

    private readonly object _stateLock = new();
    private readonly ConcurrentDictionary<string, MobileSession> _mobileSessions = new();
    private readonly List<string> _persistentSlotIds = []; // e.g., ["vslot-1", "vslot-2"]
    private readonly Dictionary<string, int> _assignedSlotNumbers = new();
    private readonly Dictionary<string, int> _stickySlotMemory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RgbColor> _customColorOverrides = new();
    private readonly HashSet<string> _lowBatteryChimedIds = new(StringComparer.Ordinal);
    private bool _btCongestionNotified;

    private List<PhysicalDs4Device> _physicalDs4s = [];
    private List<int> _physicalXInputIndices = [];
    private List<BluetoothDeviceDto> _cachedBtDevices = [];
    private System.Threading.Timer? _pollTimer;
    private int _tickCounter;
    private int _hidChangedFlag = 1;
    private string? _detectedGameName;
    private bool _gameModeAutoActivated;

    public bool SlotsLocked { get; set; }
    public event Action? OnStateChanged;
    public event Action<bool>? OnGameModeChanged;
    /// <summary>Useful-only Windows notifications: (title, message, isWarning)</summary>
    public event Action<string, string, bool>? OnSystemNotification;

    public SlotOrchestrator(
        DualShock4HidService ds4Hid,
        XInputMonitorService xinput,
        ViGEmBridgeService vigem,
        BluetoothRepairService bluetooth,
        NetworkDiscoveryService network,
        ProfileStoreService store,
        TimerResolutionService timerRes,
        WebRtcPadService webrtc,
        SoundFeedbackService sound,
        AdbUsbBridgeService adbUsb,
        HubLoggerService logger)
    {
        _ds4Hid = ds4Hid;
        _xinput = xinput;
        _vigem = vigem;
        _bluetooth = bluetooth;
        _network = network;
        _store = store;
        _timerRes = timerRes;
        _webrtc = webrtc;
        _sound = sound;
        _adbUsb = adbUsb;
        _logger = logger;

        _bluetooth.AutoRepairWatcherEnabled = false; // Explicit Scan Mode only — never auto-pairs behind your back!
        _ds4Hid.ZeroOutputBtMode = _store.Config.ZeroOutputBtMode;
        _sound.Enabled = _store.Config.AudioChimesEnabled;
        _network.PinRequired = _store.Config.PinRequired;

        // Start every session in clean Automatic slot-color mode (P1 Blue, P2 Red, P3 Green, P4 Pink)
        // with per-slot manual overrides applied on demand!
        _vigem.OnFeedbackReceived += HandleViGEmFeedback;
        _bluetooth.OnScanStateChanged += NotifyStateChanged;
        _ds4Hid.OnBatteryUpdated += NotifyStateChanged;
        _bluetooth.OnControllerAutoPaired += () =>
        {
            _sound.PlayPairConfirmed();
            _ = Task.Run(async () =>
            {
                await Task.Delay(700);
                RefreshHardwareAndSync(forceHidScan: true);
                RefreshBluetoothList();
                // Short haptic confirmation bump on newly connected BT PS4 so user feels pair success!
                var newestBt = _physicalDs4s.LastOrDefault(d => d.IsBluetooth);
                if (newestBt is not null)
                {
                    int pairedSlot;
                    RgbColor col;
                    lock (_stateLock)
                    {
                        pairedSlot = _assignedSlotNumbers.GetValueOrDefault(newestBt.Id, 1);
                        col = GetEffectiveSlotColorLocked(newestBt.Id, pairedSlot);
                    }
                    EmitUsefulNotification(
                        $"PS4 Controller Ready — Player {pairedSlot}",
                        $"{newestBt.ProductName} auto-paired via Bluetooth ({col.Hex}).",
                        isWarning: false);

                    if (!_ds4Hid.ZeroOutputBtMode)
                    {
                        _ds4Hid.SetLightbarAndRumble(newestBt.DevicePath, new RgbColor(255, 255, 255), smallRumble: 150, largeRumble: 110, btPollIntervalMs: (byte)EffectiveBtPollMs);
                        await Task.Delay(220);
                        _ds4Hid.SetLightbarAndRumble(newestBt.DevicePath, col, smallRumble: 0, largeRumble: 0, btPollIntervalMs: (byte)EffectiveBtPollMs);
                    }
                }
            });
        };
    }

    public GameProfile ActiveProfile
    {
        get
        {
            var cfg = _store.Config;
            return cfg.Profiles.FirstOrDefault(p => p.Id == cfg.ActiveProfileId)
                   ?? cfg.Profiles[0];
        }
    }

    public int EffectiveBtPollMs
    {
        get
        {
            int cfg = _store.Config.BtPollIntervalMs;
            if (cfg is 4 or 8) return cfg;
            // Auto anti-lag: 8ms (125Hz) whenever 3+ PS4 controllers share Bluetooth; 4ms (250Hz) for 1-2!
            int btCount = _physicalDs4s.Count(d => d.IsBluetooth);
            return btCount >= 3 ? 8 : 4;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.Success("Hub", $"IridisPad ready on {_network.LanUrl} (Mobile URL: {_network.PadUrl})");
        DeviceList.Local.Changed += OnHidDeviceListChanged;

        // Pre-plug reserved virtual slots BEFORE user launches EA FC 26!
        SyncPrePluggedSlots(_store.Config.PrePluggedMobileSlots, ActiveProfile.MobileVirtualTarget, isUserManual: false);
        RefreshHardwareAndSync(forceHidScan: true);
        _cachedBtDevices = _bluetooth.GetPairedDevices(LiveBluetoothDs4Count, LiveBluetoothDs4Macs);

        // Explicit Scan Mode only: never run background BT auto-pairing at startup!

        _pollTimer = new System.Threading.Timer(_ => SafePollTick(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        return Task.CompletedTask;
    }

    public int LiveBluetoothDs4Count
    {
        get { lock (_stateLock) return _physicalDs4s.Count(d => d.IsBluetooth); }
    }

    public HashSet<string> LiveBluetoothDs4Macs
    {
        get
        {
            lock (_stateLock)
            {
                return _physicalDs4s
                    .Where(d => d.IsBluetooth && !string.IsNullOrWhiteSpace(d.BluetoothAddress))
                    .Select(d => d.BluetoothAddress!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public bool CheckBtHidMounted(string? expectedMac)
    {
        RefreshHardwareAndSync(forceHidScan: true);
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(expectedMac))
            {
                if (_physicalDs4s.Any(d => d.IsBluetooth && string.Equals(d.BluetoothAddress, expectedMac, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return _physicalDs4s.Any(d => d.IsBluetooth && (DateTimeOffset.UtcNow - d.DetectedAt).TotalSeconds < 15);
        }
    }

    public bool PowerOffSlot(string slotId)
    {
        PhysicalDs4Device? phys;
        string? mac = null;
        lock (_stateLock)
        {
            phys = _physicalDs4s.FirstOrDefault(d => d.Id == slotId);
            mac = phys?.BluetoothAddress;
        }

        if (phys is null || !phys.IsBluetooth) return false;

        // If HID didn't expose a serial MAC (some clones), match the connected BT DS4 record
        if (string.IsNullOrWhiteSpace(mac))
        {
            var liveBt = _bluetooth.GetPairedDevices(LiveBluetoothDs4Count, LiveBluetoothDs4Macs)
                .FirstOrDefault(d => d.IsDs4Candidate && d.IsConnected);
            mac = liveBt?.Address;
        }

        if (string.IsNullOrWhiteSpace(mac)) return false;

        bool ok = _bluetooth.PowerOffController(mac);
        if (ok)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(750);
                RefreshHardwareAndSync(forceHidScan: true);
                RefreshBluetoothList();
            });
        }
        return ok;
    }

    public int PowerOffAllWirelessDs4()
    {
        int count = _bluetooth.PowerOffAllConnectedDs4(LiveBluetoothDs4Macs);
        if (count > 0)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(750);
                RefreshHardwareAndSync(forceHidScan: true);
                RefreshBluetoothList();
            });
        }
        return count;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DeviceList.Local.Changed -= OnHidDeviceListChanged;
        _pollTimer?.Dispose();
        _vigem.Dispose();
        return Task.CompletedTask;
    }

    private void OnHidDeviceListChanged(object? sender, DeviceListChangedEventArgs e)
    {
        // While Zero-Lag Game Mode is active, do NOT disturb wireless Bluetooth controllers on unrelated USB/HID events
        if (_store.Config.GameModeEnabled) return;

        Interlocked.Exchange(ref _hidChangedFlag, 1);
        _ = Task.Run(() =>
        {
            try
            {
                Thread.Sleep(350);
                if (!_store.Config.GameModeEnabled)
                    RefreshHardwareAndSync(forceHidScan: true);
            }
            catch { }
        });
    }

    private void SafePollTick()
    {
        try
        {
            _tickCounter++;

            // 1. Stuck-input safety watchdog
            long nowTick = Environment.TickCount64;
            foreach (var mob in _mobileSessions.Values)
            {
                if (!mob.NeutralizedByWatchdog && (nowTick - mob.LastInputTick) > 8000)
                {
                    _vigem.ResetToNeutral(mob.VirtualHandleId);
                    mob.NeutralizedByWatchdog = true;
                }
            }

            // 1.5 Lightweight game process check every 6s (auto-engages Zero-Lag Game Mode when FC 26 starts!)
            if (_tickCounter % 3 == 0)
            {
                PollRunningGameProcess();
            }

            // 2. In Zero-Lag Game Mode, skip ALL HID/BT scans so wireless PS4 controllers are never interrupted mid-match!
            if (_store.Config.GameModeEnabled) return;

            bool hidDirty = Interlocked.Exchange(ref _hidChangedFlag, 0) == 1;
            if (hidDirty)
            {
                RefreshHardwareAndSync(forceHidScan: true);
                EvaluateAutoMode();
                return;
            }

            if (_tickCounter % 15 == 0 || (_tickCounter % 2 == 0 && _ds4Hid.HasAnyMissingBattery))
            {
                bool battUpdated = _ds4Hid.RefreshBatteriesOnly();
                if (battUpdated || _tickCounter % 15 == 0)
                    RefreshHardwareAndSync(forceHidScan: false);
            }

            if (_tickCounter % 3 == 0)
            {
                int liveBt = LiveBluetoothDs4Count;
                var liveMacs = LiveBluetoothDs4Macs;
                _cachedBtDevices = _bluetooth.GetPairedDevices(liveBt, liveMacs);
                _bluetooth.TickAutoHealWatcher(liveBt, liveMacs);
                EvaluateAutoMode();
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Hub", $"Maintenance tick warning: {ex.Message}");
        }
    }

    public void SyncPrePluggedSlots(int desiredCount, VirtualTargetMode mode, bool isUserManual = true)
    {
        desiredCount = Math.Clamp(desiredCount, 0, 4);
        if (isUserManual)
            _store.Config.AutoProfileMode = false;
        _store.Config.PrePluggedMobileSlots = desiredCount;
        _store.Save();

        List<string> toAdd = [];
        List<string> toRemove = [];

        lock (_stateLock)
        {
            for (int i = 1; i <= desiredCount; i++)
            {
                string id = $"vslot-{i}";
                if (!_persistentSlotIds.Contains(id))
                {
                    _persistentSlotIds.Add(id);
                }
                toAdd.Add(id);
            }

            foreach (var existing in _persistentSlotIds.ToList())
            {
                if (!toAdd.Contains(existing))
                {
                    _persistentSlotIds.Remove(existing);
                    toRemove.Add(existing);
                }
            }
        }

        foreach (var id in toRemove)
        {
            bool stillInUseByMobile = _mobileSessions.Values.Any(m => m.VirtualHandleId == id);
            if (!stillInUseByMobile)
                _vigem.RemoveVirtualController(id);
        }

        foreach (var id in toAdd)
        {
            _vigem.EnsureVirtualController(id, mode);
        }

        if (desiredCount > 0)
        {
            _logger.Success("Pre-Plug", $"Reserved {desiredCount} persistent {mode} virtual slot(s) — launch EA FC 26 AFTER seeing these slots ready!");
        }
        else
        {
            _logger.Info("Pre-Plug", "Pre-plugged virtual slots set to 0 (dynamic on-demand / 4× PS4 clean mode).");
        }

        NotifyStateChanged();
    }

    public void RefreshHardwareAndSync(bool forceHidScan = true)
    {
        var ds4List = forceHidScan
            ? _ds4Hid.ScanPhysicalDevices(activeVirtualDs4Count: _vigem.ActiveDs4Count)
            : _ds4Hid.Devices.OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
        var allXInput = _xinput.GetConnectedIndices();

        int virtualX360Count = _vigem.ActiveXbox360Count;
        var physicalXInput = allXInput.SkipLast(Math.Min(virtualX360Count, allXInput.Count)).ToList();

        bool changed;
        List<(PhysicalDs4Device Dev, RgbColor Color, bool LowBatt)> lightbarWrites = [];
        List<MobileSession> mobileSyncs = [];
        byte pollMs;

        lock (_stateLock)
        {
            changed = ds4List.Count != _physicalDs4s.Count ||
                      physicalXInput.Count != _physicalXInputIndices.Count ||
                      !ds4List.Select(d => (d.Id, d.IsBluetooth)).SequenceEqual(_physicalDs4s.Select(d => (d.Id, d.IsBluetooth)));

            _physicalDs4s = ds4List;
            _physicalXInputIndices = physicalXInput;
            pollMs = (byte)EffectiveBtPollMs;

            ReconcileSlotsLocked();

            var profile = ActiveProfile;
            if (_store.Config.AutoLightbarSyncEnabled && profile.SyncPhysicalDs4Lightbars)
            {
                foreach (var dev in _physicalDs4s)
                {
                    int slotNum = _assignedSlotNumbers.GetValueOrDefault(dev.Id, 1);
                    var color = GetEffectiveSlotColorLocked(dev.Id, slotNum);
                    bool lowBatt = dev.BatteryPercent is <= 15 && !dev.IsCharging;
                    if (lowBatt)
                    {
                        if (_lowBatteryChimedIds.Add(dev.Id))
                        {
                            string tagName = GetControllerDisplayName(dev);
                            _logger.Warn("Battery", $"Player {slotNum} ({tagName}) low battery ({dev.BatteryPercent}%)!");
                            _sound.PlayLowBattery();
                            EmitUsefulNotification(
                                $"Low Battery — Player {slotNum}",
                                $"{tagName} is at {dev.BatteryPercent}%. Plug in USB before kickoff!",
                                isWarning: true);
                        }
                    }
                    else if (dev.BatteryPercent is > 25)
                    {
                        _lowBatteryChimedIds.Remove(dev.Id);
                    }

                    // Never rewrite BT lightbar to already-synced controllers just because another device changed!
                    if (!dev.HasWrittenColor || dev.LastWrittenColor != color)
                    {
                        lightbarWrites.Add((dev, color, profile.LowBatteryPulse && lowBatt));
                    }
                }
            }

            mobileSyncs.AddRange(_mobileSessions.Values);
        }

        foreach (var (dev, color, lowBatt) in lightbarWrites)
        {
            int slotNum;
            lock (_stateLock) slotNum = _assignedSlotNumbers.GetValueOrDefault(dev.Id, 1);
            _ds4Hid.SetLightbarAndRumble(
                dev.DevicePath,
                color,
                smallRumble: 0,
                largeRumble: 0,
                flashOn: lowBatt ? (byte)40 : (byte)0,
                flashOff: lowBatt ? (byte)40 : (byte)0,
                btPollIntervalMs: pollMs,
                slotNumber: slotNum);
        }

        if (changed)
        {
            foreach (var m in mobileSyncs)
                _ = PushFeedbackToMobileAsync(m);
            NotifyStateChanged();
        }
    }

    public MobileSession? RegisterMobileClient(WebSocket socket, string clientIp, string? deviceName, string? requestedSkin)
    {
        if (SlotsLocked)
        {
            _logger.Warn("Mobile", $"Rejected mobile connection from {clientIp} because slots are locked.");
            return null;
        }

        var profile = ActiveProfile;
        string id = "mob-" + Guid.NewGuid().ToString("N")[..8];

        string handleId = id;
        bool usesPersistent = false;
        int assignedSlot;

        lock (_stateLock)
        {
            int activeTotal = _physicalDs4s.Count + _physicalXInputIndices.Count + _mobileSessions.Count;
            if (activeTotal >= 8)
            {
                _logger.Warn("Mobile", "All 8 slots are occupied.");
                return null;
            }

            // Bind to the first available pre-plugged persistent virtual slot (so FC 26 already recognizes it!)
            var boundPersistentIds = _mobileSessions.Values
                .Where(m => m.UsesPersistentSlot)
                .Select(m => m.VirtualHandleId)
                .ToHashSet(StringComparer.Ordinal);

            string? freePersistent = _persistentSlotIds.FirstOrDefault(pid => !boundPersistentIds.Contains(pid));
            if (freePersistent is not null)
            {
                handleId = freePersistent;
                usesPersistent = true;
            }

            var session = new MobileSession
            {
                Id = id,
                VirtualHandleId = handleId,
                UsesPersistentSlot = usesPersistent,
                Name = string.IsNullOrWhiteSpace(deviceName) ? $"Mobile Pad ({clientIp})" : deviceName.Trim(),
                ClientIp = clientIp,
                Socket = socket,
                Skin = string.IsNullOrWhiteSpace(requestedSkin) ? profile.DefaultMobileSkin : requestedSkin,
                VirtualTarget = profile.MobileVirtualTarget
            };

            _mobileSessions[id] = session;
            ReconcileSlotsLocked();
            assignedSlot = _assignedSlotNumbers[id];
            session.SlotNumber = assignedSlot;

            // Ensure virtual pad exists (instant no-op if already pre-plugged!)
            _vigem.EnsureVirtualController(handleId, session.VirtualTarget);
            _vigem.ResetToNeutral(handleId);

            // Engage 1ms Windows high-precision timer while mobile pad is active!
            _timerRes.SetActive(true);
            _sound.PlayMobileJoined();
            EmitUsefulNotification(
                $"Mobile Pad Joined — Player {assignedSlot}",
                $"{session.Name} connected as {session.VirtualTarget}.",
                isWarning: false);

            _logger.Success("Mobile",
                $"{session.Name} joined -> Player {assignedSlot} ({session.VirtualTarget}{(usesPersistent ? ", Pre-Plugged Slot " + handleId : ", Dynamic")}) alongside {_physicalDs4s.Count} PS4 + {_physicalXInputIndices.Count} XInput pad(s).");

            _ = PushFeedbackToMobileAsync(session);
            NotifyStateChanged();
            return session;
        }
    }

    public void UnregisterMobileClient(string sessionId)
    {
        _webrtc.ClosePeer(sessionId);

        if (_mobileSessions.TryRemove(sessionId, out var session))
        {
            if (_mobileSessions.IsEmpty)
                _timerRes.SetActive(false);

            if (session.UsesPersistentSlot && _persistentSlotIds.Contains(session.VirtualHandleId))
            {
                // Keep persistent virtual controller plugged in (neutralized) so EA FC 26 never loses the slot!
                _vigem.ResetToNeutral(session.VirtualHandleId);
                _logger.Info("Mobile", $"{session.Name} disconnected (kept pre-plugged slot {session.VirtualHandleId} alive for instant reconnect).");
            }
            else
            {
                _vigem.RemoveVirtualController(session.VirtualHandleId);
                _logger.Info("Mobile", $"{session.Name} (Player {session.SlotNumber}) disconnected and virtual controller unplugged.");
            }

            if (_detectedGameName is not null)
            {
                EmitUsefulNotification(
                    $"Mobile Pad Lost — Player {session.SlotNumber}",
                    $"{session.Name} disconnected during {_detectedGameName}. Slot is held for instant reconnect.",
                    isWarning: true);
            }

            lock (_stateLock)
            {
                _assignedSlotNumbers.Remove(sessionId);
                ReconcileSlotsLocked();
            }
            NotifyStateChanged();
        }
    }

    public void HandleMobileInput(string sessionId, in PadInputFrame frame)
    {
        if (_mobileSessions.TryGetValue(sessionId, out var s))
        {
            s.LastInputTick = Environment.TickCount64;
            s.NeutralizedByWatchdog = false;
            _vigem.SubmitInput(s.VirtualHandleId, frame);
        }
    }

    public void UpdateMobilePing(string sessionId, int pingMs)
    {
        if (_mobileSessions.TryGetValue(sessionId, out var s))
        {
            int clamped = Math.Clamp(pingMs, 0, 999);
            s.PingMs = clamped;
            s.LastInputTick = Environment.TickCount64;

            lock (s.PingSamples)
            {
                s.PingSamples.Enqueue(clamped);
                while (s.PingSamples.Count > 24)
                    s.PingSamples.Dequeue();

                if (s.PingSamples.Count >= 2)
                {
                    var arr = s.PingSamples.ToArray();
                    double totalDelta = 0;
                    for (int i = 1; i < arr.Length; i++)
                        totalDelta += Math.Abs(arr[i] - arr[i - 1]);
                    s.JitterMs = Math.Round(totalDelta / (arr.Length - 1), 1);
                }
            }
            NotifyStateChanged();
        }
    }

    public void SetActiveProfile(string profileId, bool isUserManual = true)
    {
        var profile = _store.Config.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile is null) return;

        if (isUserManual)
            _store.Config.AutoProfileMode = false;

        _store.Config.ActiveProfileId = profile.Id;
        _store.Save();

        // Sync pre-plugged slots & virtual target to match profile (e.g., 0 for 4x PS4 Couch, 1 for 2BT+1USB+1Mobile)
        SyncPrePluggedSlots(profile.RecommendedPrePlugSlots, profile.MobileVirtualTarget, isUserManual: false);

        foreach (var session in _mobileSessions.Values)
        {
            session.VirtualTarget = profile.MobileVirtualTarget;
            session.Skin = profile.DefaultMobileSkin;
            session.GameColorOverride = null;
            _vigem.EnsureVirtualController(session.VirtualHandleId, session.VirtualTarget);
            _ = PushFeedbackToMobileAsync(session);
        }

        _logger.Success("Profile",
            $"{(isUserManual ? "Manual Override" : "Auto Mode")}: '{profile.Name}' (Mobile -> {profile.MobileVirtualTarget}, Pre-Plugged: {profile.RecommendedPrePlugSlots}).");
        ForceSyncAllLightbars();
        NotifyStateChanged();
    }

    public void SetAutoProfileMode(bool enabled)
    {
        _store.Config.AutoProfileMode = enabled;
        if (enabled)
            _store.Config.BtPollIntervalMs = 0; // Return BT poll rate to smart Auto too
        _store.Save();
        _logger.Success("AutoMode", enabled
            ? "Automatic Game & Controller Mode ENABLED (smart profile, pre-plug & BT poll selection)."
            : "Switched to Manual Override Mode.");
        if (enabled) EvaluateAutoMode(forceApply: true);
        NotifyStateChanged();
    }

    public void SetMobileUdpActive(string sessionId, bool active)
    {
        if (_mobileSessions.TryGetValue(sessionId, out var s))
        {
            s.UsesWebRtcUdp = active;
            NotifyStateChanged();
        }
    }

    public bool HasMobileSession(string sessionId) => _mobileSessions.ContainsKey(sessionId);

    public void SetZeroOutputBtMode(bool enabled)
    {
        _ds4Hid.ZeroOutputBtMode = enabled;
        _store.Config.ZeroOutputBtMode = enabled;
        _store.Save();
        _logger.Success("PS4 HID", enabled
            ? "Zero-Output Pure BT Mode ON: suppressed all outbound BT 0x11 HID writes for minimum wireless latency."
            : "Zero-Output Pure BT Mode OFF: restored PS4 Bluetooth lightbar & rumble writes.");
        if (!enabled) ForceSyncAllLightbars();
        NotifyStateChanged();
    }

    public void SetAudioChimesEnabled(bool enabled)
    {
        _sound.Enabled = enabled;
        _store.Config.AudioChimesEnabled = enabled;
        _store.Save();
        if (enabled) _sound.PlayPairConfirmed();
        NotifyStateChanged();
    }

    public void SetWindowsNotificationsEnabled(bool enabled)
    {
        _store.Config.WindowsNotificationsEnabled = enabled;
        _store.Save();
        NotifyStateChanged();
    }

    private void EmitUsefulNotification(string title, string body, bool isWarning)
    {
        if (!_store.Config.WindowsNotificationsEnabled) return;
        OnSystemNotification?.Invoke(title, body, isWarning);
    }

    public void SetAutoGameModeOnLaunch(bool enabled)
    {
        _store.Config.AutoGameModeOnLaunch = enabled;
        _store.Save();
        NotifyStateChanged();
    }

    public void SetGameMode(bool enabled, bool isAuto = false)
    {
        if (!isAuto) _gameModeAutoActivated = false;
        _store.Config.GameModeEnabled = enabled;
        _store.Save();

        // SustainedLowLatency prevents blocking Gen2 GC pauses while EA FC 26 is running!
        try
        {
            GCSettings.LatencyMode = enabled
                ? GCLatencyMode.SustainedLowLatency
                : GCLatencyMode.Interactive;
        }
        catch { }

        if (enabled)
            _bluetooth.StopScanMode();

        _logger.Success("GameMode", enabled
            ? $"{(isAuto ? "Auto-" : "")}Game Mode ON: froze BT scans, HID polling & blocking GC for zero-stutter gameplay."
            : $"{(isAuto ? "Auto-" : "")}Game Mode OFF: resumed live controller monitoring.");
        OnGameModeChanged?.Invoke(enabled);
        NotifyStateChanged();
    }

    public void SetBtPollInterval(int intervalMs)
    {
        int clamped = intervalMs is 4 or 8 ? intervalMs : 0;
        if (clamped != 0) _store.Config.AutoProfileMode = false;
        _store.Config.BtPollIntervalMs = clamped;
        _store.Save();
        ForceSyncAllLightbars();
        _logger.Success("PS4 HID", $"Updated PS4 Bluetooth poll interval to {(clamped == 0 ? $"Auto ({EffectiveBtPollMs}ms)" : $"{clamped}ms")} ({1000 / Math.Max(1, EffectiveBtPollMs)}Hz).");
        NotifyStateChanged();
    }

    /// <summary>
    /// Zero-allocation native Win32 Toolhelp32 process scan (<0.2ms, zero managed Process objects/handles!).
    /// </summary>
    private void PollRunningGameProcess()
    {
        string? found = IsTargetGameRunningNative();

        if (found != _detectedGameName)
        {
            _detectedGameName = found;

            // Automatically engage Zero-Lag Game Mode the moment EA FC 26 starts, and disengage when it closes!
            if (_store.Config.AutoGameModeOnLaunch)
            {
                if (found is not null && !_store.Config.GameModeEnabled)
                {
                    _gameModeAutoActivated = true;
                    SetGameMode(true, isAuto: true);
                }
                else if (found is null && _gameModeAutoActivated && _store.Config.GameModeEnabled)
                {
                    _gameModeAutoActivated = false;
                    SetGameMode(false, isAuto: true);
                }
            }

            NotifyStateChanged();
        }
    }

    private void EvaluateAutoMode(bool forceApply = false)
    {
        if (!_store.Config.AutoProfileMode) return;
        // Never hot-swap virtual controller counts while EA FC 26 is actively running!
        if (_detectedGameName is not null) return;

        int btCount, usbCount, mobileCount;
        lock (_stateLock)
        {
            btCount = _physicalDs4s.Count(d => d.IsBluetooth);
            usbCount = _physicalDs4s.Count(d => !d.IsBluetooth);
            mobileCount = _mobileSessions.Count;
        }

        if (btCount >= 3 && !_btCongestionNotified)
        {
            _btCongestionNotified = true;
            EmitUsefulNotification(
                "Bluetooth Anti-Lag Active (125Hz)",
                $"{btCount} wireless PS4s detected — auto-throttled to 125Hz to prevent lag. Wire 1 pad via USB for best results.",
                isWarning: true);
        }
        else if (btCount < 3)
        {
            _btCongestionNotified = false;
        }

        string desiredProfile;
        if (btCount >= 3 || (btCount + usbCount) >= 4)
        {
            // 3-4 physical PS4s -> pure 4x PS4 zero-lag BT mode (8ms/125Hz, 0 virtual pads!)
            desiredProfile = "four-ps4-couch";
        }
        else if (mobileCount >= 2 && (btCount + usbCount) <= 2)
        {
            // 2 phones + up to 2 PS4s -> 2 pre-plugged Xbox 360 mobile slots
            desiredProfile = "fc26-steam-xbox";
        }
        else
        {
            // Default & 2 BT + 1 Wired + 1 Mobile -> optimal 1 pre-plugged Xbox 360 slot + 4ms BT
            desiredProfile = "custom-2bt-1usb-1mob";
        }

        if (forceApply || !string.Equals(ActiveProfile.Id, desiredProfile, StringComparison.Ordinal))
        {
            SetActiveProfile(desiredProfile, isUserManual: false);
        }
    }

    public void SetSlotColor(string slotId, string hexColor)
    {
        var color = RgbColor.FromHex(hexColor, RgbColor.DefaultForSlot(1));
        lock (_stateLock)
        {
            _customColorOverrides[slotId] = color;
        }

        ApplyColorToController(slotId, color);
        _logger.Info("Lightbar", $"Manual color override for {slotId} -> {color.Hex}.");
        NotifyStateChanged();
    }

    public void ClearSlotManualColor(string slotId)
    {
        RgbColor autoColor;
        lock (_stateLock)
        {
            _customColorOverrides.Remove(slotId);
            int slotNum = _assignedSlotNumbers.GetValueOrDefault(slotId, 1);
            autoColor = GetEffectiveSlotColorLocked(slotId, slotNum);
        }

        ApplyColorToController(slotId, autoColor);
        _logger.Info("Lightbar", $"Restored {slotId} to Automatic slot color ({autoColor.Hex}).");
        NotifyStateChanged();
    }

    private void ApplyColorToController(string slotId, RgbColor color)
    {
        var phys = _physicalDs4s.FirstOrDefault(d => d.Id == slotId);
        if (phys is not null)
        {
            _ds4Hid.SetLightbarAndRumble(phys.DevicePath, color, btPollIntervalMs: (byte)EffectiveBtPollMs);
        }
        else if (_mobileSessions.TryGetValue(slotId, out var mob))
        {
            mob.GameColorOverride = null;
            _ = PushFeedbackToMobileAsync(mob);
        }
    }

    public void ResetAllColorsToPs4Defaults()
    {
        lock (_stateLock)
        {
            _customColorOverrides.Clear();
            _store.Config.CustomSlotColors.Clear();
        }
        _store.Save();
        foreach (var mob in _mobileSessions.Values)
        {
            mob.GameColorOverride = null;
            _ = PushFeedbackToMobileAsync(mob);
        }
        ForceSyncAllLightbars();
        _logger.Success("Lightbar", "Reset all lightbars to official PS4 colors (Blue / Red / Green / Pink).");
        NotifyStateChanged();
    }

    public void SetMobileVirtualMode(string sessionId, VirtualTargetMode mode)
    {
        if (!_mobileSessions.TryGetValue(sessionId, out var mob)) return;
        mob.VirtualTarget = mode;
        mob.GameColorOverride = null;
        _vigem.EnsureVirtualController(mob.VirtualHandleId, mode);
        _ = PushFeedbackToMobileAsync(mob);
        _logger.Info("Mobile", $"{mob.Name}: switched virtual emulation to {mode}.");
        NotifyStateChanged();
    }

    public void SwapSlots(string slotIdA, string slotIdB)
    {
        lock (_stateLock)
        {
            if (!_assignedSlotNumbers.TryGetValue(slotIdA, out int numA) ||
                !_assignedSlotNumbers.TryGetValue(slotIdB, out int numB))
                return;

            _assignedSlotNumbers[slotIdA] = numB;
            _assignedSlotNumbers[slotIdB] = numA;
            _stickySlotMemory[slotIdA] = numB;
            _stickySlotMemory[slotIdB] = numA;

            if (_mobileSessions.TryGetValue(slotIdA, out var mobA)) mobA.SlotNumber = numB;
            if (_mobileSessions.TryGetValue(slotIdB, out var mobB)) mobB.SlotNumber = numA;
        }

        ForceSyncAllLightbars();
        foreach (var mob in _mobileSessions.Values)
            _ = PushFeedbackToMobileAsync(mob);

        _logger.Success("Slots", $"Swapped player slot order ({slotIdA} <-> {slotIdB}) and synced lightbar colors.");
        NotifyStateChanged();
    }

    public async Task IdentifySlotAsync(string slotId)
    {
        var phys = _physicalDs4s.FirstOrDefault(d => d.Id == slotId);
        if (phys is not null)
        {
            RgbColor restore;
            lock (_stateLock)
            {
                int slotNum = _assignedSlotNumbers.GetValueOrDefault(phys.Id, 1);
                restore = GetEffectiveSlotColorLocked(phys.Id, slotNum);
            }
            await _ds4Hid.IdentifyControllerAsync(phys.DevicePath, restore);
            return;
        }

        if (_mobileSessions.TryGetValue(slotId, out var mob))
        {
            var whitePacket = PadFeedbackPacket.CreateFeedback(
                (byte)mob.SlotNumber,
                new RgbColor(255, 255, 255),
                smallMotor: 220,
                largeMotor: 180,
                flashOn: 16,
                flashOff: 16,
                isGameDrivenColor: false,
                targetMode: mob.VirtualTarget);
            await SendBytesToMobileAsync(mob, whitePacket);
            await Task.Delay(500);
            await PushFeedbackToMobileAsync(mob);
        }
    }

    public void KickMobileClient(string sessionId)
    {
        if (_mobileSessions.TryGetValue(sessionId, out var mob))
        {
            try
            {
                mob.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Disconnected by host", CancellationToken.None);
            }
            catch { }
            UnregisterMobileClient(sessionId);
        }
    }

    public void ForceSyncAllLightbars()
    {
        List<(PhysicalDs4Device Dev, RgbColor Color)> writes = [];
        byte pollMs;
        lock (_stateLock)
        {
            pollMs = (byte)EffectiveBtPollMs;
            foreach (var dev in _physicalDs4s)
            {
                int slotNum = _assignedSlotNumbers.GetValueOrDefault(dev.Id, 1);
                writes.Add((dev, GetEffectiveSlotColorLocked(dev.Id, slotNum)));
            }
        }
        foreach (var (dev, color) in writes)
        {
            _ds4Hid.SetLightbarAndRumble(dev.DevicePath, color, btPollIntervalMs: pollMs);
        }
    }

    public void SetAutoRepairWatcher(bool enabled)
    {
        _bluetooth.AutoRepairWatcherEnabled = enabled;
        _store.Config.AutoRepairWatcherEnabled = enabled;
        _store.Save();
        if (enabled && !_store.Config.GameModeEnabled)
            _bluetooth.StartBackgroundFastBlinkWatcher();
        else
            _bluetooth.StopBackgroundFastBlinkWatcher();
        NotifyStateChanged();
    }

    public void SetAutoLightbarSync(bool enabled)
    {
        _store.Config.AutoLightbarSyncEnabled = enabled;
        _store.Save();
        if (enabled) ForceSyncAllLightbars();
        NotifyStateChanged();
    }

    public void SetPinRequired(bool required)
    {
        _network.PinRequired = required;
        _network.RegenerateQr();
        _store.Config.PinRequired = required;
        _store.Save();
        NotifyStateChanged();
    }

    public void ToggleCloneCompat(string slotId, bool enabled)
    {
        var phys = _physicalDs4s.FirstOrDefault(d => d.Id == slotId);
        if (phys is null) return;
        _ds4Hid.SetCloneCompatMode(phys.DevicePath, enabled);
        ForceSyncAllLightbars();
        NotifyStateChanged();
    }

    public HubStateSnapshot GetSnapshot()
    {
        List<ControllerSlotDto> slots = [];

        lock (_stateLock)
        {
            foreach (var dev in _physicalDs4s)
            {
                int slotNum = _assignedSlotNumbers.GetValueOrDefault(dev.Id, 1);
                var color = GetEffectiveSlotColorLocked(dev.Id, slotNum);
                string displayName = GetControllerDisplayName(dev);

                slots.Add(new ControllerSlotDto
                {
                    Id = dev.Id,
                    SlotNumber = slotNum,
                    Name = displayName,
                    Kind = ControllerKind.PhysicalDs4,
                    Transport = dev.IsBluetooth ? ConnectionTransport.Bluetooth : ConnectionTransport.Usb,
                    IsConnected = true,
                    IsDualSense = dev.IsDualSense,
                    IsClone = dev.IsClone,
                    CloneCompatMode = dev.CloneCompatMode,
                    BatteryPercent = dev.BatteryPercent,
                    IsCharging = dev.IsCharging,
                    ColorHex = color.Hex,
                    IsManualColor = _customColorOverrides.ContainsKey(dev.Id),
                    DevicePath = dev.DevicePath,
                    BluetoothAddress = dev.BluetoothAddress
                });
            }

            foreach (int xIdx in _physicalXInputIndices)
            {
                string id = $"xinput-{xIdx}";
                int slotNum = _assignedSlotNumbers.GetValueOrDefault(id, 1);
                var color = GetEffectiveSlotColorLocked(id, slotNum);
                slots.Add(new ControllerSlotDto
                {
                    Id = id,
                    SlotNumber = slotNum,
                    Name = $"Xbox / XInput Controller #{xIdx + 1}",
                    Kind = ControllerKind.PhysicalXInput,
                    Transport = ConnectionTransport.Usb,
                    IsConnected = true,
                    ColorHex = color.Hex
                });
            }

            foreach (var mob in _mobileSessions.Values)
            {
                int slotNum = _assignedSlotNumbers.GetValueOrDefault(mob.Id, mob.SlotNumber);
                var color = GetEffectiveSlotColorLocked(mob.Id, slotNum);
                List<int> pingHist;
                lock (mob.PingSamples) pingHist = mob.PingSamples.ToList();

                slots.Add(new ControllerSlotDto
                {
                    Id = mob.Id,
                    SlotNumber = slotNum,
                    Name = mob.Name,
                    Kind = ControllerKind.MobileVirtual,
                    Transport = ConnectionTransport.WiFi,
                    IsConnected = mob.Socket.State == WebSocketState.Open,
                    PingMs = mob.PingMs,
                    JitterMs = mob.JitterMs,
                    PingHistory = pingHist,
                    DroppedPackets = _vigem.GetDroppedPacketCount(mob.VirtualHandleId),
                    InputHz = _vigem.GetInputRateHz(mob.VirtualHandleId),
                    UsesWebRtcUdp = mob.UsesWebRtcUdp,
                    ColorHex = color.Hex,
                    IsManualColor = _customColorOverrides.ContainsKey(mob.Id),
                    GameColorHex = mob.GameColorOverride?.Hex,
                    RumbleSmall = mob.RumbleSmall,
                    RumbleLarge = mob.RumbleLarge,
                    VirtualTarget = mob.VirtualTarget,
                    ClientIp = mob.ClientIp,
                    MobileSkin = mob.Skin,
                    ConnectedAt = mob.ConnectedAt
                });
            }
        }

        slots = slots.OrderBy(s => s.SlotNumber).ToList();

        return new HubStateSnapshot
        {
            ActiveProfileId = ActiveProfile.Id,
            Profiles = _store.Config.Profiles,
            Slots = slots,
            System = new SystemStatusDto
            {
                ViGEmAvailable = _vigem.IsAvailable,
                ViGEmError = _vigem.LastError,
                BluetoothRadioAvailable = _bluetooth.RadioAvailable,
                AutoRepairWatcherEnabled = _bluetooth.AutoRepairWatcherEnabled,
                FastBlinkWatcherActive = _bluetooth.IsBackgroundWatcherActive,
                ScanModeActive = _bluetooth.IsScanModeActive,
                ScanSecondsRemaining = _bluetooth.ScanSecondsRemaining,
                ScanStatusMessage = _bluetooth.ScanStatusMessage,
                AutoLightbarSyncEnabled = _store.Config.AutoLightbarSyncEnabled,
                AutoProfileMode = _store.Config.AutoProfileMode,
                AutoGameModeOnLaunch = _store.Config.AutoGameModeOnLaunch,
                DetectedGameName = _detectedGameName,
                GameModeEnabled = _store.Config.GameModeEnabled,
                ZeroOutputBtMode = _store.Config.ZeroOutputBtMode,
                AudioChimesEnabled = _store.Config.AudioChimesEnabled,
                WindowsNotificationsEnabled = _store.Config.WindowsNotificationsEnabled,
                AdbInstalled = _adbUsb.IsAdbInstalled,
                HighResTimerActive = _timerRes.IsHighResolutionActive,
                PrePluggedMobileSlots = _store.Config.PrePluggedMobileSlots,
                BtPollIntervalMs = _store.Config.BtPollIntervalMs,
                EffectiveBtPollMs = EffectiveBtPollMs,
                BluetoothHealth = ComputeBluetoothHealth(),
                PhysicalCount = _physicalDs4s.Count + _physicalXInputIndices.Count,
                MobileCount = _mobileSessions.Count,
                MaxSlots = 8,
                LanUrl = _network.LanUrl,
                PadUrl = _network.PadUrl,
                SessionPin = _network.SessionPin,
                QrVersion = _network.QrVersion,
                PinRequired = _network.PinRequired,
                SlotsLocked = SlotsLocked,
                HostIp = _network.HostIp,
                Port = _network.Port
            },
            BluetoothDevices = _cachedBtDevices,
            RecentLogs = _logger.GetRecent(50)
        };
    }

    private string GetControllerDisplayName(PhysicalDs4Device dev)
    {
        if (_store.Config.DeviceNicknames.TryGetValue(dev.Id, out var customNick) && !string.IsNullOrWhiteSpace(customNick))
            return customNick;
        if (!string.IsNullOrWhiteSpace(dev.BluetoothAddress))
            return _store.GetOrCreateMacUsername(dev.BluetoothAddress);
        return ControllerIdentity.GenerateGamerTag(dev.Id);
    }

    private BluetoothHealthDto ComputeBluetoothHealth()
    {
        int btCount, usbCount;
        lock (_stateLock)
        {
            btCount = _physicalDs4s.Count(d => d.IsBluetooth);
            usbCount = _physicalDs4s.Count(d => !d.IsBluetooth);
        }

        int stale = _cachedBtDevices.Count(d => d.IsStaleZombie);
        int pollHz = 1000 / Math.Max(1, EffectiveBtPollMs);

        if (btCount == 0)
            return new BluetoothHealthDto("Idle", 0, usbCount, pollHz, stale,
                stale > 0 ? $"{stale} stale BT record(s) cached — click Forget Stale or hold SHARE+PS." : "Bluetooth radio clean & ready.");

        if (btCount <= 2)
            return new BluetoothHealthDto("Optimal", btCount, usbCount, pollHz, stale,
                $"Ideal load ({btCount} wireless + {usbCount} wired) at {pollHz}Hz. Keep PC Wi-Fi on 5GHz/Ethernet.");

        if (btCount == 3)
            return new BluetoothHealthDto("Moderate", btCount, usbCount, pollHz, stale,
                $"3 wireless PS4s sharing 1 BT radio ({pollHz}Hz). Wire 1 pad via USB for rock-solid zero-lag.");

        return new BluetoothHealthDto("Congested", btCount, usbCount, pollHz, stale,
            $"4 wireless PS4s saturate built-in BT! Keep 8ms (125Hz) or wire 1–2 controllers via USB.");
    }

    public void RefreshBluetoothList()
    {
        _cachedBtDevices = _bluetooth.GetPairedDevices(LiveBluetoothDs4Count, LiveBluetoothDs4Macs);
        NotifyStateChanged();
    }

    private void HandleViGEmFeedback(VirtualFeedbackEvent evt)
    {
        var mob = _mobileSessions.Values.FirstOrDefault(m => m.VirtualHandleId == evt.SlotId);
        if (mob is null) return;

        mob.RumbleSmall = evt.SmallMotor;
        mob.RumbleLarge = evt.LargeMotor;

        if (evt.LightbarColor is { } c && (c.R != 0 || c.G != 0 || c.B != 0) && ActiveProfile.SyncGameLightbarToMobile)
        {
            mob.GameColorOverride = c;
        }

        _ = PushFeedbackToMobileAsync(mob);
    }

    private async Task PushFeedbackToMobileAsync(MobileSession mob)
    {
        RgbColor color;
        int slotNum;
        lock (_stateLock)
        {
            slotNum = _assignedSlotNumbers.GetValueOrDefault(mob.Id, mob.SlotNumber);
            color = mob.GameColorOverride ?? GetEffectiveSlotColorLocked(mob.Id, slotNum);
        }

        var packet = PadFeedbackPacket.CreateFeedback(
            (byte)Math.Clamp(slotNum, 1, 8),
            color,
            mob.RumbleSmall,
            mob.RumbleLarge,
            flashOn: 0,
            flashOff: 0,
            isGameDrivenColor: mob.GameColorOverride is not null,
            targetMode: mob.VirtualTarget);

        await SendBytesToMobileAsync(mob, packet);
    }

    private async Task SendBytesToMobileAsync(MobileSession mob, byte[] bytes)
    {
        // Fast path: send game rumble & lightbar updates over unordered WebRTC UDP DataChannel (zero TCP HoL delay!)
        if (mob.UsesWebRtcUdp && _webrtc.TrySendFeedback(mob.Id, bytes))
            return;

        if (mob.Socket.State != WebSocketState.Open) return;
        await mob.SendLock.WaitAsync();
        try
        {
            if (mob.Socket.State == WebSocketState.Open)
                await mob.Socket.SendAsync(bytes, WebSocketMessageType.Binary, true, CancellationToken.None);
        }
        catch { }
        finally
        {
            mob.SendLock.Release();
        }
    }

    private const uint Th32csSnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static string? IsTargetGameRunningNative()
    {
        IntPtr snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap == IntPtr.Zero || snap == InvalidHandleValue) return null;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry)) return null;
            do
            {
                string exe = entry.szExeFile;
                if (exe.Equals("FC26.exe", StringComparison.OrdinalIgnoreCase) ||
                    exe.Equals("FC25.exe", StringComparison.OrdinalIgnoreCase) ||
                    exe.StartsWith("EAFootball", StringComparison.OrdinalIgnoreCase))
                {
                    return "EA Sports FC 26";
                }
            } while (Process32NextW(snap, ref entry));
        }
        catch { }
        finally
        {
            CloseHandle(snap);
        }
        return null;
    }

    private void ReconcileSlotsLocked()
    {
        var activeIds = new List<string>();
        activeIds.AddRange(_physicalDs4s.Select(d => d.Id));
        activeIds.AddRange(_physicalXInputIndices.Select(i => $"xinput-{i}"));
        activeIds.AddRange(_mobileSessions.Values.OrderBy(m => m.ConnectedAt).Select(m => m.Id));

        var activeSet = activeIds.ToHashSet(StringComparer.Ordinal);
        foreach (var k in _assignedSlotNumbers.Keys.Where(k => !activeSet.Contains(k)).ToList())
            _assignedSlotNumbers.Remove(k);

        var usedSlots = _assignedSlotNumbers.Values.ToHashSet();

        // Pass 1: Restore any reconnecting controller back to its exact sticky slot (prevents P1<->P2 swap after BT hiccup!)
        foreach (var id in activeIds)
        {
            if (_assignedSlotNumbers.ContainsKey(id)) continue;
            if (_stickySlotMemory.TryGetValue(id, out int preferred) &&
                preferred is >= 1 and <= 8 &&
                usedSlots.Add(preferred))
            {
                _assignedSlotNumbers[id] = preferred;
            }
        }

        // Pass 2: Assign lowest free slot to brand-new controllers
        foreach (var id in activeIds)
        {
            if (_assignedSlotNumbers.ContainsKey(id)) continue;
            for (int candidate = 1; candidate <= 8; candidate++)
            {
                if (usedSlots.Add(candidate))
                {
                    _assignedSlotNumbers[id] = candidate;
                    break;
                }
            }
        }

        foreach (var kv in _assignedSlotNumbers)
        {
            if (!kv.Key.StartsWith("mob-", StringComparison.Ordinal))
                _stickySlotMemory[kv.Key] = kv.Value;
        }

        foreach (var mob in _mobileSessions.Values)
        {
            if (_assignedSlotNumbers.TryGetValue(mob.Id, out int s))
                mob.SlotNumber = s;
        }
    }

    private RgbColor GetEffectiveSlotColorLocked(string id, int slotNumber)
    {
        if (_customColorOverrides.TryGetValue(id, out var custom))
            return custom;

        var profile = ActiveProfile;
        int idx = Math.Clamp(slotNumber - 1, 0, profile.SlotColors.Length - 1);
        return RgbColor.FromHex(profile.SlotColors[idx], RgbColor.DefaultForSlot(slotNumber));
    }

    private void NotifyStateChanged() => OnStateChanged?.Invoke();

    public void Dispose()
    {
        _pollTimer?.Dispose();
    }
}
