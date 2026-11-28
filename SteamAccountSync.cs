using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace GameHub;

internal sealed record SteamAchievementCheck(DateTimeOffset CheckedAt, int? Unlocked, int? Total)
{
    public bool IsDue(DateTimeOffset now) => CheckedAt.AddDays(7) <= now;
}

internal static class SteamAccountSync
{
    public const string Provider = "Steam conta";
    private const int AchievementsPerStartup = 24;

    public static async Task<string> RunAsync(LibraryDatabase database, HashSet<uint> catalogIds,
        IProgress<SteamDownloadProgress> progress, CancellationToken token)
    {
        if (catalogIds.Count == 0)
            return "";

        try
        {
            if (new WindowsCredentialStore().Read() is not { } saved || !ulong.TryParse(saved.UserName, out var account))
                return "";
            if (database.ReadProviderRetry(Provider) is { } until && until > DateTimeOffset.UtcNow)
                return $"Conta Steam em pausa até {until.ToLocalTime():dd/MM HH:mm}.";

            var games = await SteamLibrary.FetchAsync(account, saved.Secret, token);
            var owned = games.Where(game => catalogIds.Contains(game.AppId)).ToArray();
            database.SaveSteamPlaytimes(owned, token);

            var previous = database.ReadSteamAchievementChecks(account);
            var now = DateTimeOffset.UtcNow;
            var pending = owned.Where(game => previous.GetValueOrDefault(game.AppId)?.IsDue(now) != false)
                .OrderBy(game => previous.GetValueOrDefault(game.AppId)?.CheckedAt)
                .ThenByDescending(game => game.PlaytimeMinutes).ToArray();
            var batch = pending.Take(AchievementsPerStartup).ToArray();
            for (var i = 0; i < batch.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                progress.Report(new(i, batch.Length));
                await RefreshAchievementsAsync(database, account, saved.Secret, batch[i].AppId, token);
                if (i + 1 < batch.Length)
                    await Task.Delay(300, token);
            }
            progress.Report(new(batch.Length, batch.Length));

            var playtimes = owned.Count(game => game.PlaytimeMinutes.HasValue);
            var message = $"Conta Steam: {playtimes} tempos de jogo atualizados e {batch.Length} jogos verificados para conquistas.";
            return pending.Length == batch.Length ? message :
                $"{message} {pending.Length - batch.Length} ficam para as próximas aberturas.";
        }
        catch (ProviderRateLimitException error)
        {
            try
            {
                database.SaveProviderRetry(Provider, error.RetryAt);
            }
            catch (SqliteException)
            {
            }
            return $"Conta Steam em pausa até {error.RetryAt.ToLocalTime():dd/MM HH:mm}.";
        }
        catch (Exception error) when (error is Win32Exception or HttpRequestException or IOException or UnauthorizedAccessException
            or SqliteException or JsonException or InvalidDataException || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return "A atualização da conta Steam ficou pendente.";
        }
    }

    public static async Task<SteamAchievementCheck> RefreshAchievementsAsync(LibraryDatabase database,
        ulong account, string apiKey, uint appId, CancellationToken token)
    {
        var result = await SteamLibrary.FetchAchievementsAsync(appId, account, apiKey, token);
        token.ThrowIfCancellationRequested();
        var previous = result is null ? database.ReadSteamAchievements(account, appId) : null;
        var check = new SteamAchievementCheck(DateTimeOffset.UtcNow, result?.Unlocked ?? previous?.Unlocked,
            result?.Total ?? previous?.Total);
        database.SaveSteamAchievements(account, appId, check);
        return check;
    }

    public static string[] MarkTestedFromSavedAccount(LibraryDatabase database)
    {
        try
        {
            return new WindowsCredentialStore().Read() is { } saved && ulong.TryParse(saved.UserName, out var account)
                ? database.MarkTestedFromSteamAchievements(account) : [];
        }
        catch (Win32Exception)
        {
            return [];
        }
    }
}
