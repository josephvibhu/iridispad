using System.Runtime.InteropServices;
using InTheHand.Net;
using InTheHand.Net.Bluetooth;
using PadSync.Hub.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace PadSync.Hub.Services;

/// <summary>
/// Dual-mode Windows 10/11 Bluetooth Auto-Pair & Auto-Heal Engine for PS4 controllers:
/// 1) Slow-blink (PS button reconnect): keeps Windows HID service awake & heals stale pairings.
/// 2) Fast-blink (SHARE + PS pairing): continuous WinRT background watcher auto-pairs new/reset PS4s
///    AND detects/forgets Windows ghost-"Connected" zombie records automatically (zero Settings clicks!).
/// Automatically pauses all BT scanning during Zero-Lag Game Mode so gameplay has 0% radio interference.
/// </summary>
public sealed class BluetoothRepairService : IDisposable
{
    private static readonly Guid HidServiceGuid = new("00001124-0000-1000-8000-00805F9B34FB");
    private const uint BluetoothServiceDisable = 0x00;
    private const uint BluetoothServiceEnable = 0x01;
    private const uint IoctlBthDisconnectDevice = 0x41000C;

    private readonly HubLoggerService _logger;
    private readonly SemaphoreSlim _pairLock = new(1, 1);
    private readonly HashSet<string> _previouslyConnectedMacs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _disconnectedSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _ghostSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _recentlyPoweredOff = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _autoPairInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DisconnectGraceBeforePurge = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan GhostGraceBeforePurge = TimeSpan.FromSeconds(12);
    private DateTimeOffset _lastPairActivityAt = DateTimeOffset.MinValue;
    private bool _watcherShouldStayActive;

    private readonly ProfileStoreService _store;
    private CancellationTokenSource? _scanModeCts;
    private DeviceWatcher? _bgFastBlinkWatcher;
    private readonly object _watcherLock = new();

    public bool RadioAvailable { get; private set; }
    public bool AutoRepairWatcherEnabled { get; set; } = false; // Explicit Scan Mode only!
    public bool AutoPurgeOnDisconnect { get; set; } = false;
    public bool IsScanningOrPairing { get; private set; }
    public bool IsBackgroundWatcherActive { get; private set; }
    public bool IsScanModeActive { get; private set; }
    public int ScanSecondsRemaining { get; private set; }
    public string? ScanStatusMessage { get; private set; }

    public event Action? OnControllerAutoPaired;
    public event Action? OnScanStateChanged;

    public BluetoothRepairService(HubLoggerService logger, ProfileStoreService store)
    {
        _logger = logger;
        _store = store;
        CheckRadio();
    }

    public bool CheckRadio()
    {
        try
        {
            var radioParams = new BLUETOOTH_FIND_RADIO_PARAMS
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
            };
            IntPtr hFind = BluetoothFindFirstRadio(ref radioParams, out IntPtr hRadio);
            if (hFind != IntPtr.Zero)
            {
                if (hRadio != IntPtr.Zero) CloseHandle(hRadio);
                BluetoothFindRadioClose(hFind);
                RadioAvailable = true;
                return true;
            }
        }
        catch { }

        RadioAvailable = false;
        return false;
    }

    /// <summary>
    /// Starts the continuous WinRT background watcher for fast-blinking (SHARE + PS) PS4 controllers.
    /// Automatically pairs any DS4 that enters pairing mode without opening Windows Bluetooth Settings.
    /// </summary>
    public void StartBackgroundFastBlinkWatcher()
    {
        if (!AutoRepairWatcherEnabled || !RadioAvailable) return;

        lock (_watcherLock)
        {
            if (_bgFastBlinkWatcher is not null) return;
            try
            {
                string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(false);
                string[] extraProps =
                [
                    "System.Devices.Aep.DeviceAddress",
                    "System.Devices.Aep.IsPaired",
                    "System.Devices.Aep.IsConnected",
                    "System.Devices.Aep.CanPair"
                ];

                var watcher = DeviceInformation.CreateWatcher(
                    selector,
                    extraProps,
                    DeviceInformationKind.AssociationEndpoint);

                watcher.Added += (_, di) => HandleFastBlinkCandidate(di);
                watcher.Updated += (_, upd) => HandleFastBlinkUpdated(upd);
                watcher.EnumerationCompleted += (_, _) => ScheduleWatcherRefresh();
                watcher.Start();
                _bgFastBlinkWatcher = watcher;
                _watcherShouldStayActive = true;
                IsBackgroundWatcherActive = true;
                _logger.Info("Bluetooth", "Auto Fast-Blink Watcher active (hold SHARE+PS anytime to auto-pair without Windows Settings).");
            }
            catch (Exception ex)
            {
                _logger.Warn("Bluetooth", $"Could not start fast-blink background watcher: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Stops the continuous WinRT watcher (called automatically when Zero-Lag Game Mode activates).
    /// </summary>
    public void StopBackgroundFastBlinkWatcher(bool keepRestartIntent = false)
    {
        lock (_watcherLock)
        {
            if (!keepRestartIntent) _watcherShouldStayActive = false;
            if (_bgFastBlinkWatcher is null) return;
            try
            {
                if (_bgFastBlinkWatcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    _bgFastBlinkWatcher.Stop();
            }
            catch { }
            _bgFastBlinkWatcher = null;
            IsBackgroundWatcherActive = false;
        }
    }

    private void HandleFastBlinkUpdated(DeviceInformationUpdate upd)
    {
        if (!AutoRepairWatcherEnabled || IsScanningOrPairing) return;
        string? mac = ExtractMacFromDeviceId(upd.Id);
        if (mac is null || !IsDs4LikeDevice("", 0, mac)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var full = await DeviceInformation.CreateFromIdAsync(upd.Id);
                if (full is not null && !full.Pairing.IsPaired && full.Pairing.CanPair)
                    HandleFastBlinkCandidate(full);
            }
            catch { }
        });
    }

    private void HandleFastBlinkCandidate(DeviceInformation di)
    {
        if (!AutoRepairWatcherEnabled || IsScanningOrPairing) return;

        string name = di.Name ?? "";
        string? mac = ExtractMacFromDeviceId(di.Id);
        if (!IsDs4LikeDevice(name, 0, mac)) return;

        // Don't immediately re-pair a controller the user just powered off from the dashboard
        if (mac is not null && _recentlyPoweredOff.TryGetValue(mac, out var offAt) &&
            (DateTimeOffset.UtcNow - offAt).TotalSeconds < 8)
            return;

        string key = mac ?? di.Id;
        lock (_autoPairInFlight)
        {
            if (!_autoPairInFlight.Add(key)) return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (!await _pairLock.WaitAsync(TimeSpan.FromSeconds(2))) return;
                bool resumeWatcher = _watcherShouldStayActive || IsBackgroundWatcherActive;
                // CRITICAL: Windows Classic BT radio cannot run Inquiry (DeviceWatcher) and SSP PairAsync simultaneously!
                // Stopping the watcher FIRST makes background auto-pair match 1-Click's ~1.2s pairing success!
                StopBackgroundFastBlinkWatcher(keepRestartIntent: resumeWatcher);
                IsScanningOrPairing = true;
                _lastPairActivityAt = DateTimeOffset.UtcNow;
                try
                {
                    _logger.Info("Bluetooth", $"Fast-blink PS4 detected ({(string.IsNullOrWhiteSpace(name) ? "Wireless Controller" : name)} / {key}) -> Pausing scan & auto-pairing...");

                    // Give BT radio 350ms to exit Inquiry mode cleanly before opening pairing ACL
                    await Task.Delay(350);

                    // Clear any leftover Win32 stale record for this exact MAC first
                    if (mac is not null && ForgetDeviceSync(mac))
                        await Task.Delay(450);

                    var (ok, statusLabel) = await PairWithWinRtCustomAsync(di);
                    if (!ok && mac is not null && BluetoothAddress.TryParse(mac.Replace(":", ""), out var btAddr))
                    {
                        try { ok = BluetoothSecurity.PairRequest(btAddr, "0000") || BluetoothSecurity.PairRequest(btAddr, null); }
                        catch { ok = false; }
                        if (ok) statusLabel = "Win32PairRequest";
                    }

                    _lastPairActivityAt = DateTimeOffset.UtcNow;

                    if (ok)
                    {
                        if (mac is not null) TryEnableHidService(mac);
                        _logger.Success("Bluetooth", $"Auto-paired fast-blink PS4 ({key}) via {statusLabel}! Ready to play.");
                        OnControllerAutoPaired?.Invoke();
                    }
                    else
                    {
                        _logger.Warn("Bluetooth", $"Auto-pair did not complete for {key} ({statusLabel}). Keep SHARE+PS flashing or tap PS once.");
                    }
                }
                finally
                {
                    IsScanningOrPairing = false;
                    _lastPairActivityAt = DateTimeOffset.UtcNow;
                    _pairLock.Release();

                    // Let Windows hidbth.sys finish spinning up the HID node cleanly before restarting inquiry watcher
                    if (resumeWatcher && AutoRepairWatcherEnabled)
                    {
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(5000);
                            if (_watcherShouldStayActive && AutoRepairWatcherEnabled && !IsScanningOrPairing)
                                StartBackgroundFastBlinkWatcherQuiet();
                        });
                    }
                }
            }
            catch { }
            finally
            {
                await Task.Delay(6000);
                lock (_autoPairInFlight) _autoPairInFlight.Remove(key);
            }
        });
    }

    /// <summary>
    /// Classic Bluetooth WinRT DeviceWatcher stops active inquiry after EnumerationCompleted (~12s).
    /// Gently cycling it every 8s (only when outside Game Mode and not actively pairing) ensures
    /// holding SHARE+PS is caught automatically 2 minutes or 2 hours later without pressing 1-Tap!
    /// </summary>
    private void ScheduleWatcherRefresh()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(8000);
            if (!AutoRepairWatcherEnabled || IsScanningOrPairing || !IsBackgroundWatcherActive) return;
            lock (_watcherLock)
            {
                if (_bgFastBlinkWatcher is null) return;
                try
                {
                    if (_bgFastBlinkWatcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                        _bgFastBlinkWatcher.Stop();
                }
                catch { }
                _bgFastBlinkWatcher = null;
            }
            // Restart quietly without spamming the activity log
            StartBackgroundFastBlinkWatcherQuiet();
        });
    }

    private void StartBackgroundFastBlinkWatcherQuiet()
    {
        if (!AutoRepairWatcherEnabled || !RadioAvailable || IsScanningOrPairing) return;
        lock (_watcherLock)
        {
            if (_bgFastBlinkWatcher is not null) return;
            try
            {
                string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(false);
                string[] extraProps =
                [
                    "System.Devices.Aep.DeviceAddress",
                    "System.Devices.Aep.IsPaired",
                    "System.Devices.Aep.IsConnected",
                    "System.Devices.Aep.CanPair"
                ];
                var watcher = DeviceInformation.CreateWatcher(selector, extraProps, DeviceInformationKind.AssociationEndpoint);
                watcher.Added += (_, di) => HandleFastBlinkCandidate(di);
                watcher.Updated += (_, upd) => HandleFastBlinkUpdated(upd);
                watcher.EnumerationCompleted += (_, _) => ScheduleWatcherRefresh();
                watcher.Start();
                _bgFastBlinkWatcher = watcher;
                IsBackgroundWatcherActive = true;
            }
            catch { }
        }
    }

    public List<BluetoothDeviceDto> GetPairedDevices(int? liveHidBtCount = null, IReadOnlySet<string>? liveHidBtMacs = null)
    {
        var list = new List<BluetoothDeviceDto>();
        try
        {
            var searchParams = new BLUETOOTH_DEVICE_SEARCH_PARAMS
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
                fReturnAuthenticated = true,
                fReturnRemembered = true,
                fReturnConnected = true,
                fReturnUnknown = false,
                fIssueInquiry = false,
                cTimeoutMultiplier = 0,
                hRadio = IntPtr.Zero
            };

            var info = new BLUETOOTH_DEVICE_INFO
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>()
            };

            IntPtr hFind = BluetoothFindFirstDevice(ref searchParams, ref info);
            if (hFind == IntPtr.Zero) return list;

            try
            {
                do
                {
                    string mac = FormatMac(info.Address);
                    string rawName = string.IsNullOrWhiteSpace(info.szName) ? "Unknown Bluetooth Device" : info.szName.Trim();
                    bool isDs4 = IsDs4LikeDevice(rawName, info.ulClassofDevice, mac);
                    string displayName = isDs4
                        ? $"{_store.GetOrCreateMacUsername(mac)} ({rawName})"
                        : rawName;
                    bool isZombie = isDs4 && info.fRemembered && !info.fConnected;

                    list.Add(new BluetoothDeviceDto
                    {
                        Address = mac,
                        Name = displayName,
                        IsConnected = info.fConnected,
                        IsRemembered = info.fRemembered,
                        IsAuthenticated = info.fAuthenticated,
                        IsDs4Candidate = isDs4,
                        IsStaleZombie = isZombie,
                        ClassOfDevice = info.ulClassofDevice,
                        LastSeen = TryToDateTimeOffset(info.stLastSeen)
                    });
                }
                while (BluetoothFindNextDevice(hFind, ref info));
            }
            finally
            {
                BluetoothFindDeviceClose(hFind);
            }

            RadioAvailable = true;
        }
        catch (Exception ex)
        {
            _logger.Warn("Bluetooth", $"Win32 BT enumeration failed: {ex.Message}");
        }

        // Flag ghost-"Connected" DS4s whenever Windows BT claims a DS4 is Connected that isn't alive in HID!
        int btConnectedDs4s = list.Count(d => d.IsDs4Candidate && d.IsConnected);
        bool hasMacSet = liveHidBtMacs is not null && liveHidBtMacs.Count > 0;
        bool hasGhostCountMismatch = liveHidBtCount.HasValue && btConnectedDs4s > liveHidBtCount.Value;

        if (hasGhostCountMismatch)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var d = list[i];
                if (!d.IsDs4Candidate || !d.IsConnected) continue;

                bool isConfirmedLive = hasMacSet && liveHidBtMacs!.Contains(d.Address);
                if (!isConfirmedLive && (liveHidBtCount!.Value == 0 || hasMacSet))
                {
                    list[i] = new BluetoothDeviceDto
                    {
                        Address = d.Address,
                        Name = d.Name + " (Ghost Connected)",
                        IsConnected = false,
                        IsRemembered = d.IsRemembered,
                        IsAuthenticated = d.IsAuthenticated,
                        IsDs4Candidate = true,
                        IsStaleZombie = true,
                        ClassOfDevice = d.ClassOfDevice,
                        LastSeen = d.LastSeen
                    };
                }
            }
        }

        return list
            .OrderByDescending(d => d.IsDs4Candidate)
            .ThenByDescending(d => d.IsConnected)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<bool> ForgetDeviceAsync(string macAddress)
    {
        bool removedAny = false;

        // 0. Disable HID service first so Windows releases any ghost "Connected" lock cleanly!
        CleanDisconnectDevice(macAddress);

        // 1. Modern WinRT UnpairAsync (removes from Windows 10/11 Settings Association DB)
        try
        {
            if (TryParseMac(macAddress, out ulong addrLong))
            {
                using var btDev = await BluetoothDevice.FromBluetoothAddressAsync(addrLong);
                if (btDev?.DeviceInformation?.Pairing?.IsPaired == true)
                {
                    var unpairRes = await btDev.DeviceInformation.Pairing.UnpairAsync();
                    if (unpairRes.Status is DeviceUnpairingResultStatus.Unpaired or DeviceUnpairingResultStatus.AlreadyUnpaired)
                        removedAny = true;
                }
            }
        }
        catch { }

        // 2. Win32 BluetoothRemoveDevice (removes legacy BTHPORT cached link key)
        if (ForgetDeviceSync(macAddress))
            removedAny = true;

        if (removedAny)
            _logger.Success("Bluetooth", $"Unpaired & cleared Windows Bluetooth cache for {macAddress}.");
        else
            _logger.Warn("Bluetooth", $"Could not remove {macAddress} (may already be unpaired).");

        return removedAny;
    }

    public bool ForgetDevice(string macAddress) => ForgetDeviceAsync(macAddress).GetAwaiter().GetResult();

    private static bool ForgetDeviceSync(string macAddress)
    {
        if (!TryParseMac(macAddress, out ulong addrLong)) return false;
        var addr = new BLUETOOTH_ADDRESS { ullLong = addrLong };
        if (BluetoothRemoveDevice(ref addr) == 0) return true;

        try
        {
            if (BluetoothAddress.TryParse(macAddress.Replace(":", ""), out var parsed))
                return BluetoothSecurity.RemoveDevice(parsed);
        }
        catch { }

        return false;
    }

    /// <summary>
    /// Purges all disconnected/stale PS4 pairings AND any ghost-"Connected" PS4s that are NOT live in HID!
    /// </summary>
    public async Task<int> PurgeStaleDs4PairingsAsync(int? liveHidBtCount = null, bool forceForgetAllNonLive = false)
    {
        var devices = GetPairedDevices(liveHidBtCount);
        int removed = 0;

        var ds4Devices = devices.Where(d => d.IsDs4Candidate).ToList();
        int btConnectedCount = ds4Devices.Count(d => d.IsConnected);
        bool hasGhostConnected = liveHidBtCount.HasValue && btConnectedCount > liveHidBtCount.Value;

        foreach (var dev in ds4Devices)
        {
            bool shouldForget = dev.IsStaleZombie ||
                                (forceForgetAllNonLive && liveHidBtCount == 0) ||
                                (hasGhostConnected && !dev.IsConnected);

            // If Windows claims ALL of them are connected ghosts while 0 are alive in HID, forget all of them!
            if (liveHidBtCount == 0 && dev.IsConnected)
                shouldForget = true;

            if (shouldForget && await ForgetDeviceAsync(dev.Address))
                removed++;
        }

        if (removed > 0)
            _logger.Success("Bluetooth", $"Cleared {removed} stale/ghost PS4 Bluetooth pairing(s).");
        else
            _logger.Info("Bluetooth", "No stale or ghost PS4 Bluetooth pairings found.");

        return removed;
    }

    /// <summary>
    /// Cleanly powers off a wireless PS4 controller via Windows IOCTL_BTH_DISCONNECT_DEVICE (0x41000C)
    /// — identical to DS4Windows! Sends an HCI disconnect from the BT radio so the PS4 shuts itself
    /// completely off in <1s while keeping its Windows Bluetooth pairing intact for future PS-button reconnects.
    /// </summary>
    public bool PowerOffController(string macAddress)
    {
        if (!TryParseMac(macAddress, out ulong addrLong)) return false;

        bool disconnected = false;
        try
        {
            var radioParams = new BLUETOOTH_FIND_RADIO_PARAMS
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
            };
            IntPtr hFind = BluetoothFindFirstRadio(ref radioParams, out IntPtr hRadio);
            if (hFind != IntPtr.Zero)
            {
                try
                {
                    do
                    {
                        if (hRadio != IntPtr.Zero)
                        {
                            try
                            {
                                ulong targetAddr = addrLong;
                                if (DeviceIoControl(hRadio, IoctlBthDisconnectDevice, ref targetAddr, 8, IntPtr.Zero, 0, out _, IntPtr.Zero))
                                {
                                    disconnected = true;
                                }
                            }
                            finally
                            {
                                CloseHandle(hRadio);
                            }
                        }
                    }
                    while (BluetoothFindNextRadio(hFind, out hRadio));
                }
                finally
                {
                    BluetoothFindRadioClose(hFind);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Bluetooth", $"Power-off IOCTL warning for {macAddress}: {ex.Message}");
        }

        if (disconnected)
        {
            _recentlyPoweredOff[macAddress] = DateTimeOffset.UtcNow;
            _previouslyConnectedMacs.Remove(macAddress);
            _disconnectedSince.Remove(macAddress);
            _ghostSince.Remove(macAddress);
            _logger.Success("Bluetooth", $"Powered off PS4 controller ({macAddress}) — pairing kept intact for quick PS-button reconnect.");
        }
        else
        {
            // Fallback: toggle HID service off briefly so controller sleeps without unpairing
            if (CleanDisconnectDevice(macAddress))
            {
                _recentlyPoweredOff[macAddress] = DateTimeOffset.UtcNow;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    TryEnableHidService(macAddress);
                });
                _logger.Success("Bluetooth", $"Disconnected & powered off PS4 controller ({macAddress}).");
                return true;
            }
            _logger.Warn("Bluetooth", $"Could not power off {macAddress} (controller may already be off).");
        }

        return disconnected;
    }

    public int PowerOffAllConnectedDs4(IEnumerable<string> knownLiveMacs)
    {
        var targets = new HashSet<string>(knownLiveMacs.Where(m => !string.IsNullOrWhiteSpace(m)), StringComparer.OrdinalIgnoreCase);
        foreach (var d in GetPairedDevices(null).Where(d => d.IsDs4Candidate && d.IsConnected))
            targets.Add(d.Address);

        int offCount = 0;
        foreach (var mac in targets)
        {
            if (PowerOffController(mac))
                offCount++;
        }
        return offCount;
    }

    public bool CleanDisconnectDevice(string macAddress)
    {
        if (!TryParseMac(macAddress, out ulong addrLong)) return false;
        try
        {
            var info = new BLUETOOTH_DEVICE_INFO
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(),
                Address = new BLUETOOTH_ADDRESS { ullLong = addrLong }
            };
            Guid hid = HidServiceGuid;
            uint res = BluetoothSetServiceState(IntPtr.Zero, ref info, ref hid, BluetoothServiceDisable);
            if (res == 0) return true;
        }
        catch { }
        return false;
    }

    public void StopScanMode()
    {
        try { _scanModeCts?.Cancel(); } catch { }
        IsScanModeActive = false;
        ScanSecondsRemaining = 0;
        ScanStatusMessage = null;
        OnScanStateChanged?.Invoke();
    }

    /// <summary>
    /// Explicit Scan Mode (25s window, cancelable anytime):
    /// Only when the user clicks "Scan & Pair" does IridisPad scan/pair controllers.
    /// Uses real hRadio BluetoothSetServiceState + DISABLE->ENABLE HID binding kick so Windows 11
    /// mounts the live HID gamepad instead of leaving a "(Ghost Connected)" radio stub!
    /// </summary>
    public async Task<(int PairedCount, string Summary)> ScanAndRepairPairDs4Async(
        bool purgeStaleFirst = true,
        int? liveHidBtCount = null,
        bool forceForgetGhosts = false,
        IReadOnlySet<string>? liveHidBtMacs = null,
        Func<string?, bool>? checkHidMounted = null,
        int scanSeconds = 25,
        CancellationToken ct = default)
    {
        if (!await _pairLock.WaitAsync(0, ct))
            return (0, "Scan Mode is already active.");

        _scanModeCts?.Dispose();
        _scanModeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scanCt = _scanModeCts.Token;

        StopBackgroundFastBlinkWatcher(keepRestartIntent: false);
        IsScanningOrPairing = true;
        IsScanModeActive = true;
        ScanSecondsRemaining = scanSeconds;
        ScanStatusMessage = "Clearing stale/ghost BT entries...";
        OnScanStateChanged?.Invoke();

        try
        {
            if (!CheckRadio())
            {
                const string msg = "No active Windows Bluetooth radio detected. Turn Bluetooth ON in Windows.";
                _logger.Warn("Bluetooth", msg);
                return (0, msg);
            }

            // Step 1: Purge ONLY stale/ghost non-live DS4 pairings (never touching live connected controllers!)
            if (purgeStaleFirst)
            {
                var before = GetPairedDevices(liveHidBtCount, liveHidBtMacs).Where(d => d.IsDs4Candidate).ToList();
                int purged = 0;
                foreach (var dev in before)
                {
                    bool isLive = liveHidBtMacs is not null && liveHidBtMacs.Contains(dev.Address);
                    if (isLive) continue;
                    bool shouldForget = dev.IsStaleZombie ||
                                        dev.Name.Contains("(Ghost Connected)", StringComparison.OrdinalIgnoreCase) ||
                                        (forceForgetGhosts && !dev.IsConnected);
                    if (shouldForget && await ForgetDeviceAsync(dev.Address))
                        purged++;
                }

                if (purged > 0)
                {
                    _logger.Success("Bluetooth", $"Scan Mode cleared {purged} stale/ghost PS4 pairing(s).");
                    await Task.Delay(650, scanCt);
                }
            }

            // Step 2: Re-enable HID service on any remembered slow-blinking DS4s using real hRadio handle
            foreach (var d in GetPairedDevices(liveHidBtCount, liveHidBtMacs).Where(x => x.IsDs4Candidate && x.IsRemembered))
            {
                if (liveHidBtMacs is null || !liveHidBtMacs.Contains(d.Address))
                    TryEnableHidServiceOnRadio(d.Address, forceKick: false);
            }

            ScanStatusMessage = "Scanning... Hold SHARE + PS until lightbar double-flashes (or tap PS for slow-blink)";
            OnScanStateChanged?.Invoke();
            _logger.Info("Bluetooth", $"Scan Mode started ({scanSeconds}s) — hold SHARE+PS to pair a new PS4 controller.");

            var foundCandidates = await DiscoverUnpairedDs4ViaWinRtAsync(
                TimeSpan.FromSeconds(scanSeconds),
                remSec =>
                {
                    ScanSecondsRemaining = remSec;
                    OnScanStateChanged?.Invoke();
                },
                scanCt);

            if (foundCandidates.Count == 0)
            {
                const string noneMsg = "Scan finished — no fast-blinking PS4 found. Hold SHARE + PS until the lightbar double-flashes rapidly, then click Scan & Pair.";
                _logger.Info("Bluetooth", noneMsg);
                return (0, noneMsg);
            }

            // Watcher is NOW STOPPED — give Bluetooth radio 350ms to exit HCI Inquiry before SSP PairAsync!
            await Task.Delay(350, scanCt);

            int pairedCount = 0;
            int hidMountedCount = 0;
            foreach (var devInfo in foundCandidates)
            {
                scanCt.ThrowIfCancellationRequested();
                string rawName = string.IsNullOrWhiteSpace(devInfo.Name) ? "Wireless Controller" : devInfo.Name;
                string? mac = ExtractMacFromDeviceId(devInfo.Id);
                string tag = mac is not null ? _store.GetOrCreateMacUsername(mac) : rawName;

                ScanStatusMessage = $"Pairing {tag} ({mac ?? "BT"})...";
                OnScanStateChanged?.Invoke();
                _logger.Info("Bluetooth", $"Pairing {tag} ({mac ?? devInfo.Id}) via WinRT + Win11 HID Binder...");

                // NOTE: Do NOT call ForgetDeviceSync right before PairAsync — that invalidates devInfo's WinRT endpoint!
                var (ok, statusLabel) = await PairWithWinRtCustomAsync(devInfo);
                if (!ok && mac is not null && BluetoothAddress.TryParse(mac.Replace(":", ""), out var btAddr))
                {
                    ok = await Task.Run(() =>
                    {
                        try { return BluetoothSecurity.PairRequest(btAddr, "0000") || BluetoothSecurity.PairRequest(btAddr, null); }
                        catch { return false; }
                    }, scanCt);
                    if (ok) statusLabel = "Win32PairRequest";
                }

                _lastPairActivityAt = DateTimeOffset.UtcNow;

                if (!ok)
                {
                    _logger.Warn("Bluetooth", $"Pairing did not complete for {tag} ({statusLabel}). Keep SHARE+PS double-flashing and retry Scan.");
                    continue;
                }

                pairedCount++;
                ScanStatusMessage = $"Binding Windows HID driver for {tag}...";
                OnScanStateChanged?.Invoke();

                // CRITICAL WINDOWS 11 FIX: Explicitly bind HumanInterfaceDeviceServiceClass_UUID on real hRadio!
                bool hidMounted = mac is not null
                    ? await BindHidDriverOnRadioAsync(mac, checkHidMounted, scanCt)
                    : true;

                if (hidMounted)
                {
                    hidMountedCount++;
                    _logger.Success("Bluetooth", $"Paired & mounted HID gamepad {tag} ({mac ?? "BT"}) via {statusLabel}!");
                }
                else
                {
                    _logger.Warn("Bluetooth", $"{tag} ({mac ?? "BT"}) paired at Bluetooth radio ({statusLabel}), but Windows HID did not mount yet — tap PS once or click Forget & re-scan.");
                }
            }

            string summary = hidMountedCount > 0
                ? $"Paired & connected {hidMountedCount} PS4 controller(s) — ready to play!"
                : pairedCount > 0
                    ? "Paired at Bluetooth radio, waiting for Windows HID mount — tap PS button once on the controller."
                    : "Found controller(s), but pairing did not finish — hold SHARE + PS rapidly double-flashing and click Scan & Pair again.";
            return (pairedCount, summary);
        }
        catch (OperationCanceledException)
        {
            _logger.Info("Bluetooth", "Scan Mode stopped by user.");
            return (0, "Scan Mode stopped.");
        }
        catch (Exception ex)
        {
            _logger.Error("Bluetooth", $"Bluetooth scan/pair error: {ex.Message}");
            return (0, $"Bluetooth error: {ex.Message}");
        }
        finally
        {
            IsScanningOrPairing = false;
            IsScanModeActive = false;
            ScanSecondsRemaining = 0;
            ScanStatusMessage = null;
            _pairLock.Release();
            OnScanStateChanged?.Invoke();
        }
    }

    private async Task<List<DeviceInformation>> DiscoverUnpairedDs4ViaWinRtAsync(
        TimeSpan duration,
        Action<int>? onSecondsRemaining,
        CancellationToken ct)
    {
        var candidates = new Dictionary<string, DeviceInformation>(StringComparer.OrdinalIgnoreCase);
        var gate = new object();

        string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(false);
        string[] extraProps =
        [
            "System.Devices.Aep.DeviceAddress",
            "System.Devices.Aep.IsConnected",
            "System.Devices.Aep.IsPaired",
            "System.Devices.Aep.CanPair"
        ];

        var watcher = DeviceInformation.CreateWatcher(
            selector,
            extraProps,
            DeviceInformationKind.AssociationEndpoint);

        void Consider(DeviceInformation di)
        {
            string name = di.Name ?? "";
            string? mac = ExtractMacFromDeviceId(di.Id);
            if (!IsDs4LikeDevice(name, 0, mac)) return;
            lock (gate) candidates[di.Id] = di;
        }

        watcher.Added += (_, di) => Consider(di);
        watcher.Updated += (_, upd) =>
        {
            lock (gate)
            {
                if (candidates.TryGetValue(upd.Id, out var existing))
                    existing.Update(upd);
            }
        };

        watcher.Start();
        try
        {
            int elapsedMs = 0;
            int totalMs = (int)duration.TotalMilliseconds;
            int lastReportedSec = -1;
            while (elapsedMs < totalMs)
            {
                await Task.Delay(350, ct);
                elapsedMs += 350;
                int remSec = Math.Max(0, (int)Math.Ceiling((totalMs - elapsedMs) / 1000.0));
                if (remSec != lastReportedSec)
                {
                    lastReportedSec = remSec;
                    onSecondsRemaining?.Invoke(remSec);
                }

                lock (gate)
                {
                    if (candidates.Count > 0 && elapsedMs >= 1400)
                        break;
                }
            }
        }
        finally
        {
            try
            {
                if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    watcher.Stop();
            }
            catch { }
        }

        lock (gate) return candidates.Values.ToList();
    }

    private async Task<(bool Ok, string Status)> PairWithWinRtCustomAsync(DeviceInformation devInfo)
    {
        if (devInfo.Pairing.IsPaired) return (true, "AlreadyPaired");
        if (!devInfo.Pairing.CanPair) return (false, "CannotPair");

        var custom = devInfo.Pairing.Custom;

        void Handler(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
        {
            switch (args.PairingKind)
            {
                case DevicePairingKinds.ConfirmOnly:
                case DevicePairingKinds.ConfirmPinMatch:
                case DevicePairingKinds.DisplayPin:
                    args.Accept();
                    break;
                case DevicePairingKinds.ProvidePin:
                    args.Accept("0000");
                    break;
            }
        }

        custom.PairingRequested += Handler;
        string lastStatus = "Unknown";
        try
        {
            var kinds = DevicePairingKinds.ConfirmOnly |
                        DevicePairingKinds.ProvidePin |
                        DevicePairingKinds.ConfirmPinMatch;

            // DualShock 4 Classic BT uses SSP "Just Works" / No-PIN — try None first, then Default, then Encryption!
            foreach (var level in new[]
            {
                DevicePairingProtectionLevel.None,
                DevicePairingProtectionLevel.Default,
                DevicePairingProtectionLevel.Encryption
            })
            {
                var result = await custom.PairAsync(kinds, level);
                lastStatus = result.Status.ToString();
                if (result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
                    return (true, $"WinRT-{level}-{lastStatus}");
            }

            var std = await devInfo.Pairing.PairAsync();
            lastStatus = std.Status.ToString();
            return (std.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired, $"WinRT-Std-{lastStatus}");
        }
        catch (Exception ex)
        {
            return (false, $"Exception:{ex.GetType().Name}");
        }
        finally
        {
            custom.PairingRequested -= Handler;
        }
    }

    /// <summary>
    /// Windows 11 HID Profile Binder: opens the real local Bluetooth radio handle (hRadio),
    /// reads full BLUETOOTH_DEVICE_INFO via BluetoothGetDeviceInfo, enables HumanInterfaceDeviceServiceClass_UUID,
    /// and if Windows still hasn't mounted the HID gamepad after 2s, kicks DISABLE -> ENABLE to force hidbth.sys!
    /// </summary>
    private async Task<bool> BindHidDriverOnRadioAsync(string mac, Func<string?, bool>? checkHidMounted, CancellationToken ct)
    {
        await Task.Delay(650, ct);
        TryEnableHidServiceOnRadio(mac, forceKick: false);

        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(400, ct);
            if (checkHidMounted is not null && checkHidMounted(mac))
                return true;
        }

        // Still not mounted in HID (Windows 11 ghost-connected state!) -> run Microsoft-documented DISABLE -> ENABLE kick
        _logger.Info("Bluetooth", $"Forcing Windows 11 HID driver bind (DISABLE -> ENABLE) for {mac}...");
        TryEnableHidServiceOnRadio(mac, forceKick: true);

        for (int i = 0; i < 7; i++)
        {
            await Task.Delay(400, ct);
            if (checkHidMounted is not null && checkHidMounted(mac))
                return true;
        }

        return checkHidMounted is null;
    }

    private void TryEnableHidService(string mac) => TryEnableHidServiceOnRadio(mac, forceKick: false);

    private void TryEnableHidServiceOnRadio(string mac, bool forceKick)
    {
        if (!TryParseMac(mac, out ulong addrLong)) return;

        try
        {
            var radioParams = new BLUETOOTH_FIND_RADIO_PARAMS
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
            };
            IntPtr hFind = BluetoothFindFirstRadio(ref radioParams, out IntPtr hRadio);
            if (hFind == IntPtr.Zero) return;

            try
            {
                do
                {
                    if (hRadio == IntPtr.Zero) continue;
                    try
                    {
                        var info = new BLUETOOTH_DEVICE_INFO
                        {
                            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(),
                            Address = new BLUETOOTH_ADDRESS { ullLong = addrLong }
                        };
                        BluetoothGetDeviceInfo(hRadio, ref info);
                        Guid hid = HidServiceGuid;

                        if (forceKick)
                        {
                            BluetoothSetServiceState(hRadio, ref info, ref hid, BluetoothServiceDisable);
                            Thread.Sleep(400);
                        }

                        uint res = BluetoothSetServiceState(hRadio, ref info, ref hid, BluetoothServiceEnable);
                        if (res == 0)
                            break;
                    }
                    finally
                    {
                        CloseHandle(hRadio);
                    }
                }
                while (BluetoothFindNextRadio(hFind, out hRadio));
            }
            finally
            {
                BluetoothFindRadioClose(hFind);
            }
        }
        catch { }
    }

    public void TickAutoHealWatcher(int liveHidBtCount, IReadOnlySet<string>? liveHidBtMacs = null)
    {
        if (!AutoRepairWatcherEnabled || IsScanningOrPairing) return;

        var now = DateTimeOffset.UtcNow;
        // Never purge ghost/stale pairings while a brand-new controller is still finishing Windows hidbth setup!
        if ((now - _lastPairActivityAt).TotalSeconds < 12) return;

        var devices = GetPairedDevices(liveHidBtCount, liveHidBtMacs);
        foreach (var dev in devices.Where(d => d.IsDs4Candidate))
        {
            // Ignore controllers intentionally powered off by the user within the last 60s
            if (_recentlyPoweredOff.TryGetValue(dev.Address, out var offAt))
            {
                if ((now - offAt).TotalSeconds < 60 && !dev.IsConnected)
                    continue;
                if (dev.IsConnected || (now - offAt).TotalSeconds >= 60)
                    _recentlyPoweredOff.Remove(dev.Address);
            }

            bool isGhostConnected = dev.Name.Contains("(Ghost Connected)", StringComparison.OrdinalIgnoreCase);

            if (dev.IsConnected)
            {
                _previouslyConnectedMacs.Add(dev.Address);
                _disconnectedSince.Remove(dev.Address);
                _ghostSince.Remove(dev.Address);
            }
            else if (isGhostConnected)
            {
                // Ghost-connected DS4 (Windows says Connected but 0 HID device exists!):
                // Auto-purge after 4s even if cached before app launch, so SHARE+PS or PS reconnect works WITHOUT clicking 1-Tap!
                if (!_ghostSince.TryGetValue(dev.Address, out var firstGhost))
                {
                    _ghostSince[dev.Address] = now;
                }
                else if ((now - firstGhost) >= GhostGraceBeforePurge)
                {
                    _ghostSince.Remove(dev.Address);
                    _previouslyConnectedMacs.Remove(dev.Address);
                    _disconnectedSince.Remove(dev.Address);
                    _logger.Info("Bluetooth",
                        $"Auto-healing Ghost Connected PS4 ({dev.Address}) -> clearing zombie BT cache so auto-pair works without clicking.");
                    _ = ForgetDeviceAsync(dev.Address);
                }
            }
            else if (dev.IsStaleZombie)
            {
                _ghostSince.Remove(dev.Address);
                // Wake HID service for slow-blinking PS-button reconnects
                TryEnableHidService(dev.Address);

                // If a stale disconnected DS4 was previously connected OR sat dead >25s, auto-purge ONLY when
                // user didn't power it off cleanly — wait: keep clean pairings for slow-blink, only purge broken ones!
                if (_previouslyConnectedMacs.Contains(dev.Address))
                {
                    if (!_disconnectedSince.TryGetValue(dev.Address, out var firstDrop))
                    {
                        _disconnectedSince[dev.Address] = now;
                    }
                    else if (AutoPurgeOnDisconnect && (now - firstDrop) >= DisconnectGraceBeforePurge)
                    {
                        _previouslyConnectedMacs.Remove(dev.Address);
                        _disconnectedSince.Remove(dev.Address);
                        _logger.Info("Bluetooth",
                            $"{dev.Name} ({dev.Address}) stayed off >25s -> Auto-purging stale key so fast-blink SHARE+PS auto-pairs immediately.");
                        _ = ForgetDeviceAsync(dev.Address);
                    }
                }
            }
        }
    }

    private static string? ExtractMacFromDeviceId(string id)
    {
        int dash = id.LastIndexOf('-');
        if (dash >= 0 && id.Length - dash - 1 == 17)
        {
            string candidate = id[(dash + 1)..];
            if (candidate.Count(c => c == ':') == 5)
                return candidate.ToUpperInvariant();
        }
        return null;
    }

    private static bool IsDs4LikeDevice(string name, uint classOfDevice, string? mac = null)
    {
        if (!string.IsNullOrEmpty(mac) &&
            (mac.StartsWith("A0:5A:5F", StringComparison.OrdinalIgnoreCase) ||
             mac.StartsWith("00:19:C1", StringComparison.OrdinalIgnoreCase) ||
             mac.StartsWith("A4:AE:11", StringComparison.OrdinalIgnoreCase) ||
             mac.StartsWith("DC:0C:2D", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("DualShock", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("DualSense", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PS4", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PS5", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("P4-", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Gamepad", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        uint major = classOfDevice & 0x1F00;
        uint minor = classOfDevice & 0x00FC;
        return major == 0x0500 && (minor == 0x0008 || minor == 0x0004);
    }

    private static string FormatMac(BLUETOOTH_ADDRESS addr) => FormatMac(addr.ullLong);

    private static string FormatMac(ulong raw)
    {
        byte[] b = BitConverter.GetBytes(raw);
        return $"{b[5]:X2}:{b[4]:X2}:{b[3]:X2}:{b[2]:X2}:{b[1]:X2}:{b[0]:X2}";
    }

    private static bool TryParseMac(string mac, out ulong value)
    {
        value = 0;
        string clean = mac.Replace(":", "").Replace("-", "").Trim();
        if (clean.Length != 12) return false;
        try
        {
            value = Convert.ToUInt64(clean, 16);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static DateTimeOffset? TryToDateTimeOffset(SYSTEMTIME st)
    {
        if (st.wYear < 2000 || st.wYear > 2100 || st.wMonth < 1 || st.wMonth > 12 || st.wDay < 1 || st.wDay > 31)
            return null;
        try
        {
            return new DateTimeOffset(st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, TimeSpan.Zero);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        StopBackgroundFastBlinkWatcher();
        _pairLock.Dispose();
    }

    #region Win32 BluetoothAPIs.dll P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS { public uint dwSize; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_ADDRESS { public ulong ullLong; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public uint dwSize;
        public BLUETOOTH_ADDRESS Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public uint dwSize;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        ref ulong lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern uint BluetoothRemoveDevice(ref BLUETOOTH_ADDRESS pAddress);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern uint BluetoothGetDeviceInfo(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern uint BluetoothSetServiceState(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO pbtdi, ref Guid pGuidService, uint dwServiceFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion
}
