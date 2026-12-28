using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using PadSync.Hub.Services;

namespace PadSync.Hub;

/// <summary>
/// Ultra-light native Windows desktop shell hosting the PadSync Dashboard & 4P Test Arena
/// inside Microsoft Edge WebView2 with:
/// - Lazy WebView2 creation (--tray starts with 0 MB Chromium RAM!)
/// - Full WebView2 unload on close-to-tray (0 Chromium processes while EA FC 26 runs!)
/// - Auto-suspend + working-set trim on Minimize or Auto Game Mode
/// - Native Windows 10/11 Notifications (useful events only, Focus Assist friendly)
/// </summary>
public sealed class DesktopShellForm : Form
{
    private readonly string _baseUrl;
    private readonly BluetoothRepairService _bluetooth;
    private readonly SlotOrchestrator _orchestrator;
    private readonly bool _startInTray;
    private readonly NotifyIcon _trayIcon;
    private WebView2? _webView;
    private bool _initializingWebView;
    private bool _forceExit;
    private bool _shownTrayBalloon;
    private bool _isFullscreen;
    private FormWindowState _prevWindowState;
    private FormBorderStyle _prevBorderStyle;
    private string _pendingPath = "/";

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    private const int DwmwaUseImmersiveDarkMode = 20;

    public DesktopShellForm(
        string baseUrl,
        BluetoothRepairService bluetooth,
        SlotOrchestrator orchestrator,
        bool startInTray = false)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _bluetooth = bluetooth;
        _orchestrator = orchestrator;
        _startInTray = startInTray;

        Text = "PadSync Hub — PS4 & Mobile Controller Engine";
        Size = new Size(1340, 860);
        MinimumSize = new Size(920, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(7, 11, 20);
        KeyPreview = true;

        Icon? appIcon = TryLoadAppIcon();
        if (appIcon is not null) Icon = appIcon;

        // System Tray Menu
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Open PadSync Hub", null, (_, _) => RestoreWindow("/"));
        trayMenu.Items.Add("Launch 4P Football Test Arena", null, (_, _) => RestoreWindow("/arena.html"));
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("1-Click Repair & Pair PS4", null, async (_, _) =>
        {
            var (_, summary) = await _bluetooth.ScanAndRepairPairDs4Async(
                purgeStaleFirst: true,
                liveHidBtCount: _orchestrator.LiveBluetoothDs4Count,
                forceForgetGhosts: true);
            ShowWindowsNotification("PadSync PS4 Bluetooth", summary, isWarning: false);
        });
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Quit PadSync Hub", null, (_, _) =>
        {
            _forceExit = true;
            Close();
        });

        _trayIcon = new NotifyIcon
        {
            Text = "PadSync Hub (Ultra-Light)",
            Icon = appIcon ?? SystemIcons.Application,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreWindow();

        _orchestrator.OnGameModeChanged += OnGameModeChanged;
        _orchestrator.OnSystemNotification += ShowWindowsNotification;

        Shown += async (_, _) =>
        {
            if (_startInTray)
            {
                Hide();
                TrimProcessMemory();
            }
            else
            {
                await EnsureWebViewLoadedAsync("/");
            }
        };

        Resize += async (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                await SuspendWebViewAsync();
                TrimProcessMemory();
            }
            else if (Visible)
            {
                ResumeWebView();
            }
        };

        FormClosing += OnShellClosing;
        KeyDown += OnShellKeyDown;
    }

    protected override void SetVisibleCore(bool value)
    {
        // Prevent window flicker when launched with --tray at Windows startup
        if (_startInTray && !IsHandleCreated)
        {
            CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(Handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        }
        catch { }
    }

    private void OnGameModeChanged(bool gameModeEnabled)
    {
        if (IsDisposed) return;
        BeginInvoke(async () =>
        {
            if (gameModeEnabled)
            {
                // Auto-suspend Chromium UI & trim RAM the instant EA FC 26 launches!
                if (!Visible)
                    UnloadWebView();
                else
                    await SuspendWebViewAsync();
                TrimProcessMemory();
            }
            else if (Visible)
            {
                ResumeWebView();
            }
        });
    }

    private void ShowWindowsNotification(string title, string body, bool isWarning)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowWindowsNotification(title, body, isWarning));
            return;
        }
        try
        {
            _trayIcon.ShowBalloonTip(
                timeout: isWarning ? 4500 : 3000,
                tipTitle: title,
                tipText: body,
                tipIcon: isWarning ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        catch { }
    }

    private async Task EnsureWebViewLoadedAsync(string relativePath)
    {
        _pendingPath = relativePath;
        if (_webView?.CoreWebView2 is not null)
        {
            ResumeWebView();
            if (!string.IsNullOrEmpty(relativePath))
                _webView.CoreWebView2.Navigate(_baseUrl + relativePath);
            return;
        }

        if (_initializingWebView) return;
        _initializingWebView = true;

        try
        {
            if (_webView is null)
            {
                _webView = new WebView2
                {
                    Dock = DockStyle.Fill,
                    DefaultBackgroundColor = Color.FromArgb(7, 11, 20)
                };
                Controls.Add(_webView);
            }

            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PadSync",
                "WebView2");
            Directory.CreateDirectory(userDataDir);

            // Lightweight Chromium flags: strip extensions, background sync, auto-updates & extra renderers
            var envOptions = new CoreWebView2EnvironmentOptions(
                additionalBrowserArguments:
                    "--disable-extensions --disable-background-networking --disable-sync " +
                    "--disable-default-apps --disable-component-update --renderer-process-limit=1");

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, envOptions);
            await _webView.EnsureCoreWebView2Async(env);

            var settings = _webView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsStatusBarEnabled = false;
#if DEBUG
            settings.AreDevToolsEnabled = true;
#else
            settings.AreDevToolsEnabled = false;
#endif
            settings.IsZoomControlEnabled = false;

            _webView.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                string uri = args.Uri ?? "";
                if (uri.StartsWith(_baseUrl, StringComparison.OrdinalIgnoreCase))
                {
                    _webView.CoreWebView2.Navigate(uri);
                }
                else if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
                }
            };

            _webView.CoreWebView2.Navigate(_baseUrl + _pendingPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"WebView2 Runtime could not initialize ({ex.Message}).\n\nPadSync Hub is still running at {_baseUrl} — opening in your browser instead.",
                "PadSync Hub",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            try { Process.Start(new ProcessStartInfo(_baseUrl) { UseShellExecute = true }); } catch { }
        }
        finally
        {
            _initializingWebView = false;
        }
    }

    private async Task SuspendWebViewAsync()
    {
        try
        {
            if (_webView?.CoreWebView2 is not null)
                await _webView.CoreWebView2.TrySuspendAsync();
        }
        catch { }
    }

    private void ResumeWebView()
    {
        try { _webView?.CoreWebView2?.Resume(); } catch { }
    }

    /// <summary>
    /// Fully disposes WebView2 Chromium processes when closed to tray (~150 MB RAM + 0% GPU reclaimed!).
    /// Re-creates smoothly in ~150ms whenever the user clicks the tray icon.
    /// </summary>
    private void UnloadWebView()
    {
        if (_webView is null || _initializingWebView) return;
        try
        {
            Controls.Remove(_webView);
            _webView.Dispose();
        }
        catch { }
        finally
        {
            _webView = null;
        }
        TrimProcessMemory();
    }

    private static void TrimProcessMemory()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            EmptyWorkingSet(Process.GetCurrentProcess().Handle);
        }
        catch { }
    }

    private async void RestoreWindow(string? relativePath = null)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => RestoreWindow(relativePath));
            return;
        }

        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();

        await EnsureWebViewLoadedAsync(relativePath ?? "/");
    }

    private void OnShellClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_forceExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            // Fully unload WebView2 Chromium so gaming RAM/GPU usage drops to ~0!
            UnloadWebView();

            if (!_shownTrayBalloon)
            {
                _shownTrayBalloon = true;
                ShowWindowsNotification(
                    "PadSync Hub in Tray (Ultra-Light)",
                    "UI unloaded for 0% GPU & minimal RAM. Controllers stay active! Double-click tray icon to reopen.",
                    isWarning: false);
            }
            return;
        }

        _orchestrator.OnGameModeChanged -= OnGameModeChanged;
        _orchestrator.OnSystemNotification -= ShowWindowsNotification;
        UnloadWebView();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
    }

    private void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Escape && _isFullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _prevWindowState = WindowState;
            _prevBorderStyle = FormBorderStyle;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            FormBorderStyle = _prevBorderStyle;
            WindowState = _prevWindowState;
            _isFullscreen = false;
        }
    }

    private static Icon? TryLoadAppIcon()
    {
        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "padsync.ico");
            if (File.Exists(icoPath)) return new Icon(icoPath);
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch
        {
            return null;
        }
    }
}
