using System;
using System.IO;
using System.Text;

namespace Vesper.DesktopSmoke;

/// <summary>Creates a deterministic local media fixture without ffmpeg or any network access.</summary>
internal static class SyntheticMedia
{
    public static void WriteSilentWav(string path, double seconds, int sampleRate = 44100, short channels = 1)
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

        writer.Write(new byte[dataSize]);
    }
}
