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
        IProgress<SteamDownloadProgress> progress, CancellationToken token)
    {
        var folder = Path.Combine(LibraryDatabase.DataDirectory, "covers");
        var pending = new List<(string Id, Uri Url)>();
        var paused = database.ReadProviderRetry("Capas") is { } until && until > DateTimeOffset.UtcNow;
        foreach (var game in database.AutoCoverCandidates(gameId))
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
