using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Vesper;

// Each lease owns the pipes exclusively. Only a fully drained reply can be recycled.
internal sealed class EngineWorker : IDisposable
{
    private static readonly List<EngineWorker> Idle = [];
    private readonly string mode;
    private readonly string? cache;
    internal Process Child { get; }
    internal bool Complete { private get; set; }

    private EngineWorker(string mode, string? cache, Process? child)
    {
        this.mode = mode;
        this.cache = cache;
        if (child != null) { Child = child; return; }
        string name = OperatingSystem.IsWindows() ? "vesper-engine.exe" : "vesper-engine";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name), mode)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false)
        };
        if (cache == null) start.Environment.Remove("VESPER_CATALOG_CACHE");
        else start.Environment["VESPER_CATALOG_CACHE"] = cache;
        Child = Process.Start(start) ?? throw new IOException("Не удалось запустить движок");
    }

    internal static EngineWorker Rent(string mode = "session-v1", string? cache = null)
    {
        lock (Idle)
        {
            while (Idle.Find(w => w.mode == mode && w.cache == cache) is { } worker)
            {
                Idle.Remove(worker);
                if (!worker.Child.HasExited) return new(mode, cache, worker.Child);
                worker.Child.Dispose();
            }
        }
        return new(mode, cache, null);
    }

    internal async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, uint id = 0)
    {
        if (data.Length > 16 << 20) throw new InvalidDataException();
        var input = Child.StandardInput.BaseStream;
        byte[] header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, id);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), data.Length);
        await input.WriteAsync(header, token).ConfigureAwait(false);
        await input.WriteAsync(data, token).ConfigureAwait(false);
        await input.FlushAsync(token).ConfigureAwait(false);
    }

    internal void Stop()
    {
        try { if (!Child.HasExited) Child.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    public void Dispose()
    {
        lock (Idle)
        {
            if (Complete && Idle.Count < 4 && !Child.HasExited)
            {
                Idle.Add(this);
                _ = ExpireAsync();
                return;
            }
        }
        Stop();
        Child.Dispose();
    }

#if VESPER_QA
    internal static void StopIdleSessionsForTests()
    {
        lock (Idle)
        {
            foreach (var worker in Idle.Where(w => w.mode == "session-v1").ToArray())
            {
                Idle.Remove(worker);
                worker.Stop();
                worker.Child.WaitForExit(3000);
                worker.Child.Dispose();
            }
        }
    }
#endif

    private async Task ExpireAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        lock (Idle) { if (!Idle.Remove(this)) return; }
        Stop();
        Child.Dispose();
    }
}
