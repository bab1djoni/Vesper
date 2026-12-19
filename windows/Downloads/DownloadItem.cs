using System.ComponentModel;
using System.Globalization;
using System.Windows.Threading;

namespace Vesper;

internal enum DownloadState
{
    Preparing,
    Waiting,
    Downloading,
    Finalizing,
    Completed,
    Canceled,
    Failed,
}

/// <summary>Строка списка загрузок. Поля можно обновлять из фонового потока, уведомления уходят в UI-поток.</summary>
internal sealed class DownloadItem : INotifyPropertyChanged
{
    private static readonly string[] FullPropertySet =
    {
        nameof(State), nameof(StatusText), nameof(BytesReceived), nameof(TotalBytes), nameof(IsIndeterminate),
        nameof(ProgressPercent), nameof(FilePath), nameof(IsActive), nameof(IsCompleted), nameof(CanReveal),
        nameof(IsFailed), nameof(ToolTipText),
    };

    private readonly object sync = new();
    private readonly Dispatcher? dispatcher;
    private DownloadState state = DownloadState.Preparing;
    private string statusText;
    private long bytesReceived;
    private long totalBytes;
    private double progressPercent;
    private bool isIndeterminate = true;
    private string filePath = string.Empty;
    private int acceptProgress = 1;

    internal DownloadItem(Dispatcher? dispatcher, string title, string subtitle)
    {
        this.dispatcher = dispatcher;
        Title = title ?? string.Empty;
        Subtitle = subtitle ?? string.Empty;
        statusText = "Подготовка загрузки…";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; }
    public string Subtitle { get; }

    internal Action? CancelRequest { get; set; }

    public DownloadState State
    {
        get { lock (sync) return state; }
    }

    public string StatusText
    {
        get { lock (sync) return statusText; }
    }

    public long BytesReceived
    {
        get { lock (sync) return bytesReceived; }
    }

    public long TotalBytes
    {
        get { lock (sync) return totalBytes; }
    }

    public double ProgressPercent
    {
        get { lock (sync) return progressPercent; }
    }

    public bool IsIndeterminate
    {
        get { lock (sync) return isIndeterminate; }
    }

    public string FilePath
    {
        get { lock (sync) return filePath; }
    }

    public bool IsActive
    {
        get
        {
            lock (sync)
                return state is DownloadState.Preparing or DownloadState.Waiting or DownloadState.Downloading or DownloadState.Finalizing;
        }
    }

    public bool IsCompleted
    {
        get { lock (sync) return state == DownloadState.Completed; }
    }

    public bool CanReveal
    {
        get
        {
            lock (sync)
                return state == DownloadState.Completed && filePath.Length > 0;
        }
    }

    public bool IsFailed
    {
        get { lock (sync) return state == DownloadState.Failed; }
    }

    public string ToolTipText
    {
        get
        {
            lock (sync)
            {
                if (filePath.Length > 0) return Title + "\n" + Subtitle + "\n" + filePath;
                return Title + "\n" + Subtitle;
            }
        }
    }

    internal void RequestCancel()
    {
        try
        {
            CancelRequest?.Invoke();
        }
        catch (Exception)
        {
            // Отмена уже завершённой задачи безопасна.
        }
    }

    internal void SetPreparing(string status) => SetActiveState(DownloadState.Preparing, status, indeterminate: true);

    internal void SetWaiting(string status) => SetActiveState(DownloadState.Waiting, status, indeterminate: true);

    private System.Text.Json.JsonElement Transition(DownloadState next, long received = 0, long total = 0)
        => PlaybackCore.Call(new
        {
            op = "downloads.transition", state = state.ToString(), next = next.ToString(), received, total
        });

    private bool CanTransition(DownloadState next) => Transition(next).GetProperty("accepted").GetBoolean();

    internal void SetFinalizing(bool indeterminate)
    {
        bool changed;
        lock (sync)
        {
            if (!CanTransition(DownloadState.Finalizing)) return;
            changed = state != DownloadState.Finalizing || statusText != "Сохранение файла…" || isIndeterminate != indeterminate;
            state = DownloadState.Finalizing;
            statusText = "Сохранение файла…";
            isIndeterminate = indeterminate;
            filePath = string.Empty;
            if (!indeterminate) progressPercent = 100d;
        }
        if (changed) Raise(FullPropertySet);
    }

    private void SetActiveState(DownloadState newState, string status, bool indeterminate)
    {
        string safeStatus = string.IsNullOrWhiteSpace(status) ? "Подготовка загрузки…" : status;
        lock (sync)
        {
            if (!CanTransition(newState)) return;
            if (state == newState && statusText == safeStatus && isIndeterminate == indeterminate && filePath.Length == 0)
                return;
            state = newState;
            statusText = safeStatus;
            isIndeterminate = indeterminate;
            filePath = string.Empty;
            bytesReceived = 0;
            totalBytes = 0;
            progressPercent = 0d;
        }
        Raise(FullPropertySet);
    }

    internal void SetDownloading(long received, long total)
    {
        if (Volatile.Read(ref acceptProgress) == 0) return;
        lock (sync)
        {
            var update = Transition(DownloadState.Downloading, received, total);
            if (!update.GetProperty("accepted").GetBoolean()) return;
            long safeReceived = update.GetProperty("received").GetInt64();
            long safeTotal = update.GetProperty("total").GetInt64();
            bool unknown = safeTotal <= 0;
            double percent = update.GetProperty("percent").GetDouble();
            string text;
            if (unknown)
            {
                text = "Загрузка… " + DownloadFiles.FormatSize(safeReceived);
            }
            else
            {
                int whole = (int)Math.Floor(percent);
                text = "Загрузка… " + whole.ToString(CultureInfo.InvariantCulture) + "% · " +
                       DownloadFiles.FormatSize(safeReceived) + " из " + DownloadFiles.FormatSize(safeTotal);
            }
            if (state == DownloadState.Downloading && bytesReceived == safeReceived && totalBytes == safeTotal &&
                statusText == text && isIndeterminate == unknown && progressPercent == percent)
                return;
            state = DownloadState.Downloading;
            bytesReceived = safeReceived;
            totalBytes = safeTotal;
            isIndeterminate = unknown;
            progressPercent = percent;
            statusText = text;
            filePath = string.Empty;
        }
        Raise(FullPropertySet);
    }

    internal void SetCompleted(string path, long size)
    {
        Interlocked.Exchange(ref acceptProgress, 0);
        long safeSize = Math.Max(0, size);
        lock (sync)
        {
            if (!CanTransition(DownloadState.Completed)) return;
            state = DownloadState.Completed;
            filePath = path ?? string.Empty;
            bytesReceived = safeSize;
            totalBytes = safeSize;
            progressPercent = 100d;
            isIndeterminate = false;
            statusText = "Готово · " + DownloadFiles.FormatSize(safeSize);
        }
        Raise(FullPropertySet);
    }

    internal void SetCanceled()
    {
        Interlocked.Exchange(ref acceptProgress, 0);
        lock (sync)
        {
            if (!CanTransition(DownloadState.Canceled)) return;
            state = DownloadState.Canceled;
            statusText = "Отменено";
            isIndeterminate = false;
            filePath = string.Empty;
        }
        Raise(FullPropertySet);
    }

    internal void SetFailed(string message)
    {
        Interlocked.Exchange(ref acceptProgress, 0);
        string safe = CleanMessage(message, "Не удалось загрузить видео");
        lock (sync)
        {
            if (!CanTransition(DownloadState.Failed)) return;
            state = DownloadState.Failed;
            statusText = "Ошибка: " + safe;
            isIndeterminate = false;
            filePath = string.Empty;
        }
        Raise(FullPropertySet);
    }

    private static string CleanMessage(string? message, string fallback)
    {
        if (string.IsNullOrWhiteSpace(message)) return fallback;
        var builder = new System.Text.StringBuilder(message.Length);
        foreach (char c in message.Trim())
        {
            if (char.IsControl(c))
            {
                if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
                continue;
            }
            builder.Append(c);
        }
        string text = builder.ToString().Trim();
        if (text.Length == 0) return fallback;
        if (text.Length > 220) text = text[..220].TrimEnd() + "…";
        return text;
    }

    private void Raise(string[] names)
    {
        Dispatcher? d = dispatcher;
        if (d is null || d.CheckAccess())
        {
            Notify(names);
            return;
        }
        try
        {
            if (d.HasShutdownStarted || d.HasShutdownFinished) return;
            d.BeginInvoke(new Action(() => Notify(names)));
        }
        catch (Exception)
        {
            // Окно уже закрывается: данные строки всё равно обновлены.
        }
    }

    private void Notify(string[] names)
    {
        PropertyChangedEventHandler? handler = PropertyChanged;
        if (handler is null) return;
        foreach (string name in names)
            handler(this, new PropertyChangedEventArgs(name));
    }
}
