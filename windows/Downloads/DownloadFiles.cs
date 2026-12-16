using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Vesper;

/// <summary>Папка загрузок, безопасные имена, уникальные .part и атомарное сохранение без перезаписи.</summary>
internal static class DownloadFiles
{
    internal const int MaxBaseNameLength = 120;

    private static readonly HashSet<char> InvalidChars = BuildInvalidChars();
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    internal static string DefaultDirectory
    {
        get
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                home = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
            if (string.IsNullOrWhiteSpace(home))
                home = Path.GetTempPath();
            return Path.Combine(home, "Downloads", "Vesper");
        }
    }

    private static HashSet<char> BuildInvalidChars()
    {
        var set = new HashSet<char>(Path.GetInvalidFileNameChars())
        {
            '<', '>', ':', '"', '/', '\\', '|', '?', '*',
        };
        for (int i = 0; i < 32; i++) set.Add((char)i);
        set.Add((char)0x7f);
        return set;
    }

    internal static string SanitizeSegment(string? value, int maxLength = 80, string fallback = "Видео")
    {
        if (maxLength < 0) maxLength = 0;
        if (value is null) return fallback;
        var builder = new StringBuilder(value.Length);
        bool pendingSpace = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                if (pendingSpace && builder.Length > 0) builder.Append(' ');
                pendingSpace = false;
                builder.Append(c).Append(value[i + 1]);
                i++;
                continue;
            }
            if (char.IsSurrogate(c) || InvalidChars.Contains(c) || char.IsControl(c) || IsFormatChar(c))
            {
                if (builder.Length > 0) pendingSpace = true;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                if (builder.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace && builder.Length > 0) builder.Append(' ');
            pendingSpace = false;
            builder.Append(c);
        }
        string text = builder.ToString().Trim(' ', '.');
        if (text.Length > maxLength)
        {
            int cut = maxLength;
            if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
            text = text[..cut].Trim(' ', '.');
        }
        if (text.Length == 0 || text == "." || text == "..") return fallback;
        int dot = text.IndexOf('.');
        string stem = (dot >= 0 ? text[..dot] : text).TrimEnd(' ');
        if (ReservedNames.Contains(stem) || ReservedNames.Contains(text))
            text = "_" + text;
        return text;
    }

    private static bool IsFormatChar(char c) =>
        char.GetUnicodeCategory(c) == UnicodeCategory.Format;

    internal static string BuildBaseName(Film? film, int season, int episode, string? quality, string? source)
    {
        var parts = new List<string>(4);
        parts.Add(SanitizeSegment(film?.Title, 64, "Видео"));
        if (film is not null && film.Series && season > 0 && episode > 0)
            parts.Add(string.Format(CultureInfo.InvariantCulture, "S{0:00}E{1:00}", season, episode));
        string q = SanitizeSegment(quality, 16, "");
        if (q.Length > 0) parts.Add(q);
        string s = SanitizeSegment(source, 30, "");
        if (s.Length > 0) parts.Add(s);
        return SanitizeSegment(string.Join(" — ", parts), MaxBaseNameLength, "Видео");
    }

    internal static string CheckDestination(string directory)
    {
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new DownloadException("Папка недоступна. Выберите другую папку.");
        try
        {
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            using var probe = new FileStream(Path.Combine(path, Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new DownloadException("Не удалось записать файл в эту папку. Выберите другую.", ex);
        }
    }

    internal static void EnsureDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new DownloadException("Не удалось создать папку загрузок", ex);
        }
    }

    internal static string CreateUniquePartPath(string directory, string baseName)
    {
        for (int attempt = 0; attempt < 32; attempt++)
        {
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            string path = Path.Combine(directory, baseName + "." + token + ".part");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
        throw new DownloadException("Не удалось создать временный файл");
    }

    internal static FileStream CreateExclusiveFile(string path)
    {
        try
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException ex)
        {
            throw new DownloadException("Не удалось создать временный файл. Проверьте папку загрузок", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DownloadException("Нет доступа к папке загрузок", ex);
        }
    }

    /// <summary>Атомарно переносит .part в итоговый файл; существующие файлы никогда не перезаписываются.</summary>
    internal static string CommitPart(string partPath, string directory, string baseName, string extension)
    {
        for (int number = 1; number <= 9999; number++)
        {
            string fileName = number == 1
                ? baseName + extension
                : baseName + " (" + number.ToString(CultureInfo.InvariantCulture) + ")" + extension;
            string candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate) || Directory.Exists(candidate)) continue;
            try
            {
                File.Move(partPath, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException ex)
            {
                if (File.Exists(candidate) || Directory.Exists(candidate)) continue;
                throw new DownloadException("Не удалось сохранить файл в папку загрузок", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new DownloadException("Нет доступа к папке загрузок", ex);
            }
        }
        throw new DownloadException("Не удалось подобрать свободное имя файла");
    }

    internal static void TryDeletePartial(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // Временный файл не критичен для работы приложения.
        }
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes < 0) return string.Empty;
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " Б";
        if (bytes < 1024 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0.#} КБ", bytes / 1024d);
        if (bytes < 1024L * 1024 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0.#} МБ", bytes / (1024d * 1024d));
        return string.Format(CultureInfo.InvariantCulture, "{0:0.##} ГБ", bytes / (1024d * 1024d * 1024d));
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    internal static bool RevealInFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (!File.Exists(path)) return false;
            int hr = SHParseDisplayName(path, IntPtr.Zero, out IntPtr pidl, 0, out _);
            if (hr != 0 || pidl == IntPtr.Zero) return false;
            try
            {
                return SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0) == 0;
            }
            finally
            {
                ILFree(pidl);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }
}
