using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace GameHub;

internal sealed record SteamReleaseInfo(DateOnly? Date, string? ContentType, string? Status);

internal static class SteamReleaseUpdate
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly TimeZoneInfo SteamTime = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");

    public static async Task<string> RunAsync(LibraryDatabase database, IProgress<SteamDownloadProgress> progress,
        CancellationToken token)
    {
        if (database.ReadProviderRetry("Steam") is { } retry && retry > DateTimeOffset.UtcNow)
            return $"Steam em pausa até {retry.ToLocalTime():dd/MM HH:mm}.";

        var candidates = database.SteamReleaseCandidates();
        if (candidates.Length == 0)
            return "As datas de lançamento da Steam já foram consultadas.";

        var processed = 0;
        var dated = 0;
        try
        {
            progress.Report(new(0, candidates.Length));
            foreach (var batch in candidates.Chunk(40))
            {
                token.ThrowIfCancellationRequested();
                var ids = batch.Select(game => game.AppId).ToArray();
                var results = await FetchAsync(ids, token);
                token.ThrowIfCancellationRequested();
                database.SaveSteamReleases(batch.Select(game => (game.Id, results.GetValueOrDefault(game.AppId))));
                dated += results.Values.Count(result => result.Date is not null);
                processed += batch.Length;
                progress.Report(new(processed, candidates.Length));
                if (processed < candidates.Length)
                    await Task.Delay(350, token);
            }
        }
        catch (ProviderRateLimitException error)
        {
            database.SaveProviderRetry("Steam", error.RetryAt);
            return $"Steam em pausa até {error.RetryAt.ToLocalTime():dd/MM HH:mm}. Datas recebidas: {dated}.";
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !token.IsCancellationRequested))
        {
            return $"A consulta de lançamentos foi interrompida. Datas recebidas: {dated}.";
        }
        return $"Steam · {processed} registros consultados. Datas recebidas: {dated}.";
    }

    private static async Task<Dictionary<uint, SteamReleaseInfo>> FetchAsync(uint[] ids, CancellationToken token)
    {
        var request = JsonSerializer.Serialize(new
        {
            ids = ids.Select(id => new { appid = id }),
            context = new { language = "brazilian", country_code = "BR" },
            data_request = new { include_release = true, include_basic_info = true, include_best_purchase_option = false }
        });
        using var response = await Client.GetAsync("https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" +
            Uri.EscapeDataString(request), token);
        ProviderRateLimitException.Check(response);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        return Parse(document.RootElement, ids);
    }

    internal static Dictionary<uint, SteamReleaseInfo> Parse(JsonElement root, uint[] requested)
    {
        var items = Property(Property(root, "response"), "store_items");
        if (items.ValueKind != JsonValueKind.Array)
            throw new JsonException("Resposta de lançamentos da Steam inválida.");

        var results = new Dictionary<uint, SteamReleaseInfo>();
        foreach (var item in items.EnumerateArray())
        {
            if (Number(item, "success") != 1 || Number(item, "appid") is not { } id ||
                id is < 1 or > uint.MaxValue || !requested.Contains((uint)id))
                continue;

            var release = Property(item, "release");
            var announced = Flag(item, "is_coming_soon") || Flag(release, "is_coming_soon") || Flag(release, "is_preload");
            var earlyAccess = Flag(item, "is_early_access") || Flag(release, "is_early_access");
            var date = Flag(release, "is_abridged_release_date") ? null :
                (!earlyAccess ? SteamDate(Number(release, "release_from_early_access_date")) : null) ??
                SteamDate(Number(release, "steam_release_date"));
            var type = Number(item, "type") switch
            {
                0 => GameMetadata.InferType(Text(item, "name") ?? "", Text(Property(item, "basic_info"), "short_description")) ?? "Jogo",
                1 => "Demo", 4 => "DLC", 12 => "Playtest",
                >= 2 and <= 14 => "Outro",
                _ => GameMetadata.InferType(Text(item, "name") ?? "")
            };
            results[(uint)id] = new(date, type, announced ? "Anunciado" :
                earlyAccess ? "Acesso antecipado" : date is not null ? "Lançado" : null);
        }
        return results;
    }

    private static DateOnly? SteamDate(long? timestamp) =>
        timestamp is > 0 and <= uint.MaxValue
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(timestamp.Value), SteamTime).DateTime)
            : null;

    private static JsonElement Property(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    private static long? Number(JsonElement item, string key) =>
        Property(item, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;
    private static bool Flag(JsonElement item, string key) => Property(item, key).ValueKind == JsonValueKind.True;
    private static string? Text(JsonElement item, string key) =>
        Property(item, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
