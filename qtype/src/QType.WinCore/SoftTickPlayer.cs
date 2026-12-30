using System.IO;
using System.Media;

namespace QType.WinCore;

// Synthesizes tiny in-memory 44.1 kHz 16-bit PCM WAV micro-sounds at startup so
// Prototype 4 (unknown-word audio cue) sounds like a gentle mechanical key tap
// in headphones rather than a jarring Windows system alert chime, with zero external files.
public static class SoftTickPlayer
{
    private static readonly byte[] UnknownWordWav = BuildDampedDoubleTapWav(
        freq1Hz: 660.0,
        freq2Hz: 485.0,
        tap1Ms: 11.0,
        gapMs: 6.0,
        tap2Ms: 14.0,
        amplitude: 0.19);

    private static readonly byte[] AutoFixPipWav = BuildDampedDoubleTapWav(
        freq1Hz: 820.0,
        freq2Hz: 1090.0,
        tap1Ms: 10.0,
        gapMs: 4.0,
        tap2Ms: 13.0,
        amplitude: 0.12);

    private static long _lastPlayTicks;

    public static void PlayUnknownWordTick(bool force = false) =>
        PlayWavBytes(UnknownWordWav, force);

    public static void PlayAutoFixPip(bool force = false) =>
        PlayWavBytes(AutoFixPipWav, force);

    private static void PlayWavBytes(byte[] wavBytes, bool force)
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastPlayTicks);
        if (!force && now - prev < 85)
            return;
        Interlocked.Exchange(ref _lastPlayTicks, now);

        _ = ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                using var ms = new MemoryStream(wavBytes, writable: false);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch
            {
                // Audio device unavailable or muted; fail silently.
            }
        });
    }

    private static byte[] BuildDampedDoubleTapWav(
        double freq1Hz,
        double freq2Hz,
        double tap1Ms,
        double gapMs,
        double tap2Ms,
        double amplitude)
    {
        const int sampleRate = 44100;
        int n1 = Math.Max(1, (int)(sampleRate * (tap1Ms / 1000.0)));
        int nGap = Math.Max(1, (int)(sampleRate * (gapMs / 1000.0)));
        int n2 = Math.Max(1, (int)(sampleRate * (tap2Ms / 1000.0)));
        int totalSamples = n1 + nGap + n2 + 64;

        var pcm = new short[totalSamples];

        WriteDampedBurst(pcm, 0, n1, sampleRate, freq1Hz, amplitude);
        WriteDampedBurst(pcm, n1 + nGap, n2, sampleRate, freq2Hz, amplitude * 0.88);

        int dataBytes = totalSamples * sizeof(short);
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        // Standard RIFF WAVE PCM header (mono, 16-bit, 44.1 kHz).
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int i = 0; i < totalSamples; i++)
            bw.Write(pcm[i]);

        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteDampedBurst(
        short[] dst,
        int offset,
        int count,
        int sampleRate,
        double freqHz,
        double amplitude)
    {
        int attackSamples = Math.Max(8, count / 9);
        for (int i = 0; i < count && offset + i < dst.Length; i++)
        {
            double t = (double)i / sampleRate;
            double progress = (double)i / count;
            double attack = i < attackSamples ? (double)i / attackSamples : 1.0;
            double decay = Math.Exp(-5.2 * progress);
            // Slight downward pitch glide mimics a dampened mechanical key switch tap.
            double phase = 2.0 * Math.PI * freqHz * (1.0 - 0.12 * progress) * t;
            double wave = Math.Sin(phase) + 0.22 * Math.Sin(2.0 * phase);
            double sample = amplitude * attack * decay * wave;
            int val = (int)Math.Round(Math.Clamp(sample, -0.95, 0.95) * short.MaxValue);
            dst[offset + i] = (short)val;
        }
    }
}
