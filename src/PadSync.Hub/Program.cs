using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using PadSync.Hub;
using PadSync.Hub.Models;
using PadSync.Hub.Services;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        bool headless = args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase));
        bool startInTray = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        // Single-instance guard so double-clicking IridisPad.exe never conflicts on port 7777
        using var singleInstanceMutex = new Mutex(true, "IridisPad_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            if (!headless)
            {
                MessageBox.Show(
                    "IridisPad is already running!\nCheck your Windows System Tray (bottom-right near the clock) or open http://localhost:7777.",
                    "IridisPad",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            return;
        }

        // Keep Normal process priority so EA FC 26 always receives full CPU/GPU scheduling priority!

        // Resolve wwwroot cleanly regardless of working directory
        string? resolvedWebRoot = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"),
            Path.Combine(Directory.GetCurrentDirectory(), "src", "PadSync.Hub", "wwwroot")
        }.FirstOrDefault(Directory.Exists);

        // CreateSlimBuilder strips unused MVC/IIS/EventLog startup overhead for faster launch & lower RAM!
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            WebRootPath = resolvedWebRoot ?? "wwwroot"
        });

        int port = 7777;
        string? portEnv = Environment.GetEnvironmentVariable("IRIDISPAD_PORT")
                          ?? Environment.GetEnvironmentVariable("PADSYNC_PORT");
        if (int.TryParse(portEnv, out int envPort) && envPort is >= 1024 and <= 65535)
            port = envPort;

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenAnyIP(port);
            kestrel.Limits.MaxConcurrentConnections = 32;
            kestrel.Limits.MaxConcurrentUpgradedConnections = 16;
            kestrel.AddServerHeader = false;
        });
        // Explicitly enforce TCP_NODELAY (disable Nagle buffering) on Kestrel sockets
        builder.Services.Configure<Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.SocketTransportOptions>(opts =>
        {
            opts.NoDelay = true;
            opts.IOQueueCount = 2; // Cap Kestrel socket I/O threads (no need for 16+ queues on a local hub)
        });

        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.AddSingleton<HubLoggerService>();
        builder.Services.AddSingleton<ProfileStoreService>();
        builder.Services.AddSingleton<TimerResolutionService>();
        builder.Services.AddSingleton<SoundFeedbackService>();
        builder.Services.AddSingleton(sp => new NetworkDiscoveryService(sp.GetRequiredService<ProfileStoreService>(), port));
        builder.Services.AddSingleton<DualShock4HidService>();
        builder.Services.AddSingleton<XInputMonitorService>();
        builder.Services.AddSingleton<ViGEmBridgeService>();
        builder.Services.AddSingleton<BluetoothRepairService>();
        builder.Services.AddSingleton<WebRtcPadService>();
        builder.Services.AddSingleton<AdbUsbBridgeService>();
        builder.Services.AddSingleton<SlotOrchestrator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SlotOrchestrator>());

        var app = builder.Build();

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(10)
        });

        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                // Hashed Vite assets under /assets/ never change — let Android/WebView2 cache them aggressively!
                if (ctx.Context.Request.Path.StartsWithSegments("/assets", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                }
            }
        });

        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        var dashboardSockets = new ConcurrentDictionary<string, WebSocket>();
        var orchestrator = app.Services.GetRequiredService<SlotOrchestrator>();
        var logger = app.Services.GetRequiredService<HubLoggerService>();
        var btService = app.Services.GetRequiredService<BluetoothRepairService>();
        var network = app.Services.GetRequiredService<NetworkDiscoveryService>();
        var vigem = app.Services.GetRequiredService<ViGEmBridgeService>();
        var webrtc = app.Services.GetRequiredService<WebRtcPadService>();
        var adbUsb = app.Services.GetRequiredService<AdbUsbBridgeService>();

        int broadcastPending = 0;

        async Task BroadcastDashboardSnapshotAsync()
        {
            if (dashboardSockets.IsEmpty) return;
            string json = JsonSerializer.Serialize(orchestrator.GetSnapshot(), jsonOptions);
            byte[] payload = Encoding.UTF8.GetBytes(json);

            foreach (var (id, ws) in dashboardSockets)
            {
                if (ws.State != WebSocketState.Open)
                {
                    dashboardSockets.TryRemove(id, out _);
                    continue;
                }
                try
                {
                    await ws.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
                }
                catch
                {
                    dashboardSockets.TryRemove(id, out _);
                }
            }
        }

        void ScheduleDashboardBroadcast()
        {
            if (dashboardSockets.IsEmpty) return;
            if (Interlocked.Exchange(ref broadcastPending, 1) == 1) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(120);
                Interlocked.Exchange(ref broadcastPending, 0);
                await BroadcastDashboardSnapshotAsync();
            });
        }

        orchestrator.OnStateChanged += ScheduleDashboardBroadcast;
        logger.OnLogAdded += _ => ScheduleDashboardBroadcast();

        // 1. Live PC Dashboard WebSocket
        app.Map("/ws/dashboard", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            string id = Guid.NewGuid().ToString("N");
            dashboardSockets[id] = ws;

            try
            {
                string initial = JsonSerializer.Serialize(orchestrator.GetSnapshot(), jsonOptions);
                await ws.SendAsync(Encoding.UTF8.GetBytes(initial), WebSocketMessageType.Text, true, ctx.RequestAborted);

                var buf = new byte[1024];
                while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
                {
                    var res = await ws.ReceiveAsync(buf, ctx.RequestAborted);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch { }
            finally
            {
                dashboardSockets.TryRemove(id, out _);
            }
        });

        // 2. Ultra-Low-Latency Binary Mobile Gamepad WebSocket
        app.Map("/ws/pad", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            string? pin = ctx.Request.Query["pin"].FirstOrDefault();
            if (!network.ValidatePin(pin))
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsync("Invalid or missing session PIN.");
                return;
            }

            string? deviceName = ctx.Request.Query["name"].FirstOrDefault();
            string? skin = ctx.Request.Query["skin"].FirstOrDefault();
            string clientIp = ctx.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "LAN";

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var session = orchestrator.RegisterMobileClient(ws, clientIp, deviceName, skin);
            if (session is null)
            {
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Slots full or locked", CancellationToken.None);
                return;
            }

            // Send sessionId as initial JSON text message so the phone can upgrade to WebRTC UDP DataChannel!
            try
            {
                byte[] hello = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "hello", sessionId = session.Id }));
                await session.SendLock.WaitAsync(ctx.RequestAborted);
                try { await ws.SendAsync(hello, WebSocketMessageType.Text, true, ctx.RequestAborted); }
                finally { session.SendLock.Release(); }
            }
            catch { }

            var buffer = new byte[128];
            try
            {
                while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
                {
                    var result = await ws.ReceiveAsync(buffer, ctx.RequestAborted);
                    if (result.MessageType == WebSocketMessageType.Close) break;

                    if (result.MessageType == WebSocketMessageType.Binary && result.Count > 0)
                    {
                        byte packetType = buffer[0];

                        if (packetType == PadInputFrame.TypeInput &&
                            PadInputFrame.TryParse(buffer.AsSpan(0, result.Count), out var frame))
                        {
                            orchestrator.HandleMobileInput(session.Id, frame);
                        }
                        else if (packetType == PadInputFrame.TypePing && result.Count >= 9)
                        {
                            byte[] pong = PadFeedbackPacket.CreatePong(buffer.AsSpan(1, 8));
                            if (result.Count >= 11)
                            {
                                int reportedPing = BitConverter.ToUInt16(buffer, 9);
                                orchestrator.UpdateMobilePing(session.Id, reportedPing);
                            }
                            await session.SendLock.WaitAsync(ctx.RequestAborted);
                            try
                            {
                                if (ws.State == WebSocketState.Open)
                                    await ws.SendAsync(pong, WebSocketMessageType.Binary, true, ctx.RequestAborted);
                            }
                            finally
                            {
                                session.SendLock.Release();
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                orchestrator.UnregisterMobileClient(session.Id);
            }
        });

        // 3. REST APIs
        app.MapGet("/api/state", () => Results.Json(orchestrator.GetSnapshot(), jsonOptions));

        // Cached static SVG QR endpoint (removes ~15 KB base64 bloat from every live WebSocket snapshot!)
        app.MapGet("/api/qr.svg", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Bytes(network.QrSvgUtf8, "image/svg+xml");
        });

        app.MapPost("/api/refresh", () =>
        {
            orchestrator.RefreshHardwareAndSync();
            orchestrator.RefreshBluetoothList();
            return Results.Json(orchestrator.GetSnapshot(), jsonOptions);
        });

        app.MapPost("/api/profile/{profileId}", (string profileId) =>
        {
            orchestrator.SetActiveProfile(profileId);
            return Results.Ok(new { activeProfileId = orchestrator.ActiveProfile.Id });
        });

        app.MapPost("/api/slots/{slotId}/color", (string slotId, ColorUpdateReq req) =>
        {
            orchestrator.SetSlotColor(slotId, req.ColorHex);
            return Results.Ok();
        });

        app.MapPost("/api/slots/{slotId}/color/auto", (string slotId) =>
        {
            orchestrator.ClearSlotManualColor(slotId);
            return Results.Ok();
        });

        app.MapPost("/api/slots/reset-colors", () =>
        {
            orchestrator.ResetAllColorsToPs4Defaults();
            return Results.Ok();
        });

        app.MapPost("/api/slots/swap", (SwapSlotsReq req) =>
        {
            orchestrator.SwapSlots(req.SlotIdA, req.SlotIdB);
            return Results.Ok();
        });

        app.MapPost("/api/slots/{slotId}/identify", async (string slotId) =>
        {
            await orchestrator.IdentifySlotAsync(slotId);
            return Results.Ok();
        });

        app.MapPost("/api/slots/{slotId}/mode", (string slotId, ModeUpdateReq req) =>
        {
            orchestrator.SetMobileVirtualMode(slotId, req.Mode);
            return Results.Ok();
        });

        app.MapPost("/api/slots/{slotId}/clone-compat", (string slotId, ToggleReq req) =>
        {
            orchestrator.ToggleCloneCompat(slotId, req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/slots/{slotId}/kick", (string slotId) =>
        {
            orchestrator.KickMobileClient(slotId);
            return Results.Ok();
        });

        app.MapPost("/api/slots/{slotId}/power-off", (string slotId) =>
        {
            bool ok = orchestrator.PowerOffSlot(slotId);
            return Results.Ok(new { poweredOff = ok });
        });

        app.MapPost("/api/bluetooth/power-off-all", () =>
        {
            int count = orchestrator.PowerOffAllWirelessDs4();
            return Results.Ok(new { count });
        });

        app.MapPost("/api/bluetooth/refresh", () =>
        {
            orchestrator.RefreshBluetoothList();
            return Results.Json(btService.GetPairedDevices(orchestrator.LiveBluetoothDs4Count), jsonOptions);
        });

        app.MapPost("/api/bluetooth/purge-stale", async () =>
        {
            int count = await btService.PurgeStaleDs4PairingsAsync(orchestrator.LiveBluetoothDs4Count, forceForgetAllNonLive: true);
            orchestrator.RefreshBluetoothList();
            return Results.Ok(new { removed = count });
        });

        app.MapPost("/api/bluetooth/repair-pair", async (CancellationToken ct) =>
        {
            var (pairedCount, summary) = await btService.ScanAndRepairPairDs4Async(
                purgeStaleFirst: true,
                liveHidBtCount: orchestrator.LiveBluetoothDs4Count,
                forceForgetGhosts: true,
                liveHidBtMacs: orchestrator.LiveBluetoothDs4Macs,
                checkHidMounted: orchestrator.CheckBtHidMounted,
                scanSeconds: 25,
                ct: ct);
            orchestrator.RefreshBluetoothList();
            await Task.Delay(500, ct);
            orchestrator.RefreshHardwareAndSync(forceHidScan: true);
            return Results.Ok(new { pairedCount, summary });
        });

        app.MapPost("/api/bluetooth/scan-stop", () =>
        {
            btService.StopScanMode();
            return Results.Ok();
        });

        app.MapPost("/api/bluetooth/forget", async (MacReq req) =>
        {
            bool ok = await btService.ForgetDeviceAsync(req.Address);
            orchestrator.RefreshBluetoothList();
            return Results.Ok(new { removed = ok });
        });

        app.MapPost("/api/bluetooth/disconnect", (MacReq req) =>
        {
            bool ok = btService.CleanDisconnectDevice(req.Address);
            orchestrator.RefreshBluetoothList();
            return Results.Ok(new { disconnected = ok });
        });

        app.MapPost("/api/settings/auto-repair", (ToggleReq req) =>
        {
            orchestrator.SetAutoRepairWatcher(req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/settings/lightbar-sync", (ToggleReq req) =>
        {
            orchestrator.SetAutoLightbarSync(req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/settings/game-mode", (ToggleReq req) =>
        {
            orchestrator.SetGameMode(req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/settings/auto-profile", (ToggleReq req) =>
        {
            orchestrator.SetAutoProfileMode(req.Enabled);
            return Results.Ok();
        });

        // WebRTC Unordered/Unreliable UDP DataChannel SDP signaling (zero TCP head-of-line blocking!)
        app.MapPost("/api/webrtc/offer/{sessionId}", async (string sessionId, HttpContext ctx, WebRtcOfferReq req, CancellationToken ct) =>
        {
            string? pin = ctx.Request.Query["pin"].FirstOrDefault();
            if (!network.ValidatePin(pin))
                return Results.Unauthorized();
            if (!orchestrator.HasMobileSession(sessionId))
                return Results.NotFound(new { error = "Mobile session not found." });

            var (answerSdp, err) = await webrtc.HandleOfferAsync(
                sessionId,
                req.Sdp,
                frame => orchestrator.HandleMobileInput(sessionId, frame),
                ping => orchestrator.UpdateMobilePing(sessionId, ping),
                isUdp => orchestrator.SetMobileUdpActive(sessionId, isUdp),
                ct);

            if (answerSdp is null)
                return Results.BadRequest(new { error = err ?? "Failed to create WebRTC answer." });

            return Results.Ok(new { type = "answer", sdp = answerSdp });
        });

        // 1-Click Wired USB Android Phone Mode (~1ms via adb reverse) + Official Google ADB Auto-Downloader
        app.MapPost("/api/usb/adb-reverse", async (CancellationToken ct) =>
        {
            var status = await adbUsb.SetupUsbReverseAsync(ct);
            return Results.Json(status, jsonOptions);
        });

        app.MapPost("/api/usb/adb-download", async (CancellationToken ct) =>
        {
            var status = await adbUsb.DownloadAndInstallAdbAsync(ct);
            ScheduleDashboardBroadcast();
            return Results.Json(status, jsonOptions);
        });

        app.MapPost("/api/settings/audio-chimes", (ToggleReq req) =>
        {
            orchestrator.SetAudioChimesEnabled(req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/settings/notifications", (ToggleReq req) =>
        {
            orchestrator.SetWindowsNotificationsEnabled(req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/settings/zero-output-bt", (ToggleReq req) =>
        {
            orchestrator.SetZeroOutputBtMode(req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/settings/auto-gamemode", (ToggleReq req) =>
        {
            orchestrator.SetAutoGameModeOnLaunch(req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/settings/preplug-slots", (CountReq req) =>
        {
            orchestrator.SyncPrePluggedSlots(req.Count, orchestrator.ActiveProfile.MobileVirtualTarget);
            return Results.Ok();
        });

        app.MapPost("/api/settings/bt-poll-rate", (CountReq req) =>
        {
            orchestrator.SetBtPollInterval(req.Count);
            return Results.Ok();
        });

        app.MapPost("/api/settings/pin-required", (ToggleReq req) =>
        {
            orchestrator.SetPinRequired(req.Enabled);
            return Results.Ok();
        });

        app.MapPost("/api/settings/rotate-pin", () =>
        {
            network.RotatePin();
            logger.Info("Security", $"Rotated mobile join PIN to {network.SessionPin}.");
            ScheduleDashboardBroadcast();
            return Results.Ok(new { sessionPin = network.SessionPin, padUrl = network.PadUrl });
        });

        app.MapPost("/api/settings/lock-slots", (ToggleReq req) =>
        {
            orchestrator.SlotsLocked = req.Enabled;
            logger.Info("Security", req.Enabled ? "Locked controller slots (no new phones can join)." : "Unlocked controller slots.");
            ScheduleDashboardBroadcast();
            return Results.Ok();
        });

        app.MapPost("/api/vigem/retry", () =>
        {
            bool ok = vigem.TryInitialize();
            ScheduleDashboardBroadcast();
            return Results.Ok(new { available = ok, error = vigem.LastError });
        });

        if (headless)
        {
            app.Run();
            return;
        }

        // Start Kestrel + hardware services in background, then launch native Windows WebView2 Desktop App!
        app.StartAsync().GetAwaiter().GetResult();

        ApplicationConfiguration.Initialize();
        using var mainForm = new DesktopShellForm($"http://127.0.0.1:{port}", btService, orchestrator, startInTray);
        Application.Run(mainForm);

        // Clean shutdown when user clicks "Quit PadSync Hub" from tray menu
        app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

record ColorUpdateReq(string ColorHex);
record SwapSlotsReq(string SlotIdA, string SlotIdB);
record ModeUpdateReq(VirtualTargetMode Mode);
record ToggleReq(bool Enabled);
record CountReq(int Count);
record MacReq(string Address);
record WebRtcOfferReq(string Sdp);
