using System.Net;
using System.Net.Http;
using Microsoft.Data.Sqlite;

namespace GameHub;

internal enum DetailsContent { Both, Data, Images }

internal sealed record DetailsUpdateOptions(string[] Order, bool AutomaticFallback, bool UseSteamGridDb = false)
{
    public static readonly string[] Providers = ["IGDB", "Wikidata", "Steam"];

    public static DetailsUpdateOptions Normalize(IEnumerable<string>? order, bool automaticFallback, bool useSteamGridDb = false) =>
        new((order ?? []).Where(Providers.Contains).Concat(Providers).Distinct().ToArray(), automaticFallback, useSteamGridDb);
}

internal sealed record ImportedDetailsScope(string? IdsJson)
{
    public static ImportedDetailsScope All { get; } = new((string?)null);

    public static ImportedDetailsScope ForIds(IEnumerable<string> ids) =>
        new(System.Text.Json.JsonSerializer.Serialize(ids));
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
    internal static async Task<(string Provider, StoreProfile Profile)?> FindDraftAsync(
        LibraryDatabase database, CommunityGame game, CancellationToken token)
    {
        var options = database.ReadDetailsOptions();
        var byTitle = options.Order.Where(provider => provider is "IGDB" or "Wikidata");
        var sources = options.AutomaticFallback ? byTitle : byTitle.Take(1);
        var igdb = new IgdbDetailsDownload();
        Exception? failure = null;
        foreach (var provider in sources)
        {
            if (database.ReadProviderRetry(provider) is { } retry && retry > DateTimeOffset.UtcNow)
                continue;

            try
            {
                var profile = provider switch
                {
                    "Wikidata" => await CommunityDetailsDownload.FindByTitleAsync(game, token),
                    "IGDB" when new WindowsCredentialStore(IgdbSetupWindow.CredentialTarget).Read() is { } saved =>
                        await igdb.FindByTitleAsync(game, saved.UserName, saved.Secret, token),
                    _ => null
                };
                if (profile is not null)
                    return (provider, profile);
            }
            catch (ProviderRateLimitException error)
            {
                database.SaveProviderRetry(provider, error.RetryAt);
                failure = error;
            }
            catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception
                || error is OperationCanceledException && !token.IsCancellationRequested)
            {
                failure = error;
            }
        }

        if (failure is not null)
            throw new HttpRequestException("Não foi possível consultar as fontes de detalhes configuradas.", failure);
        return null;
    }

    public static async Task<string> RunAsync(LibraryDatabase database, DetailsUpdateOptions options, string? gameId,
        Func<string, bool, IProgress<SteamDownloadProgress>, CancellationToken, Task<ProviderResult>> query,
        Action<string, SteamDownloadProgress> report, CancellationToken token, ImportedDetailsScope? imports = null, bool includeCovers = true)
    {
        var messages = new List<string>();
        var providers = options.AutomaticFallback ? options.Order : options.Order.Take(1);
        try
        {
            foreach (var provider in providers)
            {
                if (token.IsCancellationRequested)
                    return "Atualização interrompida. " + string.Join(" ", messages);

                if (options.AutomaticFallback && database.CountGamesWithoutProfiles(gameId, imports) == 0 &&
                    (!includeCovers || !database.HasMissingCoverCandidates(gameId, imports)) &&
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
                database.CountGamesWithoutProfiles(gameId, imports) is > 0 and var remaining)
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
