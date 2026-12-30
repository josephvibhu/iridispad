using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using HidSharp;
using Microsoft.Win32.SafeHandles;
using PadSync.Hub.Models;

namespace PadSync.Hub.Services;

public sealed class PhysicalDs4Device
{
    public required string Id { get; init; }
    public required string DevicePath { get; init; }
    public string? BluetoothAddress { get; set; }
    public required HidDevice HidRef { get; set; }
    public required string ProductName { get; set; }
    public int VendorId { get; init; }
    public int ProductId { get; init; }
    public bool IsBluetooth { get; init; }
    public bool IsDualSense { get; init; }
    public bool IsClone { get; init; }
    public bool CloneCompatMode { get; set; }
    public int MaxOutputReportLength { get; init; }
    public int MaxInputReportLength { get; init; }
    public int? BatteryPercent { get; set; }
    public bool IsCharging { get; set; }
    public RgbColor LastWrittenColor { get; set; }
    public bool HasWrittenColor { get; set; }
    public DateTimeOffset DetectedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastBatteryRead { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Direct cached HID driver for genuine Sony DualShock 4 (v1/v2/dongle) AND 3rd-party/replica PS4
/// controllers. Caches HidDevice handles so lightbar updates execute in <2ms without re-scanning
/// the Windows HID tree, and throttles battery reads to every 20s to prevent in-game USB/BT jitter.
/// </summary>
public sealed class DualShock4HidService
{
    private const int SonyVid = 0x054C;
    private static readonly HashSet<int> GenuineDs4Pids = [0x05C4, 0x09CC, 0x0BA0];
    private static readonly HashSet<int> GenuineDualSensePids = [0x0CE6, 0x0DF2]; // PS5 DualSense & DualSense Edge
    private static readonly HashSet<int> KnownCloneDs4Vids = [0x0F0D, 0x0C12, 0x7545, 0x1532, 0x1F4F, 0x2563, 0x20D6, 0x146B];
    private static readonly TimeSpan BatteryPollInterval = TimeSpan.FromSeconds(20);

    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private static readonly OpenConfiguration SharedLowPriorityOpen = CreateSharedOpenConfig();

    private readonly HubLoggerService _logger;
    private readonly object _scanLock = new();
    private readonly ConcurrentDictionary<string, PhysicalDs4Device> _devices = new();
    private readonly ConcurrentDictionary<string, HidOutputJob> _pendingJobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> _outputSignal = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _workerCts = new();

    /// <summary>
    /// DS4Windows-style "Disable Output Data" optimization: when true, suppresses all outbound
    /// Bluetooth 0x11 HID writes so Bluetooth remains a pure 1-way lowest-latency input link.
    /// </summary>
    public bool ZeroOutputBtMode { get; set; }
    public event Action? OnBatteryUpdated;

    private readonly record struct HidOutputJob(
        string DevicePath,
        RgbColor Color,
        byte SmallRumble,
        byte LargeRumble,
        byte FlashOn,
        byte FlashOff,
        byte BtPollIntervalMs,
        int SlotNumber);

    public DualShock4HidService(HubLoggerService logger)
    {
        _logger = logger;
        _ = Task.Run(() => RunDedicatedOutputWorkerAsync(_workerCts.Token));
    }

    private async Task RunDedicatedOutputWorkerAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var devicePath in _outputSignal.Reader.ReadAllAsync(ct))
            {
                if (_pendingJobs.TryRemove(devicePath, out var job))
                {
                    ExecuteLightbarWriteSync(
                        job.DevicePath, job.Color, job.SmallRumble, job.LargeRumble,
                        job.FlashOn, job.FlashOff, job.BtPollIntervalMs, job.SlotNumber);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public IReadOnlyCollection<PhysicalDs4Device> Devices => DeduplicateByMac(_devices.Values);

    /// <summary>
    /// If the exact same physical PS4 controller (same hardware MAC) is exposed simultaneously
    /// on BOTH USB and Bluetooth by Windows, prefer the lower-latency Wired USB node and hide
    /// the duplicate Bluetooth shadow so the controller never shows up twice with two slots!
    /// </summary>
    private static List<PhysicalDs4Device> DeduplicateByMac(IEnumerable<PhysicalDs4Device> all)
    {
        var result = new List<PhysicalDs4Device>();
        var byId = new Dictionary<string, PhysicalDs4Device>(StringComparer.OrdinalIgnoreCase);

        foreach (var dev in all)
        {
            if (byId.TryGetValue(dev.Id, out var existing))
            {
                // Prefer Wired USB (!IsBluetooth) over Bluetooth when both represent the same physical MAC!
                if (existing.IsBluetooth && !dev.IsBluetooth)
                    byId[dev.Id] = dev;
            }
            else
            {
                byId[dev.Id] = dev;
            }
        }

        result.AddRange(byId.Values.OrderBy(d => d.Id, StringComparer.Ordinal));
        return result;
    }

    private static OpenConfiguration CreateSharedOpenConfig()
    {
        var cfg = new OpenConfiguration();
        cfg.SetOption(OpenOption.Exclusive, false);
        cfg.SetOption(OpenOption.Priority, OpenPriority.Low);
        return cfg;
    }

    public List<PhysicalDs4Device> ScanPhysicalDevices(bool forceBatteryRefresh = false, int activeVirtualDs4Count = 0)
    {
        lock (_scanLock)
        {
            var foundPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var now = DateTimeOffset.UtcNow;

            try
            {
                var hidDevices = DeviceList.Local.GetHidDevices();
                foreach (var dev in hidDevices)
                {
                    if (!IsPhysicalPlayStationPad(dev, activeVirtualDs4Count, out bool isBluetooth, out bool isDualSense, out bool isClone))
                        continue;

                    string path = dev.DevicePath;
                    foundPaths.Add(path);

                    if (_devices.TryGetValue(path, out var existing))
                    {
                        existing.HidRef = dev;
                        existing.LastSeen = now;
                        bool needsInitialBattery = existing.BatteryPercent is null && (now - existing.LastBatteryRead).TotalSeconds >= 4;
                        if (forceBatteryRefresh || needsInitialBattery || (now - existing.LastBatteryRead) >= BatteryPollInterval)
                        {
                            TryRefreshBattery(dev, existing);
                            existing.LastBatteryRead = now;
                        }
                        continue;
                    }

                    string prodName = SafeGetProductName(dev);
                    string? btMac = TryExtractControllerMac(dev, path, isBluetooth, isDualSense);
                    string stableId = btMac is not null
                        ? (isDualSense ? "ps5-mac-" : "ps4-mac-") + btMac.Replace(":", "").ToLowerInvariant()
                        : (isDualSense ? "ps5-" : "ps4-") + ComputeShortHash(path);
                    var tracked = new PhysicalDs4Device
                    {
                        Id = stableId,
                        DevicePath = path,
                        BluetoothAddress = btMac,
                        HidRef = dev,
                        ProductName = string.IsNullOrWhiteSpace(prodName)
                            ? (isDualSense ? "DualSense Wireless Controller" : isClone ? "PS4 Controller (3rd-Party)" : "DualShock 4")
                            : prodName,
                        VendorId = dev.VendorID,
                        ProductId = dev.ProductID,
                        IsBluetooth = isBluetooth,
                        IsDualSense = isDualSense,
                        IsClone = isClone,
                        CloneCompatMode = false,
                        MaxOutputReportLength = SafeGetMaxOutputLen(dev),
                        MaxInputReportLength = SafeGetMaxInputLen(dev),
                        DetectedAt = now,
                        LastSeen = now
                    };

                    if (isBluetooth)
                    {
                        TryWakeBluetoothFullMode(dev);
                    }

                    TryRefreshBattery(dev, tracked);
                    tracked.LastBatteryRead = now;
                    _devices[path] = tracked;
                    _logger.Success(isDualSense ? "PS5 HID" : "PS4 HID",
                        $"Detected {tracked.ProductName} ({(isDualSense ? "PS5 DualSense " : "")}{(isBluetooth ? "Bluetooth" : "USB")}{(btMac is not null ? $" {btMac}" : "")}{(isClone ? ", 3rd-party" : "")}, VID:{dev.VendorID:X4} PID:{dev.ProductID:X4}, OutLen:{tracked.MaxOutputReportLength}).");

                    // Bluetooth DS4s often take ~1s after slow-blink reconnect before responding with Report 0x11 battery.
                    // Schedule fast post-handshake retries right after the 550ms lightbar sync so battery % shows up reliably!
                    if (isBluetooth && tracked.BatteryPercent is null)
                    {
                        ScheduleFastBatteryRetries(path);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("PS4 HID", $"HID scan warning: {ex.Message}");
            }

            foreach (var path in _devices.Keys.ToList())
            {
                if (!foundPaths.Contains(path) && _devices.TryRemove(path, out var removed))
                {
                    _logger.Info("PS4 HID", $"Disconnected {removed.ProductName} ({removed.Id}).");
                }
            }

            return DeduplicateByMac(_devices.Values);
        }
    }

    private void ScheduleFastBatteryRetries(string devicePath)
    {
        _ = Task.Run(async () =>
        {
            foreach (int delayMs in new[] { 1200, 2200, 3500 })
            {
                await Task.Delay(delayMs);
                if (!_devices.TryGetValue(devicePath, out var dev) || dev.BatteryPercent is not null)
                    return;
                TryWakeBluetoothFullMode(dev.HidRef);
                TryRefreshBattery(dev.HidRef, dev);
                dev.LastBatteryRead = DateTimeOffset.UtcNow;
                if (dev.BatteryPercent is not null)
                {
                    OnBatteryUpdated?.Invoke();
                    return;
                }
            }
        });
    }

    public bool HasAnyMissingBattery => _devices.Values.Any(d => d.BatteryPercent is null);

    public bool RefreshBatteriesOnly()
    {
        var now = DateTimeOffset.UtcNow;
        bool updatedAny = false;
        foreach (var tracked in _devices.Values)
        {
            var interval = tracked.BatteryPercent is null ? TimeSpan.FromSeconds(4) : BatteryPollInterval;
            if ((now - tracked.LastBatteryRead) < interval) continue;
            int? prev = tracked.BatteryPercent;
            bool prevChg = tracked.IsCharging;
            if (tracked.IsBluetooth && tracked.BatteryPercent is null)
                TryWakeBluetoothFullMode(tracked.HidRef);
            TryRefreshBattery(tracked.HidRef, tracked);
            tracked.LastBatteryRead = now;
            if (tracked.BatteryPercent != prev || tracked.IsCharging != prevChg)
                updatedAny = true;
        }
        return updatedAny;
    }

    /// <summary>
    /// Non-blocking coalesced enqueue onto the dedicated HID output thread (inspired by Ryochan7/DS4Windows).
    /// Returns immediately (<0.01ms) so Bluetooth HID writes never stall UI or input threads.
    /// </summary>
    public bool SetLightbarAndRumble(
        string devicePath,
        RgbColor color,
        byte smallRumble = 0,
        byte largeRumble = 0,
        byte flashOn = 0,
        byte flashOff = 0,
        byte btPollIntervalMs = 4,
        int slotNumber = 1)
    {
        if (!_devices.TryGetValue(devicePath, out var tracked)) return false;

        // Pure 1-way Bluetooth mode: skip outbound BT 0x11/0x31 writes completely
        if (ZeroOutputBtMode && tracked.IsBluetooth)
            return false;

        bool alreadyQueued = _pendingJobs.ContainsKey(devicePath);
        _pendingJobs[devicePath] = new HidOutputJob(
            devicePath, color, smallRumble, largeRumble, flashOn, flashOff, btPollIntervalMs, slotNumber);
        if (!alreadyQueued)
            _outputSignal.Writer.TryWrite(devicePath);
        return true;
    }

    private bool ExecuteLightbarWriteSync(
        string devicePath,
        RgbColor color,
        byte smallRumble,
        byte largeRumble,
        byte flashOn,
        byte flashOff,
        byte btPollIntervalMs,
        int slotNumber = 1)
    {
        if (!_devices.TryGetValue(devicePath, out var tracked)) return false;

        // Let brand-new Bluetooth HID connections finish Windows L2CAP handshake before sending first output report!
        if (tracked.IsBluetooth)
        {
            double ageMs = (DateTimeOffset.UtcNow - tracked.DetectedAt).TotalMilliseconds;
            if (ageMs < 550)
                Thread.Sleep((int)Math.Clamp(550 - ageMs, 50, 550));
            if (!_devices.ContainsKey(devicePath)) return false;
        }

        var hidDev = tracked.HidRef;
        var ledColor = CalibrateColorForDs4Led(color);

        // PS5 DualSense / DualSense Edge path (USB Report 0x02 or BT Report 0x31 + Player Indicator LEDs 1-4!)
        if (tracked.IsDualSense)
        {
            if (tracked.IsBluetooth)
            {
                byte[] dsBt = BuildDualSenseBluetoothOutputReport(ledColor, smallRumble, largeRumble, slotNumber);
                if (TryWriteOutputReportViaControl(devicePath, dsBt))
                {
                    tracked.LastWrittenColor = color;
                    tracked.HasWrittenColor = true;
                    return true;
                }
                try
                {
                    using var stream = hidDev.Open(SharedLowPriorityOpen);
                    stream.WriteTimeout = 350;
                    stream.Write(dsBt);
                    tracked.LastWrittenColor = color;
                    tracked.HasWrittenColor = true;
                    return true;
                }
                catch { return false; }
            }
            else
            {
                try
                {
                    using var stream = hidDev.Open(SharedLowPriorityOpen);
                    stream.WriteTimeout = 250;
                    byte[] dsUsb = BuildDualSenseUsbOutputReport(ledColor, smallRumble, largeRumble, slotNumber, Math.Max(48, tracked.MaxOutputReportLength));
                    stream.Write(dsUsb);
                    tracked.LastWrittenColor = color;
                    tracked.HasWrittenColor = true;
                    return true;
                }
                catch { return false; }
            }
        }

        bool useBtReport = tracked.IsBluetooth && tracked.MaxOutputReportLength >= 78;

        if (useBtReport)
        {
            // DS4Windows-proven fix: on Windows BT HID (MaxOutputReportLength=547), send exact 78-byte Report 0x11
            // via HidD_SetOutputReport control channel FIRST so hidbth.sys never stalls/times out on 547-byte writes!
            byte[] report78 = BuildBluetoothOutputReport(
                ledColor, smallRumble, largeRumble, flashOn, flashOff,
                len: 78,
                cloneCompat: tracked.CloneCompatMode,
                btPollIntervalMs: btPollIntervalMs);

            if (TryWriteOutputReportViaControl(devicePath, report78))
            {
                tracked.LastWrittenColor = color;
                tracked.HasWrittenColor = true;
                return true;
            }

            // Secondary path: interrupt pipe WriteFile (exact 78 bytes or MaxOutputReportLength)
            try
            {
                using var stream = hidDev.Open(SharedLowPriorityOpen);
                stream.WriteTimeout = 350;
                byte[] reportFull = BuildBluetoothOutputReport(
                    ledColor, smallRumble, largeRumble, flashOn, flashOff,
                    len: Math.Max(78, tracked.MaxOutputReportLength),
                    cloneCompat: tracked.CloneCompatMode,
                    btPollIntervalMs: btPollIntervalMs);
                stream.Write(reportFull);
                tracked.LastWrittenColor = color;
                tracked.HasWrittenColor = true;
                return true;
            }
            catch (Exception ex)
            {
                // Only switch to CloneCompat if the device is still alive (not mid-disconnect!)
                if (_devices.ContainsKey(devicePath) && !tracked.CloneCompatMode)
                {
                    tracked.CloneCompatMode = true;
                    _logger.Warn("PS4 HID", $"{tracked.ProductName}: BT lightbar write fallback ({ex.Message}); trying clone framing.");
                    byte[] clone78 = BuildBluetoothOutputReport(
                        ledColor, smallRumble, largeRumble, flashOn, flashOff,
                        len: 78, cloneCompat: true, btPollIntervalMs: btPollIntervalMs);
                    if (TryWriteOutputReportViaControl(devicePath, clone78))
                    {
                        tracked.LastWrittenColor = color;
                        tracked.HasWrittenColor = true;
                        return true;
                    }
                }
                return false;
            }
        }

        // Wired USB DS4 (32-byte Report 0x05)
        try
        {
            using var stream = hidDev.Open(SharedLowPriorityOpen);
            stream.WriteTimeout = 250;
            int usbLen = Math.Max(32, tracked.MaxOutputReportLength);
            byte[] report = BuildUsbOutputReport(ledColor, smallRumble, largeRumble, flashOn, flashOff, usbLen);
            stream.Write(report);
            tracked.LastWrittenColor = color;
            tracked.HasWrittenColor = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task IdentifyControllerAsync(string devicePath, RgbColor restoreColor)
    {
        SetLightbarAndRumble(devicePath, new RgbColor(255, 255, 255), smallRumble: 180, largeRumble: 140, flashOn: 16, flashOff: 16);
        await Task.Delay(450);
        SetLightbarAndRumble(devicePath, restoreColor, smallRumble: 0, largeRumble: 0, flashOn: 0, flashOff: 0);
    }

    public void SetCloneCompatMode(string devicePath, bool enabled)
    {
        if (_devices.TryGetValue(devicePath, out var dev))
        {
            dev.CloneCompatMode = enabled;
            _logger.Info("PS4 HID", $"{dev.ProductName}: Clone BT compat mode {(enabled ? "ENABLED" : "DISABLED")}.");
        }
    }

    public static byte[] BuildUsbOutputReport(
        RgbColor color,
        byte smallRumble,
        byte largeRumble,
        byte flashOn,
        byte flashOff,
        int length = 32)
    {
        var buf = new byte[Math.Max(32, length)];
        buf[0] = 0x05;
        buf[1] = 0xFF;
        buf[2] = 0x04;
        buf[3] = 0x00;
        buf[4] = smallRumble;
        buf[5] = largeRumble;
        buf[6] = color.R;
        buf[7] = color.G;
        buf[8] = color.B;
        buf[9] = flashOn;
        buf[10] = flashOff;
        return buf;
    }

    public static byte[] BuildBluetoothOutputReport(
        RgbColor color,
        byte smallRumble,
        byte largeRumble,
        byte flashOn,
        byte flashOff,
        int len = 78,
        bool cloneCompat = false,
        byte btPollIntervalMs = 4)
    {
        var buf = new byte[Math.Max(78, len)];
        // Lower 4 bits of buf[1] control DualShock 4 BT report interval (4ms=250Hz, 8ms=125Hz anti-lag for 3-4 BT pads!)
        byte pollNibble = (byte)Math.Clamp((int)btPollIntervalMs, 1, 15);
        buf[0] = 0x11;
        buf[1] = cloneCompat ? (byte)(0x80 | pollNibble) : (byte)(0xC0 | pollNibble);
        buf[2] = 0x00;
        buf[3] = 0x07;
        buf[4] = 0x04;
        buf[5] = 0x00;
        buf[6] = smallRumble;
        buf[7] = largeRumble;
        buf[8] = color.R;
        buf[9] = color.G;
        buf[10] = color.B;
        buf[11] = flashOn;
        buf[12] = flashOff;

        uint crc = ComputeDs4BtCrc32(buf, 74);
        buf[74] = (byte)(crc & 0xFF);
        buf[75] = (byte)((crc >> 8) & 0xFF);
        buf[76] = (byte)((crc >> 16) & 0xFF);
        buf[77] = (byte)((crc >> 24) & 0xFF);
        return buf;
    }

    private static byte GetDualSensePlayerLedMask(int slotNumber) => slotNumber switch
    {
        1 => 0x04, // Center dot (P1)
        2 => 0x0A, // Two dots (P2)
        3 => 0x15, // Three dots (P3)
        4 => 0x1B, // Four dots (P4)
        _ => 0x1F  // All five dots (P5+)
    };

    /// <summary>
    /// Official PS5 DualSense USB Output Report 0x02 (48 bytes) per Linux hid-playstation &amp; DS4Windows spec.
    /// Sets lightbar RGB, Player Indicator LEDs (1-4), and dual-motor rumble.
    /// </summary>
    public static byte[] BuildDualSenseUsbOutputReport(
        RgbColor color,
        byte smallRumble,
        byte largeRumble,
        int slotNumber = 1,
        int length = 48)
    {
        var buf = new byte[Math.Max(48, length)];
        buf[0] = 0x02;
        buf[1] = 0x03; // Enable rumble emulation
        buf[2] = 0x14; // Enable Player LEDs (0x10) + Lightbar RGB (0x04)
        buf[3] = smallRumble;
        buf[4] = largeRumble;
        buf[39] = 0x02; // LED options: brightness valid
        buf[42] = 0x02; // Lightbar setup: fade out reset
        buf[43] = 0x00; // Brightness: 0x00 = High
        buf[44] = GetDualSensePlayerLedMask(slotNumber);
        buf[45] = color.R;
        buf[46] = color.G;
        buf[47] = color.B;
        return buf;
    }

    /// <summary>
    /// Official PS5 DualSense Bluetooth Output Report 0x31 (78 bytes with 0xA2-seeded CRC-32 at bytes 74..77).
    /// </summary>
    public static byte[] BuildDualSenseBluetoothOutputReport(
        RgbColor color,
        byte smallRumble,
        byte largeRumble,
        int slotNumber = 1)
    {
        var buf = new byte[78];
        buf[0] = 0x31;
        buf[1] = 0x02; // DualSense BT output tag
        buf[2] = 0x03; // Rumble flags
        buf[3] = 0x14; // Player LEDs (0x10) + Lightbar RGB (0x04)
        buf[4] = smallRumble;
        buf[5] = largeRumble;
        buf[40] = 0x02;
        buf[43] = 0x02;
        buf[44] = 0x00; // Brightness: High
        buf[45] = GetDualSensePlayerLedMask(slotNumber);
        buf[46] = color.R;
        buf[47] = color.G;
        buf[48] = color.B;

        uint crc = ComputeDs4BtCrc32(buf, 74);
        buf[74] = (byte)(crc & 0xFF);
        buf[75] = (byte)((crc >> 8) & 0xFF);
        buf[76] = (byte)((crc >> 16) & 0xFF);
        buf[77] = (byte)((crc >> 24) & 0xFF);
        return buf;
    }

    private static bool IsPhysicalPlayStationPad(HidDevice dev, int activeVirtualDs4Count, out bool isBluetooth, out bool isDualSense, out bool isClone)
    {
        isBluetooth = false;
        isDualSense = false;
        isClone = false;

        string path = dev.DevicePath ?? "";
        string pathLower = path.ToLowerInvariant();

        if (pathLower.Contains("vigem") || pathLower.Contains("nefarius"))
            return false;

        int maxIn = SafeGetMaxInputLen(dev);
        int maxOut = SafeGetMaxOutputLen(dev);
        if (maxIn < 32) return false;

        bool pathIsBt = pathLower.Contains("{00001124-0000-1000-8000-00805f9b34fb}")
                        || pathLower.Contains("bthenum")
                        || maxIn >= 78
                        || maxOut >= 78;

        if (dev.VendorID == SonyVid && GenuineDualSensePids.Contains(dev.ProductID))
        {
            isBluetooth = pathIsBt;
            isDualSense = true;
            isClone = false;
            return true;
        }

        if (dev.VendorID == SonyVid && GenuineDs4Pids.Contains(dev.ProductID))
        {
            // Only filter out non-composite 054C:05C4 devices when PadSync itself has active virtual DS4s spawned
            // so wired 3rd-party USB PS4 clones (which sometimes omit &mi_ audio) are always detected!
            if (activeVirtualDs4Count > 0 && !pathIsBt && dev.ProductID == 0x05C4 && !pathLower.Contains("&mi_"))
            {
                string serial = SafeGetSerial(dev);
                if (string.IsNullOrWhiteSpace(serial) || serial.All(c => c == '0'))
                    return false;
            }

            isBluetooth = pathIsBt;
            isClone = false;
            return true;
        }

        string name = SafeGetProductName(dev);
        bool looksLikePs4Name =
            name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("DualShock", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PS4", StringComparison.OrdinalIgnoreCase);

        if (looksLikePs4Name || (KnownCloneDs4Vids.Contains(dev.VendorID) && (maxOut == 32 || maxOut >= 78)))
        {
            isBluetooth = pathIsBt;
            isClone = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Converts linear sRGB screen color into physically accurate DualShock 4 LED RGB.
    /// DS4 blue & green LEDs are much brighter than red at low PWM values, which turns
    /// colors like #FF2442 pink without gamma (2.2) and blue-channel attenuation.
    /// </summary>
    public static RgbColor CalibrateColorForDs4Led(RgbColor screen)
    {
        static byte Gamma(byte v, double gain = 1.0)
        {
            if (v == 0) return 0;
            double linear = Math.Pow(v / 255.0, 2.2) * gain;
            int outVal = (int)Math.Round(Math.Clamp(linear, 0.0, 1.0) * 255.0);
            return (byte)outVal;
        }

        // Preserve pure white / pure blue brightness; attenuate blue/green spill when red dominates
        bool isPureWhite = screen.R > 230 && screen.G > 230 && screen.B > 230;
        double gGain = isPureWhite ? 0.88 : 0.85;
        double bGain = isPureWhite ? 0.78 : (screen.R > screen.B ? 0.65 : 0.90);

        byte r = Gamma(screen.R, 1.0);
        byte g = Gamma(screen.G, gGain);
        byte b = Gamma(screen.B, bGain);

        // Zero out tiny trace bleed (< 6) so red stays pure red, green stays pure green
        if (r > 120 && b < 14) b = 0;
        if (r > 120 && g < 10) g = 0;
        if (g > 120 && b < 14) b = 0;

        return new RgbColor(r, g, b);
    }

    private static void TryWakeBluetoothFullMode(HidDevice dev)
    {
        try
        {
            using var stream = dev.Open(SharedLowPriorityOpen);
            int featLen = Math.Max(41, SafeGetMaxFeatureLen(dev));
            // Bluetooth DS4 requires Feature Report 0x05 (buffer >= MaxFeatureReportLength on Windows HidD_GetFeature!)
            // to switch from basic 10-byte Report 0x01 into full 78-byte Extended Report 0x11 (carrying battery % at byte 32)!
            try
            {
                var btCal = new byte[featLen];
                btCal[0] = 0x05;
                stream.GetFeature(btCal);
                return;
            }
            catch { }

            // Fallback: Feature Report 0x02 for certain 3rd-party/dongle firmwares
            var usbCal = new byte[Math.Max(37, featLen)];
            usbCal[0] = 0x02;
            stream.GetFeature(usbCal);
        }
        catch { }
    }

    private static void TryRefreshBattery(HidDevice dev, PhysicalDs4Device tracked)
    {
        try
        {
            using var stream = dev.Open(SharedLowPriorityOpen);
            stream.ReadTimeout = 110;

            var buf = new byte[Math.Max(78, tracked.MaxInputReportLength)];
            byte? latestStatus = null;
            bool wokeBtDuringRead = false;

            // Drain up to 12 buffered HID packets so we clear queued basic 0x01 reports and catch fresh 0x11 reports!
            for (int attempt = 0; attempt < 12; attempt++)
            {
                int read;
                try { read = stream.Read(buf, 0, buf.Length); }
                catch { break; }
                if (read <= 0) break;

                byte reportId = buf[0];
                if (tracked.IsDualSense)
                {
                    if (reportId == 0x01 && read >= 54 && !tracked.IsBluetooth)
                    {
                        latestStatus = buf[53];
                        if (attempt >= 3) break;
                    }
                    else if (reportId == 0x31 && read >= 55)
                    {
                        latestStatus = buf[54];
                        if (attempt >= 3) break;
                    }
                    else if (reportId == 0x01 && tracked.IsBluetooth && !wokeBtDuringRead)
                    {
                        wokeBtDuringRead = true;
                        try
                        {
                            var btCal = new byte[Math.Max(41, SafeGetMaxFeatureLen(dev))];
                            btCal[0] = 0x05;
                            stream.GetFeature(btCal);
                        }
                        catch { }
                    }
                }
                else if (reportId == 0x01 && read >= 31 && !tracked.IsBluetooth)
                {
                    latestStatus = buf[30];
                    if (attempt >= 3) break;
                }
                else if (reportId == 0x11 && read >= 33)
                {
                    latestStatus = buf[32];
                    if (attempt >= 3) break;
                }
                else if (reportId == 0x01 && tracked.IsBluetooth && !wokeBtDuringRead)
                {
                    // Still in basic BT Report 0x01 mode — request Feature Report 0x05 to unlock Extended Report 0x11!
                    wokeBtDuringRead = true;
                    try
                    {
                        var btCal = new byte[Math.Max(41, SafeGetMaxFeatureLen(dev))];
                        btCal[0] = 0x05;
                        stream.GetFeature(btCal);
                    }
                    catch { }
                }
            }

            if (latestStatus.HasValue)
            {
                if (tracked.IsDualSense)
                    ParseDualSenseBatteryByte(latestStatus.Value, tracked);
                else
                    ParseBatteryByte(latestStatus.Value, tracked);
            }
        }
        catch { }
    }

    private static void ParseDualSenseBatteryByte(byte raw, PhysicalDs4Device tracked)
    {
        int level = raw & 0x0F;
        int status = (raw >> 4) & 0x0F;
        if (level > 10) return;

        // DualSense status nibble: 0 = discharging, 1 = charging, 2 = full
        if (status == 2)
        {
            tracked.IsCharging = false;
            tracked.BatteryPercent = 100;
        }
        else if (status == 1)
        {
            tracked.IsCharging = true;
            tracked.BatteryPercent = Math.Clamp(level * 10 + 5, 5, 100);
        }
        else
        {
            tracked.IsCharging = false;
            tracked.BatteryPercent = Math.Clamp(level * 10 + 5, 5, 100);
        }
    }

    private static void ParseBatteryByte(byte raw, PhysicalDs4Device tracked)
    {
        // High bit (0x80) is unused/0 on valid Sony DS4 status bytes; reject corrupted/clone-garbage bytes
        if ((raw & 0x80) != 0)
            return;

        bool cableConnected = (raw & 0x10) != 0;
        int level = raw & 0x0F;

        if (level > 11)
            return;

        if (cableConnected)
        {
            // Wired / Charging: 0..10 => 0%..100% charging, 11 => 100% fully charged
            tracked.IsCharging = level < 11;
            tracked.BatteryPercent = level >= 11 ? 100 : Math.Clamp(level * 10, 0, 100);
        }
        else
        {
            // Wireless Bluetooth: Sony DS4 reports 0..8 (where 8 = 100% full, NOT 80%!)
            tracked.IsCharging = false;
            int[] wirelessLookup = [5, 15, 25, 35, 50, 65, 75, 90, 100, 100, 100, 100];
            tracked.BatteryPercent = wirelessLookup[Math.Clamp(level, 0, wirelessLookup.Length - 1)];
        }
    }

    private static uint ComputeDs4BtCrc32(byte[] buffer, int length)
    {
        uint crc = 0xFFFFFFFF;
        crc = (crc >> 8) ^ Crc32Table[(crc & 0xFF) ^ 0xA2];
        for (int i = 0; i < length; i++)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc & 0xFF) ^ buffer[i]];
        }
        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int j = 0; j < 8; j++)
                crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            table[i] = crc;
        }
        return table;
    }

    private static string? TryExtractControllerMac(HidDevice dev, string devicePath, bool isBluetooth, bool isDualSense = false)
    {
        // 1. On Windows Bluetooth DS4/DualSense, HidDevice.GetSerialNumber() returns the 12-hex MAC
        string? fromSerial = ControllerIdentity.NormalizeMac(SafeGetSerial(dev));
        if (fromSerial is not null)
            return fromSerial;

        // 2. On Wired USB: DualSense uses Feature Report 0x09 (20 bytes), DS4 uses 0x12 (16 bytes) or 0x81 (7 bytes).
        //    All store the 6-byte hardware BT MAC in little-endian order at buf[6]..buf[1]!
        if (!isBluetooth)
        {
            try
            {
                using var stream = dev.Open(SharedLowPriorityOpen);
                int featLen = Math.Max(64, SafeGetMaxFeatureLen(dev));
                byte[] reportIds = isDualSense ? [0x09, 0x12, 0x81] : [0x12, 0x81];

                foreach (byte reportId in reportIds)
                {
                    try
                    {
                        var feat = new byte[featLen];
                        feat[0] = reportId;
                        stream.GetFeature(feat);
                        string macHex = $"{feat[6]:X2}:{feat[5]:X2}:{feat[4]:X2}:{feat[3]:X2}:{feat[2]:X2}:{feat[1]:X2}";
                        string? normUsb = ControllerIdentity.NormalizeMac(macHex);
                        if (normUsb is not null)
                            return normUsb;
                    }
                    catch { }
                }
            }
            catch { }
        }

        // 3. Fallback: some BT stacks embed the 12-hex MAC directly in the HID instance path
        foreach (string part in devicePath.Split('#', '&', '_'))
        {
            string? fromPath = ControllerIdentity.NormalizeMac(part);
            if (fromPath is not null)
                return fromPath;
        }
        return null;
    }

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_SetOutputReport(SafeFileHandle hidDeviceObject, byte[] lpReportBuffer, uint reportBufferLength);

    private static bool TryWriteOutputReportViaControl(string devicePath, byte[] report)
    {
        try
        {
            using var handle = CreateFileW(
                devicePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
            if (handle.IsInvalid) return false;
            return HidD_SetOutputReport(handle, report, (uint)report.Length);
        }
        catch
        {
            return false;
        }
    }

    private static string SafeGetProductName(HidDevice d) { try { return d.GetProductName() ?? ""; } catch { return ""; } }
    private static string SafeGetSerial(HidDevice d) { try { return d.GetSerialNumber() ?? ""; } catch { return ""; } }
    private static int SafeGetMaxInputLen(HidDevice d) { try { return d.GetMaxInputReportLength(); } catch { return 0; } }
    private static int SafeGetMaxOutputLen(HidDevice d) { try { return d.GetMaxOutputReportLength(); } catch { return 0; } }
    private static int SafeGetMaxFeatureLen(HidDevice d) { try { return d.GetMaxFeatureReportLength(); } catch { return 0; } }

    private static string ComputeShortHash(string input)
    {
        uint h = 2166136261;
        foreach (char c in input.ToLowerInvariant())
        {
            h ^= c;
            h *= 16777619;
        }
        return h.ToString("x8");
    }
}
