namespace Vesper;

internal sealed class RewindStore : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<long, (long Start, int Length)> index = new();
    private readonly Queue<long> order = new();
    private readonly int capacity;
    private FileStream? file;
    private long cursor;

    internal static int Budget()
    {
        try
        {
            long free = new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!).AvailableFreeSpace;
            return PlaybackCore.Call(new { op = "downloads.cache", free }).GetProperty("capacity").GetInt32();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return 0; }
    }

    internal RewindStore(int limit = int.MaxValue)
    {
        try
        {
            string temp = Path.GetTempPath();
            capacity = Math.Min(limit, Budget());
            if (capacity <= 0) return;
            file = new FileStream(Path.Combine(temp, "vesper-" + Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
                FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    internal int Capacity => capacity;
    internal bool Available => file != null;

    internal int ReadSlice(long key, int offset, Span<byte> destination)
    {
        lock (gate)
        {
            if (file == null || !index.TryGetValue(key, out var slot) || offset >= slot.Length) return 0;
            int count = Math.Min(destination.Length, slot.Length - offset);
            try
            {
                file.Position = slot.Start % capacity + offset;
                file.ReadExactly(destination[..count]);
                return count;
            }
            catch (IOException) { Dispose(); return 0; }
        }
    }

    internal byte[]? Read(long key)
    {
        lock (gate)
        {
            if (file == null || !index.TryGetValue(key, out var slot)) return null;
            var data = new byte[slot.Length];
            return ReadSlice(key, 0, data) == data.Length ? data : null;
        }
    }

    internal void Write(long key, ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            if (file == null || data.IsEmpty || data.Length > capacity || index.ContainsKey(key)) return;
            var slot = PlaybackCore.Call(new { op = "downloads.slot", cursor, capacity, size = data.Length });
            cursor = slot.GetProperty("start").GetInt64();
            long evictBefore = slot.GetProperty("evictBefore").GetInt64();
            while (order.TryPeek(out long oldest) && index[oldest].Start < evictBefore)
                index.Remove(order.Dequeue());
            try
            {
                file.Position = cursor % capacity;
                file.Write(data);
                index.Add(key, (cursor, data.Length));
                order.Enqueue(key);
                cursor += data.Length;
            }
            catch (IOException) { Dispose(); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            try { file?.Dispose(); } catch (IOException) { }
            file = null;
            index.Clear();
            order.Clear();
        }
    }
}
