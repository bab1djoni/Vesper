namespace Vesper;

internal sealed class SegmentedTsValidator
{
    private const int PacketSize = 188;
    private readonly int _expectedSegments;
    private readonly byte[] _packet = new byte[PacketSize];
    private int _packetFill;
    private int _segmentBytes;
    private int _segmentIndex = -1;
    private bool _patSeen;
    private bool _pmtSeen;
    private int? _pmtPid;
    private readonly Dictionary<int, byte> _streamTypes = new();
    private readonly List<HashSet<int>> _segmentPids = new();
    private readonly List<HashSet<int>> _segmentPesPids = new();
    private HashSet<int>? _currentPids;
    private HashSet<int>? _currentPesPids;

    internal SegmentedTsValidator(int expectedSegments)
    {
        if (expectedSegments <= 0) throw new ArgumentOutOfRangeException(nameof(expectedSegments));
        _expectedSegments = expectedSegments;
    }

    internal void BeginSegment(int index)
    {
        if (index != _segmentIndex + 1) throw new InvalidOperationException("Segments must be sequential");
        if (_currentPids != null) throw new InvalidOperationException("Previous segment is still open");
        _segmentIndex = index;
        _segmentBytes = 0;
        _packetFill = 0;
        _currentPids = new HashSet<int>();
        _currentPesPids = new HashSet<int>();
    }

    internal void Feed(ReadOnlySpan<byte> data)
    {
        if (_currentPids == null) throw new InvalidOperationException("No open segment");
        _segmentBytes += data.Length;
        int offset = 0;
        if (_packetFill > 0)
        {
            int take = Math.Min(PacketSize - _packetFill, data.Length);
            data[..take].CopyTo(_packet.AsSpan(_packetFill));
            _packetFill += take;
            offset += take;
            if (_packetFill == PacketSize)
            {
                ProcessPacket(_packet);
                _packetFill = 0;
            }
        }
        while (offset + PacketSize <= data.Length)
        {
            ProcessPacket(data.Slice(offset, PacketSize));
            offset += PacketSize;
        }
        int remaining = data.Length - offset;
        if (remaining > 0)
        {
            data[offset..].CopyTo(_packet.AsSpan(_packetFill));
            _packetFill += remaining;
        }
    }

    internal void EndSegment()
    {
        if (_currentPids == null) throw new InvalidOperationException("No open segment");
        if (_packetFill != 0) throw new IOException("Truncated MPEG-TS segment");
        if (_segmentBytes == 0) throw new IOException("Empty MPEG-TS segment");
        if (_segmentBytes % PacketSize != 0) throw new IOException("Truncated MPEG-TS segment");
        if (_currentPids.Count == 0) throw new IOException("Empty MPEG-TS segment");
        _segmentPids.Add(_currentPids);
        _segmentPesPids.Add(_currentPesPids!);
        _currentPids = null;
        _currentPesPids = null;
    }

    internal void EndStream()
    {
        if (_currentPids != null) throw new InvalidOperationException("Last segment is still open");
        if (!_patSeen || !_pmtSeen) throw new IOException("Missing MPEG-TS program tables");
        if (_streamTypes.Count == 0) throw new IOException("Missing MPEG-TS elementary streams");
        int videoPid = -1;
        int audioPid = -1;
        foreach (KeyValuePair<int, byte> pair in _streamTypes)
        {
            if (pair.Value is 0x1B or 0x24) videoPid = pair.Key;
            else if (pair.Value == 0x0F) audioPid = pair.Key;
        }
        if (videoPid < 0) throw new IOException("Missing MPEG-TS video track");
        if (_segmentPids.Count != _expectedSegments) throw new IOException("Missing MPEG-TS segments");

        bool sawAudioPes = false;
        for (int i = 0; i < _segmentPids.Count; i++)
        {
            if (!_segmentPesPids[i].Contains(videoPid))
                throw new IOException("Truncated or empty MPEG-TS segment");
            if (audioPid >= 0 && _segmentPesPids[i].Contains(audioPid)) sawAudioPes = true;
        }
        if (audioPid >= 0 && !sawAudioPes) throw new IOException("MPEG-TS audio track has no data");
    }

    private void ProcessPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length != PacketSize || packet[0] != 0x47)
            throw new IOException("Malformed MPEG-TS segment");
        if ((packet[1] & 0x80) != 0) throw new IOException("Corrupt MPEG-TS segment");
        bool payloadStart = (packet[1] & 0x40) != 0;
        int pid = ((packet[1] & 0x1F) << 8) | packet[2];
        byte control = packet[3];
        if ((control & 0xC0) != 0)
            throw new SegmentedUnsupportedException("Scrambled MPEG-TS is not supported");
        int adaptation = (control >> 4) & 0x03;
        if (adaptation == 0) throw new IOException("Malformed MPEG-TS segment");
        int offset = 4;
        if (adaptation is 2 or 3)
        {
            int adaptationLength = packet[4];
            if (adaptationLength > 183) throw new IOException("Malformed MPEG-TS segment");
            offset = 5 + adaptationLength;
            if (offset > PacketSize) throw new IOException("Malformed MPEG-TS segment");
        }
        if (adaptation == 2) return;
        if (offset >= PacketSize) return;
        ReadOnlySpan<byte> payload = packet[offset..];
        _currentPids!.Add(pid);

        if (pid == 0)
        {
            ParsePat(payload, payloadStart);
            return;
        }
        if (_pmtPid.HasValue && pid == _pmtPid.Value)
        {
            ParsePmt(payload, payloadStart);
            return;
        }
        if (_streamTypes.TryGetValue(pid, out byte streamType))
        {
            if (payloadStart)
            {
                if (payload.Length < 4 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
                    throw new IOException("Malformed MPEG-TS segment");
                byte streamId = payload[3];
                if (streamType is 0x1B or 0x24)
                {
                    if (streamId < 0xE0 || streamId > 0xEF) throw new IOException("Malformed MPEG-TS segment");
                }
                else if (streamType == 0x0F)
                {
                    if (!((streamId >= 0xC0 && streamId <= 0xDF) || streamId == 0xBD))
                        throw new IOException("Malformed MPEG-TS segment");
                }
                _currentPesPids!.Add(pid);
            }
        }
    }

    private void ParsePat(ReadOnlySpan<byte> payload, bool payloadStart)
    {
        if (!payloadStart) return;
        if (payload.Length < 4) throw new IOException("Malformed MPEG-TS segment");
        int pointer = payload[0];
        int start = 1 + pointer;
        if (start + 3 > payload.Length) throw new IOException("Malformed MPEG-TS segment");
        if (payload[start] != 0x00 || (payload[start + 1] & 0x80) == 0)
            throw new IOException("Malformed MPEG-TS segment");
        int sectionLength = ((payload[start + 1] & 0x0F) << 8) | payload[start + 2];
        if (sectionLength < 9) throw new IOException("Malformed MPEG-TS segment");
        int sectionEnd = start + 3 + sectionLength;
        if (sectionEnd > payload.Length) throw new IOException("Malformed MPEG-TS segment");
        int pos = start + 8;
        int tableEnd = sectionEnd - 4;
        if (pos > tableEnd) throw new IOException("Malformed MPEG-TS segment");
        while (pos + 4 <= tableEnd)
        {
            int program = (payload[pos] << 8) | payload[pos + 1];
            int mapPid = ((payload[pos + 2] & 0x1F) << 8) | payload[pos + 3];
            pos += 4;
            if (program == 0) continue;
            if (mapPid == 0 || mapPid == 0x1FFF) throw new IOException("Malformed MPEG-TS segment");
            if (_pmtPid.HasValue && _pmtPid.Value != mapPid)
                throw new SegmentedUnsupportedException("Multiple MPEG-TS programs are not supported");
            _pmtPid = mapPid;
        }
        if (pos != tableEnd) throw new IOException("Malformed MPEG-TS segment");
        _patSeen = true;
    }

    private void ParsePmt(ReadOnlySpan<byte> payload, bool payloadStart)
    {
        if (!payloadStart) return;
        if (payload.Length < 4) throw new IOException("Malformed MPEG-TS segment");
        int pointer = payload[0];
        int start = 1 + pointer;
        if (start + 3 > payload.Length) throw new IOException("Malformed MPEG-TS segment");
        if (payload[start] != 0x02 || (payload[start + 1] & 0x80) == 0)
            throw new IOException("Malformed MPEG-TS segment");
        int sectionLength = ((payload[start + 1] & 0x0F) << 8) | payload[start + 2];
        if (sectionLength < 13) throw new IOException("Malformed MPEG-TS segment");
        int sectionEnd = start + 3 + sectionLength;
        if (sectionEnd > payload.Length) throw new IOException("Malformed MPEG-TS segment");
        int tableEnd = sectionEnd - 4;
        int programInfoLength = ((payload[start + 10] & 0x0F) << 8) | payload[start + 11];
        int pos = start + 12 + programInfoLength;
        if (pos > tableEnd) throw new IOException("Malformed MPEG-TS segment");
        while (pos + 5 <= tableEnd)
        {
            byte streamType = payload[pos];
            int elementaryPid = ((payload[pos + 1] & 0x1F) << 8) | payload[pos + 2];
            int esInfoLength = ((payload[pos + 3] & 0x0F) << 8) | payload[pos + 4];
            pos += 5 + esInfoLength;
            if (pos > tableEnd) throw new IOException("Malformed MPEG-TS segment");
            if (elementaryPid == 0 || elementaryPid == 0x1FFF)
                throw new IOException("Malformed MPEG-TS segment");
            // HLS may carry timed metadata (e.g. ID3) in a separate PES.
            // Track its PID for consistency, but never count it as video or audio.
            if (streamType is not (0x1B or 0x24 or 0x0F or 0x15))
                throw new SegmentedUnsupportedException($"Unsupported MPEG-TS track type 0x{streamType:X2}");
            if (_streamTypes.TryGetValue(elementaryPid, out byte existing))
            {
                if (existing != streamType) throw new IOException("Malformed MPEG-TS segment");
            }
            else
            {
                _streamTypes[elementaryPid] = streamType;
            }
        }
        if (pos != tableEnd) throw new IOException("Malformed MPEG-TS segment");

        int videoCount = 0;
        int audioCount = 0;
        foreach (byte type in _streamTypes.Values)
        {
            if (type is 0x1B or 0x24) videoCount++;
            else if (type == 0x0F) audioCount++;
        }
        if (videoCount != 1 || audioCount > 1)
            throw new SegmentedUnsupportedException("Unsupported MPEG-TS track layout");
        _pmtSeen = true;
    }
}
