using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace GameHub;

internal sealed record SteamGame(uint AppId, string? Name, int? PlaytimeMinutes = null, long? LastPlayed = null);

internal static class SteamLibrary
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    public static bool TryGetAppId(Game? game, out uint appId)
    {
        appId = 0;
        return game?.Source == "steam" &&
            uint.TryParse(game.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out appId) && appId != 0;
    }

    public static async Task<SteamGame[]> FetchAsync(ulong steamId, string apiKey, CancellationToken token = default)
    {
        var id = steamId.ToString(CultureInfo.InvariantCulture);
        var url = "https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/" +
            $"?key={Uri.EscapeDataString(apiKey)}&steamid={id}&include_appinfo=1&include_played_free_games=1";

        using var result = await Client.GetAsync(url, token);
        ProviderRateLimitException.Check(result);
        if (result.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidDataException("A Steam recusou o acesso. Confira a chave da API.");
        result.EnsureSuccessStatusCode();

        using var payload = await result.Content.ReadAsStreamAsync(token);
        using var json = await JsonDocument.ParseAsync(payload, cancellationToken: token);
        return Parse(json.RootElement);
    }

    internal static SteamGame[] Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("response", out var response) ||
            response.ValueKind != JsonValueKind.Object)
            throw new JsonException("Resposta da Steam inválida.");

        if (!response.TryGetProperty("game_count", out var count))
            throw new InvalidDataException("A Steam não retornou a biblioteca. Confira o SteamID e a visibilidade dos detalhes de jogos.");

        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var total) || total < 0)
            throw new JsonException("Contagem de jogos inválida.");
        if (total == 0)
            return [];

        if (!response.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Array ||
            games.GetArrayLength() != total)
            throw new JsonException("Lista de jogos incompleta.");

        var entries = new Dictionary<uint, SteamGame>();
        foreach (var item in games.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("appid", out var appId) ||
                appId.ValueKind != JsonValueKind.Number || !appId.TryGetUInt32(out var id) || id == 0)
                throw new JsonException("AppID inválido.");

            var name = item.TryGetProperty("name", out var title) && title.ValueKind == JsonValueKind.String
                ? title.GetString()?.Trim() : null;
            int? minutes = item.TryGetProperty("playtime_forever", out var playtime) && playtime.ValueKind == JsonValueKind.Number &&
                playtime.TryGetInt32(out var parsedMinutes) && parsedMinutes >= 0 ? parsedMinutes : null;
            long? lastPlayed = item.TryGetProperty("rtime_last_played", out var played) && played.ValueKind == JsonValueKind.Number &&
                played.TryGetInt64(out var timestamp) && timestamp > 0 && timestamp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                ? timestamp : null;
            var game = new SteamGame(id, string.IsNullOrWhiteSpace(name) ? null : name, minutes, lastPlayed);
            if (!entries.TryAdd(id, game) && game.Name is not null)
                entries[id] = game;
        }

        return entries.Values.ToArray();
    }

    public static async Task<(int Unlocked, int Total)?> FetchAchievementsAsync(
        uint appId, ulong steamId, string apiKey, CancellationToken cancellationToken)
    {
        var url = "https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v1/" +
            $"?key={Uri.EscapeDataString(apiKey)}&steamid={steamId.ToString(CultureInfo.InvariantCulture)}" +
            $"&appid={appId.ToString(CultureInfo.InvariantCulture)}";
        using var response = await Client.GetAsync(url, cancellationToken);
        ProviderRateLimitException.Check(response);
        if ((int)response.StatusCode >= 500)
            response.EnsureSuccessStatusCode();
        if (!response.IsSuccessStatusCode)
            return null;

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!json.RootElement.TryGetProperty("playerstats", out var stats) || stats.ValueKind != JsonValueKind.Object ||
            !stats.TryGetProperty("achievements", out var achievements) || achievements.ValueKind != JsonValueKind.Array ||
            achievements.GetArrayLength() == 0)
            return null;

        var unlocked = 0;
        foreach (var achievement in achievements.EnumerateArray())
        {
            if (achievement.ValueKind != JsonValueKind.Object || !achievement.TryGetProperty("achieved", out var achieved) ||
                achieved.ValueKind != JsonValueKind.Number || !achieved.TryGetInt32(out var value) || value is not (0 or 1))
                return null;
            unlocked += value;
        }
        return (unlocked, achievements.GetArrayLength());
    }
}
