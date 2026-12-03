using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace GameHub;

internal sealed record SteamDetailsUpdate(string GameId, StoreDetails Details, string? CoverFile);

internal sealed record SteamDownloadProgress(int Processed, int Total, SteamDetailsUpdate? Update = null,
    CommunityDetailsUpdate? CommunityUpdate = null, CoverUpdate? Cover = null);

internal static class SteamDetailsDownload
{
    public static async Task<ProviderResult> RunAsync(LibraryDatabase database, string? gameId, bool onlyUncovered, IProgress<SteamDownloadProgress> progress,
        CancellationToken token, ImportedDetailsScope? imports = null, bool includeCovers = true)
    {
        var updated = 0;
        var unavailable = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            var candidates = database.SteamStoreCandidates(gameId, onlyUncovered, imports, includeCovers);
            if (candidates.Length == 0)
                return "Nenhum jogo da Steam está pendente de atualização.";

            progress.Report(new(0, candidates.Length));
            for (var index = 0; index < candidates.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var game = candidates[index];
                var details = await SteamStore.FetchAsync(game.AppId, token);
                var cover = !includeCovers || !game.CanDownloadCover ? null : await DownloadCoverAsync(game.AppId, game.CoverFile, details, token);
                token.ThrowIfCancellationRequested();

                SteamDetailsUpdate? update = null;
                if (Save(database, game.Id, details, cover, out var filename))
                {
                    if (details is null)
                        unavailable++;
                    else
                    {
                        updated++;
                        update = new(game.Id, details, filename);
                    }
                }

                progress.Report(new(index + 1, candidates.Length, update));
                if (index + 1 < candidates.Length)
                    await Task.Delay(700, token);
            }

            return $"Jogos atualizados: {updated}. Sem detalhes disponíveis: {unavailable}.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return $"Download interrompido. Jogos atualizados: {updated}.";
        }
        catch (ProviderRateLimitException error)
        {
            return new($"Limite temporário da fonte. Jogos atualizados: {updated}.", error.RetryAt);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            return $"Não foi possível continuar a consulta à loja Steam. Jogos atualizados: {updated}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            return new($"Não foi possível concluir o salvamento. Jogos atualizados: {updated}.", LocalFailure: true);
        }
    }

    private static async Task<byte[]?> DownloadCoverAsync(uint appId, string? existing, StoreDetails? details,
        CancellationToken token)
    {
        if (existing is not null && !IsSteamCover(existing))
            return null;

        var image = existing is null ? null :
            CoverImageConverter.TryReadImage(Path.Combine(LibraryDatabase.DataDirectory, "covers", existing));
        if (image is not null && CoverImageConverter.Fits(image))
            return null;

        return details is null ? null :
            await SteamStore.DownloadCoverAsync(appId, details.HeaderImage, token);
    }

    private static bool IsSteamCover(string filename) =>
        filename.Length == 42 && filename.StartsWith("steam-", StringComparison.Ordinal) &&
        filename.EndsWith(".jpg", StringComparison.Ordinal) &&
        Guid.TryParseExact(filename.AsSpan(6, 32), "N", out _);

    private static bool Save(LibraryDatabase database, string id, StoreDetails? details, byte[]? cover,
        out string? filename)
    {
        filename = null;
        string? path = null;
        var saved = false;
        try
        {
            if (cover is not null)
            {
                var folder = Path.Combine(LibraryDatabase.DataDirectory, "covers");
                Directory.CreateDirectory(folder);
                filename = $"steam-{Guid.NewGuid():N}.jpg";
                path = Path.Combine(folder, filename);
                File.WriteAllBytes(path, cover);
                if (CoverImageConverter.TryReadImage(path) is null)
                    filename = null;
            }

            saved = database.SaveStoreDetails(id, details, filename);
            return saved;
        }
        finally
        {
            if (path is not null && (!saved || filename is null))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

}
