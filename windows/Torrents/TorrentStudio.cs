using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>Нормализация названий студий озвучки (порт правил Android-клиента Vesper).</summary>
internal static class TorrentStudio
{
    private static readonly Regex CodecTail = new(
        @"\s*[,|/]\s*(?:aac|ac3|dts|flac|mp3|eac3).*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex VoicePrefix = new(
        @"^(?:Russian|Rus|Русский|DUB|MVO|DVO|AVO)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Punctuation = new(
        @"[^\p{L}\p{Nd}]+",
        RegexOptions.CultureInvariant);
    private static readonly Regex JunkKey = new(
        @"^(?:audio|track|ru|rus|дорожка|аудио|звук|стерео|stereo|ac3|aac|dts|flac)[0-9]*$",
        RegexOptions.CultureInvariant);

    public static string Fold(string value) => value.ToLowerInvariant().Replace('ё', 'е').Trim();

    public static string Normalized(string value) => Punctuation.Replace(Fold(value), " ").Trim();

    public static string Key(string label) => Normalized(Display(label));

    public static string Display(string value)
    {
        if (value is null) return "";
        string text = CodecTail.Replace(value, "");
        text = VoicePrefix.Replace(text, "").Trim();
        if (text.Length >= 2 && text.StartsWith('(') && text.EndsWith(')'))
            text = text[1..^1].Trim();
        string key = Normalized(text).Replace(" ", "");
        if (JunkKey.IsMatch(key)) return "";
        return key switch
        {
            "мегааниме" or "megaanime" or "megaanime2x2" or "2x2megaanime" or "2х2мегааниме" or "мегааниме2x2" or "мегааниме2x2" => "Mega-Anime",
            "свдубль" or "svdubl" => "СВ-Дубль",
            "anilibria" or "anilibriatv" or "анилибрия" => "AniLibria",
            "сербин" or "юсербин" or "юрийсербин" => "Юрий Сербин",
            "bandstudio" or "studioband" or "студийнаябанда" => "Студийная Банда",
            "kansaistudio" or "kansai" => "Kansai",
            "deepdub" or "dubdeep" => "DEEP DUB",
            "deepvo" => "DEEP VO",
            "anidub" or "анидуб" => "AniDub",
            "anifilm" or "анифильм" => "AniFilm",
            // TSM — явный псевдоним «Студии МИР». Само слово «мир» студией не считается.
            "tsm" or "тсм" or "студиямир" or "творческаястудиямир" or "studiomir" or
            "tsmстудиямир" or "студиямирtsm" or "тсмстудиямир" or "студиямиртсм" or
            "tsmstudiomir" or "studiomirtsm" or "творческаястудиямирtsm" => "Студия МИР",
            // Onibaku — альтернативная подпись SENU в обычных дорожках.
            "senu" or "сену" or "onibaku" or "onibakugroup" or "онибаку" or "senuonibaku" or "onibakusenu" or
            "senuонибаку" or "онибакуsenu" or "сенуонибаку" or "онибакусену" or "senuonibakugroup" or "onibakugroupsenu" => "SENU",
            "" or "dub" or "rus" or "русский" or "russian" or "озвучка" or "многоголосый" or
            "дубляж" or "профессиональный" or "original" => "",
            _ => text,
        };
    }
}
