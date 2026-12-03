using System.IO;
using System.Net.Http;

namespace GameHub;

internal sealed record CoverUpdate(string GameId, string? Filename);

internal static class CoverDownload
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };
    private static readonly Lazy<Dictionary<string, string>> Curated = new(() =>
        GameCatalog.LoadSeed().Where(game => game.CoverUrl is not null)
            .ToDictionary(game => game.Id, game => game.CoverUrl!));

    public static async Task<int> CompleteAsync(LibraryDatabase database, string? gameId, ISet<string> attempted,
        IProgress<SteamDownloadProgress> progress, CancellationToken token, ImportedDetailsScope? imports = null)
    {
        var folder = Path.Combine(LibraryDatabase.DataDirectory, "covers");
        var pending = new List<(string Id, Uri Url)>();
        var paused = database.ReadProviderRetry("Capas") is { } until && until > DateTimeOffset.UtcNow;
        foreach (var game in database.AutoCoverCandidates(gameId, imports))
        {
            token.ThrowIfCancellationRequested();
            if (game.File is { } file)
            {
                if (IsLocalCover(folder, file) || !database.ReplaceAutoCover(game.Id, file, null))
                    continue;
                progress.Report(new(0, 0, Cover: new(game.Id, null)));
            }

            if (paused || attempted.Contains(game.Id))
                continue;
            var source = game.IgdbUrl ?? Curated.Value.GetValueOrDefault(game.Id);
            if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
                uri.Host == "images.igdb.com" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
                uri.AbsolutePath.StartsWith("/igdb/image/upload/t_cover_", StringComparison.Ordinal))
                pending.Add((game.Id, uri));
        }

        var completed = 0;
        for (var index = 0; index < pending.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var game = pending[index];
            attempted.Add(game.Id);
            string? filename = null;
            string? path = null;
            var saved = false;
            try
            {
                using var response = await Client.GetAsync(game.Url, token);
                ProviderRateLimitException.Check(response);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "image/jpeg")
                    continue;

                Directory.CreateDirectory(folder);
                filename = $"igdb-{Guid.NewGuid():N}.jpg";
                path = Path.Combine(folder, filename);
                await File.WriteAllBytesAsync(path, await response.Content.ReadAsByteArrayAsync(token), token);
                var image = CoverImageConverter.TryReadImage(path);
                if (image is not null && CoverImageConverter.Fits(image) &&
                    database.ReplaceAutoCover(game.Id, null, filename))
                {
                    saved = true;
                    completed++;
                }
            }
            catch (ProviderRateLimitException error)
            {
                database.SaveProviderRetry("Capas", error.RetryAt);
                break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException
                || error is OperationCanceledException && !token.IsCancellationRequested)
            {
            }
            finally
            {
                if (path is not null && !saved)
                {
                    try { File.Delete(path); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }

                progress.Report(new(index + 1, pending.Count, Cover: saved ? new(game.Id, filename) : null));
            }
        }

        return completed;
    }

    internal static async Task<(int Count, string? Message)> CompleteMissingAsync(LibraryDatabase database,
        string? gameId, ImportedDetailsScope? imports, bool officialSteam, bool useSteamGridDb,
        IProgress<SteamDownloadProgress> progress, CancellationToken token)
    {
        string? key = null;
        string? message = null;
        if (useSteamGridDb && IsPaused(SteamGridDb.Name))
            message = "SteamGridDB · Fonte temporariamente em pausa.";
        else if (useSteamGridDb)
        {
            try
            {
                key = new WindowsCredentialStore(SteamGridDb.CredentialTarget).Read()?.Secret;
                if (key is null)
                    message = "SteamGridDB · Configure a chave da API.";
            }
            catch (System.ComponentModel.Win32Exception)
            {
                message = "SteamGridDB · Não foi possível ler a chave no Windows.";
            }
        }

        var steam = officialSteam && !IsPaused("Capas Steam");
        if (!steam && key is null)
            return (0, message);

        var completed = 0;
        var pending = database.MissingCoverGames(gameId, imports);
        for (var index = 0; index < pending.Length && (steam || key is not null); index++)
        {
            token.ThrowIfCancellationRequested();
            var game = pending[index];
            (byte[] Bytes, string Extension)? image = null;
            var prefix = "steam";
            if (steam && game.SteamId is uint appId && !IsPaused($"Capas Steam:{game.Id}"))
            {
                try
                {
                    if (await SteamStore.DownloadCoverAsync(appId, null, token) is { } bytes)
                        image = (bytes, ".jpg");
                    else
                        database.SaveProviderRetry($"Capas Steam:{game.Id}", DateTimeOffset.UtcNow.AddDays(7));
                }
                catch (ProviderRateLimitException error)
                {
                    database.SaveProviderRetry("Capas Steam", error.RetryAt);
                    steam = false;
                    message = "Capas Steam · A fonte limitou as consultas.";
                }
                catch (Exception error) when (error is HttpRequestException ||
                    error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    steam = false;
                    message = "Capas Steam · Não foi possível consultar a fonte.";
                }
            }

            if (image is null && key is not null && !IsPaused($"{SteamGridDb.Name}:{game.Id}"))
            {
                try
                {
                    prefix = "steamgriddb";
                    image = await SteamGridDb.FindCoverAsync(game.Title, game.SteamId, key, token);
                    if (image is null)
                        database.SaveProviderRetry($"{SteamGridDb.Name}:{game.Id}", DateTimeOffset.UtcNow.AddDays(7));
                }
                catch (ProviderRateLimitException error)
                {
                    database.SaveProviderRetry(SteamGridDb.Name, error.RetryAt);
                    key = null;
                    message = "SteamGridDB · A fonte limitou as consultas.";
                }
                catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Forbidden
                    or System.Net.HttpStatusCode.Unauthorized)
                {
                    key = null;
                    message = "SteamGridDB · A chave da API foi recusada.";
                }
                catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException
                    or KeyNotFoundException or InvalidOperationException or FormatException ||
                    error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    key = null;
                    message = "SteamGridDB · Não foi possível obter as capas.";
                }
            }

            var filename = image is { } cover ? await SaveCoverAsync(database, game.Id, prefix, cover, token) : null;
            if (filename is not null)
                completed++;
            progress.Report(new(index + 1, pending.Length, Cover: filename is null ? null : new(game.Id, filename)));
        }

        return (completed, message);

        bool IsPaused(string source) => database.ReadProviderRetry(source) is { } until && until > DateTimeOffset.UtcNow;
    }

    private static async Task<string?> SaveCoverAsync(LibraryDatabase database, string id, string prefix,
        (byte[] Bytes, string Extension) cover, CancellationToken token)
    {
        var folder = Path.Combine(LibraryDatabase.DataDirectory, "covers");
        Directory.CreateDirectory(folder);
        var filename = $"{prefix}-{Guid.NewGuid():N}{cover.Extension}";
        var path = Path.Combine(folder, filename);
        var saved = false;
        try
        {
            await File.WriteAllBytesAsync(path, cover.Bytes, token);
            saved = database.ReplaceAutoCover(id, null, filename);
            return saved ? filename : null;
        }
        finally
        {
            if (!saved)
                LocalGameImages.Delete(path);
        }
    }

    private static bool IsLocalCover(string folder, string filename) =>
        filename.Length > 0 && filename.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        filename is not ("." or "..") && IsCompatibleCover(Path.Combine(folder, filename));

    private static bool IsCompatibleCover(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return CoverImageConverter.Fits(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
