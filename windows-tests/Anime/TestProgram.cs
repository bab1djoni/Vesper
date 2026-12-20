using System.Text.Json;

namespace Vesper.Tests;

internal static class TestProgram
{
    internal static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        bool live = args.Any(arg => string.Equals(arg, "--live", StringComparison.OrdinalIgnoreCase));
        List<(string Name, Func<Task> Run)> tests = new();
        AniLibertyTests.Register(tests);
        RustAnimeTests.Register(tests);
        ServiceTests.Register(tests);
        if (live || args.Contains("--live-animego")) LiveTests.RegisterAnimeGo(tests);
        if (live || args.Contains("--live-sites")) LiveTests.RegisterSites(tests);
        if (live) LiveTests.Register(tests);
        else if (args.Contains("--live-aniliberty")) LiveTests.RegisterAniLiberty(tests);
        else if (!args.Contains("--live-sites") && !args.Contains("--live-animego")) Console.WriteLine("Live network checks are opt-in: run with --live");
        int failed = 0;
        foreach ((string name, Func<Task> run) in tests)
        {
            try
            {
                await run().ConfigureAwait(false);
                Console.WriteLine("PASS " + name);
            }
            catch (Exception error)
            {
                failed++;
                Console.WriteLine("FAIL " + name);
                Console.WriteLine(error);
            }
        }
        Console.WriteLine($"Total: {tests.Count}, passed: {tests.Count - failed}, failed: {failed}");
        return failed == 0 ? 0 : 1;
    }
}

internal static class Check
{
    internal static void True(bool condition, string? message = null)
    {
        if (!condition) throw new Exception(message ?? "Expected true");
    }

    internal static void False(bool condition, string? message = null)
    {
        if (condition) throw new Exception(message ?? "Expected false");
    }

    internal static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message ?? "Values differ"}: expected <{expected}>, actual <{actual}>");
    }

    internal static void Same(string expected, string actual, string? message = null)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new Exception($"{message ?? "Strings differ"}: expected <{expected}>, actual <{actual}>");
    }

    internal static void Empty<T>(IReadOnlyList<T> list, string? message = null)
    {
        if (list == null || list.Count != 0)
            throw new Exception($"{message ?? "Expected empty list"}: count {list?.Count}");
    }

    internal static void Count<T>(int expected, IReadOnlyList<T> list, string? message = null)
    {
        if (list == null || list.Count != expected)
            throw new Exception($"{message ?? "Unexpected count"}: expected {expected}, actual {list?.Count}");
    }

    internal static void SequenceEmpty<T>(IEnumerable<T> items, string? message = null)
    {
        if (items.Any()) throw new Exception(message ?? "Expected empty sequence");
    }

    internal static TException Throws<TException>(Action action, string? message = null)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException expected)
        {
            return expected;
        }
        catch (Exception other)
        {
            throw new Exception($"{message ?? "Wrong exception"}: expected {typeof(TException).Name}, got {other.GetType().Name}: {other.Message}");
        }
        throw new Exception($"{message ?? "No exception"}: expected {typeof(TException).Name}");
    }

    internal static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string? message = null)
        where TException : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TException expected)
        {
            return expected;
        }
        catch (Exception other)
        {
            throw new Exception($"{message ?? "Wrong exception"}: expected {typeof(TException).Name}, got {other.GetType().Name}: {other.Message}");
        }
        throw new Exception($"{message ?? "No exception"}: expected {typeof(TException).Name}");
    }

    internal static JsonElement Json(string body)
    {
        return JsonDocument.Parse(body).RootElement;
    }

    internal static Film AnimeSeries(
        string title,
        string original,
        int year,
        int season = 1,
        int shiki = 0,
        int liberty = 0,
        string id = "")
    {
        if (id.Length == 0) id = "anime-" + (shiki > 0 ? shiki : 1);
        return new Film(id, title, original, year, true, true, "", "", "", 0, 0, season, shiki, liberty);
    }

    internal static Film AnimeMovie(
        string title,
        string original,
        int year,
        int shiki = 0,
        int liberty = 0,
        string id = "")
    {
        if (id.Length == 0) id = "anime-" + (shiki > 0 ? shiki : 1);
        return new Film(id, title, original, year, false, true, "", "", "", 0, 0, 0, shiki, liberty);
    }
}
