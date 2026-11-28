using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace GameHub;

internal sealed record SteamGame(uint AppId, string? Name);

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

    public static async Task<SteamGame[]> FetchAsync(ulong steamId, string apiKey)
    {
        var id = steamId.ToString(CultureInfo.InvariantCulture);
        var url = "https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/" +
            $"?key={Uri.EscapeDataString(apiKey)}&steamid={id}&include_appinfo=1&include_played_free_games=1";

        using var result = await Client.GetAsync(url);
        if (result.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidDataException("A Steam recusou o acesso. Confira a chave da API.");
        if (result.StatusCode == HttpStatusCode.TooManyRequests)
            throw new InvalidDataException("A Steam limitou as consultas. Tente novamente mais tarde.");
        result.EnsureSuccessStatusCode();

        using var payload = await result.Content.ReadAsStreamAsync();
        using var json = await JsonDocument.ParseAsync(payload);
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
            var game = new SteamGame(id, string.IsNullOrWhiteSpace(name) ? null : name);
            if (!entries.TryAdd(id, game) && game.Name is not null)
                entries[id] = game;
        }

        return entries.Values.ToArray();
    }
}
