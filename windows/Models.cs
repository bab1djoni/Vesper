namespace Vesper;

/// <summary>Карточка фильма, сериала или аниме из каталога.</summary>
public sealed record Film(
    string Id,
    string Title,
    string Original,
    int Year,
    bool Series,
    bool Anime,
    string Poster,
    string Backdrop,
    string Overview,
    double Rating,
    int Episodes = 0,
    int Season = 1,
    int Shiki = 0,
    int Liberty = 0)
{
    public int Minutes { get; init; }
    public string[] Genres { get; init; } = Array.Empty<string>();
    public string[] Countries { get; init; } = Array.Empty<string>();
}

/// <summary>Идентифицирует конкретный фильм или эпизод независимо от оформления карточки.</summary>
internal sealed record VideoRequest(string FilmId, string Title, string Original, int Year, int Season, int Episode)
{
    internal bool Series => Season > 0;
    internal int Minutes { get; init; }
    internal string Poster { get; init; } = "";

    internal static VideoRequest From(Film film, int season, int episode)
    {
        if (film.Anime || string.IsNullOrWhiteSpace(film.Title))
            throw new ArgumentException("Для поиска нужен фильм или сериал.");
        if (film.Series && (season is < 1 or > 999 || episode is < 1 or > 99999))
            throw new ArgumentException("Выберите сезон и серию.");
        return new(film.Id, film.Title, film.Original, film.Year, film.Series ? season : 0, film.Series ? episode : 0)
            { Poster = film.Poster, Minutes = film.Minutes };
    }
}

/// <summary>Запись каталога источников. Ключ публикации не содержит временную ссылку на поток.</summary>
internal sealed record VideoSource(VideoRequest Request, string Provider, string Key,
    string Voice, int DurationSeconds, string Channel = "")
{
    internal int RuntimeRank => RankFor(DurationSeconds);

    internal int RankFor(int seconds) => Request.Series || Request.Minutes <= 0 ? 0
        : seconds <= 0 ? 1
        : Math.Abs(seconds - Request.Minutes * 60L) > Math.Max(900L, Request.Minutes * 12L) ? 2 : 0;
}

internal sealed record SavedAudio(int Id, string Label);

/// <summary>Вариант онлайн-воспроизведения (озвучка, качество, плеер).</summary>
public sealed record StreamOption(
    string Label,
    string Url,
    int Height = 0,
    string Studio = "")
{
    internal VideoSource? Source { get; init; }
    internal SavedAudio? Track { get; init; }
    internal string? AnimeProvider { get; init; }
    internal string? AniDubMaster { get; init; }
    internal string? Preference => Source is null ? null : $"{Source.Provider}|{Height}|{Studio}";
    internal int StreamSeconds { get; init; }
    private int DurationSeconds => StreamSeconds > 0 ? StreamSeconds : Source?.DurationSeconds ?? 0;
    internal int RuntimeRank => Source?.RankFor(DurationSeconds) ?? 0;
    internal string RuntimeWarning => RuntimeRank == 2 && Source is { } s
        ? $"{(DurationSeconds + 30L) / 60} мин вместо {s.Request.Minutes} мин" : "";
    internal long ResolvedAt { get; init; }
}

/// <summary>Раздача для прямого просмотра через локальный torrent-движок.</summary>
public sealed record TorrentChoice(
    string Id,
    string Label,
    string Studio,
    int Height,
    int Seeds);
