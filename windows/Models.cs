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

/// <summary>Вариант онлайн-воспроизведения (озвучка, качество, плеер).</summary>
public sealed record StreamOption(
    string Label,
    string Url,
    int Height = 0,
    string Studio = "");

/// <summary>Раздача для прямого просмотра через локальный torrent-движок.</summary>
public sealed record TorrentChoice(
    string Id,
    string Label,
    string Studio,
    int Height,
    int Seeds);
