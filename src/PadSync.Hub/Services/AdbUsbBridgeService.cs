using System.Diagnostics;
using System.IO.Compression;

namespace PadSync.Hub.Services;

public sealed record AdbUsbStatus(
    bool AdbAvailable,
    int ConnectedUsbPhones,
    bool ReverseActive,
    string Message,
    string? UsbPadUrl,
    bool Downloading = false);

/// <summary>
/// 1-Click Wired USB Android Controller Mode (~1ms latency, zero Wi-Fi jitter)
/// with automatic 1-Click official Google Platform-Tools ADB downloader!
/// Extracts only adb.exe + AdbWinApi.dll + AdbWinUsbApi.dll into %LOCALAPPDATA%\PadSync\adb\.
/// </summary>
public sealed class AdbUsbBridgeService
{
    private const string OfficialGooglePlatformToolsUrl =
        "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";

    private static readonly HashSet<string> NeededFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "adb.exe",
        "AdbWinApi.dll",
        "AdbWinUsbApi.dll"
    };

    private readonly HubLoggerService _logger;
    private readonly NetworkDiscoveryService _network;
    private readonly SemaphoreSlim _dlLock = new(1, 1);

    private static string ManagedAdbDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IridisPad",
        "adb");

    public bool IsAdbInstalled => FindAdbExecutable() is not null;

    public AdbUsbBridgeService(HubLoggerService logger, NetworkDiscoveryService network)
    {
        _logger = logger;
        _network = network;
    }

    public async Task<AdbUsbStatus> DownloadAndInstallAdbAsync(CancellationToken ct = default)
    {
        if (!await _dlLock.WaitAsync(0, ct))
            return new AdbUsbStatus(false, 0, false, "ADB download is already in progress...", null, Downloading: true);

        string tempZip = Path.Combine(Path.GetTempPath(), $"iridispad-adb-{Guid.NewGuid():N}.zip");
        try
        {
            Directory.CreateDirectory(ManagedAdbDir);
            _logger.Info("USB Phone", "Downloading official Google Android Platform-Tools (adb.exe)...");

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("IridisPad/1.5");

            using (var resp = await http.GetAsync(OfficialGooglePlatformToolsUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = File.Create(tempZip);
                await netStream.CopyToAsync(fileStream, ct);
            }

            int extracted = 0;
            using (var archive = ZipFile.OpenRead(tempZip))
            {
                foreach (var entry in archive.Entries)
                {
                    string fileName = Path.GetFileName(entry.FullName);
                    if (NeededFiles.Contains(fileName))
                    {
                        string dest = Path.Combine(ManagedAdbDir, fileName);
                        entry.ExtractToFile(dest, overwrite: true);
                        extracted++;
                    }
                }
            }

            if (extracted == 0 || !File.Exists(Path.Combine(ManagedAdbDir, "adb.exe")))
            {
                const string err = "Downloaded archive did not contain adb.exe.";
                _logger.Error("USB Phone", err);
                return new AdbUsbStatus(false, 0, false, err, null);
            }

            _logger.Success("USB Phone", $"Installed official Google ADB ({extracted} files) to {ManagedAdbDir}.");

            // Immediately try setting up USB reverse tunnel if phone is already plugged in!
            return await SetupUsbReverseAsync(ct);
        }
        catch (Exception ex)
        {
            string err = $"Failed to download official Google ADB: {ex.Message}";
            _logger.Error("USB Phone", err);
            return new AdbUsbStatus(false, 0, false, err, null);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            _dlLock.Release();
        }
    }

    public async Task<AdbUsbStatus> SetupUsbReverseAsync(CancellationToken ct = default)
    {
        string? adbPath = FindAdbExecutable();
        if (adbPath is null)
        {
            const string missing = "ADB not installed yet. Click '1-Click Download Official ADB' to fetch Google's adb.exe (~6 MB) automatically.";
            _logger.Info("USB Phone", missing);
            return new AdbUsbStatus(false, 0, false, missing, null);
        }

        try
        {
            string devicesOut = await RunProcessAsync(adbPath, "devices", ct);
            var lines = devicesOut
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Skip(1)
                .Select(l => l.Trim())
                .Where(l => l.EndsWith("\tdevice", StringComparison.OrdinalIgnoreCase) || l.Contains(" device"))
                .ToList();

            if (lines.Count == 0)
            {
                const string none = "ADB ready! Plug your Android phone via USB data cable, enable USB Debugging, accept the prompt on your phone, and click again.";
                _logger.Info("USB Phone", none);
                return new AdbUsbStatus(true, 0, false, none, null);
            }

            int port = _network.Port;
            await RunProcessAsync(adbPath, $"reverse tcp:{port} tcp:{port}", ct);

            string usbUrl = _network.PinRequired
                ? $"http://localhost:{port}/pad.html?pin={_network.SessionPin}"
                : $"http://localhost:{port}/pad.html";

            string okMsg = $"~1ms Wired USB Tunnel active for {lines.Count} Android phone(s)! Open {usbUrl} in Chrome on your phone.";
            _logger.Success("USB Phone", okMsg);
            return new AdbUsbStatus(true, lines.Count, true, okMsg, usbUrl);
        }
        catch (Exception ex)
        {
            string err = $"ADB reverse failed: {ex.Message}";
            _logger.Warn("USB Phone", err);
            return new AdbUsbStatus(true, 0, false, err, null);
        }
    }

    private static string? FindAdbExecutable()
    {
        string[] candidates =
        [
            Path.Combine(ManagedAdbDir, "adb.exe"),
            Path.Combine(AppContext.BaseDirectory, "adb.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"),
            @"C:\platform-tools\adb.exe",
            @"C:\Android\platform-tools\adb.exe"
        ];

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string p = Path.Combine(dir.Trim(), "adb.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        }
        return null;
    }

    private static async Task<string> RunProcessAsync(string fileName, string args, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        proc.Start();
        string output = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return output;
    }
}
