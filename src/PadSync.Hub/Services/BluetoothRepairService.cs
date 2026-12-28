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

    private readonly HubLoggerService _logger;
    private readonly SemaphoreSlim _pairLock = new(1, 1);
    private readonly HashSet<string> _previouslyConnectedMacs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _disconnectedSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _autoPairInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DisconnectGraceBeforePurge = TimeSpan.FromSeconds(25);

    private DeviceWatcher? _bgFastBlinkWatcher;
    private readonly object _watcherLock = new();

    public bool RadioAvailable { get; private set; }
    public bool AutoRepairWatcherEnabled { get; set; } = true;
    public bool AutoPurgeOnDisconnect { get; set; } = true;
    public bool IsScanningOrPairing { get; private set; }
    public bool IsBackgroundWatcherActive { get; private set; }

    public event Action? OnControllerAutoPaired;

    public BluetoothRepairService(HubLoggerService logger)
    {
        _logger = logger;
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
                    "System.Devices.Aep.CanPair"
                ];

                var watcher = DeviceInformation.CreateWatcher(
                    selector,
                    extraProps,
                    DeviceInformationKind.AssociationEndpoint);

                watcher.Added += (_, di) => HandleFastBlinkCandidate(di);
                watcher.Start();
                _bgFastBlinkWatcher = watcher;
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
    public void StopBackgroundFastBlinkWatcher()
    {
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
            IsBackgroundWatcherActive = false;
        }
    }

    private void HandleFastBlinkCandidate(DeviceInformation di)
    {
        if (!AutoRepairWatcherEnabled || IsScanningOrPairing) return;

        string name = di.Name ?? "";
        string? mac = ExtractMacFromDeviceId(di.Id);
        if (!IsDs4LikeDevice(name, 0, mac)) return;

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
                IsScanningOrPairing = true;
                try
                {
                    _logger.Info("Bluetooth", $"Fast-blink PS4 detected ({(string.IsNullOrWhiteSpace(name) ? "Wireless Controller" : name)} / {key}) -> Auto-pairing...");

                    // Clear any leftover Win32 stale record for this exact MAC first
                    if (mac is not null)
                        ForgetDeviceSync(mac);

                    bool ok = await PairWithWinRtCustomAsync(di);
                    if (!ok && mac is not null && BluetoothAddress.TryParse(mac.Replace(":", ""), out var btAddr))
                    {
                        try { ok = BluetoothSecurity.PairRequest(btAddr, "0000") || BluetoothSecurity.PairRequest(btAddr, null); }
                        catch { ok = false; }
                    }

                    if (ok)
                    {
                        if (mac is not null) TryEnableHidService(mac);
                        _logger.Success("Bluetooth", $"Auto-paired fast-blink PS4 ({key})! Ready to play.");
                        OnControllerAutoPaired?.Invoke();
                    }
                }
                finally
                {
                    IsScanningOrPairing = false;
                    _pairLock.Release();
                }
            }
            catch { }
            finally
            {
                await Task.Delay(4000);
                lock (_autoPairInFlight) _autoPairInFlight.Remove(key);
            }
        });
    }

    public List<BluetoothDeviceDto> GetPairedDevices(int? liveHidBtCount = null)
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
                    string name = string.IsNullOrWhiteSpace(info.szName) ? "Unknown Bluetooth Device" : info.szName.Trim();
                    bool isDs4 = IsDs4LikeDevice(name, info.ulClassofDevice, mac);
                    bool isZombie = isDs4 && info.fRemembered && !info.fConnected;

                    list.Add(new BluetoothDeviceDto
                    {
                        Address = mac,
                        Name = name,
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

        // Flag ghost-"Connected" DS4s if Windows BT claims more connected DS4s than HidSharp actually sees live!
        if (liveHidBtCount.HasValue && liveHidBtCount.Value == 0)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var d = list[i];
                if (d.IsDs4Candidate && d.IsConnected)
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

    /// <summary>
    /// Handles BOTH PS4 modes automatically in 1 click:
    /// - Slow-blink (PS button): re-enables Windows HID service on paired DS4s so they snap right in.
    /// - Fast-blink (SHARE + PS): auto-forgets stale AND ghost-"Connected" DS4s (even when Windows falsely
    ///   still lists them as Connected!), discovers the flashing controller via WinRT, and pairs it cleanly!
    /// </summary>
    public async Task<(int PairedCount, string Summary)> ScanAndRepairPairDs4Async(
        bool purgeStaleFirst = true,
        int? liveHidBtCount = null,
        bool forceForgetGhosts = false,
        CancellationToken ct = default)
    {
        if (!await _pairLock.WaitAsync(0, ct))
            return (0, "Bluetooth scan/repair is already running.");

        bool restartBgWatcher = IsBackgroundWatcherActive;
        if (restartBgWatcher) StopBackgroundFastBlinkWatcher();

        IsScanningOrPairing = true;
        try
        {
            if (!CheckRadio())
            {
                const string msg = "No active Windows Bluetooth radio detected. Turn Bluetooth ON in Windows.";
                _logger.Warn("Bluetooth", msg);
                return (0, msg);
            }

            // Step 1: Slow-blink wake assist — enable HID on any currently remembered DS4s first if not forcing purge
            var beforeDevices = GetPairedDevices(liveHidBtCount);
            if (!purgeStaleFirst)
            {
                foreach (var d in beforeDevices.Where(x => x.IsDs4Candidate && x.IsRemembered))
                    TryEnableHidService(d.Address);
            }

            // Step 2: Purge stale disconnected AND ghost-"Connected" DS4s so fast-blink (SHARE+PS) never needs Windows Settings!
            if (purgeStaleFirst)
            {
                await PurgeStaleDs4PairingsAsync(liveHidBtCount, forceForgetAllNonLive: forceForgetGhosts);

                // If user clicked Force-Forget & Pair for a fast-blinking controller that Windows still falsely marks Connected,
                // unpair any DS4 whose HID count doesn't match!
                if (forceForgetGhosts)
                {
                    var remaining = GetPairedDevices(liveHidBtCount).Where(d => d.IsDs4Candidate).ToList();
                    if (liveHidBtCount.HasValue && remaining.Count > liveHidBtCount.Value)
                    {
                        foreach (var ghost in remaining.Where(r => !r.IsConnected))
                            await ForgetDeviceAsync(ghost.Address);
                    }
                }

                await Task.Delay(500, ct);
            }

            _logger.Info("Bluetooth", "Scanning for PS4 controllers (Slow-blink PS reconnect OR Fast-blink SHARE+PS)...");

            var foundCandidates = await DiscoverUnpairedDs4ViaWinRtAsync(TimeSpan.FromSeconds(6), ct);

            if (foundCandidates.Count == 0)
            {
                // Re-try waking HID service on any slow-blinking remembered controllers
                foreach (var d in GetPairedDevices(liveHidBtCount).Where(x => x.IsDs4Candidate))
                    TryEnableHidService(d.Address);

                const string noneMsg = "Cleared stale/ghost profiles. For Fast-Blink pairing, hold SHARE + PS until lightbar double-flashes; for Slow-Blink, tap PS once.";
                _logger.Info("Bluetooth", noneMsg);
                return (0, noneMsg);
            }

            int pairedCount = 0;
            foreach (var devInfo in foundCandidates)
            {
                ct.ThrowIfCancellationRequested();
                string name = string.IsNullOrWhiteSpace(devInfo.Name) ? "Wireless Controller" : devInfo.Name;
                string? mac = ExtractMacFromDeviceId(devInfo.Id);

                _logger.Info("Bluetooth", $"Pairing {name} ({mac ?? devInfo.Id}) via WinRT Custom Pairing...");

                if (mac is not null)
                    ForgetDeviceSync(mac);

                bool ok = await PairWithWinRtCustomAsync(devInfo);
                if (!ok && mac is not null && BluetoothAddress.TryParse(mac.Replace(":", ""), out var btAddr))
                {
                    ok = await Task.Run(() =>
                    {
                        try { return BluetoothSecurity.PairRequest(btAddr, "0000") || BluetoothSecurity.PairRequest(btAddr, null); }
                        catch { return false; }
                    }, ct);
                }

                if (ok)
                {
                    if (mac is not null) TryEnableHidService(mac);
                    pairedCount++;
                    _logger.Success("Bluetooth", $"Paired & connected {name} ({mac ?? "BT"}) without Windows Settings!");
                }
                else
                {
                    _logger.Warn("Bluetooth", $"Pairing did not complete for {name}. Keep lightbar double-flashing and retry.");
                }
            }

            string summary = pairedCount > 0
                ? $"Paired & connected {pairedCount} PS4 controller(s) automatically!"
                : "Found controller(s), but pairing did not finish — keep SHARE + PS rapidly double-flashing and retry.";
            return (pairedCount, summary);
        }
        catch (OperationCanceledException)
        {
            return (0, "Bluetooth repair scan cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Error("Bluetooth", $"Bluetooth repair error: {ex.Message}");
            return (0, $"Bluetooth error: {ex.Message}");
        }
        finally
        {
            IsScanningOrPairing = false;
            _pairLock.Release();
            if (restartBgWatcher && AutoRepairWatcherEnabled)
                StartBackgroundFastBlinkWatcher();
        }
    }

    private async Task<List<DeviceInformation>> DiscoverUnpairedDs4ViaWinRtAsync(TimeSpan duration, CancellationToken ct)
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
            while (elapsedMs < totalMs)
            {
                await Task.Delay(400, ct);
                elapsedMs += 400;
                lock (gate)
                {
                    if (candidates.Count > 0 && elapsedMs >= 2400)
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

    private async Task<bool> PairWithWinRtCustomAsync(DeviceInformation devInfo)
    {
        if (devInfo.Pairing.IsPaired) return true;
        if (!devInfo.Pairing.CanPair) return false;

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
        try
        {
            var kinds = DevicePairingKinds.ConfirmOnly |
                        DevicePairingKinds.ProvidePin |
                        DevicePairingKinds.ConfirmPinMatch;

            foreach (var level in new[]
            {
                DevicePairingProtectionLevel.Default,
                DevicePairingProtectionLevel.Encryption,
                DevicePairingProtectionLevel.None
            })
            {
                var result = await custom.PairAsync(kinds, level);
                if (result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
                    return true;
            }

            var std = await devInfo.Pairing.PairAsync();
            return std.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired;
        }
        catch
        {
            return false;
        }
        finally
        {
            custom.PairingRequested -= Handler;
        }
    }

    private void TryEnableHidService(string mac)
    {
        try
        {
            if (TryParseMac(mac, out ulong addrLong))
            {
                var info = new BLUETOOTH_DEVICE_INFO
                {
                    dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(),
                    Address = new BLUETOOTH_ADDRESS { ullLong = addrLong }
                };
                Guid hid = HidServiceGuid;
                BluetoothSetServiceState(IntPtr.Zero, ref info, ref hid, BluetoothServiceEnable);
            }
        }
        catch { }
    }

    public void TickAutoHealWatcher(int liveHidBtCount)
    {
        if (!AutoRepairWatcherEnabled || IsScanningOrPairing) return;

        var now = DateTimeOffset.UtcNow;
        var devices = GetPairedDevices(liveHidBtCount);
        foreach (var dev in devices.Where(d => d.IsDs4Candidate))
        {
            if (dev.IsConnected)
            {
                _previouslyConnectedMacs.Add(dev.Address);
                _disconnectedSince.Remove(dev.Address);
            }
            else if (dev.IsStaleZombie)
            {
                // Wake HID service for slow-blinking PS-button reconnects
                TryEnableHidService(dev.Address);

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
                            $"{dev.Name} ({dev.Address}) stayed off >25s -> Auto-purging stale key so both slow-blink and fast-blink reconnects work instantly.");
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
            name.Contains("PS4", StringComparison.OrdinalIgnoreCase) ||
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
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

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
    private static extern uint BluetoothSetServiceState(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO pbtdi, ref Guid pGuidService, uint dwServiceFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion
}
