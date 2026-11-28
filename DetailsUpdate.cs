using System.Net;
using System.Net.Http;
using Microsoft.Data.Sqlite;

namespace GameHub;

internal sealed record DetailsUpdateOptions(string[] Order, bool AutomaticFallback)
{
    public static readonly string[] Providers = ["IGDB", "Wikidata", "Steam"];

    public static DetailsUpdateOptions Normalize(IEnumerable<string>? order, bool automaticFallback) =>
        new((order ?? []).Where(Providers.Contains).Concat(Providers).Distinct().ToArray(), automaticFallback);
}

internal sealed record ProviderResult(string Message, DateTimeOffset? RetryAt = null, bool LocalFailure = false)
{
    public static implicit operator ProviderResult(string message) => new(message);
}

internal sealed class ProviderRateLimitException(DateTimeOffset retryAt) : Exception
{
    public DateTimeOffset RetryAt { get; } = retryAt;

    public static void Check(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (response.StatusCode != HttpStatusCode.TooManyRequests &&
            response.StatusCode != HttpStatusCode.ServiceUnavailable)
            return;

        var now = DateTimeOffset.UtcNow;
        var waitUntil = retry?.Date ?? (retry?.Delta is { } delay ? now.Add(delay) : now.AddMinutes(15));
        throw new ProviderRateLimitException(waitUntil > now ? waitUntil : now.AddSeconds(1));
    }
}

internal static class DetailsUpdate
{
    public static async Task<string> RunAsync(LibraryDatabase database, DetailsUpdateOptions options, string? gameId,
        Func<string, bool, IProgress<SteamDownloadProgress>, CancellationToken, Task<ProviderResult>> query,
        Action<string, SteamDownloadProgress> report, CancellationToken token)
    {
        var messages = new List<string>();
        var providers = options.AutomaticFallback ? options.Order : options.Order.Take(1);
        try
        {
            foreach (var provider in providers)
            {
                if (token.IsCancellationRequested)
                    return "Atualização interrompida. " + string.Join(" ", messages);

                if (options.AutomaticFallback && database.CountGamesWithoutProfiles(gameId) == 0 &&
                    !database.HasMissingCoverCandidates(gameId) &&
                    (gameId is null || !database.HasLegacyMetadataProfile(gameId)))
                    return messages.Count == 0 ? "Nenhum jogo está sem detalhes." : string.Join(" ", messages);

                if (database.ReadProviderRetry(provider) is { } retry && retry > DateTimeOffset.UtcNow)
                {
                    messages.Add(PauseMessage(provider, retry));
                    continue;
                }

                report(provider, new(0, 0));
                var result = await query(provider, options.AutomaticFallback, new ForwardProgress(
                    update => report(provider, update)), token);
                messages.Add(result.Message);
                if (result.RetryAt is { } retryAt)
                {
                    database.SaveProviderRetry(provider, retryAt);
                    messages.Add(PauseMessage(provider, retryAt));
                }

                if (result.LocalFailure || token.IsCancellationRequested)
                    break;
            }

            if (options.AutomaticFallback && !token.IsCancellationRequested &&
                database.CountGamesWithoutProfiles(gameId) is > 0 and var remaining)
                messages.Add($"Jogos que continuam sem detalhes: {remaining}.");
        }
        catch (SqliteException)
        {
            messages.Add("Não foi possível consultar ou salvar o estado da atualização no banco local.");
        }

        return string.Join(" ", messages);
    }

    private static string PauseMessage(string provider, DateTimeOffset retryAt) =>
        $"{provider} em pausa até {retryAt.ToLocalTime():dd/MM HH:mm:ss}.";

    private sealed class ForwardProgress(Action<SteamDownloadProgress> report) : IProgress<SteamDownloadProgress>
    {
        public void Report(SteamDownloadProgress value) => report(value);
    }
}
