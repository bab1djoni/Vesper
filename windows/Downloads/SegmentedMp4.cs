using System.Text;

namespace Vesper;

internal sealed class SegmentedMp4Init
{
    internal HashSet<uint> TrackIds { get; } = new();
    internal List<string> Codecs { get; } = new();
    internal int VideoTracks { get; set; }
    internal int AudioTracks { get; set; }
}

internal readonly struct SegmentedBox
{
    internal int Offset { get; }
    internal int Size { get; }
    internal int HeaderSize { get; }
    internal string Type { get; }
    internal int End => Offset + Size;
    internal int PayloadOffset => Offset + HeaderSize;
    internal int PayloadSize => Size - HeaderSize;

    internal SegmentedBox(int offset, int size, int headerSize, string type)
    {
        Offset = offset;
        Size = size;
        HeaderSize = headerSize;
        Type = type;
    }
}

internal static class SegmentedMp4Inspector
{
    private const long MaxMoovBytes = 64L * 1024 * 1024;
    private const int MaxBoxesPerFile = 2_000_000;

    internal static SegmentedMp4Init ParseInit(byte[] data)
    {
        if (data == null || data.Length < 16) throw new IOException("Malformed MP4 init segment");
        SegmentedMp4Init? info = null;
        int ftypCount = 0;
        int moovCount = 0;
        int pos = 0;
        while (pos < data.Length)
        {
            SegmentedBox box = ReadBox(data, pos, data.Length);
            if (pos == 0 && box.Type != "ftyp") throw new IOException("Malformed MP4 init segment");
            switch (box.Type)
            {
                case "ftyp":
                    ftypCount++;
                    if (ftypCount > 1 || pos != 0) throw new IOException("Malformed MP4 init segment");
                    ValidateFtyp(data, box);
                    break;
                case "moov":
                    moovCount++;
                    if (moovCount > 1) throw new IOException("Malformed MP4 init segment");
                    info = ParseMoov(new ReadOnlySpan<byte>(data, box.Offset, box.Size), requireMvex: true);
                    break;
                case "free":
                case "skip":
                case "wide":
                    break;
                default:
                    throw new IOException("Malformed MP4 init segment");
            }
            pos = box.End;
        }
        if (ftypCount != 1 || moovCount != 1 || info == null) throw new IOException("Malformed MP4 init segment");
        return info;
    }

    internal static uint? ValidateFragment(byte[] data, SegmentedMp4Init init, uint? previousSequence)
    {
        if (data == null || data.Length < 16) throw new IOException("Malformed MP4 fragment");
        bool sawMoof = false;
        bool sawMdat = false;
        int pos = 0;
        while (pos < data.Length)
        {
            SegmentedBox box = ReadBox(data, pos, data.Length);
            switch (box.Type)
            {
                case "styp":
                    ValidateBrandBox(data, box, "Malformed MP4 fragment");
                    break;
                case "sidx":
                    if (box.PayloadSize < 12) throw new IOException("Malformed MP4 fragment");
                    break;
                case "moof":
                    sawMoof = true;
                    previousSequence = ParseMoof(data, box, init, previousSequence);
                    break;
                case "mdat":
                    if (box.PayloadSize <= 0) throw new IOException("Malformed MP4 fragment");
                    sawMdat = true;
                    break;
                case "free":
                case "skip":
                case "emsg":
                case "prft":
                    break;
                default:
                    throw new IOException("Malformed or unsupported MP4 fragment");
            }
            pos = box.End;
        }
        if (!sawMoof || !sawMdat) throw new IOException("Malformed MP4 fragment");
        return previousSequence;
    }

    internal static void ValidateFile(string path, bool requireFragmented)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.SequentialScan);
        long fileLength = stream.Length;
        if (fileLength < 16) throw new IOException("Malformed MP4 output");
        long pos = 0;
        int boxCount = 0;
        int ftypCount = 0;
        int moovCount = 0;
        int moofCount = 0;
        int mdatCount = 0;
        long mdatPayload = 0;
        byte[] header = new byte[16];
        while (pos < fileLength)
        {
            if (++boxCount > MaxBoxesPerFile) throw new IOException("Malformed MP4 output");
            if (fileLength - pos < 8) throw new IOException("Malformed MP4 output");
            stream.Position = pos;
            ReadExactly(stream, header, 8);
            uint size32 = ReadUInt32(header, 0);
            string type = Encoding.ASCII.GetString(header, 4, 4);
            int headerSize = 8;
            long size;
            if (size32 == 1)
            {
                if (fileLength - pos < 16) throw new IOException("Malformed MP4 output");
                ReadExactly(stream, header.AsSpan(8, 8), 8);
                ulong largeSize = ReadUInt64(header, 8);
                if (largeSize > long.MaxValue) throw new IOException("Malformed MP4 output");
                size = (long)largeSize;
                headerSize = 16;
                if (size < 16) throw new IOException("Malformed MP4 output");
            }
            else if (size32 == 0)
            {
                size = fileLength - pos;
            }
            else
            {
                size = size32;
                if (size < 8) throw new IOException("Malformed MP4 output");
            }
            if (size > fileLength - pos) throw new IOException("Malformed MP4 output");
            if (pos == 0 && type != "ftyp") throw new IOException("Malformed MP4 output");

            switch (type)
            {
                case "ftyp":
                    ftypCount++;
                    if (ftypCount > 1 || pos != 0 || size - headerSize < 8 || size - headerSize > 4096)
                        throw new IOException("Malformed MP4 output");
                    {
                        byte[] ftyp = new byte[(int)size];
                        stream.Position = pos;
                        ReadExactly(stream, ftyp, ftyp.Length);
                        SegmentedBox fb = ReadBox(ftyp, 0, ftyp.Length);
                        ValidateFtyp(ftyp, fb);
                    }
                    break;
                case "moov":
                    moovCount++;
                    if (moovCount > 1 || size - headerSize > MaxMoovBytes) throw new IOException("Malformed MP4 output");
                    {
                        byte[] moov = new byte[(int)size];
                        stream.Position = pos;
                        ReadExactly(stream, moov, moov.Length);
                        ParseMoov(new ReadOnlySpan<byte>(moov), requireMvex: requireFragmented);
                    }
                    break;
                case "mdat":
                    mdatCount++;
                    mdatPayload += size - headerSize;
                    break;
                case "moof":
                    moofCount++;
                    break;
                case "styp":
                case "sidx":
                case "free":
                case "skip":
                case "wide":
                case "emsg":
                case "prft":
                case "mfra":
                case "uuid":
                    break;
                default:
                    throw new IOException("Malformed or unsupported MP4 output");
            }
            pos += size;
        }
        if (ftypCount != 1 || moovCount != 1 || mdatCount < 1 || mdatPayload <= 0)
            throw new IOException("Malformed MP4 output");
        if (requireFragmented && moofCount < 1) throw new IOException("Malformed fragmented MP4 output");
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int count)
    {
        ReadExactly(stream, buffer.AsSpan(0, count), count);
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = stream.Read(buffer[read..count]);
            if (n <= 0) throw new IOException("Malformed MP4 output");
            read += n;
        }
    }

    private static uint? ParseMoof(byte[] data, SegmentedBox moof, SegmentedMp4Init init, uint? previousSequence)
    {
        int pos = moof.PayloadOffset;
        int end = moof.End;
        bool sawMfhd = false;
        bool sawTraf = false;
        while (pos < end)
        {
            SegmentedBox box = ReadBox(data, pos, end);
            switch (box.Type)
            {
                case "mfhd":
                    if (sawMfhd || box.PayloadSize < 8) throw new IOException("Malformed MP4 fragment");
                    {
                        int p = box.PayloadOffset;
                        if (data[p] != 0) throw new IOException("Malformed MP4 fragment");
                        uint sequence = ReadUInt32(data, p + 4);
                        if (previousSequence.HasValue && unchecked(previousSequence.Value + 1) != sequence)
                            throw new IOException("HLS fragments are out of sequence");
                        previousSequence = sequence;
                        sawMfhd = true;
                    }
                    break;
                case "traf":
                    sawTraf = true;
                    ParseTraf(data, box, init);
                    break;
                case "pssh":
                case "senc":
                case "saiz":
                case "saio":
                case "tenc":
                case "encv":
                case "enca":
                    throw new IOException("Encrypted MP4 is not supported");
                case "free":
                case "skip":
                case "meta":
                    break;
                default:
                    throw new IOException("Malformed MP4 fragment");
            }
            pos = box.End;
        }
        if (!sawMfhd || !sawTraf) throw new IOException("Malformed MP4 fragment");
        return previousSequence;
    }

    private static void ParseTraf(byte[] data, SegmentedBox traf, SegmentedMp4Init init)
    {
        int pos = traf.PayloadOffset;
        int end = traf.End;
        bool sawTfhd = false;
        long samples = 0;
        while (pos < end)
        {
            SegmentedBox box = ReadBox(data, pos, end);
            switch (box.Type)
            {
                case "tfhd":
                    if (box.PayloadSize < 8) throw new IOException("Malformed MP4 fragment");
                    {
                        int p = box.PayloadOffset;
                        uint trackId = ReadUInt32(data, p + 4);
                        if (!init.TrackIds.Contains(trackId)) throw new IOException("Malformed MP4 fragment");
                        sawTfhd = true;
                    }
                    break;
                case "tfdt":
                    if (box.PayloadSize < 8) throw new IOException("Malformed MP4 fragment");
                    {
                        int p = box.PayloadOffset;
                        int version = data[p];
                        if (version == 0 && box.PayloadSize < 8) throw new IOException("Malformed MP4 fragment");
                        if (version == 1 && box.PayloadSize < 12) throw new IOException("Malformed MP4 fragment");
                        if (version > 1) throw new IOException("Malformed MP4 fragment");
                    }
                    break;
                case "trun":
                    if (box.PayloadSize < 8) throw new IOException("Malformed MP4 fragment");
                    {
                        int p = box.PayloadOffset;
                        uint sampleCount = ReadUInt32(data, p + 4);
                        if (sampleCount == 0) throw new IOException("Malformed MP4 fragment");
                        samples += sampleCount;
                    }
                    break;
                case "senc":
                case "saiz":
                case "saio":
                case "pssh":
                case "tenc":
                case "encv":
                case "enca":
                    throw new IOException("Encrypted MP4 is not supported");
                case "sdtp":
                case "sbgp":
                case "subs":
                case "sgpd":
                case "free":
                case "skip":
                    break;
                default:
                    throw new IOException("Malformed MP4 fragment");
            }
            pos = box.End;
        }
        if (!sawTfhd || samples <= 0) throw new IOException("Malformed MP4 fragment");
    }

    private static void ValidateFtyp(byte[] data, SegmentedBox box)
    {
        if (box.Type != "ftyp" || box.PayloadSize < 8 || (box.PayloadSize - 8) % 4 != 0 || box.PayloadSize > 4096)
            throw new IOException("Malformed MP4 file type box");
        int p = box.PayloadOffset;
        int end = box.End;
        for (int i = p; i < end; i += 4)
        {
            if (i == p + 4) continue; // minor_version
            for (int j = 0; j < 4; j++)
            {
                byte ch = data[i + j];
                if (ch < 0x20 || ch > 0x7E) throw new IOException("Malformed MP4 file type box");
            }
        }
    }

    private static void ValidateBrandBox(byte[] data, SegmentedBox box, string error)
    {
        if (box.PayloadSize < 8 || (box.PayloadSize - 8) % 4 != 0 || box.PayloadSize > 4096)
            throw new IOException(error);
        int p = box.PayloadOffset;
        int end = box.End;
        for (int i = p; i < end; i++)
        {
            if (i == p + 4 || i == p + 5 || i == p + 6 || i == p + 7) continue;
            byte ch = data[i];
            if (ch < 0x20 || ch > 0x7E) throw new IOException(error);
        }
    }

    private static SegmentedMp4Init ParseMoov(ReadOnlySpan<byte> moov, bool requireMvex)
    {
        SegmentedBox root = ReadBox(moov, 0, moov.Length);
        if (root.Type != "moov" || root.End != moov.Length) throw new IOException("Malformed MP4 movie box");
        SegmentedMp4Init info = new();
        bool hasMvhd = false;
        bool hasMvex = false;
        int pos = root.PayloadOffset;
        while (pos < root.End)
        {
            SegmentedBox box = ReadBox(moov, pos, root.End);
            switch (box.Type)
            {
                case "mvhd":
                    hasMvhd = true;
                    break;
                case "mvex":
                    hasMvex = true;
                    ValidateMvex(moov, box);
                    break;
                case "trak":
                    ParseTrak(moov, box, info);
                    break;
                case "pssh":
                case "senc":
                case "tenc":
                case "encv":
                case "enca":
                    throw new IOException("Encrypted MP4 is not supported");
                case "free":
                case "skip":
                case "udta":
                case "meta":
                case "iods":
                    break;
                default:
                    throw new IOException("Malformed or unsupported MP4 movie box");
            }
            pos = box.End;
        }
        if (!hasMvhd) throw new IOException("Malformed MP4 movie box");
        if (requireMvex && !hasMvex) throw new IOException("MP4 init segment is missing movie extends box");
        if (info.VideoTracks != 1) throw new IOException("MP4 must contain exactly one video track");
        if (info.AudioTracks > 1) throw new IOException("MP4 contains unsupported audio tracks");
        if (info.Codecs.Count != info.VideoTracks + info.AudioTracks)
            throw new IOException("Malformed MP4 track layout");
        return info;
    }

    private static void ValidateMvex(ReadOnlySpan<byte> data, SegmentedBox mvex)
    {
        int pos = mvex.PayloadOffset;
        int trex = 0;
        while (pos < mvex.End)
        {
            SegmentedBox box = ReadBox(data, pos, mvex.End);
            if (box.Type == "trex")
            {
                if (box.PayloadSize < 24) throw new IOException("Malformed MP4 movie extends box");
                trex++;
            }
            else if (box.Type is not ("mehd" or "free" or "skip"))
            {
                throw new IOException("Malformed MP4 movie extends box");
            }
            pos = box.End;
        }
        if (trex < 1) throw new IOException("Malformed MP4 movie extends box");
    }

    private static void ParseTrak(ReadOnlySpan<byte> data, SegmentedBox trak, SegmentedMp4Init info)
    {
        bool hasTkhd = false;
        uint trackId = 0;
        bool hasMdia = false;
        string handler = string.Empty;
        string? codec = null;
        bool mdiaVideo = false;
        int pos = trak.PayloadOffset;
        while (pos < trak.End)
        {
            SegmentedBox box = ReadBox(data, pos, trak.End);
            switch (box.Type)
            {
                case "tkhd":
                    if (hasTkhd || box.PayloadSize < 16) throw new IOException("Malformed MP4 track box");
                    {
                        int p = box.PayloadOffset;
                        int version = data[p];
                        int offset;
                        if (version == 0)
                        {
                            if (box.PayloadSize < 16) throw new IOException("Malformed MP4 track box");
                            offset = p + 12;
                        }
                        else if (version == 1)
                        {
                            if (box.PayloadSize < 24) throw new IOException("Malformed MP4 track box");
                            offset = p + 20;
                        }
                        else
                        {
                            throw new IOException("Malformed MP4 track box");
                        }
                        trackId = ReadUInt32(data, offset);
                        if (trackId == 0 || !info.TrackIds.Add(trackId))
                            throw new IOException("Malformed MP4 track box");
                        hasTkhd = true;
                    }
                    break;
                case "mdia":
                    if (hasMdia) throw new IOException("Malformed MP4 track box");
                    hasMdia = true;
                    ParseMdia(data, box, out handler, out codec, out mdiaVideo, info);
                    break;
                case "pssh":
                case "senc":
                case "tenc":
                case "encv":
                case "enca":
                    throw new IOException("Encrypted MP4 is not supported");
                case "edts":
                case "udta":
                case "meta":
                case "free":
                case "skip":
                case "tref":
                    break;
                default:
                    throw new IOException("Malformed or unsupported MP4 track box");
            }
            pos = box.End;
        }
        if (!hasTkhd || !hasMdia || codec == null) throw new IOException("Malformed MP4 track box");
        if (handler == "vide")
        {
            if (!mdiaVideo) throw new IOException("Malformed MP4 track box");
            info.VideoTracks++;
            info.Codecs.Add(codec);
        }
        else if (handler == "soun")
        {
            info.AudioTracks++;
            info.Codecs.Add(codec);
        }
        else
        {
            throw new IOException("Unsupported MP4 track type");
        }
    }

    private static void ParseMdia(ReadOnlySpan<byte> data, SegmentedBox mdia, out string handler, out string? codec,
        out bool isVideo, SegmentedMp4Init info)
    {
        handler = string.Empty;
        codec = null;
        isVideo = false;
        bool hasHdlr = false;
        bool hasMinf = false;
        int pos = mdia.PayloadOffset;
        while (pos < mdia.End)
        {
            SegmentedBox box = ReadBox(data, pos, mdia.End);
            switch (box.Type)
            {
                case "hdlr":
                    if (hasHdlr || box.PayloadSize < 12) throw new IOException("Malformed MP4 media box");
                    {
                        int p = box.PayloadOffset;
                        for (int i = 8; i < 12; i++)
                        {
                            byte ch = data[p + i];
                            if (ch < 0x20 || ch > 0x7E) throw new IOException("Malformed MP4 media box");
                        }
                        handler = Encoding.ASCII.GetString(data.Slice(p + 8, 4).ToArray());
                        hasHdlr = true;
                    }
                    break;
                case "minf":
                    if (hasMinf) throw new IOException("Malformed MP4 media box");
                    hasMinf = true;
                    ParseMinf(data, box, handler, out codec, out isVideo, info);
                    break;
                case "mdhd":
                case "elng":
                case "free":
                case "skip":
                    break;
                default:
                    throw new IOException("Malformed or unsupported MP4 media box");
            }
            pos = box.End;
        }
        if (!hasHdlr || !hasMinf) throw new IOException("Malformed MP4 media box");
    }

    private static void ParseMinf(ReadOnlySpan<byte> data, SegmentedBox minf, string handler, out string? codec,
        out bool isVideo, SegmentedMp4Init info)
    {
        codec = null;
        isVideo = false;
        bool hasStbl = false;
        int pos = minf.PayloadOffset;
        while (pos < minf.End)
        {
            SegmentedBox box = ReadBox(data, pos, minf.End);
            switch (box.Type)
            {
                case "stbl":
                    if (hasStbl) throw new IOException("Malformed MP4 media information box");
                    hasStbl = true;
                    ParseStbl(data, box, handler, out codec, out isVideo, info);
                    break;
                case "vmhd":
                case "smhd":
                case "hmhd":
                case "nmhd":
                case "sthd":
                case "dinf":
                case "free":
                case "skip":
                    break;
                default:
                    throw new IOException("Malformed or unsupported MP4 media information box");
            }
            pos = box.End;
        }
        if (!hasStbl) throw new IOException("Malformed MP4 media information box");
    }

    private static void ParseStbl(ReadOnlySpan<byte> data, SegmentedBox stbl, string handler, out string? codec,
        out bool isVideo, SegmentedMp4Init info)
    {
        codec = null;
        isVideo = false;
        bool hasStsd = false;
        int pos = stbl.PayloadOffset;
        while (pos < stbl.End)
        {
            SegmentedBox box = ReadBox(data, pos, stbl.End);
            if (box.Type == "stsd")
            {
                if (hasStsd) throw new IOException("Malformed MP4 sample table box");
                hasStsd = true;
                ParseStsd(data, box, handler, out codec, out isVideo, info);
            }
            else if (box.Type is "stts" or "stsc" or "stsz" or "stco" or "co64" or "stss" or "ctts" or
                     "sdtp" or "sgpd" or "sbgp" or "subs" or "free" or "skip")
            {
            }
            else
            {
                throw new IOException("Malformed or unsupported MP4 sample table box");
            }
            pos = box.End;
        }
        if (!hasStsd || codec == null) throw new IOException("Malformed MP4 sample table box");
    }

    private static void ParseStsd(ReadOnlySpan<byte> data, SegmentedBox stsd, string handler, out string? codec,
        out bool isVideo, SegmentedMp4Init info)
    {
        codec = null;
        isVideo = false;
        if (stsd.PayloadSize < 8) throw new IOException("Malformed MP4 sample description box");
        int p = stsd.PayloadOffset;
        ReadOnlySpan<byte> payload = data.Slice(p, stsd.PayloadSize);
        if (payload[0] != 0) throw new IOException("Malformed MP4 sample description box");
        uint entryCount = ReadUInt32(payload, 4);
        if (entryCount == 0 || entryCount > 4) throw new IOException("Malformed MP4 sample description box");
        int pos = p + 8;
        int entries = 0;
        while (pos < stsd.End)
        {
            SegmentedBox entry = ReadBox(data, pos, stsd.End);
            entries++;
            if (entries > entryCount) throw new IOException("Malformed MP4 sample description box");
            string format = entry.Type;
            if (format is "encv" or "enca") throw new IOException("Encrypted MP4 is not supported");
            if (handler == "vide")
            {
                if (format is not ("avc1" or "avc3" or "hvc1" or "hev1"))
                    throw new IOException("Unsupported MP4 video codec");
                if (codec == null) { codec = format; isVideo = true; }
                else if (codec != format) throw new IOException("Unsupported MP4 video codec");
            }
            else if (handler == "soun")
            {
                if (format != "mp4a") throw new IOException("Unsupported MP4 audio codec");
                if (codec == null) codec = format;
                else if (codec != format) throw new IOException("Unsupported MP4 audio codec");
            }
            else
            {
                throw new IOException("Unsupported MP4 track type");
            }
            pos = entry.End;
        }
        if (entries != entryCount || codec == null) throw new IOException("Malformed MP4 sample description box");
    }

    private static SegmentedBox ReadBox(ReadOnlySpan<byte> data, int offset, int end)
    {
        if (offset < 0 || end > data.Length || end - offset < 8) throw new IOException("Malformed MP4 box");
        uint size32 = ReadUInt32(data, offset);
        string type = Encoding.ASCII.GetString(data.Slice(offset + 4, 4));
        int headerSize = 8;
        long size;
        if (size32 == 1)
        {
            if (end - offset < 16) throw new IOException("Malformed MP4 box");
            ulong large = ReadUInt64(data, offset + 8);
            if (large > int.MaxValue || large < 16) throw new IOException("Malformed MP4 box");
            size = (long)large;
            headerSize = 16;
        }
        else if (size32 == 0)
        {
            size = end - offset;
        }
        else
        {
            size = size32;
            if (size < 8) throw new IOException("Malformed MP4 box");
        }
        if (size > end - offset) throw new IOException("Malformed MP4 box");
        return new SegmentedBox(offset, (int)size, headerSize, type);
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length) throw new IOException("Malformed MP4 box");
        return (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]);
    }

    private static ulong ReadUInt64(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset + 8 > data.Length) throw new IOException("Malformed MP4 box");
        return ((ulong)data[offset] << 56) | ((ulong)data[offset + 1] << 48) | ((ulong)data[offset + 2] << 40) |
               ((ulong)data[offset + 3] << 32) | ((ulong)data[offset + 4] << 24) |
               ((ulong)data[offset + 5] << 16) | ((ulong)data[offset + 6] << 8) | data[offset + 7];
    }

    private static uint ReadUInt32(byte[] data, int offset) => ReadUInt32(new ReadOnlySpan<byte>(data), offset);
    private static ulong ReadUInt64(byte[] data, int offset) => ReadUInt64(new ReadOnlySpan<byte>(data), offset);
}
