using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;

namespace Vesper;

/// <summary>Вид источника, от которого зависят параметры запуска и текст ошибки.</summary>
internal enum PlayerSourceKind
{
    Invalid = 0,
    Hls = 1,
    Http = 2,
    LocalGateway = 3,
}

/// <summary>Проверенный источник воспроизведения.</summary>
internal readonly record struct PlayerSourceInfo(PlayerSourceKind Kind, string Location, string ErrorMessage)
{
    public bool IsValid => Kind != PlayerSourceKind.Invalid;
}

/// <summary>Пункт меню дорожки с оценкой предпочтения.</summary>
internal sealed record PlayerTrackOption(int Id, string Label, int Score, bool IsRussian, bool IsStudioMatch);

/// <summary>Разбор адреса источника, параметры LibVLC и форматирование времени.</summary>
internal static class PlayerMedia
{
    public static PlayerSourceInfo Resolve(string? url)
    {
        var raw = (url ?? string.Empty).Trim();
        if (raw.Length == 0)
            return new PlayerSourceInfo(PlayerSourceKind.Invalid, string.Empty, "Источник видео не указан.");

        if (raw.Length >= 2 &&
            ((raw[0] == '"' && raw[^1] == '"') || (raw[0] == '\'' && raw[^1] == '\'')))
        {
            raw = raw[1..^1].Trim();
            if (raw.Length == 0)
                return new PlayerSourceInfo(PlayerSourceKind.Invalid, string.Empty, "Источник видео не указан.");
        }

        if (!raw.Contains("://", StringComparison.Ordinal))
            return new PlayerSourceInfo(PlayerSourceKind.Invalid, raw, "Некорректный адрес видео.");

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return new PlayerSourceInfo(PlayerSourceKind.Invalid, raw, "Некорректный адрес видео.");

        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !(isHttp && uri.IsLoopback))
        {
            return new PlayerSourceInfo(
                PlayerSourceKind.Invalid,
                raw,
                "Этот источник не поддерживается. Нужен HTTPS-адрес или поток торрент-движка.");
        }

        if (IsHlsUri(uri))
            return new PlayerSourceInfo(PlayerSourceKind.Hls, raw, string.Empty);

        // http://127.0.0.1:порт/ключ — локальный torrent range-сервер.
        if (uri.IsLoopback)
            return new PlayerSourceInfo(PlayerSourceKind.LocalGateway, raw, string.Empty);

        return new PlayerSourceInfo(PlayerSourceKind.Http, raw, string.Empty);
    }

    private static bool IsHlsUri(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase))
            return true;

        // Некоторые ссылки на HLS прячут расширение в параметрах запроса.
        return uri.Query.Contains("m3u8", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Опции, которые передаются в <see cref="Media"/> для конкретного источника.</summary>
    public static string[] BuildMediaOptions(PlayerSourceKind kind, long startMs)
    {
        var options = new List<string>(4);
        switch (kind)
        {
            case PlayerSourceKind.Hls:
            case PlayerSourceKind.Http:
                options.Add(":network-caching=1500");
                break;
            case PlayerSourceKind.LocalGateway:
                options.Add(":network-caching=1200");
                options.Add(":http-reconnect=true");
                break;
        }

        if (startMs > 0)
        {
            var seconds = (startMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            options.Add(":start-time=" + seconds);
        }

        return options.ToArray();
    }

    /// <summary>Время в формате mm:ss или h:mm:ss.</summary>
    public static string FormatClock(long milliseconds, bool withHours)
    {
        if (milliseconds < 0)
            milliseconds = 0;

        var totalSeconds = milliseconds / 1000;
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds % 3600 / 60;
        var seconds = totalSeconds % 60;
        return withHours || hours > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", hours, minutes, seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", minutes, seconds);
    }

    /// <summary>Сумма шагов перемотки для подсказки рядом с кнопкой воспроизведения.</summary>
    public static string FormatSeekDelta(long milliseconds)
    {
        var seconds = Math.Abs(milliseconds) / 1000;
        if (seconds == 0)
            return "0 с";

        return (milliseconds > 0 ? "+" : "−") + seconds.ToString(CultureInfo.InvariantCulture) + " с";
    }
}

/// <summary>Названия и предпочтения дорожек: выбранная студия, затем русский язык.</summary>
internal static class PlayerTrackPreference
{
    private static readonly Dictionary<string, (string Pretty, string[] Markers)> Languages = BuildLanguages();

    // Псевдонимы студий из TorrentStudio.Display: каноническое имя → варианты
    // написания в метаданных дорожек. «Мир» сам по себе студией не считается.
    private static readonly Dictionary<string, string[]> StudioAliases = new(StringComparer.Ordinal)
    {
        ["студиямир"] = new[]
        {
            "tsm", "тсм", "студиямир", "творческаястудиямир", "studiomir",
            "tsmстудиямир", "студиямирtsm", "тсмстудиямир", "студиямиртсм",
            "tsmstudiomir", "studiomirtsm", "творческаястудиямирtsm",
        },
        ["senu"] = new[]
        {
            "senu", "сену", "onibaku", "onibakugroup", "онибаку",
            "senuonibaku", "onibakusenu", "senuонибаку", "онибакуsenu",
            "сенуонибаку", "онибакусену", "senuonibakugroup", "onibakugroupsenu",
        },
        ["студийнаябанда"] = new[]
        {
            "bandstudio", "studioband", "студийнаябанда",
        },
    };

    public static List<PlayerTrackOption> BuildAudioOptions(
        IReadOnlyList<TrackDescription>? descriptions,
        IReadOnlyList<MediaTrack>? mediaTracks,
        string? studio)
    {
        var tracks = mediaTracks?.Where(t => t.TrackType == TrackType.Audio).ToArray() ?? Array.Empty<MediaTrack>();
        return BuildOptions(descriptions, tracks, studio, subtitle: false);
    }

    public static List<PlayerTrackOption> BuildSubtitleOptions(
        IReadOnlyList<TrackDescription>? descriptions,
        IReadOnlyList<MediaTrack>? mediaTracks,
        string? studio)
    {
        var tracks = mediaTracks?.Where(t => t.TrackType == TrackType.Text).ToArray() ?? Array.Empty<MediaTrack>();
        return BuildOptions(descriptions, tracks, studio, subtitle: true);
    }

    public static PlayerTrackOption? PickAudio(IReadOnlyList<PlayerTrackOption> options) =>
        PickBest(options, requireRussian: false);

    public static PlayerTrackOption? PickSubtitle(IReadOnlyList<PlayerTrackOption> options) =>
        PickBest(options, requireRussian: true);

    private static PlayerTrackOption? PickBest(IReadOnlyList<PlayerTrackOption> options, bool requireRussian)
    {
        PlayerTrackOption? best = null;
        foreach (var option in options)
        {
            if (option.Score <= 0)
                continue;
            if (requireRussian && !option.IsRussian)
                continue;

            // При равенстве баллов остаётся первая дорожка — порядок LibVLC стабилен.
            if (best is null || option.Score > best.Score)
                best = option;
        }

        return best;
    }

    private static List<PlayerTrackOption> BuildOptions(
        IReadOnlyList<TrackDescription>? descriptions,
        MediaTrack[] tracks,
        string? studio,
        bool subtitle)
    {
        var result = new List<PlayerTrackOption>();
        if (descriptions is null || descriptions.Count == 0)
            return result;

        var unique = new List<TrackDescription>();
        var seenIds = new HashSet<int>();
        foreach (var description in descriptions)
        {
            if (description.Id < 0)
                continue;
            if (seenIds.Add(description.Id))
                unique.Add(description);
        }

        if (unique.Count == 0)
            return result;

        // В LibVLC 3 id дорожки в TrackDescription и MediaTrack обычно совпадают.
        // Если совпадений нет, сопоставляем по порядку следования однотипных дорожек.
        var matchById = unique.Any(d => tracks.Any(t => t.Id == d.Id));

        for (var i = 0; i < unique.Count; i++)
        {
            var description = unique[i];
            MediaTrack? info = null;
            for (var t = 0; t < tracks.Length; t++)
            {
                var track = tracks[t];
                if (matchById ? track.Id == description.Id : t == i)
                {
                    info = track;
                    break;
                }
            }

            var rawName = (description.Name ?? string.Empty).Trim();
            var descriptionText = (info?.Description ?? string.Empty).Trim();
            var language = (info?.Language ?? string.Empty).Trim();
            var combined = string.Join(' ', rawName, descriptionText, language);

            var russian = IsRussianLanguage(language) || ContainsRussianMarker(rawName) || ContainsRussianMarker(descriptionText);
            var studioMatch = MatchesStudio(rawName + " " + descriptionText, studio);
            var score = (russian ? 200 : 0) + (studioMatch ? 1000 : 0);
            if (subtitle && !russian)
                score = 0;

            var label = BuildLabel(description, descriptionText, language, i, subtitle);
            result.Add(new PlayerTrackOption(description.Id, label, score, russian, studioMatch));
        }

        return result;
    }

    private static string BuildLabel(
        TrackDescription description,
        string descriptionText,
        string language,
        int ordinal,
        bool subtitle)
    {
        var rawName = (description.Name ?? string.Empty).Trim();

        // В HLS-потоках LibVLC иногда подставляет качество («720») в имя и
        // описание аудиодорожки — для выбора звука это бесполезно.
        if (IsQualityLike(descriptionText))
            descriptionText = string.Empty;
        if (IsQualityLike(rawName))
            rawName = string.Empty;

        string label;
        if (descriptionText.Length > 0)
            label = descriptionText;
        else if (rawName.Length > 0)
            label = LocalizeRawName(rawName);
        else
            label = ordinal == 0
                ? (subtitle ? "Субтитры" : "Дорожка 1")
                : $"Дорожка {ordinal + 1}";

        var suffix = LanguageSuffix(label, language);
        if (suffix.Length > 0)
            label += " · " + suffix;

        return label;
    }

    private static bool IsQualityLike(string value) =>
        value.Length is >= 2 and <= 5 &&
        Regex.IsMatch(value, @"^[0-9]{2,4}[pi]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// LibVLC часто называет дорожки «Track 1 - [English]». Приводим такие
    /// названия к русскому виду: «Дорожка 1 - [Английский]».
    /// </summary>
    private static string LocalizeRawName(string rawName)
    {
        var trimmed = rawName.Trim();
        var direct = FindLanguageName(trimmed);
        if (direct != null)
            return direct;

        var text = Regex.Replace(
            trimmed,
            @"^\s*Track\s+(\d+)\b",
            match => "Дорожка " + match.Groups[1].Value,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        text = Regex.Replace(text, @"\[([^\]]+)\]", match =>
        {
            var inner = match.Groups[1].Value.Trim();
            if (inner.Length == 0)
                return match.Value;

            var splitAt = inner.IndexOf(' ');
            var first = splitAt >= 0 ? inner[..splitAt] : inner;
            var languageName = FindLanguageName(first);
            if (languageName == null)
                return match.Value;

            var rest = splitAt >= 0 ? inner[splitAt..] : string.Empty;
            return "[" + languageName + rest + "]";
        });

        return text;
    }

    /// <summary>Ищет русское название языка по коду или английскому/русскому слову.</summary>
    private static string? FindLanguageName(string token)
    {
        var key = token.Trim().ToLowerInvariant();
        if (key.Length == 0)
            return null;
        if (Languages.TryGetValue(key, out var direct))
            return direct.Pretty;

        foreach (var info in Languages.Values)
        {
            foreach (var marker in info.Markers)
            {
                if (marker.Equals(key, StringComparison.OrdinalIgnoreCase))
                    return info.Pretty;
            }
        }

        return null;
    }

    private static string LanguageSuffix(string label, string language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return string.Empty;

        var primary = PrimaryLanguage(language);
        if (primary.Length == 0 || primary is "und" or "unk" or "unknown" or "mul" or "mis" or "zxx")
            return string.Empty;

        if (Languages.TryGetValue(primary, out var info))
        {
            if (IsRussianLanguage(primary) && ContainsRussianMarker(label))
                return string.Empty;
            foreach (var marker in info.Markers)
            {
                if (label.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return string.Empty;
            }

            return info.Pretty;
        }

        if (primary.Length > 3)
            return string.Empty;

        var tokenPattern = @"(?<![\p{L}\p{N}])" + Regex.Escape(primary) + @"(?![\p{L}\p{N}])";
        if (Regex.IsMatch(label, tokenPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return string.Empty;

        return primary.ToUpperInvariant();
    }

    private static string PrimaryLanguage(string language)
    {
        var value = language.Trim().ToLowerInvariant();
        var cut = value.IndexOfAny(new[] { '-', '_' });
        if (cut >= 0)
            value = value[..cut];
        return value;
    }

    public static bool IsRussianLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return false;

        var primary = PrimaryLanguage(language);
        return primary is "ru" or "rus" or "russian" || primary.StartsWith("рус", StringComparison.Ordinal);
    }

    public static bool ContainsRussianMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        foreach (var token in Tokenize(text))
        {
            if (token is "ru" or "rus" or "russ" or "russian" or "russkiy" or "russkii" or "рус" or "русск")
                return true;
            if (token.StartsWith("русск", StringComparison.Ordinal) ||
                token.StartsWith("russian", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool MatchesStudio(string trackText, string? studio)
    {
        if (string.IsNullOrWhiteSpace(trackText) || string.IsNullOrWhiteSpace(studio))
            return false;

        // Канонизируем выбор оболочки через TorrentStudio: например,
        // «TSM» → «Студия МИР», «Onibaku Group» → «SENU», «StudioBand» → «Студийная Банда».
        var canonical = TorrentStudio.Display(studio);
        var wanted = Normalize(canonical);
        if (wanted.Length < 2)
            return false;

        // Одиночное «Мир» — не студия.
        if (wanted is "мир" or "mir")
            return false;

        var candidate = Normalize(trackText);
        if (candidate.Length < 2)
            return false;

        if (StudioAliases.TryGetValue(wanted, out var aliases))
        {
            foreach (var alias in aliases)
            {
                if (candidate.Contains(alias, StringComparison.Ordinal))
                    return true;
            }

            // Для студий с явными псевдонимами не применяем частичные совпадения:
            // «Студия» или «Мир» сами по себе не должны выбирать дорожку.
            return false;
        }

        if (candidate.Contains(wanted, StringComparison.Ordinal))
            return true;

        // Название студии может быть длиннее подписи дорожки: «Кубик в кубе» и «Кубик».
        return candidate.Length >= 4 && wanted.Contains(candidate, StringComparison.Ordinal);
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (!char.IsLetterOrDigit(ch))
                continue;

            var folded = ch == 'ё' ? 'е' : ch == 'Ё' ? 'Е' : ch;
            builder.Append(char.ToLowerInvariant(folded));
        }

        return builder.ToString();
    }

    private static IEnumerable<string> Tokenize(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length > 0);

    private static Dictionary<string, (string Pretty, string[] Markers)> BuildLanguages()
    {
        static (string, string[]) L(string pretty, params string[] markers) => (pretty, markers);

        return new Dictionary<string, (string, string[])>(StringComparer.OrdinalIgnoreCase)
        {
            ["ru"] = L("Русский", "русск", "russian"),
            ["rus"] = L("Русский", "русск", "russian"),
            ["russian"] = L("Русский", "русск", "russian"),
            ["en"] = L("Английский", "english", "английск"),
            ["eng"] = L("Английский", "english", "английск"),
            ["english"] = L("Английский", "english", "английск"),
            ["uk"] = L("Украинский", "украинск", "ukrainian"),
            ["ukr"] = L("Украинский", "украинск", "ukrainian"),
            ["ukrainian"] = L("Украинский", "украинск", "ukrainian"),
            ["be"] = L("Белорусский", "белорусск", "belarusian"),
            ["bel"] = L("Белорусский", "белорусск", "belarusian"),
            ["kk"] = L("Казахский", "казахск", "kazakh"),
            ["kaz"] = L("Казахский", "казахск", "kazakh"),
            ["de"] = L("Немецкий", "немецк", "german", "deutsch"),
            ["ger"] = L("Немецкий", "немецк", "german", "deutsch"),
            ["deu"] = L("Немецкий", "немецк", "german", "deutsch"),
            ["fr"] = L("Французский", "французск", "french", "français", "francais"),
            ["fra"] = L("Французский", "французск", "french", "français", "francais"),
            ["fre"] = L("Французский", "французск", "french", "français", "francais"),
            ["es"] = L("Испанский", "испанск", "spanish", "español", "espanol"),
            ["spa"] = L("Испанский", "испанск", "spanish", "español", "espanol"),
            ["it"] = L("Итальянский", "итальянск", "italian", "italiano"),
            ["ita"] = L("Итальянский", "итальянск", "italian", "italiano"),
            ["ja"] = L("Японский", "японск", "japanese", "日本語"),
            ["jpn"] = L("Японский", "японск", "japanese", "日本語"),
            ["ko"] = L("Корейский", "корейск", "korean"),
            ["kor"] = L("Корейский", "корейск", "korean"),
            ["zh"] = L("Китайский", "китайск", "chinese", "中文"),
            ["chi"] = L("Китайский", "китайск", "chinese", "中文"),
            ["zho"] = L("Китайский", "китайск", "chinese", "中文"),
            ["pl"] = L("Польский", "польск", "polish"),
            ["pol"] = L("Польский", "польск", "polish"),
            ["tr"] = L("Турецкий", "турецк", "turkish"),
            ["tur"] = L("Турецкий", "турецк", "turkish"),
            ["pt"] = L("Португальский", "португальск", "portuguese"),
            ["por"] = L("Португальский", "португальск", "portuguese"),
            ["ar"] = L("Арабский", "арабск", "arabic"),
            ["ara"] = L("Арабский", "арабск", "arabic"),
            ["hi"] = L("Хинди", "хинди", "hindi"),
            ["hin"] = L("Хинди", "хинди", "hindi"),
            ["ka"] = L("Грузинский", "грузинск", "georgian"),
            ["geo"] = L("Грузинский", "грузинск", "georgian"),
            ["kat"] = L("Грузинский", "грузинск", "georgian"),
            ["hy"] = L("Армянский", "армянск", "armenian"),
            ["arm"] = L("Армянский", "армянск", "armenian"),
            ["hye"] = L("Армянский", "армянск", "armenian"),
            ["az"] = L("Азербайджанский", "азербайджанск", "azerbaijani"),
            ["aze"] = L("Азербайджанский", "азербайджанск", "azerbaijani"),
            ["uz"] = L("Узбекский", "узбекск", "uzbek"),
            ["uzb"] = L("Узбекский", "узбекск", "uzbek"),
            ["ro"] = L("Румынский", "румынск", "romanian"),
            ["ron"] = L("Румынский", "румынск", "romanian"),
            ["rum"] = L("Румынский", "румынск", "romanian"),
            ["cs"] = L("Чешский", "чешск", "czech"),
            ["ces"] = L("Чешский", "чешск", "czech"),
            ["cze"] = L("Чешский", "чешск", "czech"),
            ["nl"] = L("Нидерландский", "нидерландск", "dutch"),
            ["nld"] = L("Нидерландский", "нидерландск", "dutch"),
            ["dut"] = L("Нидерландский", "нидерландск", "dutch"),
            ["sv"] = L("Шведский", "шведск", "swedish"),
            ["swe"] = L("Шведский", "шведск", "swedish"),
            ["no"] = L("Норвежский", "норвежск", "norwegian"),
            ["nor"] = L("Норвежский", "норвежск", "norwegian"),
            ["da"] = L("Датский", "датск", "danish"),
            ["dan"] = L("Датский", "датск", "danish"),
            ["fi"] = L("Финский", "финск", "finnish"),
            ["fin"] = L("Финский", "финск", "finnish"),
            ["el"] = L("Греческий", "греческ", "greek"),
            ["ell"] = L("Греческий", "греческ", "greek"),
            ["gre"] = L("Греческий", "греческ", "greek"),
            ["he"] = L("Иврит", "иврит", "hebrew"),
            ["heb"] = L("Иврит", "иврит", "hebrew"),
            ["th"] = L("Тайский", "тайск", "thai"),
            ["tha"] = L("Тайский", "тайск", "thai"),
            ["vi"] = L("Вьетнамский", "вьетнамск", "vietnamese"),
            ["vie"] = L("Вьетнамский", "вьетнамск", "vietnamese"),
            ["id"] = L("Индонезийский", "индонезийск", "indonesian"),
            ["ind"] = L("Индонезийский", "индонезийск", "indonesian"),
            ["sr"] = L("Сербский", "сербск", "serbian"),
            ["srp"] = L("Сербский", "сербск", "serbian"),
            ["bg"] = L("Болгарский", "болгарск", "bulgarian"),
            ["bul"] = L("Болгарский", "болгарск", "bulgarian"),
            ["hu"] = L("Венгерский", "венгерск", "hungarian"),
            ["hun"] = L("Венгерский", "венгерск", "hungarian"),
            ["lt"] = L("Литовский", "литовск", "lithuanian"),
            ["lit"] = L("Литовский", "литовск", "lithuanian"),
            ["lv"] = L("Латышский", "латышск", "latvian"),
            ["lav"] = L("Латышский", "латышск", "latvian"),
            ["et"] = L("Эстонский", "эстонск", "estonian"),
            ["est"] = L("Эстонский", "эстонск", "estonian"),
        };
    }
}

/// <summary>Win32-вызовы для полноэкранного режима, перетаскивания и изменения размера.</summary>
internal static class PlayerNative
{
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const long WS_POPUP = 0x80000000L;
    public const long WS_VISIBLE = 0x10000000L;
    public const long WS_OVERLAPPEDWINDOW = 0x00CF0000L;
    public const long WS_EX_TOPMOST = 0x00000008L;

    public const int WM_NCLBUTTONDOWN = 0x00A1;
    public const int WM_SYSCOMMAND = 0x0112;
    public const int SC_CLOSE = 0xF060;

    public const int HTCAPTION = 2;
    public const int HTLEFT = 10;
    public const int HTRIGHT = 11;
    public const int HTTOP = 12;
    public const int HTTOPLEFT = 13;
    public const int HTTOPRIGHT = 14;
    public const int HTBOTTOM = 15;
    public const int HTBOTTOMLEFT = 16;
    public const int HTBOTTOMRIGHT = 17;

    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_NOOWNERZORDER = 0x0200;

    public const uint MONITOR_DEFAULTTONEAREST = 2;

    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public bool IsEmpty => Width <= 0 || Height <= 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);
}
