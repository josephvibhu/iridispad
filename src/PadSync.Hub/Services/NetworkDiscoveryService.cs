using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using QRCoder;

namespace PadSync.Hub.Services;

/// <summary>
/// Discovers the best LAN IPv4 address for phones on the same Wi-Fi network,
/// manages the rotating 6-digit security PIN / QR join token, and generates SVG QR codes.
/// </summary>
public sealed class NetworkDiscoveryService
{
    public int Port { get; }
    public string HostIp { get; private set; }
    public string SessionPin { get; private set; }
    public bool PinRequired { get; set; } = true;
    public string QrSvgRaw { get; private set; } = "";
    public byte[] QrSvgUtf8 { get; private set; } = [];
    public int QrVersion { get; private set; } = 1;

    public string LanUrl => $"http://{HostIp}:{Port}";
    public string PadUrl => PinRequired
        ? $"http://{HostIp}:{Port}/pad.html?pin={SessionPin}"
        : $"http://{HostIp}:{Port}/pad.html";

    private readonly ProfileStoreService _store;

    public NetworkDiscoveryService(ProfileStoreService store, int port = 7777)
    {
        _store = store;
        Port = port;
        HostIp = DetectBestLanIp();
        PinRequired = store.Config.PinRequired;

        // Reuse persisted PIN so Android Home Screen icon auto-connects every session without re-scanning!
        if (!string.IsNullOrWhiteSpace(store.Config.SavedSessionPin) &&
            store.Config.SavedSessionPin.Length == 6)
        {
            SessionPin = store.Config.SavedSessionPin;
        }
        else
        {
            SessionPin = GeneratePin();
            store.Config.SavedSessionPin = SessionPin;
            store.Save();
        }
        RegenerateQr();
    }

    public void RotatePin()
    {
        SessionPin = GeneratePin();
        _store.Config.SavedSessionPin = SessionPin;
        _store.Save();
        RegenerateQr();
    }

    public void RefreshNetwork()
    {
        HostIp = DetectBestLanIp();
        RegenerateQr();
    }

    public bool ValidatePin(string? suppliedPin)
    {
        if (!PinRequired) return true;
        return !string.IsNullOrWhiteSpace(suppliedPin) &&
               string.Equals(suppliedPin.Trim(), SessionPin, StringComparison.Ordinal);
    }

    public void RegenerateQr()
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(PadUrl, QRCodeGenerator.ECCLevel.M);
        var svgQr = new SvgQRCode(data);
        string svg = svgQr.GetGraphic(
            pixelsPerModule: 6,
            darkColorHex: "#0B1020",
            lightColorHex: "#FFFFFF",
            drawQuietZones: true);
        QrSvgRaw = svg;
        QrSvgUtf8 = System.Text.Encoding.UTF8.GetBytes(svg);
        QrVersion++;
    }

    private static string GeneratePin()
    {
        int code = RandomNumberGenerator.GetInt32(100000, 999999);
        return code.ToString();
    }

    private static string DetectBestLanIp()
    {
        try
        {
            // Method 1: Ask OS routing table which local IP reaches the internet/LAN gateway (no actual packet sent!)
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("1.1.1.1", 65530);
            if (socket.LocalEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
            {
                return ep.Address.ToString();
            }
        }
        catch { }

        try
        {
            // Method 2: Prefer active Wi-Fi or Ethernet private IPv4 (192.168.x.x / 10.x.x.x / 172.16-31.x.x)
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                             ni.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet &&
                             !ni.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                             !ni.Description.Contains("WSL", StringComparison.OrdinalIgnoreCase) &&
                             !ni.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) &&
                             !ni.Description.Contains("Loopback", StringComparison.OrdinalIgnoreCase))
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                    .Select(a => (ni.NetworkInterfaceType, Ip: a.Address.ToString())))
                .OrderByDescending(x => x.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                .ThenByDescending(x => x.Ip.StartsWith("192.168."))
                .ToList();

            if (candidates.Count > 0) return candidates[0].Ip;
        }
        catch { }

        return "127.0.0.1";
    }
}
