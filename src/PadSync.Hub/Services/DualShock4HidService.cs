using System.Collections.Concurrent;
using System.Threading.Channels;
using HidSharp;
using PadSync.Hub.Models;

namespace PadSync.Hub.Services;

public sealed class PhysicalDs4Device
{
    public required string Id { get; init; }
    public required string DevicePath { get; init; }
    public required HidDevice HidRef { get; set; }
    public required string ProductName { get; set; }
    public int VendorId { get; init; }
    public int ProductId { get; init; }
    public bool IsBluetooth { get; init; }
    public bool IsClone { get; init; }
    public bool CloneCompatMode { get; set; }
    public int MaxOutputReportLength { get; init; }
    public int MaxInputReportLength { get; init; }
    public int? BatteryPercent { get; set; }
    public bool IsCharging { get; set; }
    public RgbColor LastWrittenColor { get; set; }
    public bool HasWrittenColor { get; set; }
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
    private static readonly HashSet<int> KnownCloneDs4Vids = [0x0F0D, 0x0C12, 0x7545, 0x1532, 0x1F4F, 0x2563, 0x20D6, 0x146B];
    private static readonly TimeSpan BatteryPollInterval = TimeSpan.FromSeconds(20);

    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private static readonly OpenConfiguration SharedLowPriorityOpen = CreateSharedOpenConfig();

    private readonly HubLoggerService _logger;
    private readonly ConcurrentDictionary<string, PhysicalDs4Device> _devices = new();
    private readonly ConcurrentDictionary<string, HidOutputJob> _pendingJobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> _outputSignal = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _workerCts = new();

    /// <summary>
    /// DS4Windows-style "Disable Output Data" optimization: when true, suppresses all outbound
    /// Bluetooth 0x11 HID writes so Bluetooth remains a pure 1-way lowest-latency input link.
    /// </summary>
    public bool ZeroOutputBtMode { get; set; }

    private readonly record struct HidOutputJob(
        string DevicePath,
        RgbColor Color,
        byte SmallRumble,
        byte LargeRumble,
        byte FlashOn,
        byte FlashOff,
        byte BtPollIntervalMs);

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
                        job.FlashOn, job.FlashOff, job.BtPollIntervalMs);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public IReadOnlyCollection<PhysicalDs4Device> Devices => _devices.Values.ToList();

    private static OpenConfiguration CreateSharedOpenConfig()
    {
        var cfg = new OpenConfiguration();
        cfg.SetOption(OpenOption.Exclusive, false);
        cfg.SetOption(OpenOption.Priority, OpenPriority.Low);
        return cfg;
    }

    public List<PhysicalDs4Device> ScanPhysicalDevices(bool forceBatteryRefresh = false, int activeVirtualDs4Count = 0)
    {
        var foundPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;

        try
        {
            var hidDevices = DeviceList.Local.GetHidDevices();
            foreach (var dev in hidDevices)
            {
                if (!IsPhysicalDualShock4(dev, activeVirtualDs4Count, out bool isBluetooth, out bool isClone))
                    continue;

                string path = dev.DevicePath;
                foundPaths.Add(path);

                if (_devices.TryGetValue(path, out var existing))
                {
                    existing.HidRef = dev;
                    existing.LastSeen = now;
                    if (forceBatteryRefresh || (now - existing.LastBatteryRead) >= BatteryPollInterval)
                    {
                        TryRefreshBattery(dev, existing);
                        existing.LastBatteryRead = now;
                    }
                    continue;
                }

                string prodName = SafeGetProductName(dev);
                string stableId = "ps4-" + ComputeShortHash(path);
                var tracked = new PhysicalDs4Device
                {
                    Id = stableId,
                    DevicePath = path,
                    HidRef = dev,
                    ProductName = string.IsNullOrWhiteSpace(prodName)
                        ? (isClone ? "PS4 Controller (3rd-Party)" : "DualShock 4")
                        : prodName,
                    VendorId = dev.VendorID,
                    ProductId = dev.ProductID,
                    IsBluetooth = isBluetooth,
                    IsClone = isClone,
                    CloneCompatMode = false,
                    MaxOutputReportLength = SafeGetMaxOutputLen(dev),
                    MaxInputReportLength = SafeGetMaxInputLen(dev),
                    LastSeen = now
                };

                if (isBluetooth)
                {
                    TryWakeBluetoothFullMode(dev);
                }

                TryRefreshBattery(dev, tracked);
                tracked.LastBatteryRead = now;
                _devices[path] = tracked;
                _logger.Success("PS4 HID",
                    $"Detected {tracked.ProductName} ({(isBluetooth ? "Bluetooth" : "USB")}{(isClone ? ", 3rd-party" : "")}, VID:{dev.VendorID:X4} PID:{dev.ProductID:X4}, OutLen:{tracked.MaxOutputReportLength}).");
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

        return _devices.Values.OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
    }

    public void RefreshBatteriesOnly()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var tracked in _devices.Values)
        {
            if ((now - tracked.LastBatteryRead) < BatteryPollInterval) continue;
            TryRefreshBattery(tracked.HidRef, tracked);
            tracked.LastBatteryRead = now;
        }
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
        byte btPollIntervalMs = 4)
    {
        if (!_devices.TryGetValue(devicePath, out var tracked)) return false;

        // Pure 1-way Bluetooth mode: skip outbound BT 0x11 writes completely
        if (ZeroOutputBtMode && tracked.IsBluetooth)
            return false;

        bool alreadyQueued = _pendingJobs.ContainsKey(devicePath);
        _pendingJobs[devicePath] = new HidOutputJob(
            devicePath, color, smallRumble, largeRumble, flashOn, flashOff, btPollIntervalMs);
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
        byte btPollIntervalMs)
    {
        if (!_devices.TryGetValue(devicePath, out var tracked)) return false;

        // Direct cached HidDevice write (<2ms, zero full-bus enumeration!)
        var hidDev = tracked.HidRef;
        try
        {
            using var stream = hidDev.Open(SharedLowPriorityOpen);
            stream.WriteTimeout = 200;

            // Apply hardware LED gamma (2.2) + blue-diode compensation so Red looks pure Red (not pink!)
            var ledColor = CalibrateColorForDs4Led(color);

            bool useBtReport = tracked.IsBluetooth && tracked.MaxOutputReportLength >= 78;
            if (useBtReport)
            {
                byte[] report = BuildBluetoothOutputReport(
                    ledColor, smallRumble, largeRumble, flashOn, flashOff,
                    len: Math.Max(78, tracked.MaxOutputReportLength),
                    cloneCompat: tracked.CloneCompatMode,
                    btPollIntervalMs: btPollIntervalMs);
                stream.Write(report);
            }
            else
            {
                int usbLen = Math.Max(32, tracked.MaxOutputReportLength);
                byte[] report = BuildUsbOutputReport(ledColor, smallRumble, largeRumble, flashOn, flashOff, usbLen);
                stream.Write(report);
            }

            tracked.LastWrittenColor = color;
            tracked.HasWrittenColor = true;
            return true;
        }
        catch (Exception ex)
        {
            if (tracked.IsBluetooth && !tracked.CloneCompatMode)
            {
                tracked.CloneCompatMode = true;
                _logger.Warn("PS4 HID", $"{tracked.ProductName}: standard BT lightbar write failed ({ex.Message}); enabling clone compatibility mode.");
                try
                {
                    var ledColor = CalibrateColorForDs4Led(color);
                    using var stream = hidDev.Open(SharedLowPriorityOpen);
                    stream.WriteTimeout = 200;
                    byte[] fallback = BuildBluetoothOutputReport(
                        ledColor, smallRumble, largeRumble, flashOn, flashOff,
                        len: Math.Max(78, tracked.MaxOutputReportLength),
                        cloneCompat: true,
                        btPollIntervalMs: btPollIntervalMs);
                    stream.Write(fallback);
                    tracked.LastWrittenColor = color;
                    tracked.HasWrittenColor = true;
                    return true;
                }
                catch { }
            }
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

    private static bool IsPhysicalDualShock4(HidDevice dev, int activeVirtualDs4Count, out bool isBluetooth, out bool isClone)
    {
        isBluetooth = false;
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
            var feature = new byte[37];
            feature[0] = 0x02;
            stream.GetFeature(feature);
        }
        catch { }
    }

    private static void TryRefreshBattery(HidDevice dev, PhysicalDs4Device tracked)
    {
        try
        {
            using var stream = dev.Open(SharedLowPriorityOpen);
            stream.ReadTimeout = 35;

            var buf = new byte[Math.Max(78, tracked.MaxInputReportLength)];
            byte? latestStatus = null;

            // Drain up to 4 buffered HID packets so we read the freshest hardware report, not stale OS cache!
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int read;
                try { read = stream.Read(buf, 0, buf.Length); }
                catch { break; }
                if (read <= 0) break;

                byte reportId = buf[0];
                if (reportId == 0x01 && read >= 31 && !tracked.IsBluetooth)
                {
                    latestStatus = buf[30];
                }
                else if (reportId == 0x11 && read >= 33)
                {
                    latestStatus = buf[32];
                }
            }

            if (latestStatus.HasValue)
            {
                ParseBatteryByte(latestStatus.Value, tracked);
            }
        }
        catch { }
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

    private static string SafeGetProductName(HidDevice d) { try { return d.GetProductName() ?? ""; } catch { return ""; } }
    private static string SafeGetSerial(HidDevice d) { try { return d.GetSerialNumber() ?? ""; } catch { return ""; } }
    private static int SafeGetMaxInputLen(HidDevice d) { try { return d.GetMaxInputReportLength(); } catch { return 0; } }
    private static int SafeGetMaxOutputLen(HidDevice d) { try { return d.GetMaxOutputReportLength(); } catch { return 0; } }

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
