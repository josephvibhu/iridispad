using System.Buffers.Binary;

namespace PadSync.Hub.Models;

[Flags]
public enum PadButtons : ushort
{
    None         = 0,
    South        = 1 << 0,  // Cross / A
    East         = 1 << 1,  // Circle / B
    West         = 1 << 2,  // Square / X
    North        = 1 << 3,  // Triangle / Y
    LeftBumper   = 1 << 4,  // L1 / LB
    RightBumper  = 1 << 5,  // R1 / RB
    LeftStick    = 1 << 6,  // L3 / LS
    RightStick   = 1 << 7,  // R3 / RS
    Select       = 1 << 8,  // Share / Back
    Start        = 1 << 9,  // Options / Start
    Guide        = 1 << 10, // PS / Guide
    DpadUp       = 1 << 11,
    DpadDown     = 1 << 12,
    DpadLeft     = 1 << 13,
    DpadRight    = 1 << 14,
    Touchpad     = 1 << 15  // PS4 Touchpad click
}

public readonly record struct PadInputFrame(
    PadButtons Buttons,
    short LeftX,
    short LeftY,
    short RightX,
    short RightY,
    byte LeftTrigger,
    byte RightTrigger,
    byte Flags,
    ushort Sequence)
{
    public const int PacketLength = 16;
    public const byte TypeInput = 0x01;
    public const byte TypePing = 0x02;

    public static bool TryParse(ReadOnlySpan<byte> data, out PadInputFrame frame)
    {
        if (data.Length < PacketLength || data[0] != TypeInput)
        {
            frame = default;
            return false;
        }

        frame = new PadInputFrame(
            Buttons: (PadButtons)BinaryPrimitives.ReadUInt16LittleEndian(data[1..3]),
            LeftX: BinaryPrimitives.ReadInt16LittleEndian(data[3..5]),
            LeftY: BinaryPrimitives.ReadInt16LittleEndian(data[5..7]),
            RightX: BinaryPrimitives.ReadInt16LittleEndian(data[7..9]),
            RightY: BinaryPrimitives.ReadInt16LittleEndian(data[9..11]),
            LeftTrigger: data[11],
            RightTrigger: data[12],
            Flags: data[13],
            Sequence: BinaryPrimitives.ReadUInt16LittleEndian(data[14..16]));
        return true;
    }
}

public static class PadFeedbackPacket
{
    public const int FeedbackLength = 10;
    public const byte TypeFeedback = 0x10;
    public const byte TypePong = 0x11;

    public static byte[] CreateFeedback(
        byte slotNumber,
        RgbColor color,
        byte smallMotor,
        byte largeMotor,
        byte flashOn,
        byte flashOff,
        bool isGameDrivenColor,
        VirtualTargetMode targetMode)
    {
        byte modeFlags = 0;
        if (isGameDrivenColor) modeFlags |= 1 << 0;
        if (targetMode == VirtualTargetMode.DualShock4) modeFlags |= 1 << 1;
        else modeFlags |= 1 << 2;

        return
        [
            TypeFeedback,
            slotNumber,
            color.R,
            color.G,
            color.B,
            smallMotor,
            largeMotor,
            flashOn,
            flashOff,
            modeFlags
        ];
    }

    public static byte[] CreatePong(ReadOnlySpan<byte> clientTimestampBytes)
    {
        var buf = new byte[9];
        buf[0] = TypePong;
        int copyLen = Math.Min(8, clientTimestampBytes.Length);
        clientTimestampBytes[..copyLen].CopyTo(buf.AsSpan(1));
        return buf;
    }
}
