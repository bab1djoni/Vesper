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
    public string[] Genres { get; init; } = Array.Empty<string>();
    public string[] Countries { get; init; } = Array.Empty<string>();
}

/// <summary>Идентифицирует конкретный фильм или эпизод независимо от оформления карточки.</summary>
internal sealed record VideoRequest(string FilmId, string Title, string Original, int Year, int Season, int Episode)
{
    internal bool Series => Season > 0;
    internal string Poster { get; init; } = "";

    internal static VideoRequest From(Film film, int season, int episode)
    {
        if (film.Anime || string.IsNullOrWhiteSpace(film.Title))
            throw new ArgumentException("Для поиска нужен фильм или сериал.");
        if (film.Series && (season is < 1 or > 999 || episode is < 1 or > 99999))
            throw new ArgumentException("Выберите сезон и серию.");
        return new(film.Id, film.Title, film.Original, film.Year, film.Series ? season : 0, film.Series ? episode : 0)
            { Poster = film.Poster };
    }
}

/// <summary>Запись каталога источников. Ключ публикации не содержит временную ссылку на поток.</summary>
internal sealed record VideoSource(VideoRequest Request, string Provider, string Key,
    string Voice, int DurationSeconds, string Channel = "");

/// <summary>Вариант онлайн-воспроизведения (озвучка, качество, плеер).</summary>
public sealed record StreamOption(
    string Label,
    string Url,
    int Height = 0,
    string Studio = "")
{
    internal VideoSource? Source { get; init; }
    internal long ResolvedAt { get; init; }
}

/// <summary>Раздача для прямого просмотра через локальный torrent-движок.</summary>
public sealed record TorrentChoice(
    string Id,
    string Label,
    string Studio,
    int Height,
    int Seeds);
