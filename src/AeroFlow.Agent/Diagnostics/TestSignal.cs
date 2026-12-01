namespace AeroFlow.Agent.Diagnostics;

/// <summary>
/// A short two-tone chime for the sound check, built in code so the release archive
/// carries no audio file: 16-bit PCM mono WAV.
/// </summary>
public static class TestSignal
{
    private const int SampleRate = 22050;
    private const double Volume = 0.3;

    public static byte[] Wav()
    {
        var samples = new List<short>();
        AddTone(samples, frequency: 880, seconds: 0.35);
        AddTone(samples, frequency: 660, seconds: 0.6);

        var dataSize = samples.Count * sizeof(short);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);                       // fmt chunk size
        writer.Write((short)1);                 // PCM
        writer.Write((short)1);                 // mono
        writer.Write(SampleRate);
        writer.Write(SampleRate * sizeof(short)); // byte rate
        writer.Write((short)sizeof(short));     // block align
        writer.Write((short)16);                // bits per sample
        writer.Write("data"u8);
        writer.Write(dataSize);
        foreach (var sample in samples)
        {
            writer.Write(sample);
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>10 ms attack and a linear fade-out, so the tone starts and ends without a click.</summary>
    private static void AddTone(List<short> samples, double frequency, double seconds)
    {
        var count = (int)(SampleRate * seconds);
        for (var i = 0; i < count; i++)
        {
            var envelope = Math.Min(1.0, i / (SampleRate * 0.01)) * (1.0 - (double)i / count);
            samples.Add((short)(Math.Sin(2 * Math.PI * frequency * i / SampleRate) * envelope * Volume * short.MaxValue));
        }
    }
}
