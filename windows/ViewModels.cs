using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Vesper;

internal abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

internal static partial class UiText
{
    public static string Kind(Film film) =>
        film.Anime ? "Аниме" : film.Series ? "Сериал" : "Фильм";

    public static string Title(Film film) =>
        string.IsNullOrWhiteSpace(film.Title) ? "Без названия" : film.Title.Trim();

    public static string Poster(Film film) =>
        string.IsNullOrWhiteSpace(film.Poster) ? string.Empty : film.Poster.Trim();

    public static string WideImage(Film film)
    {
        if (!string.IsNullOrWhiteSpace(film.Backdrop))
            return film.Backdrop.Trim();
        return Poster(film);
    }

    public static string FormatTime(double milliseconds)
    {
        if (double.IsNaN(milliseconds) || double.IsInfinity(milliseconds) || milliseconds <= 0)
            return "0:00";

        var totalSeconds = (long)Math.Floor(milliseconds / 1000d);
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds % 3600 / 60;
        var seconds = totalSeconds % 60;
        return hours > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", hours, minutes, seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", minutes, seconds);
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 0)
            return string.Empty;
        if (bytes < 1024)
            return $"{bytes} Б";
        if (bytes < 1024 * 1024)
            return string.Format(CultureInfo.InvariantCulture, "{0:0.#} КБ", bytes / 1024d);
        if (bytes < 1024L * 1024 * 1024)
            return string.Format(CultureInfo.InvariantCulture, "{0:0.#} МБ", bytes / (1024d * 1024d));
        return string.Format(CultureInfo.InvariantCulture, "{0:0.##} ГБ", bytes / (1024d * 1024d * 1024d));
    }

    public static string Plural(int count, string one, string few, string many)
    {
        var n = Math.Abs(count) % 100;
        if (n is >= 11 and <= 14)
            return many;
        return (n % 10) switch
        {
            1 => one,
            2 or 3 or 4 => few,
            _ => many,
        };
    }

    public static string Quality(StreamOption option)
    {
        if (option.Height > 0)
            return $"{option.Height}p";
        var text = option.Label ?? string.Empty;
        var match = QualityRegex().Match(text);
        return match.Success ? match.Groups[1].Value + "p" : string.Empty;
    }

    public static string Quality(TorrentChoice choice)
    {
        if (choice.Height > 0)
            return $"{choice.Height}p";
        var text = choice.Label ?? string.Empty;
        var match = QualityRegex().Match(text);
        return match.Success ? match.Groups[1].Value + "p" : string.Empty;
    }

    public static int? QualityHeight(StreamOption option)
    {
        if (option.Height > 0)
            return option.Height;
        var match = QualityRegex().Match(option.Label ?? string.Empty);
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
            return height;
        return null;
    }

    [GeneratedRegex(@"\b(2160|1440|1080|720|576|480|360|240)p\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QualityRegex();
}

internal sealed class FilmCardVm : ObservableObject
{
    public FilmCardVm(Film film) => Film = film;

    public Film Film { get; }
    public string Id => Film.Id;
    public string Title => UiText.Title(Film);
    public string Poster => UiText.Poster(Film);
    public bool IsFavorite => StateStore.IsFavorite(Film.Id);
    public bool HasRating => Film.Rating > 0;
    public string RatingText => Film.Rating > 0
        ? Film.Rating.ToString("0.0", CultureInfo.InvariantCulture)
        : string.Empty;
    public bool HasProgress => StateStore.GetProgress(Film.Id) is { } p && p.DurationMs > 0 && p.PositionMs >= StateStore.ResumeThresholdMs;
    public double ProgressPercent
    {
        get
        {
            var p = StateStore.GetProgress(Film.Id);
            if (p is null || p.DurationMs <= 0)
                return 0;
            return Math.Clamp(p.PositionMs / p.DurationMs * 100d, 0, 100);
        }
    }

    public string Subtitle
    {
        get
        {
            var kind = UiText.Kind(Film);
            return Film.Year > 0 ? $"{Film.Year} · {kind}" : kind;
        }
    }

    public string FavoriteTooltip => IsFavorite ? "Убрать из избранного" : "В избранное";

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteTooltip));
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(ProgressPercent));
    }
}

internal sealed class ContinueItemVm
{
    public ContinueItemVm(ProgressEntry entry)
    {
        Entry = entry;
    }

    public ProgressEntry Entry { get; }
    public Film Film => Entry.Film!;
    public string Title => UiText.Title(Film);
    public string ImageUrl => UiText.WideImage(Film);
    public double ProgressPercent => Entry.DurationMs > 0
        ? Math.Clamp(Entry.PositionMs / Entry.DurationMs * 100d, 0, 100)
        : 0;
    public string ActionText => Entry.DurationMs > 0 ? "Продолжить" : "Просмотрено";
    public string TimeText => Entry.DurationMs <= 0 ? ActionText : $"{UiText.FormatTime(Entry.PositionMs)} из {UiText.FormatTime(Entry.DurationMs)}";

    public string Subtitle => BuildSubtitle(TimeText);

    public string SubtitleDisplay => BuildSubtitle(TimeText.Replace(' ', '\u00A0'));

    private string BuildSubtitle(string time)
    {
        if (!Film.Series)
            return $"{UiText.Kind(Film)} · {time}";

        var episode = Math.Max(1, Entry.Episode);
        return Entry.Season > 0
            ? $"Сезон {Entry.Season} · серия {episode} · {time}"
            : $"Серия {episode} · {time}";
    }
}

internal sealed class StreamRowVm
{
    public StreamRowVm(StreamOption option)
    {
        Option = option;
        Quality = UiText.Quality(option);
        Studio = string.IsNullOrWhiteSpace(option.Studio) ? string.Empty : option.Studio.Trim();
        Label = string.IsNullOrWhiteSpace(option.Label) ? "Вариант воспроизведения" : option.Label.Trim();
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(Studio))
            parts.Add(Studio);
        if (!string.IsNullOrEmpty(Quality))
            parts.Add(Quality);
        Secondary = parts.Count == 0 ? "Онлайн-поток" : string.Join(" · ", parts);
    }

    public StreamOption Option { get; }
    public string Label { get; }
    public string Quality { get; }
    public string Studio { get; }
    public string Secondary { get; }
}

internal sealed class TorrentRowVm
{
    public TorrentRowVm(TorrentChoice choice)
    {
        Choice = choice;
        string originalLabel = string.IsNullOrWhiteSpace(choice.Label) ? "Раздача без названия" : choice.Label.Trim();
        string label = originalLabel;
        if (choice.Seeds >= 0)
        {
            string seedTail = " · Раздают " + choice.Seeds.ToString(CultureInfo.InvariantCulture);
            if (label.EndsWith(seedTail, StringComparison.Ordinal))
                label = label[..^seedTail.Length];
        }
        Label = label.TrimEnd();
        HasSeedCount = choice.Seeds >= 0;
        SeedsText = HasSeedCount ? "Сидов по каталогу · " + choice.Seeds.ToString(CultureInfo.InvariantCulture) : string.Empty;
        AutomationName = HasSeedCount ? $"{Label} · {SeedsText}" : originalLabel;
        SeedsTooltip = "Число сидов по данным каталога. Чтобы проверить подключение, нажмите «Проверить раздачи».";
    }

    public TorrentChoice Choice { get; }
    public string Label { get; }
    public string AutomationName { get; }
    public string DownloadAutomationName => "Скачать: " + (string.IsNullOrWhiteSpace(Label) ? AutomationName : Label);
    public bool HasSeedCount { get; }
    public string SeedsText { get; }
    public string SeedsTooltip { get; }
}
