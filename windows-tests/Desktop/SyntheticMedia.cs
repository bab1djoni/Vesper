using System;
using System.IO;
using System.Text;

namespace Vesper.DesktopSmoke;

/// <summary>Creates a deterministic local media fixture without ffmpeg or any network access.</summary>
internal static class SyntheticMedia
{
    public static void WriteToneWav(string path, double seconds, double frequencyHz, int sampleRate = 44100, short channels = 1)
    {
        if (seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));

        int sampleCount = (int)Math.Round(seconds * sampleRate);
        const int bytesPerSample = 2;
        int blockAlign = channels * bytesPerSample;
        int dataSize = sampleCount * blockAlign;
        int byteRate = sampleRate * blockAlign;

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataSize);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);              // PCM
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write((short)blockAlign);
        writer.Write((short)(bytesPerSample * 8));
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataSize);

        for (int i = 0; i < sampleCount; i++)
        {
            double t = i / (double)sampleRate;
            double fade = Math.Min(1.0, Math.Min(t / 0.02, (seconds - t) / 0.02));
            if (fade < 0) fade = 0;
            short sample = (short)Math.Round(Math.Sin(2 * Math.PI * frequencyHz * t) * 0.25 * fade * short.MaxValue);
            for (int c = 0; c < channels; c++)
                writer.Write(sample);
        }
    }
}
