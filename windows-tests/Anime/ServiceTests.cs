namespace Vesper.Tests;

internal static class ServiceTests
{
    internal static void Register(List<(string, Func<Task>)> tests)
    {
        tests.Add(("AnimeService: rejects invalid provider, film and episode inputs", RejectsInvalidAsync));
        tests.Add(("AnimeService: honors pre-canceled token", CancellationAsync));
    }

    private static async Task RejectsInvalidAsync()
    {
        Film series = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, 1, 40748);
        Film movie = Check.AnimeMovie("Твоё имя", "Kimi no Na wa.", 2016, 32281);
        Film foreign = new("film-1", "Магическая битва", "Jujutsu Kaisen", 2020, true, false, "", "", "", 0, 0, 1, 40748, 0);

        Check.Empty(await AnimeService.ResolveAsync(null!, 1, "aniliberty", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(foreign, 1, "aniliberty", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(foreign, 0, "animevost", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(series, 1, "", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(series, 1, "unknown", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(series, 1, "   ", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(series, 0, "aniliberty", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(series, -1, "aniliberty", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(series, 100000, "aniliberty", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(movie, 1, "aniliberty", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(movie, -1, "animevost", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(movie, 0, "tsm", CancellationToken.None));
        Check.Empty(await AnimeService.ResolveAsync(movie, 0, "tsm", CancellationToken.None));
    }

    private static async Task CancellationAsync()
    {
        Film series = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, 1, 40748);
        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        await Check.ThrowsAsync<OperationCanceledException>(() =>
            AnimeService.ResolveAsync(series, 1, "aniliberty", canceled.Token));
        await Check.ThrowsAsync<OperationCanceledException>(() =>
            AnimeService.ResolveAsync(null!, 1, "unknown", canceled.Token));
    }
}
