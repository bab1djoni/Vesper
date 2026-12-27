using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Vesper;

namespace Vesper.StateTests;

internal static class Program
{
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        if (args.Length == 3 && args[0] == "--child")
            return RunChild(args[1], args[2]);
        return RunAll();
    }

    private static int RunAll()
    {
        string root = Path.Combine(Path.GetTempPath(), "vesper-state-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        int failed = 0;
        int total = 0;

        void Test(string name, Action body)
        {
            total++;
            string dir = Path.Combine(root, total.ToString());
            Directory.CreateDirectory(dir);
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                body();
                Console.WriteLine($"PASS {name} ({watch.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.Message}");
            }
        }

        try
        {
            Test("poster bridge reuses legacy Windows cache names", () =>
            {
                string hash = new string('a', 64);
                var request = new { op = "poster.lookup", directory = root, hash };
                byte[] bytes = [0, 255, 10];
                if (!PlaybackCore.StorePoster(request, bytes) ||
                    !PlaybackCore.Call(request).GetProperty("fresh").GetBoolean() ||
                    !File.ReadAllBytes(Path.Combine(root, hash + ".img")).SequenceEqual(bytes))
                    throw new Exception("Poster was not saved under its original name.");
            });

            Test("a damaged file is backed up before the first save", () =>
            {
                foreach (string original in new[] { "{broken", "null", "   " })
                {
                    string dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(dir);
                    string file = Path.Combine(dir, "state.json");
                    File.WriteAllText(file, original);
                    RunPhase(dir, "broken");
                    string copy = Directory.GetFiles(dir, "state.corrupt-*.json").Single();
                    if (File.ReadAllText(copy) != original) throw new Exception("backup changed");
                    using var restored = JsonDocument.Parse(File.ReadAllText(file));
                }
            });
            Test("read failure protects the original state", () =>
            {
                string dir = Path.Combine(root, "blocked");
                Directory.CreateDirectory(Path.Combine(dir, "state.json"));
                RunPhase(dir, "blocked");
            });

            Test("legacy state keeps favorites and progress, completed history survives restart", () =>
            {
                string dataDir = Path.Combine(root, "legacy");
                Directory.CreateDirectory(dataDir);
                SaveLegacyState(dataDir);
                RunPhase(dataDir, "legacy-read");
                RunPhase(dataDir, "legacy-verify");
            });

            Test("completion boundary, favorites, progress and restart", () =>
            {
                string dataDir = Path.Combine(root, "completion");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "completion-seed");
                RunPhase(dataDir, "completion-verify");
            });

            Test("partial, short, invalid and unknown ids are not watched", () =>
            {
                string dataDir = Path.Combine(root, "partial");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "partial-only");
                RunPhase(dataDir, "partial-verify");
            });

            Test("completed viewing history dedupes and uses one entry per film", () =>
            {
                string dataDir = Path.Combine(root, "dedupe");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "dedupe-seed");
                string statePath = Path.Combine(dataDir, "state.json");
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(statePath));
                JsonElement watched = doc.RootElement.GetProperty("Watched");
                if (watched.ValueKind != JsonValueKind.Array || watched.GetArrayLength() != 1)
                    throw new Exception("expected one watched entry, got " + watched);
                JsonElement entry = watched[0];
                if (entry.GetProperty("Film").GetProperty("Id").GetString() != "zona/movie/repeat")
                    throw new Exception("watched entry lost film metadata");
                if (entry.GetProperty("Season").GetInt32() != 2 || entry.GetProperty("Episode").GetInt32() != 7)
                    throw new Exception("watched entry did not update season/episode");
            });

            Test("completed viewing does not erase another film progress or favorites", () =>
            {
                string dataDir = Path.Combine(root, "isolation");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "isolation-seed");
                RunPhase(dataDir, "isolation-verify");
            });

            Test("ordinary series stays visible after an episode, keeps other episode progress and favorite across restart", () =>
            {
                string dataDir = Path.Combine(root, "series");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "series-seed");
                RunPhase(dataDir, "series-verify");
            });

            Test("anime stays visible until all known episodes are watched across restart", () =>
            {
                string dataDir = Path.Combine(root, "anime");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "anime-seed");
                RunPhase(dataDir, "anime-verify-incomplete");
                RunPhase(dataDir, "anime-verify-complete");
            });

            Test("same episode number in different seasons keeps separate progress across completion and restart", () =>
            {
                string dataDir = Path.Combine(root, "seasons");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "seasons-seed");
                RunPhase(dataDir, "seasons-verify-restart");
                RunPhase(dataDir, "seasons-verify-completion");
            });

            Test("anime completion does not mix episodes from different seasons", () =>
            {
                string dataDir = Path.Combine(root, "anime-seasons");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "anime-seasons");
            });

            Test("updated catalog anime with a new episode stays visible and completes after watching it", () =>
            {
                string dataDir = Path.Combine(root, "catalog-update");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "catalog-update-seed");
                RunPhase(dataDir, "catalog-update-verify-visible");
                RunPhase(dataDir, "catalog-update-verify-complete");
            });

            Test("theme defaults to graphite and keeps a known choice across restart", () =>
            {
                string dataDir = Path.Combine(root, "theme");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "theme-default");
                File.WriteAllText(Path.Combine(dataDir, "state.json"),
                    JsonSerializer.Serialize(new
                    {
                        Version = 1, Theme = "nope", HideZeroSeeders = false,
                        DownloadDirectory = Path.Combine(dataDir, "VesperThemeKeep"),
                        Favorites = new[] { new Film("zona/movie/kept", "Kept", "", 2020, false, false, "", "", "", 0) }
                    }));
                RunPhase(dataDir, "theme-unknown");
                RunPhase(dataDir, "theme-warm");
                RunPhase(dataDir, "theme-verify-warm");
                RunPhase(dataDir, "theme-cool");
                RunPhase(dataDir, "theme-verify-cool");
                RunPhase(dataDir, "theme-black");
                RunPhase(dataDir, "theme-verify-black");
            });

            Test("seedless torrent filter defaults to hidden and survives restart", () =>
            {
                string dataDir = Path.Combine(root, "seeders");
                Directory.CreateDirectory(dataDir);
                RunPhase(dataDir, "seeders-default");
                RunPhase(dataDir, "seeders-off");
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "state.json")));
                if (!doc.RootElement.TryGetProperty("HideZeroSeeders", out JsonElement flag) || flag.ValueKind != JsonValueKind.False)
                    throw new Exception("expected HideZeroSeeders false in state.json");
                RunPhase(dataDir, "seeders-verify-off");
                RunPhase(dataDir, "seeders-on");
                using JsonDocument onDisk = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "state.json")));
                if (!onDisk.RootElement.TryGetProperty("HideZeroSeeders", out JsonElement onFlag) || onFlag.ValueKind != JsonValueKind.True)
                    throw new Exception("expected HideZeroSeeders true in state.json");
                RunPhase(dataDir, "seeders-verify-on");
            });
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }

        Console.WriteLine(failed == 0 ? $"ALL {total} TESTS PASSED" : $"{failed} OF {total} TESTS FAILED");
        return failed == 0 ? 0 : 1;
    }

    private static void SaveLegacyState(string dataDir)
    {
        var favorite = Film("zona/movie/old-fav", "Old Favorite");
        var progressFilm = Film("zona/movie/old-progress", "Old Progress");
        var legacyMovieWatched = Film("zona/movie/old-watched", "Old Watched");
        var legacySeriesWatched = Film("zona/series/legacy", "Legacy Series", series: true, episodes: 1);
        var legacyAnimeWatched = Film("anime/legacy", "Legacy Anime", series: true, episodes: 1, anime: true);
        var legacy = new
        {
            Version = 1,
            Favorites = new[] { favorite },
            Progress = new[]
            {
                new
                {
                    Film = progressFilm,
                    PositionMs = 120_000d,
                    DurationMs = 600_000d,
                    Season = 1,
                    Episode = 1,
                    UpdatedUtc = 1_700_000_000_000L,
                },
            },
            Watched = new[]
            {
                new { Film = legacyMovieWatched, Season = 1, Episode = 1, CompletedUtc = 1_700_000_000_000L },
                new { Film = legacySeriesWatched, Season = 1, Episode = 1, CompletedUtc = 1_700_000_000_001L },
                new { Film = legacyAnimeWatched, Season = 1, Episode = 1, CompletedUtc = 1_700_000_000_002L },
            },
        };
        File.WriteAllText(
            Path.Combine(dataDir, "state.json"),
            JsonSerializer.Serialize(legacy, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Film Film(string id, string title, bool series = false, int episodes = 0, bool anime = false, int season = 1) =>
        new(id, title, title + " Original", 2020, series, anime, string.Empty, string.Empty, "Overview", 7.5, episodes, season);

    private static bool HasProgress(string filmId, int season, int episode, long positionMs)
    {
        return StateStore.GetProgressEntries().Any(p =>
            p.Film is not null && p.Film.Id == filmId && p.Season == season && p.Episode == episode &&
            (long)Math.Round(p.PositionMs) == positionMs);
    }

    private static int CountProgress(string filmId)
    {
        return StateStore.GetProgressEntries().Count(p => p.Film is not null && p.Film.Id == filmId);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static void RunPhase(string dataDir, string scenario)
    {
        string exe = Environment.ProcessPath ?? throw new Exception("cannot determine current executable");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string? assembly = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(assembly))
                throw new Exception("cannot determine test assembly path");
            psi.ArgumentList.Add(assembly);
        }
        psi.ArgumentList.Add("--child");
        psi.ArgumentList.Add(scenario);
        psi.ArgumentList.Add(dataDir);
        psi.Environment["VESPER_DATA_DIR"] = dataDir;

        using Process process = Process.Start(psi) ?? throw new Exception("failed to start child process");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30_000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new Exception($"phase '{scenario}' timed out");
        }
        if (process.ExitCode != 0)
            throw new Exception($"phase '{scenario}' failed ({process.ExitCode}): {stdout.Trim()} {stderr.Trim()}");
    }

    private static int RunChild(string scenario, string dataDir)
    {
        Environment.SetEnvironmentVariable("VESPER_DATA_DIR", dataDir);
        try
        {
            switch (scenario)
            {
                case "broken":
                    StateStore.EnsureLoaded();
                    if (StateStore.LoadWarning == null || !StateStore.SaveNow(out _)) throw new Exception("backup failed");
                    break;
                case "blocked":
                    StateStore.EnsureLoaded();
                    Directory.Delete(StateStore.StateFile);
                    if (StateStore.SaveNow(out _) || File.Exists(StateStore.StateFile)) throw new Exception("state overwritten");
                    break;
                case "legacy-read": LegacyRead(); break;
                case "legacy-verify": LegacyVerify(); break;
                case "completion-seed": CompletionSeed(); break;
                case "completion-verify": CompletionVerify(); break;
                case "partial-only": PartialOnly(); break;
                case "partial-verify": PartialVerify(); break;
                case "dedupe-seed": DedupeSeed(); break;
                case "isolation-seed": IsolationSeed(); break;
                case "isolation-verify": IsolationVerify(); break;
                case "series-seed": SeriesSeed(); break;
                case "series-verify": SeriesVerify(); break;
                case "anime-seed": AnimeSeed(); break;
                case "anime-verify-incomplete": AnimeVerifyIncomplete(); break;
                case "anime-verify-complete": AnimeVerifyComplete(); break;
                case "seasons-seed": SeasonsSeed(); break;
                case "seasons-verify-restart": SeasonsVerifyRestart(); break;
                case "seasons-verify-completion": SeasonsVerifyCompletion(); break;
                case "anime-seasons": AnimeSeasons(); break;
                case "catalog-update-seed": CatalogUpdateSeed(); break;
                case "catalog-update-verify-visible": CatalogUpdateVerifyVisible(); break;
                case "catalog-update-verify-complete": CatalogUpdateVerifyComplete(); break;
                case "theme-default": Check(StateStore.Theme == "graphite", "missing theme must be graphite"); break;
                case "theme-unknown":
                    Check(StateStore.Theme == "graphite", "unknown theme must fall back to graphite");
                    Check(!StateStore.HideZeroSeeders, "unknown theme must keep the torrent filter");
                    Check(StateStore.IsFavorite("zona/movie/kept"), "unknown theme must keep favorites");
                    Check(StateStore.DownloadDirectory == Path.Combine(dataDir, "VesperThemeKeep"), "unknown theme must keep the download folder");
                    break;
                case "theme-warm":
                    Check(StateStore.SaveTheme("warm"), "could not save warm");
                    Check(!StateStore.SaveTheme("pine"), "removed theme was saved");
                    Check(StateStore.Theme == "warm", "theme did not change");
                    break;
                case "theme-verify-warm": Check(StateStore.Theme == "warm", "warm theme did not survive restart"); break;
                case "theme-cool": Check(StateStore.SaveTheme("cool"), "could not save cool"); break;
                case "theme-verify-cool": Check(StateStore.Theme == "cool", "cool theme did not survive restart"); break;
                case "theme-black": Check(StateStore.SaveTheme("black"), "could not save black"); break;
                case "theme-verify-black": Check(StateStore.Theme == "black", "black theme did not survive restart"); break;
                case "seeders-default": Check(StateStore.HideZeroSeeders, "missing filter must hide seedless torrents"); break;
                case "seeders-off":
                    Check(StateStore.SaveHideZeroSeeders(false), "could not save hidden seeders off");
                    Check(!StateStore.HideZeroSeeders, "filter stayed on");
                    break;
                case "seeders-verify-off": Check(!StateStore.HideZeroSeeders, "cleared filter did not survive restart"); break;
                case "seeders-on":
                    Check(StateStore.SaveHideZeroSeeders(true), "could not save hidden seeders on");
                    Check(StateStore.HideZeroSeeders, "filter stayed off");
                    break;
                case "seeders-verify-on": Check(StateStore.HideZeroSeeders, "enabled filter did not survive restart"); break;
                default: throw new Exception("unknown scenario: " + scenario);
            }
            Console.WriteLine("PASS " + scenario);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL " + scenario + ": " + ex.Message);
            return 1;
        }
    }

    private static void LegacyRead()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning: " + StateStore.LoadWarning);
        Check(StateStore.IsFavorite("zona/movie/old-fav"), "legacy favorite lost");
        Check(StateStore.HideZeroSeeders, "legacy state must keep the default torrent filter");
        Check(StateStore.Theme == "graphite", "legacy state must keep the graphite theme");
        ProgressEntry? oldProgress = StateStore.GetProgress("zona/movie/old-progress");
        Check(oldProgress is not null && oldProgress.PositionMs == 120_000 && oldProgress.DurationMs == 600_000,
            "legacy progress lost");
        Check(!StateStore.IsWatched("zona/movie/old-progress"), "old partial progress must not be watched");
        Check(!StateStore.IsWatched("zona/movie/old-fav"), "favorite without viewing must not be watched");
        Check(StateStore.IsWatched("zona/movie/old-watched"), "legacy watched movie lost");
        Check(!StateStore.IsWatched("zona/series/legacy"), "legacy watched series must not hide it");
        Check(!StateStore.IsWatched("anime/legacy"), "legacy watched anime must not hide it");

        var completed = Film("zona/movie/new-completed", "New Completed");
        StateStore.UpdateProgress(completed, 2, 5, 990_000, 1_000_000);
        Check(StateStore.IsWatched(completed.Id), "completed film is not watched");
        Check(StateStore.GetProgress(completed.Id) is null, "completed film still has progress");

        var partial = Film("zona/movie/new-partial", "New Partial");
        StateStore.UpdateProgress(partial, 1, 3, 50_000, 500_000);
        var remove = partial with { Id = "history-test" };
        StateStore.UpdateProgress(remove, 1, 3, 50_000, 500_000);
        StateStore.Forget(StateStore.History().Single(e => e.Film?.Id == remove.Id));
        Check(!StateStore.History().Any(e => e.Film?.Id == remove.Id), "history removal");
        Check(!StateStore.IsWatched(partial.Id), "partial film must not be watched");
        Check(StateStore.GetProgress(partial.Id) is { PositionMs: 50_000 }, "new progress not stored");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void LegacyVerify()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        Check(StateStore.IsFavorite("zona/movie/old-fav"), "legacy favorite lost after restart");
        ProgressEntry? oldProgress = StateStore.GetProgress("zona/movie/old-progress");
        Check(oldProgress is not null && oldProgress.PositionMs == 120_000 && oldProgress.DurationMs == 600_000,
            "legacy progress lost after restart");
        Check(!StateStore.IsWatched("zona/movie/old-progress"), "legacy partial progress became watched");
        Check(StateStore.IsWatched("zona/movie/old-watched"), "legacy watched movie lost after restart");
        Check(!StateStore.IsWatched("zona/series/legacy"), "legacy watched series hid it after restart");
        Check(!StateStore.IsWatched("anime/legacy"), "legacy watched anime hid it after restart");
        Check(StateStore.IsWatched("zona/movie/new-completed"), "watched history lost after restart");
        ProgressEntry? newProgress = StateStore.GetProgress("zona/movie/new-partial");
        Check(newProgress is not null && newProgress.PositionMs == 50_000, "new progress lost after restart");
        Check(!StateStore.IsWatched("zona/movie/new-partial"), "partial film became watched after restart");
    }

    private static void CompletionSeed()
    {
        var favorite = Film("zona/movie/favorite", "Favorite");
        Check(StateStore.ToggleFavorite(favorite), "favorite toggle failed");
        var target = Film("zona/movie/target", "Target");
        var other = Film("zona/movie/other", "Other");

        StateStore.UpdateProgress(other, 1, 1, 60_000, 600_000);
        StateStore.UpdateProgress(target, 1, 4, 969_000, 1_000_000);
        Check(!StateStore.IsWatched(target.Id), "96.9% must not be watched yet");
        Check(StateStore.GetProgress(target.Id) is not null, "96.9% progress must be kept");

        StateStore.UpdateProgress(target, 1, 4, 970_000, 1_000_000);
        Check(StateStore.IsWatched(target.Id), "97% completed film is not watched");
        Check(StateStore.GetProgress(target.Id) is null, "completed film progress was not removed");
        Check(!StateStore.IsWatched(other.Id), "partial film must not be watched");
        Check(StateStore.GetProgress(other.Id) is { PositionMs: 60_000 }, "other film progress lost");
        Check(StateStore.IsFavorite(favorite.Id), "favorite lost on completion");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void CompletionVerify()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        Check(StateStore.IsWatched("zona/movie/target"), "completed film not watched after restart");
        Check(StateStore.GetProgress("zona/movie/target") is null, "completed film has progress after restart");
        Check(!StateStore.IsWatched("zona/movie/other"), "partial film became watched after restart");
        Check(StateStore.GetProgress("zona/movie/other") is { PositionMs: 60_000 }, "other film progress lost after restart");
        Check(StateStore.IsFavorite("zona/movie/favorite"), "favorite lost after restart");
    }

    private static void PartialOnly()
    {
        var partial = Film("zona/movie/partial", "Partial");
        var shortClip = Film("zona/movie/short", "Short");
        var unknownDuration = Film("zona/movie/no-duration", "No Duration");
        var zero = Film("zona/movie/zero", "Zero");
        var negative = Film("zona/movie/negative", "Negative");

        StateStore.UpdateProgress(partial, 1, 1, 100_000, 600_000);
        StateStore.UpdateProgress(shortClip, 1, 1, 4_999, 600_000);
        StateStore.UpdateProgress(unknownDuration, 1, 1, 10_000, 0);
        StateStore.UpdateProgress(zero, 1, 1, 0, 600_000);
        StateStore.UpdateProgress(negative, 1, 1, -500, 600_000);

        Check(!StateStore.IsWatched(partial.Id), "partial must not be watched");
        Check(StateStore.GetProgress(partial.Id) is { PositionMs: 100_000 }, "partial progress missing");
        Check(!StateStore.IsWatched(shortClip.Id), "sub-threshold viewing must not be watched");
        Check(StateStore.GetProgress(shortClip.Id) is null, "sub-threshold viewing must not create progress");
        Check(!StateStore.IsWatched(unknownDuration.Id), "unknown duration must not be watched");
        Check(!StateStore.IsWatched(zero.Id), "zero position must not be watched");
        Check(!StateStore.IsWatched(negative.Id), "negative position must not be watched");
        Check(!StateStore.IsWatched(string.Empty), "empty id must not be watched");
        Check(!StateStore.IsWatched("   "), "blank id must not be watched");
        Check(!StateStore.IsWatched(null!), "null id must not be watched");
        Check(!StateStore.IsWatched("zona/movie/missing"), "missing id must not be watched");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void PartialVerify()
    {
        StateStore.EnsureLoaded();
        Check(!StateStore.IsWatched("zona/movie/partial"), "partial became watched after restart");
        Check(StateStore.GetProgress("zona/movie/partial") is { PositionMs: 100_000 }, "partial progress lost after restart");
        Check(!StateStore.IsWatched("zona/movie/short"), "short viewing became watched");
        Check(!StateStore.IsWatched("zona/movie/no-duration"), "unknown duration became watched");
        Check(!StateStore.IsWatched("zona/movie/zero"), "zero position became watched");
        Check(!StateStore.IsWatched("zona/movie/negative"), "negative position became watched");

        var shortCompleted = Film("zona/movie/short-completed", "Short Completed");
        StateStore.UpdateProgress(shortCompleted, 1, 1, 980, 1_000);
        var unseen = Film("zona/movie/short-unseen", "Unseen");
        Check(StateStore.CompletedIds([shortCompleted, unseen]).SetEquals([shortCompleted.Id]), "batch watched flags");
        Check(StateStore.IsWatched(shortCompleted.Id), "finished short clip must be watched");
        Check(StateStore.GetProgress(shortCompleted.Id) is null, "finished short clip must not keep progress");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void DedupeSeed()
    {
        var film = Film("zona/movie/repeat", "Repeat");
        StateStore.UpdateProgress(film, 1, 2, 500_000, 500_000);
        StateStore.UpdateProgress(film, 2, 7, 1_000_000, 1_000_000);
        Check(StateStore.IsWatched(film.Id), "repeat film not watched");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void IsolationSeed()
    {
        var keep = Film("zona/movie/keep-progress", "Keep Progress");
        var finish = Film("zona/movie/finish-me", "Finish Me");
        var favorite = Film("zona/movie/fav", "Favorite");
        StateStore.ToggleFavorite(favorite);
        StateStore.UpdateProgress(keep, 1, 1, 300_000, 600_000);
        StateStore.UpdateProgress(finish, 1, 1, 300_000, 600_000);
        StateStore.UpdateProgress(finish, 1, 1, 600_000, 600_000);
        Check(StateStore.IsWatched(finish.Id), "finished film not watched");
        Check(StateStore.GetProgress(finish.Id) is null, "finished film kept progress");
        Check(StateStore.GetProgress(keep.Id) is { PositionMs: 300_000 }, "other progress lost");
        Check(StateStore.IsFavorite(favorite.Id), "favorite lost");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void IsolationVerify()
    {
        StateStore.EnsureLoaded();
        Check(StateStore.IsWatched("zona/movie/finish-me"), "watched flag lost");
        Check(StateStore.GetProgress("zona/movie/finish-me") is null, "finished film progress reappeared");
        Check(StateStore.GetProgress("zona/movie/keep-progress") is { PositionMs: 300_000 }, "other progress lost after restart");
        Check(!StateStore.IsWatched("zona/movie/keep-progress"), "partial film watched after restart");
        Check(StateStore.IsFavorite("zona/movie/fav"), "favorite lost after restart");
    }

    private static void SeriesSeed()
    {
        var favorite = Film("zona/series/fav", "Series Favorite", series: true, episodes: 2);
        Check(StateStore.ToggleFavorite(favorite), "favorite toggle failed");
        var series = Film("zona/series/show", "Show", series: true, episodes: 2);

        StateStore.UpdateProgress(series, 1, 2, 300_000, 1_000_000);
        StateStore.UpdateProgress(series, 1, 1, 500_000, 1_000_000);
        StateStore.UpdateProgress(series, 1, 1, 969_000, 1_000_000);
        Check(!StateStore.IsWatched(series.Id), "96.9% episode must not hide series");
        Check(HasProgress(series.Id, 1, 1, 969_000), "96.9% episode progress must be kept");
        Check(HasProgress(series.Id, 1, 2, 300_000), "other episode progress lost before completion");

        StateStore.UpdateProgress(series, 1, 1, 970_000, 1_000_000);
        Check(!StateStore.IsWatched(series.Id), "one watched episode must not hide series");
        Check(!HasProgress(series.Id, 1, 1, 970_000), "completed episode progress was not removed");
        Check(HasProgress(series.Id, 1, 2, 300_000), "completing episode erased another episode progress");
        Check(CountProgress(series.Id) == 1, "expected only the other episode progress");
        Check(StateStore.IsFavorite(favorite.Id), "favorite lost on episode completion");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void SeriesVerify()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        var series = Film("zona/series/show", "Show", series: true, episodes: 2);
        Check(!StateStore.IsWatched(series.Id), "series became watched after restart");
        Check(!HasProgress(series.Id, 1, 1, 970_000), "completed episode progress reappeared");
        Check(HasProgress(series.Id, 1, 2, 300_000), "other episode progress lost after restart");
        Check(StateStore.IsFavorite("zona/series/fav"), "favorite lost after restart");

        StateStore.UpdateProgress(series, 1, 2, 970_000, 1_000_000);
        Check(!StateStore.IsWatched(series.Id), "ordinary series must stay visible when all listed episodes watched");
        Check(CountProgress(series.Id) == 0, "completed episode left progress for series");
        Check(StateStore.IsFavorite("zona/series/fav"), "favorite lost after last listed episode");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void AnimeSeed()
    {
        var favorite = Film("anime/fav", "Anime Favorite", series: true, episodes: 2, anime: true);
        Check(StateStore.ToggleFavorite(favorite), "favorite toggle failed");
        var anime = Film("anime/show", "Anime Show", series: true, episodes: 2, anime: true);

        StateStore.UpdateProgress(anime, 1, 2, 400_000, 1_000_000);
        StateStore.UpdateProgress(anime, 1, 1, 500_000, 1_000_000);
        StateStore.UpdateProgress(anime, 1, 1, 969_000, 1_000_000);
        Check(!StateStore.IsWatched(anime.Id), "96.9% anime episode must not hide series");
        Check(HasProgress(anime.Id, 1, 1, 969_000), "96.9% anime episode progress must be kept");
        Check(HasProgress(anime.Id, 1, 2, 400_000), "other anime episode progress lost before completion");

        StateStore.UpdateProgress(anime, 1, 1, 970_000, 1_000_000);
        Check(!StateStore.IsWatched(anime.Id), "partially watched anime must not be hidden");
        Check(!HasProgress(anime.Id, 1, 1, 970_000), "completed anime episode progress was not removed");
        Check(HasProgress(anime.Id, 1, 2, 400_000), "completing anime episode erased another episode progress");
        Check(CountProgress(anime.Id) == 1, "expected only the other anime episode progress");
        Check(StateStore.IsFavorite(favorite.Id), "anime favorite lost on episode completion");

        var unknown = Film("anime/unknown", "Unknown Episodes", series: true, episodes: 0, anime: true);
        StateStore.UpdateProgress(unknown, 1, 1, 970_000, 1_000_000);
        Check(!StateStore.IsWatched(unknown.Id), "anime with unknown episode count must not be hidden");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void AnimeVerifyIncomplete()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        var anime = Film("anime/show", "Anime Show", series: true, episodes: 2, anime: true);
        Check(!StateStore.IsWatched(anime.Id), "partially watched anime became watched after restart");
        Check(!HasProgress(anime.Id, 1, 1, 970_000), "completed anime episode progress reappeared");
        Check(HasProgress(anime.Id, 1, 2, 400_000), "other anime episode progress lost after restart");
        Check(!StateStore.IsWatched("anime/unknown"), "anime with unknown episode count became watched after restart");
        Check(StateStore.IsFavorite("anime/fav"), "anime favorite lost after restart");

        StateStore.UpdateProgress(anime, 1, 2, 970_000, 1_000_000);
        Check(StateStore.IsWatched(anime.Id), "fully watched anime is not watched");
        Check(CountProgress(anime.Id) == 0, "fully watched anime kept progress");
        Check(StateStore.IsFavorite("anime/fav"), "anime favorite lost after full completion");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void AnimeVerifyComplete()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        Check(StateStore.IsWatched("anime/show"), "fully watched anime status lost after restart");
        Check(CountProgress("anime/show") == 0, "fully watched anime progress reappeared after restart");
        Check(!StateStore.IsWatched("anime/unknown"), "anime with unknown episode count became watched");
        Check(!StateStore.IsWatched("anime/fav"), "unwatched anime with favorite became watched");
        Check(StateStore.IsFavorite("anime/fav"), "anime favorite lost after restart");
    }

    private static void SeasonsSeed()
    {
        var series = Film("zona/series/multi", "Multi", series: true, episodes: 2);
        var movie = Film("zona/movie/exact", "Exact Movie");
        StateStore.UpdateProgress(series, 1, 1, 100_000, 1_000_000);
        StateStore.UpdateProgress(series, 2, 1, 700_000, 1_000_000,
            new WatchSource("torrents", Release: "release-id", FileIndex: 2,
                Track: new SavedAudio(4, "Оригинал")));
        var voice = new WatchSource("online", "tsm", "TSM", 1080);
        var lower = new StreamOption("label", "temporary", 720, "TSM") { AnimeProvider = "tsm" };
        Check(voice.Match([lower, lower with { Height = 1080, Studio = "other" }]) == lower,
            "resume must preserve voice before quality");
        var publication = new VideoSource(VideoRequest.From(movie, 0, 0), "ОК", "123", "Дубляж", 600);
        var original = new StreamOption("label", "temporary", 720, "Дубляж")
            { Source = publication, Track = new SavedAudio(3, "Оригинал") };
        var other = original with { Source = publication with { Key = "456" } };
        var saved = WatchSource.From(original);
        Check(saved.Match([other, original with { Height = 1080 }], complete: false) == null,
            "wait for the saved publication and quality until the last snapshot");
        Check(saved.Match([other, original], complete: false) == original,
            "the saved version can start from a partial snapshot");
        Check(saved.Match([other, original]) == original, "preserve the original publication");
        StateStore.UpdateProgress(movie, 0, 0, 60_000, 600_000, saved);

        Check(StateStore.GetProgress(series.Id, 1, 1) is { PositionMs: 100_000 }, "season 1 episode 1 position mismatch");
        Check(StateStore.GetProgress(series.Id, 2, 1) is { PositionMs: 700_000 }, "season 2 episode 1 position mismatch");
        ProgressEntry? latest = StateStore.GetProgress(series.Id);
        Check(latest is not null && latest.Season == 2 && latest.Episode == 1 && latest.PositionMs == 700_000,
            "latest series progress is not season 2 episode 1");
        Check(StateStore.GetProgress(movie.Id, 0, 0) is { PositionMs: 60_000 }, "movie progress exact lookup failed");
        Check(CountProgress(series.Id) == 2, "expected two season progress entries");
        Check(StateStore.History(watching: true).Single(e => e.Film?.Id == series.Id).Source?.FileIndex == 2,
            "continue shelf must keep the latest episode and file");
        Check(StateStore.ResumeAt(new ProgressEntry { PositionMs = 9000, DurationMs = 9500 }) == 8500,
            "resume must leave one second of playback");
        Check(StateStore.ResumeAt(new ProgressEntry { PositionMs = 5500.5, DurationMs = 9500 }) == 5500,
            "legacy fractional positions round to even");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void SeasonsVerifyRestart()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        var series = Film("zona/series/multi", "Multi", series: true, episodes: 2);
        var movie = Film("zona/movie/exact", "Exact Movie");
        Check(StateStore.GetProgress(series.Id, 1, 1) is { PositionMs: 100_000 }, "season 1 episode 1 position lost after restart");
        Check(StateStore.GetProgress(series.Id, 2, 1) is { PositionMs: 700_000 }, "season 2 episode 1 position lost after restart");
        ProgressEntry? latest = StateStore.GetProgress(series.Id);
        Check(latest is not null && latest.Season == 2 && latest.Episode == 1 && latest.PositionMs == 700_000,
            "latest series progress changed after restart");
        Check(StateStore.GetProgress(movie.Id, 0, 0) is { PositionMs: 60_000 }, "movie progress lost after restart");
        Check(CountProgress(series.Id) == 2, "expected two season progress entries after restart");
        var online = StateStore.GetProgress(movie.Id, 0, 0)?.Source;
        Check(online?.Key == "123", "publication lost after restart");
        Check(online?.Track is { Id: 3, Label: "Оригинал" }, "online audio lost after restart");
        var publication = new VideoSource(VideoRequest.From(movie, 0, 0), "ОК", "123", "Дубляж", 600);
        var fresh = new StreamOption("label", "renewed", 720, "Дубляж") { Source = publication };
        Check(online!.RestoreAudio(fresh).Track == online.Track, "renewed URL must keep the audio track");
        Check(online.RestoreAudio(fresh with { Source = publication with { Key = "456" } }).Track == null &&
            online.RestoreAudio(fresh with { Studio = "Другая" }).Track == null,
            "a different publication or voice must not inherit the audio track");
        Check(online.RestoreAudio(fresh with { Height = 1080 }).Track == online.Track,
            "changing resolution on the same publication must keep the audio track");
        Check((online with { Key = null }).RestoreAudio(fresh with { Height = 1080, Source = null }).Track == null,
            "a missing publication key cannot establish a match across resolutions");

        var saved = StateStore.GetProgress(series.Id, 2, 1)?.Source;
        Check(saved?.AudioFor("release-id", 2) is { Id: 4, Label: "Оригинал" }, "torrent audio lost on restart");
        Check(saved?.AudioFor("other", 2) == null && saved?.AudioFor("release-id", 1) == null,
            "a different release or file must not inherit the audio track");
        StateStore.UpdateProgress(series, 2, 1, 970_000, 1_000_000);
        Check(StateStore.GetProgress(series.Id, 2, 1) is null, "completed season 2 episode still has progress");
        Check(StateStore.GetProgress(series.Id, 1, 1) is { PositionMs: 100_000 },
            "completing season 2 episode erased season 1 episode progress");
        Check(StateStore.ContinueProgress(series.Id) == null,
            "completing the latest episode must hide the title from Continue Watching");
        ProgressEntry? remaining = StateStore.GetProgress(series.Id);
        Check(remaining is not null && remaining.Season == 1 && remaining.Episode == 1 && remaining.PositionMs == 100_000,
            "latest progress after completion should be season 1 episode 1");
        Check(CountProgress(series.Id) == 1, "expected only season 1 progress after completion");
        Check(StateStore.GetProgress(movie.Id, 0, 0) is { PositionMs: 60_000 }, "movie progress lost after episode completion");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void SeasonsVerifyCompletion()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        var series = Film("zona/series/multi", "Multi", series: true, episodes: 2);
        var movie = Film("zona/movie/exact", "Exact Movie");
        Check(StateStore.GetProgress(series.Id, 2, 1) is null, "completed season 2 episode progress reappeared after restart");
        Check(StateStore.GetProgress(series.Id, 1, 1) is { PositionMs: 100_000 },
            "other season episode progress lost after restart");
        ProgressEntry? latest = StateStore.GetProgress(series.Id);
        Check(latest is not null && latest.Season == 1 && latest.Episode == 1 && latest.PositionMs == 100_000,
            "latest progress after completion did not survive restart");
        Check(StateStore.ContinueProgress(series.Id) == null, "finished title returned to Continue Watching after restart");
        Check(CountProgress(series.Id) == 1, "expected only season 1 progress after restart");
        Check(StateStore.GetProgress(movie.Id, 0, 0) is { PositionMs: 60_000 }, "movie progress lost after restart");
    }

    private static void AnimeSeasons()
    {
        var anime = Film("anime/seasons", "Anime Seasons", series: true, episodes: 2, anime: true);
        StateStore.UpdateProgress(anime, 1, 1, 970_000, 1_000_000);
        StateStore.UpdateProgress(anime, 2, 2, 970_000, 1_000_000);
        Check(!StateStore.IsWatched(anime.Id), "episodes from different anime seasons completed the series");
        Check(!StateStore.IsFilmWatched(anime), "IsFilmWatched mixed episodes from different anime seasons");

        StateStore.UpdateProgress(anime, 1, 2, 970_000, 1_000_000);
        Check(StateStore.IsFilmWatched(anime), "fully watched anime season 1 is not complete");
        Check(StateStore.IsWatched(anime.Id), "fully watched anime season 1 is not watched by id");

        var seasonTwo = Film("anime/season-two", "Anime Season Two", series: true, episodes: 2, anime: true, season: 2);
        StateStore.UpdateProgress(seasonTwo, 1, 1, 970_000, 1_000_000);
        StateStore.UpdateProgress(seasonTwo, 1, 2, 970_000, 1_000_000);
        Check(!StateStore.IsFilmWatched(seasonTwo), "anime season 2 was completed by season 1 history");
        StateStore.UpdateProgress(seasonTwo, 2, 1, 970_000, 1_000_000);
        Check(!StateStore.IsFilmWatched(seasonTwo), "incomplete anime season 2 was marked complete");
        StateStore.UpdateProgress(seasonTwo, 2, 2, 970_000, 1_000_000);
        Check(StateStore.IsFilmWatched(seasonTwo), "fully watched anime season 2 is not complete");
    }

    private static void CatalogUpdateSeed()
    {
        var oldCatalog = Film("anime/ongoing", "Ongoing", series: true, episodes: 2, anime: true);
        StateStore.UpdateProgress(oldCatalog, 1, 1, 970_000, 1_000_000);
        StateStore.UpdateProgress(oldCatalog, 1, 2, 970_000, 1_000_000);
        Check(StateStore.IsWatched(oldCatalog.Id), "completed old anime history should be watched");
        var newCatalog = oldCatalog with { Episodes = 3 };
        Check(!StateStore.IsFilmWatched(newCatalog), "updated anime was hidden by old history episode count");
        Check(StateStore.IsWatched(oldCatalog.Id), "legacy IsWatched should keep using history metadata");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void CatalogUpdateVerifyVisible()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        var newCatalog = Film("anime/ongoing", "Ongoing", series: true, episodes: 3, anime: true);
        Check(!StateStore.IsFilmWatched(newCatalog), "updated anime hidden by old history after restart");
        Check(StateStore.IsWatched(newCatalog.Id), "legacy IsWatched lost watched state after restart");

        StateStore.UpdateProgress(newCatalog, 1, 3, 970_000, 1_000_000);
        Check(StateStore.IsFilmWatched(newCatalog), "updated anime not complete after watching new episode");
        Check(StateStore.IsWatched(newCatalog.Id), "legacy IsWatched not complete after watching new episode");
        Check(StateStore.SaveNow(out string? error), "save failed: " + error);
    }

    private static void CatalogUpdateVerifyComplete()
    {
        StateStore.EnsureLoaded();
        Check(string.IsNullOrEmpty(StateStore.LoadWarning), "unexpected load warning after restart: " + StateStore.LoadWarning);
        var newCatalog = Film("anime/ongoing", "Ongoing", series: true, episodes: 3, anime: true);
        Check(StateStore.IsFilmWatched(newCatalog), "updated anime completion lost after restart");
        Check(StateStore.IsWatched(newCatalog.Id), "legacy watched state lost after restart");
    }
}
