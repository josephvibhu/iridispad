using System.Runtime.InteropServices;

namespace PadSync.Hub.Services;

/// <summary>
/// Lightweight native XInput 1.4 monitor so PadSync knows how many physical
/// Xbox / XInput controllers are connected alongside PS4 controllers.
/// </summary>
public sealed class XInputMonitorService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint dwPacketNumber;
        public XInputGamepad Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(uint dwUserIndex, out XInputState pState);

    private const uint ErrorSuccess = 0;

    /// <summary>
    /// Returns the XInput user indices (0..3) currently reporting connected.
    /// </summary>
    public List<int> GetConnectedIndices()
    {
        var connected = new List<int>(4);
        try
        {
            for (uint i = 0; i < 4; i++)
            {
                if (XInputGetState(i, out _) == ErrorSuccess)
                {
                    connected.Add((int)i);
                }
            }
        }
        catch
        {
            // xinput1_4.dll unavailable on exotic environments
        }
        return connected;
    }
}
