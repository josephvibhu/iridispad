using System.Collections.Concurrent;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.DualShock4;
using Nefarius.ViGEm.Client.Targets.Xbox360;
using PadSync.Hub.Models;

namespace PadSync.Hub.Services;

public sealed record VirtualFeedbackEvent(
    string SlotId,
    byte SmallMotor,
    byte LargeMotor,
    RgbColor? LightbarColor);

/// <summary>
/// High-efficiency ViGEmBus bridge with frame deduplication, delta button updates,
/// stuck-input watchdog reset, and live input Hz tracking.
/// </summary>
public sealed class ViGEmBridgeService : IDisposable
{
    private readonly HubLoggerService _logger;
    private readonly object _initLock = new();
    private ViGEmClient? _client;
    private readonly ConcurrentDictionary<string, VirtualPadHandle> _handles = new();

    public bool IsAvailable { get; private set; }
    public string? LastError { get; private set; }
    public int ActiveXbox360Count => _handles.Values.Count(h => h.Mode == VirtualTargetMode.Xbox360);
    public int ActiveDs4Count => _handles.Values.Count(h => h.Mode == VirtualTargetMode.DualShock4);

    public event Action<VirtualFeedbackEvent>? OnFeedbackReceived;

    public ViGEmBridgeService(HubLoggerService logger)
    {
        _logger = logger;
        TryInitialize();
    }

    public bool TryInitialize()
    {
        lock (_initLock)
        {
            if (_client is not null && IsAvailable) return true;
            try
            {
                _client = new ViGEmClient();
                IsAvailable = true;
                LastError = null;
                _logger.Success("ViGEmBus", "Connected to Nefarius ViGEmBus kernel driver.");
                return true;
            }
            catch (Exception ex)
            {
                IsAvailable = false;
                LastError = $"ViGEmBus driver not detected ({ex.Message}). Install ViGEmBus to enable virtual mobile controllers.";
                _logger.Warn("ViGEmBus", LastError);
                return false;
            }
        }
    }

    public bool EnsureVirtualController(string slotId, VirtualTargetMode mode)
    {
        if (!IsAvailable && !TryInitialize()) return false;

        if (_handles.TryGetValue(slotId, out var existing))
        {
            if (existing.Mode == mode) return true;
            RemoveVirtualController(slotId);
        }

        try
        {
            VirtualPadHandle handle;
            if (mode == VirtualTargetMode.DualShock4)
            {
                var ds4 = _client!.CreateDualShock4Controller();
                ds4.AutoSubmitReport = false;
#pragma warning disable CS0618
                ds4.FeedbackReceived += (_, e) =>
                {
                    RgbColor? color = null;
                    if (e.LightbarColor is not null)
                    {
                        color = new RgbColor(
                            e.LightbarColor.Red,
                            e.LightbarColor.Green,
                            e.LightbarColor.Blue);
                    }
                    OnFeedbackReceived?.Invoke(new VirtualFeedbackEvent(
                        slotId, e.SmallMotor, e.LargeMotor, color));
                };
#pragma warning restore CS0618
                ds4.Connect();
                // Immediately send clean neutral report so Windows & games register the controller on frame 0
                ApplyDualShock4(ds4, new PadInputFrame(PadButtons.None, 0, 0, 0, 0, 0, 0, 0, 0), true);
                handle = new VirtualPadHandle(slotId, mode, null, ds4);
            }
            else
            {
                var x360 = _client!.CreateXbox360Controller();
                x360.AutoSubmitReport = false;
                x360.FeedbackReceived += (_, e) =>
                {
                    OnFeedbackReceived?.Invoke(new VirtualFeedbackEvent(
                        slotId, e.SmallMotor, e.LargeMotor, null));
                };
                x360.Connect();
                // Immediately send clean neutral report so XInput games (FC 26) recognize the pad cleanly at boot
                ApplyXbox360(x360, new PadInputFrame(PadButtons.None, 0, 0, 0, 0, 0, 0, 0, 0), true);
                handle = new VirtualPadHandle(slotId, mode, x360, null);
            }

            _handles[slotId] = handle;
            _logger.Success("ViGEmBus", $"Plugged in virtual {mode} controller for slot {slotId}.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("ViGEmBus", $"Failed to plug in virtual {mode} for {slotId}: {ex.Message}");
            return false;
        }
    }

    public void SubmitInput(string slotId, in PadInputFrame frame)
    {
        if (!_handles.TryGetValue(slotId, out var handle)) return;

        // Drop stale/out-of-order packets (essential for unordered WebRTC UDP DataChannels!)
        if (frame.Sequence != 0 && handle.HasSequence)
        {
            short delta = (short)(frame.Sequence - handle.LastSequence);
            if (delta <= 0)
            {
                handle.DroppedOutOfOrderCount++;
                return;
            }
            if (delta > 1 && delta < 30)
            {
                handle.DroppedOutOfOrderCount += (delta - 1);
            }
        }
        if (frame.Sequence != 0)
        {
            handle.LastSequence = frame.Sequence;
            handle.HasSequence = true;
        }

        handle.RecordPacket();

        // Dedupe identical states to eliminate redundant kernel ViGEm IOCTLs
        if (handle.HasLastFrame &&
            handle.LastFrame.Buttons == frame.Buttons &&
            handle.LastFrame.LeftX == frame.LeftX &&
            handle.LastFrame.LeftY == frame.LeftY &&
            handle.LastFrame.RightX == frame.RightX &&
            handle.LastFrame.RightY == frame.RightY &&
            handle.LastFrame.LeftTrigger == frame.LeftTrigger &&
            handle.LastFrame.RightTrigger == frame.RightTrigger)
        {
            return;
        }

        bool buttonsChanged = !handle.HasLastFrame || handle.LastFrame.Buttons != frame.Buttons;
        handle.LastFrame = frame;
        handle.HasLastFrame = true;

        try
        {
            if (handle.Xbox360 is not null)
            {
                ApplyXbox360(handle.Xbox360, frame, buttonsChanged);
            }
            else if (handle.Ds4 is not null)
            {
                ApplyDualShock4(handle.Ds4, frame, buttonsChanged);
            }
        }
        catch
        {
            // Ignore transient submission errors on disconnect
        }
    }

    /// <summary>
    /// Instantly zeroes all inputs on a virtual pad (prevents stuck sprint/direction if Wi-Fi drops).
    /// </summary>
    public void ResetToNeutral(string slotId)
    {
        if (_handles.TryGetValue(slotId, out var handle))
            handle.HasSequence = false;
        var neutral = new PadInputFrame(PadButtons.None, 0, 0, 0, 0, 0, 0, 0, 0);
        SubmitInput(slotId, neutral);
    }

    public int GetInputRateHz(string slotId)
    {
        return _handles.TryGetValue(slotId, out var handle) ? handle.GetRateHz() : 0;
    }

    public long GetDroppedPacketCount(string slotId)
    {
        return _handles.TryGetValue(slotId, out var handle) ? handle.DroppedOutOfOrderCount : 0;
    }

    public void RemoveVirtualController(string slotId)
    {
        if (_handles.TryRemove(slotId, out var handle))
        {
            try
            {
                // Send neutral report before unplugging so games never observe stuck buttons on removal
                var neutral = new PadInputFrame(PadButtons.None, 0, 0, 0, 0, 0, 0, 0, 0);
                if (handle.Xbox360 is not null) ApplyXbox360(handle.Xbox360, neutral, true);
                else if (handle.Ds4 is not null) ApplyDualShock4(handle.Ds4, neutral, true);
            }
            catch { }

            handle.Dispose();
            _logger.Info("ViGEmBus", $"Unplugged virtual {handle.Mode} controller for slot {slotId}.");
        }
    }

    private static void ApplyXbox360(IXbox360Controller c, in PadInputFrame f, bool buttonsChanged)
    {
        if (buttonsChanged)
        {
            var b = f.Buttons;
            c.SetButtonState(Xbox360Button.A, b.HasFlag(PadButtons.South));
            c.SetButtonState(Xbox360Button.B, b.HasFlag(PadButtons.East));
            c.SetButtonState(Xbox360Button.X, b.HasFlag(PadButtons.West));
            c.SetButtonState(Xbox360Button.Y, b.HasFlag(PadButtons.North));
            c.SetButtonState(Xbox360Button.LeftShoulder, b.HasFlag(PadButtons.LeftBumper));
            c.SetButtonState(Xbox360Button.RightShoulder, b.HasFlag(PadButtons.RightBumper));
            c.SetButtonState(Xbox360Button.LeftThumb, b.HasFlag(PadButtons.LeftStick));
            c.SetButtonState(Xbox360Button.RightThumb, b.HasFlag(PadButtons.RightStick));
            c.SetButtonState(Xbox360Button.Back, b.HasFlag(PadButtons.Select) || b.HasFlag(PadButtons.Touchpad));
            c.SetButtonState(Xbox360Button.Start, b.HasFlag(PadButtons.Start));
            c.SetButtonState(Xbox360Button.Guide, b.HasFlag(PadButtons.Guide));
            c.SetButtonState(Xbox360Button.Up, b.HasFlag(PadButtons.DpadUp));
            c.SetButtonState(Xbox360Button.Down, b.HasFlag(PadButtons.DpadDown));
            c.SetButtonState(Xbox360Button.Left, b.HasFlag(PadButtons.DpadLeft));
            c.SetButtonState(Xbox360Button.Right, b.HasFlag(PadButtons.DpadRight));
        }

        c.SetAxisValue(Xbox360Axis.LeftThumbX, f.LeftX);
        c.SetAxisValue(Xbox360Axis.LeftThumbY, InvertAxis(f.LeftY));
        c.SetAxisValue(Xbox360Axis.RightThumbX, f.RightX);
        c.SetAxisValue(Xbox360Axis.RightThumbY, InvertAxis(f.RightY));

        c.SetSliderValue(Xbox360Slider.LeftTrigger, f.LeftTrigger);
        c.SetSliderValue(Xbox360Slider.RightTrigger, f.RightTrigger);
        c.SubmitReport();
    }

    private static void ApplyDualShock4(IDualShock4Controller c, in PadInputFrame f, bool buttonsChanged)
    {
        if (buttonsChanged)
        {
            var b = f.Buttons;
            c.SetButtonState(DualShock4Button.Cross, b.HasFlag(PadButtons.South));
            c.SetButtonState(DualShock4Button.Circle, b.HasFlag(PadButtons.East));
            c.SetButtonState(DualShock4Button.Square, b.HasFlag(PadButtons.West));
            c.SetButtonState(DualShock4Button.Triangle, b.HasFlag(PadButtons.North));
            c.SetButtonState(DualShock4Button.ShoulderLeft, b.HasFlag(PadButtons.LeftBumper));
            c.SetButtonState(DualShock4Button.ShoulderRight, b.HasFlag(PadButtons.RightBumper));
            c.SetButtonState(DualShock4Button.ThumbLeft, b.HasFlag(PadButtons.LeftStick));
            c.SetButtonState(DualShock4Button.ThumbRight, b.HasFlag(PadButtons.RightStick));
            c.SetButtonState(DualShock4Button.Share, b.HasFlag(PadButtons.Select));
            c.SetButtonState(DualShock4Button.Options, b.HasFlag(PadButtons.Start));
            c.SetButtonState(DualShock4SpecialButton.Ps, b.HasFlag(PadButtons.Guide));
            c.SetButtonState(DualShock4SpecialButton.Touchpad, b.HasFlag(PadButtons.Touchpad));
            c.SetDPadDirection(MapDpad(b));
        }

        c.SetButtonState(DualShock4Button.TriggerLeft, f.LeftTrigger > 20);
        c.SetButtonState(DualShock4Button.TriggerRight, f.RightTrigger > 20);
        c.SetAxisValue(DualShock4Axis.LeftThumbX, ShortToByteAxis(f.LeftX));
        c.SetAxisValue(DualShock4Axis.LeftThumbY, ShortToByteAxis(f.LeftY));
        c.SetAxisValue(DualShock4Axis.RightThumbX, ShortToByteAxis(f.RightX));
        c.SetAxisValue(DualShock4Axis.RightThumbY, ShortToByteAxis(f.RightY));

        c.SetSliderValue(DualShock4Slider.LeftTrigger, f.LeftTrigger);
        c.SetSliderValue(DualShock4Slider.RightTrigger, f.RightTrigger);
        c.SubmitReport();
    }

    private static short InvertAxis(short v) => v == short.MinValue ? short.MaxValue : (short)-v;

    private static byte ShortToByteAxis(short v)
    {
        int shifted = ((int)v + 32768) >> 8;
        return (byte)Math.Clamp(shifted, 0, 255);
    }

    private static DualShock4DPadDirection MapDpad(PadButtons b)
    {
        bool u = b.HasFlag(PadButtons.DpadUp);
        bool d = b.HasFlag(PadButtons.DpadDown);
        bool l = b.HasFlag(PadButtons.DpadLeft);
        bool r = b.HasFlag(PadButtons.DpadRight);

        if (u && r) return DualShock4DPadDirection.Northeast;
        if (u && l) return DualShock4DPadDirection.Northwest;
        if (d && r) return DualShock4DPadDirection.Southeast;
        if (d && l) return DualShock4DPadDirection.Southwest;
        if (u) return DualShock4DPadDirection.North;
        if (d) return DualShock4DPadDirection.South;
        if (l) return DualShock4DPadDirection.West;
        if (r) return DualShock4DPadDirection.East;
        return DualShock4DPadDirection.None;
    }

    public void Dispose()
    {
        foreach (var key in _handles.Keys.ToList())
        {
            RemoveVirtualController(key);
        }
        _client?.Dispose();
        _client = null;
    }

    private sealed class VirtualPadHandle(
        string slotId,
        VirtualTargetMode mode,
        IXbox360Controller? xbox360,
        IDualShock4Controller? ds4) : IDisposable
    {
        private int _windowPackets;
        private int _lastRateHz;
        private long _windowStartTick = Environment.TickCount64;

        public string SlotId { get; } = slotId;
        public VirtualTargetMode Mode { get; } = mode;
        public IXbox360Controller? Xbox360 { get; } = xbox360;
        public IDualShock4Controller? Ds4 { get; } = ds4;
        public bool HasLastFrame { get; set; }
        public PadInputFrame LastFrame { get; set; }
        public bool HasSequence { get; set; }
        public ushort LastSequence { get; set; }
        public long DroppedOutOfOrderCount { get; set; }

        public void RecordPacket()
        {
            long now = Environment.TickCount64;
            long elapsed = now - _windowStartTick;
            if (elapsed >= 1000)
            {
                _lastRateHz = (int)Math.Round(_windowPackets * 1000.0 / Math.Max(1, elapsed));
                _windowPackets = 1;
                _windowStartTick = now;
            }
            else
            {
                _windowPackets++;
            }
        }

        public int GetRateHz()
        {
            long elapsed = Environment.TickCount64 - _windowStartTick;
            if (elapsed > 2000) return 0;
            return _lastRateHz;
        }

        public void Dispose()
        {
            try { Xbox360?.Disconnect(); } catch { }
            try { Ds4?.Disconnect(); } catch { }
        }
    }
}
