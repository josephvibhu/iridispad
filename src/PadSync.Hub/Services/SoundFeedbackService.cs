using System.Media;

namespace PadSync.Hub.Services;

/// <summary>
/// Generates pleasant, zero-dependency synthesized PCM WAV audio chimes in memory
/// for PS4 auto-pair confirmation, mobile join, and low-battery warnings.
/// </summary>
public sealed class SoundFeedbackService
{
    private readonly byte[] _pairChimeWav;
    private readonly byte[] _mobileJoinWav;
    private readonly byte[] _lowBatteryWav;

    public bool Enabled { get; set; } = true;

    public SoundFeedbackService()
    {
        // PlayStation-inspired soft rising harmonic triad (C5 -> E5 -> G5)
        _pairChimeWav = BuildChordSequenceWav([(523.25, 85, 0.24), (659.25, 85, 0.24), (783.99, 170, 0.28)]);
        // Crisp two-tone pop for mobile join (G5 -> C6)
        _mobileJoinWav = BuildChordSequenceWav([(783.99, 75, 0.20), (1046.50, 140, 0.22)]);
        // Soft descending warning for low battery (E4 -> C4)
        _lowBatteryWav = BuildChordSequenceWav([(329.63, 130, 0.22), (261.63, 210, 0.24)]);
    }

    public void PlayPairConfirmed() => PlayAsync(_pairChimeWav);
    public void PlayMobileJoined() => PlayAsync(_mobileJoinWav);
    public void PlayLowBattery() => PlayAsync(_lowBatteryWav);

    private void PlayAsync(byte[] wavBytes)
    {
        if (!Enabled) return;
        _ = Task.Run(() =>
        {
            try
            {
                using var ms = new MemoryStream(wavBytes, writable: false);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch { }
        });
    }

    private static byte[] BuildChordSequenceWav((double FreqHz, int DurationMs, double Gain)[] notes)
    {
        const int sampleRate = 22050;
        var samples = new List<short>();

        foreach (var (freq, durMs, gain) in notes)
        {
            int count = sampleRate * durMs / 1000;
            int attack = Math.Max(1, sampleRate * 8 / 1000);
            int release = Math.Max(1, sampleRate * 35 / 1000);

            for (int i = 0; i < count; i++)
            {
                double env = 1.0;
                if (i < attack) env = i / (double)attack;
                else if (i > count - release) env = (count - i) / (double)release;

                double t = i / (double)sampleRate;
                // Fundamental + gentle 2nd harmonic for warm chime tone
                double wave = Math.Sin(2.0 * Math.PI * freq * t) * 0.78 +
                              Math.Sin(2.0 * Math.PI * (freq * 2.0) * t) * 0.22;
                double val = wave * env * gain;
                samples.Add((short)Math.Clamp(val * short.MaxValue, short.MinValue, short.MaxValue));
            }
        }

        int dataBytes = samples.Count * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        // Standard 16-bit mono PCM WAV header
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);               // PCM chunk size
        bw.Write((short)1);         // AudioFormat = PCM
        bw.Write((short)1);         // Channels = 1
        bw.Write(sampleRate);       // SampleRate
        bw.Write(sampleRate * 2);   // ByteRate
        bw.Write((short)2);         // BlockAlign
        bw.Write((short)16);        // BitsPerSample
        bw.Write("data"u8);
        bw.Write(dataBytes);
        foreach (short s in samples) bw.Write(s);

        return ms.ToArray();
    }
}
