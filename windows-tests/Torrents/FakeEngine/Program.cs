using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Vesper.FakeEngine;

/// <summary>
/// Фиктивный vesper-engine.exe для автономных тестов TorrentService.
/// Повторяет протокол движка через stdin и stdout без доступа к сети.
/// </summary>
internal static class Program
{
    private const int Block = 128 * 1024;
    private const int DefaultLength = 1_000_003;
    private const int ChunkedLength = 250_007;
    private const int ReadFailLength = 1_000;
    private const int ReadHangLength = 5_000;
    private const int TruncatedLength = 50_000;
    private const int TruncatedBytes = 12_000;

    private static Stream output = Stream.Null;
    private static readonly bool VideoHeadersEnabled =
        string.Equals(Environment.GetEnvironmentVariable("VESPER_FAKE_VIDEO_HEADERS"), "1", StringComparison.Ordinal);

    private static readonly byte[] Mp4Header =
    {
        0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
        (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0x00, 0x00, 0x00, 0x00,
        (byte)'m', (byte)'p', (byte)'4', (byte)'2', (byte)'i', (byte)'s', (byte)'o', (byte)'m',
    };

    private static readonly byte[] MkvHeader = { 0x1A, 0x45, 0xDF, 0xA3 };
    private static readonly byte[] AviHeader = { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00, (byte)'A', (byte)'V', (byte)'I', (byte)' ' };

    private static string HeaderKind(string title, bool allowFileChoice, string? selectedName)
    {
        if (!allowFileChoice) return "";
        string name = selectedName ?? (title == "__truncated__" ? "folder / truncated.mkv" : "folder / video.mkv");
        string extension = title switch
        {
            "__auto_ext__" => ".mp4",
            "__upper_extension__" => ".mkv",
            "__stale_auto__" or "__stale_choose__" or "__bad_extension__" or "__path_extension__" or "__number_extension__" => "",
            _ => ExtensionOf(name),
        };
        return extension switch
        {
            ".mkv" or ".webm" => "mkv",
            ".mp4" or ".m4v" or ".mov" => "mp4",
            ".avi" => "avi",
            _ => "",
        };
    }

    private static byte VideoByte(long index, string headerKind)
    {
        if (VideoHeadersEnabled)
        {
            byte[]? header = headerKind switch
            {
                "mkv" => MkvHeader,
                "mp4" => Mp4Header,
                "avi" => AviHeader,
                _ => null,
            };
            if (header is not null && index >= 0 && index < header.Length) return header[(int)index];
        }
        return Content(index);
    }

    private static string Id(char tag) => "local_" + new string(tag, 43);
    private static string HexKey(char tag) => new string(tag, 40);
    private static readonly (int Index, string Name, long Size)[] ChooseFiles =
    {
        (0, "folder / zero.mkv", 1_000),
        (7, "folder / seven.mkv", 250_007),
    };
    private static readonly (int Index, string Name, long Size)[] ChooseExtFiles =
    {
        (0, "folder / one.mkv", 1_000),
        (7, "folder / two.MP4", 250_007),
    };

    private static (int Index, string Name, long Size)[]? ChoiceSet(string title)
    {
        return title switch
        {
            "__choose__" or "__stale_choose__" => ChooseFiles,
            "__choose_ext__" => ChooseExtFiles,
            "__choose_then_error__" => new[] { (0, "folder / error.mkv", 1_000L) },
            "__choose_unicode__" => new[] { (0, string.Concat(Enumerable.Repeat("\U0001F600", 512)), 1_000L) },
            _ => null,
        };
    }

    private static string ExtensionOf(string name)
    {
        string normalized = name.Replace('\\', '/');
        int slash = normalized.LastIndexOf('/');
        string baseName = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        int dot = baseName.LastIndexOf('.');
        if (dot < 0) return "";
        string extension = baseName[dot..].ToLowerInvariant();
        return extension is ".mkv" or ".mp4" or ".avi" or ".m4v" or ".webm" or ".mov" or ".ts" or ".m2ts" or ".mpg" or ".mpeg"
            ? extension
            : "";
    }

    private static Dictionary<string, object?> ReadyReply(long length, string title, bool allowFileChoice, string? selectedName)
    {
        var reply = new Dictionary<string, object?> { ["length"] = length };
        if (!allowFileChoice) return reply;
        switch (title)
        {
            case "__stale_auto__":
            case "__stale_choose__":
                break;
            case "__auto_ext__":
                reply["extension"] = ".mp4";
                break;
            case "__upper_extension__":
                reply["extension"] = ".MKV";
                break;
            case "__bad_extension__":
                reply["extension"] = "../evil.exe";
                break;
            case "__path_extension__":
                reply["extension"] = "folder/evil.mkv";
                break;
            case "__number_extension__":
                reply["extension"] = 7;
                break;
            default:
                string name = selectedName ?? (title == "__truncated__" ? "folder / truncated.mkv" : "folder / video.mkv");
                string extension = ExtensionOf(name);
                if (extension.Length > 0) reply["extension"] = extension;
                break;
        }
        return reply;
    }

    private static bool WriteMaliciousEpisodeReply(string title)
    {
        static Dictionary<string, object?> File(int index, string name, long size) =>
            new() { ["index"] = index, ["name"] = name, ["size"] = size };
        static Dictionary<string, object?> Episode(params Dictionary<string, object?>[] files) =>
            new() { ["error"] = "episode", ["files"] = files };
        switch (title)
        {
            case "__episode_only__":
                WriteError("episode");
                return true;
            case "__episode_empty__":
                WriteJson(new Dictionary<string, object?> { ["error"] = "episode", ["files"] = Array.Empty<object>() });
                return true;
            case "__episode_bad_files__":
                WriteJson(new Dictionary<string, object?> { ["error"] = "episode", ["files"] = "nope" });
                return true;
            case "__episode_bad_item__":
                WriteJson(Episode(File(-1, "x.mkv", 10)));
                return true;
            case "__episode_bad_size__":
                WriteJson(Episode(File(0, "x.mkv", 0)));
                return true;
            case "__episode_long_name__":
                WriteJson(Episode(File(0, new string('я', 513), 10)));
                return true;
            case "__episode_duplicate__":
                WriteJson(Episode(File(0, "a.mkv", 10), File(0, "b.mkv", 20)));
                return true;
            case "__episode_bad_name__":
                WriteJson(Episode(File(0, "bad\nname", 10)));
                return true;
            case "__episode_traversal_name__":
                WriteJson(Episode(File(0, "../secret.mkv", 10)));
                return true;
            case "__episode_too_many__":
                var many = new List<Dictionary<string, object?>>(2049);
                for (int i = 0; i < 2049; i++) many.Add(File(i, "x.mkv", 10));
                WriteJson(Episode(many.ToArray()));
                return true;
            default:
                return false;
        }
    }

    private static byte Content(long index) => (byte)((index * 31 + (index >> 8) * 7 + 11 + (index >> 16) * 3) & 0xFF);

    private static void Log(string line)
    {
        string? path = Environment.GetEnvironmentVariable("VESPER_FAKE_LOG");
        if (string.IsNullOrEmpty(path)) return;
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        for (int attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(10);
            }
        }
    }

    private static void WriteJson(object value)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value);
        output.Write(json, 0, json.Length);
        output.WriteByte((byte)'\n');
        output.Flush();
    }

    private static void WriteError(string code) =>
        WriteJson(new Dictionary<string, object?> { ["error"] = code });

    private static Dictionary<string, object?> Row(string id, string key, string provider, string audio,
        string[]? studios, string codec, int height, int seeds)
    {
        var row = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["title"] = "Название раздачи",
            ["provider"] = provider,
            ["audio"] = audio,
            ["codec"] = codec,
            ["height"] = height,
            ["bytes"] = 1_234_567_890L,
            ["seeds"] = seeds,
            ["key"] = key,
            ["span"] = new[] { 1, 1, 1, 12 },
        };
        if (studios is not null) row["studios"] = studios;
        return row;
    }

    private static Dictionary<string, object?> RichResponse()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            // A: AniLiberty, 1080p, известные сиды.
            Row(Id('A'), HexKey('a'), "AniLiberty", "Русская озвучка", new[] { "AniLiberty" }, "H.264", 1080, 7),
            // Дубликат id A с чужой студией должен быть отброшен.
            Row(Id('A'), HexKey('a'), "AniLiberty", "Русская озвучка", new[] { "Фейк" }, "H.264", 1080, 99),
            // Неверный id и неверный провайдер/звук/название.
            Row("local_short", HexKey('x'), "SENU", "Русская озвучка", new[] { "Фейк" }, "H.264", 1080, 1),
            Row(Id('I'), HexKey('1'), "Evil", "Русская озвучка", new[] { "Фейк-Студия" }, "H.264", 1080, 1),
            Row(Id('J'), HexKey('2'), "SENU", "English", new[] { "Фейк-Аудио" }, "H.264", 1080, 1),
            // B: SENU, 720p, сиды неизвестны.
            Row(Id('B'), HexKey('b'), "SENU", "Русская озвучка", new[] { "SENU" }, "HEVC", 720, -1),
            // C: несколько студий с псевдонимами (Onibaku -> SENU, Творческая студия МИР -> Студия МИР).
            Row(Id('C'), HexKey('c'), "JacRed · kinozal", "Русский дубляж", new[] { "Onibaku Group", "Творческая студия МИР" }, "H.264", 2160, 15),
            // D: повтор TSM/Студия МИР в одной строке и псевдоним СЕНУ.
            Row(Id('D'), HexKey('d'), "MegaPeer", "Русский двухголосый", new[] { "Студия МИР", "TSM", "СЕНУ" }, "HEVC", 1080, 3),
            // Строка с magnet: в названии не проходит проверку.
            new Dictionary<string, object?>
            {
                ["id"] = Id('K'), ["title"] = "magnet:?xt=urn:btih:aaaa", ["provider"] = "SENU",
                ["audio"] = "Русская озвучка", ["codec"] = "H.264", ["height"] = 1080, ["bytes"] = 1,
                ["seeds"] = 1, ["studios"] = new[] { "Фейк-Титул" }, ["key"] = HexKey('3'), ["span"] = new[] { 1, 1, 1, 1 },
            },
            // E: без студии, без качества, нулевые сиды.
            Row(Id('E'), HexKey('e'), "Кинозал", "Русский одноголосый", null, "", 0, 0),
            // F: пустой массив студий.
            Row(Id('F'), HexKey('f'), "NNM-Club", "Русская озвучка", Array.Empty<string>(), "AV1", 480, 2),
            // G: «Мир» — отдельная студия, не «Студия МИР»; невалидные студии и ключ выбора.
            Row(Id('G'), "short", "The Pirate Bay", "Русский многоголосый", new[] { "Мир", "audio", "x://y" }, "H.264", 1080, -2),
        };
        return new Dictionary<string, object?>
        {
            ["results"] = rows,
            ["sources"] = new Dictionary<string, object?> { ["completed"] = 4, ["total"] = 5 },
        };
    }

    private static Dictionary<string, object?>? RichSearch(string title)
    {
        return title switch
        {
            "__empty__" => new Dictionary<string, object?>
            {
                ["results"] = Array.Empty<object>(),
                ["sources"] = new Dictionary<string, object?> { ["completed"] = 1, ["total"] = 1 },
            },
            _ => RichResponse(),
        };
    }

    private static string? ErrorCode(string title)
    {
        const string prefix = "__error_";
        const string suffix = "__";
        if (!title.StartsWith(prefix, StringComparison.Ordinal) || !title.EndsWith(suffix, StringComparison.Ordinal)) return null;
        int length = title.Length - prefix.Length - suffix.Length;
        if (length <= 0) return null;
        return title.Substring(prefix.Length, length);
    }

    private static void WriteCount(uint count)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, count);
        output.Write(header, 0, 4);
        output.Flush();
    }

    public static int Main()
    {
        output = Console.OpenStandardOutput();
        Log("START\tpid=" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) +
            "\tcwd=" + Environment.CurrentDirectory + "\tcmd=" + Environment.CommandLine);
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false, 16384);
        string? first = input.ReadLine();
        if (first is null)
        {
            WriteError("generic");
            return 0;
        }
        Log("REQ\t" + first);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(first);
        }
        catch (JsonException)
        {
            WriteError("generic");
            return 0;
        }
        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                WriteError("generic");
                return 0;
            }
            string op = root.TryGetProperty("op", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.String ? opEl.GetString() ?? "" : "";
            string title = "";
            if (root.TryGetProperty("query", out JsonElement queryEl) && queryEl.ValueKind == JsonValueKind.Object &&
                queryEl.TryGetProperty("title", out JsonElement titleEl) && titleEl.ValueKind == JsonValueKind.String)
                title = titleEl.GetString() ?? "";
            string id = root.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
            bool allowFileChoice = root.TryGetProperty("allowFileChoice", out JsonElement allowEl) && allowEl.ValueKind == JsonValueKind.True;
            if (op == "health")
            {
                WriteJson(new Dictionary<string, object?> { ["ok"] = true });
                return 0;
            }
            if (op == "search")
            {
                if (title == "__hang__") { Thread.Sleep(60000); return 0; }
                if (title == "__slow__") Thread.Sleep(400);
                if (title == "__crash__") { Environment.Exit(3); }
                if (title == "__badjson__") { byte[] bad = Encoding.UTF8.GetBytes("not json\n"); output.Write(bad, 0, bad.Length); output.Flush(); return 0; }
                if (title == "__toolong__")
                {
                    byte[] huge = Encoding.UTF8.GetBytes(new string('x', 300 * 1024) + "\n");
                    output.Write(huge, 0, huge.Length);
                    output.Flush();
                    return 0;
                }
                string? error = ErrorCode(title);
                if (error is not null) { WriteError(error); return 0; }
                WriteJson(RichSearch(title)!);
                return 0;
            }
            if (op == "probe")
            {
                if (title == "__probe_hang__") { Thread.Sleep(60000); return 0; }
                if (id == Id('A')) WriteJson(new { verified = true });
                else if (id == Id('B')) WriteJson(new { verified = false });
                else if (id == Id('C')) WriteJson(new { verified = "true" });
                else if (id == Id('D')) WriteError("metadata");
                else if (id == Id('E')) WriteJson(new { length = 1000 });
                return 0;
            }
            if (op == "play")
            {
                if (title == "__hang__") { Thread.Sleep(60000); return 0; }
                if (title == "__crash__") { Environment.Exit(3); }
                if (title == "__badjson__") { byte[] bad = Encoding.UTF8.GetBytes("not json\n"); output.Write(bad, 0, bad.Length); output.Flush(); return 0; }
                string? error = ErrorCode(title);
                if (error is not null) { WriteError(error); return 0; }
                if (allowFileChoice && WriteMaliciousEpisodeReply(title)) return 0;
                if (!allowFileChoice && ChoiceSet(title) is not null) { WriteError("episode"); return 0; }
                (int Index, string Name, long Size)[]? offered = allowFileChoice ? ChoiceSet(title) : null;
                long size;
                string? selectedName = null;
                if (offered is not null)
                {
                    var files = new List<Dictionary<string, object?>>(offered.Length);
                    foreach ((int index, string name, long fileSize) in offered)
                    {
                        files.Add(new Dictionary<string, object?>
                        {
                            ["index"] = index,
                            ["name"] = name,
                            ["size"] = fileSize,
                        });
                    }
                    WriteJson(new Dictionary<string, object?> { ["error"] = "episode", ["files"] = files });
                    string? pick = input.ReadLine();
                    if (pick is null) return 0;
                    Log("PICK\t" + pick);
                    int? selectedIndex = null;
                    try
                    {
                        using JsonDocument pickDocument = JsonDocument.Parse(pick);
                        JsonElement pickRoot = pickDocument.RootElement;
                        if (pickRoot.ValueKind == JsonValueKind.Object &&
                            pickRoot.TryGetProperty("fileIndex", out JsonElement chosen) &&
                            chosen.ValueKind == JsonValueKind.Number && chosen.TryGetInt32(out int parsed))
                            selectedIndex = parsed;
                    }
                    catch (JsonException) { }
                    long selectedSize = 0;
                    if (selectedIndex is int chosenIndex)
                    {
                        foreach ((int candidateIndex, string name, long fileSize) in offered)
                        {
                            if (candidateIndex == chosenIndex)
                            {
                                selectedName = name;
                                selectedSize = fileSize;
                            }
                        }
                    }
                    if (selectedSize <= 0)
                    {
                        WriteError("unavailable");
                        return 0;
                    }
                    if (title == "__choose_then_error__")
                    {
                        WriteError("metadata");
                        return 0;
                    }
                    WriteJson(ReadyReply(selectedSize, title, allowFileChoice, selectedName));
                    size = selectedSize;
                }
                else
                {
                    size = title switch
                    {
                        "__chunked__" => ChunkedLength,
                        "__readfail__" => ReadFailLength,
                        "__readhang__" => ReadHangLength,
                        "__truncated__" => TruncatedLength,
                        _ => DefaultLength,
                    };
                    _ = id;
                    WriteJson(ReadyReply(size, title, allowFileChoice, null));
                }
                string headerKind = HeaderKind(title, allowFileChoice, selectedName);
                bool chunked = title == "__chunked__";
                bool readfail = title == "__readfail__";
                bool readhang = title == "__readhang__";
                bool truncated = title == "__truncated__";
                int truncatedSent = 0;
                bool failed = false;
                while (input.ReadLine() is string command)
                {
                    Log("CMD\t" + command);
                    if (readhang) { Thread.Sleep(60000); return 0; }
                    string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length != 2 ||
                        !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long offset) ||
                        !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
                        offset < 0 || length <= 0 || length > Block)
                    {
                        return 0;
                    }
                    if (offset > size) { WriteCount(uint.MaxValue); continue; }
                    if (offset == size) { WriteCount(0); continue; }
                    int want = (int)Math.Min((long)length, size - offset);
                    if (readfail && !failed)
                    {
                        failed = true;
                        WriteCount(uint.MaxValue);
                        continue;
                    }
                    int send = chunked ? Math.Min(want, 4099) : want;
                    if (truncated)
                    {
                        int remaining = TruncatedBytes - truncatedSent;
                        if (remaining <= 0) return 0;
                        send = Math.Min(send, remaining);
                    }
                    byte[] frame = new byte[4 + send];
                    BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)send);
                    for (int i = 0; i < send; i++) frame[4 + i] = VideoByte(offset + i, headerKind);
                    output.Write(frame, 0, frame.Length);
                    output.Flush();
                    if (truncated)
                    {
                        truncatedSent += send;
                        if (truncatedSent >= TruncatedBytes) return 0;
                    }
                }
                return 0;
            }
            WriteError("generic");
            return 0;
        }
    }
}
