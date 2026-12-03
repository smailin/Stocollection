using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace GameHub;

internal sealed class IgdbDetailsDownload
{
    private const string GameFields = "id,name,url,summary,storyline,first_release_date,cover.image_id," +
        "game_type.type,game_status.status,alternative_names.name,version_title,multiplayer_modes.onlinemax,multiplayer_modes.offlinemax," +
        "release_dates.date,release_dates.date_format.format,release_dates.platform.name,release_dates.platform.abbreviation,release_dates.release_region.region," +
        "screenshots.image_id,artworks.image_id,videos.name,videos.video_id,genres.name,platforms.name," +
        "game_modes.name,player_perspectives.name,themes.name,game_engines.name,franchises.name," +
        "involved_companies.company.name,involved_companies.developer,involved_companies.publisher," +
        "rating,rating_count,aggregated_rating,aggregated_rating_count,websites.url";
    private static readonly JsonSerializerOptions QueryText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(25),
        MaxResponseContentBufferSize = 12 * 1024 * 1024
    };

    private readonly HttpClient client;
    private (string Fingerprint, string Token, DateTimeOffset Expiry)? session;

    internal IgdbDetailsDownload(HttpClient? client = null) => this.client = client ?? SharedClient;

    public async Task<ProviderResult> RunAsync(LibraryDatabase database, string? gameId, bool onlyUncovered, Func<(string ClientId, string Secret)?> credentials,
        IProgress<SteamDownloadProgress> progress, CancellationToken cancellationToken, ImportedDetailsScope? imports = null)
    {
        var updated = 0;
        var unavailable = 0;
        try
        {
            var pending = database.IgdbCandidates(gameId, onlyUncovered, imports);
            if (pending.Length == 0)
                return "IGDB · Nenhum jogo pendente.";
            if (credentials() is not { } saved)
                return "Configure o Client ID e o Client Secret em Biblioteca → Configurar IGDB.";

            var accessToken = await AuthenticateAsync(saved.ClientId, saved.Secret, cancellationToken);
            int? steamSource = null;
            if (pending.Any(game => game.SteamId.HasValue))
            {
                using var sources = await RequestAsync("external_game_sources", "fields name; where name ~ *\"Steam\"*; limit 30;",
                    saved.ClientId, accessToken, cancellationToken);
                var ids = sources.RootElement.EnumerateArray()
                    .Where(item => string.Equals(Text(item, "name"), "Steam", StringComparison.OrdinalIgnoreCase))
                    .Select(item => Number(item, "id")).OfType<int>().Distinct().ToArray();
                if (ids.Length != 1)
                    return "IGDB · A fonte de identificadores Steam não pôde ser confirmada.";
                steamSource = ids[0];
            }

            var processed = 0;
            progress.Report(new(0, pending.Length));
            foreach (var batch in pending.Chunk(60))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var profiles = await FetchAsync(batch, steamSource, saved.ClientId, accessToken, cancellationToken);
                foreach (var game in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var profile = profiles.GetValueOrDefault(game.Id);
                    if (!database.SaveIgdbProfile(game.Id, profile))
                    {
                        progress.Report(new(++processed, pending.Length));
                        continue;
                    }
                    if (profile is null)
                        unavailable++;
                    else
                        updated++;
                    progress.Report(new(++processed, pending.Length,
                        CommunityUpdate: profile is null ? null : new(game.Id, profile)));
                }
            }

            return $"IGDB · {updated} jogos atualizados. {unavailable} sem correspondência confirmada.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return $"IGDB · Consulta interrompida. Jogos atualizados: {updated}.";
        }
        catch (ProviderRateLimitException error)
        {
            return new($"Limite temporário da fonte. Jogos atualizados: {updated}.", error.RetryAt);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest
            or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            session = null;
            return $"IGDB · A consulta foi recusada. Confira a configuração no menu da biblioteca. Jogos atualizados: {updated}.";
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
        {
            return $"IGDB · Não foi possível concluir a consulta. Jogos atualizados: {updated}.";
        }
        catch (Exception error) when (error is SqliteException or System.ComponentModel.Win32Exception)
        {
            return new($"IGDB · Não foi possível acessar os dados locais. Jogos atualizados: {updated}.", LocalFailure: true);
        }
    }

    public async Task TestConnectionAsync(string clientId, string secret, CancellationToken token)
    {
        var accessToken = await AuthenticateAsync(clientId, secret, token);
        using var response = await RequestAsync("games", "fields id; limit 1;", clientId, accessToken, token);
        if (response.RootElement.GetArrayLength() == 0)
            throw new JsonException("O IGDB retornou uma lista vazia no teste.");
    }

    private async Task<string> AuthenticateAsync(string clientId, string secret, CancellationToken token)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientId + "\n" + secret)));
        if (session is { } cached && cached.Fingerprint == fingerprint && cached.Expiry > DateTimeOffset.UtcNow)
            return cached.Token;

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["client_secret"] = secret, ["grant_type"] = "client_credentials"
        });
        using var response = await client.PostAsync("https://id.twitch.tv/oauth2/token", form, token);
        ProviderRateLimitException.Check(response);
        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response, token);
        var accessToken = Text(payload.RootElement, "access_token");
        var expiry = Number(payload.RootElement, "expires_in");
        if (string.IsNullOrWhiteSpace(accessToken) || expiry is null or <= 0)
            throw new JsonException("Token IGDB inválido.");
        session = (fingerprint, accessToken, DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, expiry.Value - 60)));
        return accessToken;
    }

    internal async Task<StoreProfile?> FindByTitleAsync(CommunityGame game, string clientId, string secret, CancellationToken token)
    {
        var accessToken = await AuthenticateAsync(clientId, secret, token);
        return (await FetchAsync([game], null, clientId, accessToken, token)).GetValueOrDefault(game.Id);
    }

    private async Task<Dictionary<string, StoreProfile>> FetchAsync(CommunityGame[] batch, int? steamSource,
        string clientId, string accessToken, CancellationToken token)
    {
        var profiles = new Dictionary<string, StoreProfile>();
        var steam = batch.Where(game => game.SteamId.HasValue).ToArray();
        if (steam.Length > 0 && steamSource.HasValue)
        {
            var ids = string.Join(",", steam.Select(game => Quote(game.SteamId!.Value.ToString(CultureInfo.InvariantCulture))).Distinct());
            using var links = await RequestAsync("external_games",
                $"fields uid,game; where external_game_source = {steamSource.Value} & uid = ({ids}); limit 500;",
                clientId, accessToken, token);
            if (links.RootElement.GetArrayLength() == 500)
                throw new JsonException("Muitos vínculos para confirmação por AppID.");
            var matches = links.RootElement.EnumerateArray()
                .Select(item => (Steam: Text(item, "uid"), Game: Number(item, "game")))
                .Where(item => item.Steam is not null && item.Game is > 0)
                .GroupBy(item => item.Steam!)
                .Select(group => (Steam: group.Key, Games: group.Select(item => item.Game!.Value).Distinct().ToArray()))
                .Where(item => item.Games.Length == 1).ToDictionary(item => item.Steam, item => item.Games[0]);
            if (matches.Count > 0)
            {
                var gameIds = string.Join(",", matches.Values.Distinct());
                using var response = await RequestAsync("games", $"fields {GameFields}; where id = ({gameIds}); limit 500;",
                    clientId, accessToken, token);
                var games = response.RootElement.EnumerateArray().Where(game => Number(game, "id") is > 0)
                    .ToDictionary(game => Number(game, "id")!.Value);
                foreach (var game in steam)
                    if (matches.TryGetValue(game.SteamId!.Value.ToString(CultureInfo.InvariantCulture), out var id) &&
                        games.TryGetValue(id, out var data))
                        profiles[game.Id] = BuildProfile(data);
            }
        }

        var byTitle = batch.Where(game => !game.SteamId.HasValue).ToArray();
        if (byTitle.Length > 0)
        {
            var titles = string.Join(",", byTitle.Select(game => Quote(game.Title)).Distinct());
            using var response = await RequestAsync("games", $"fields {GameFields}; where name = ({titles}); limit 500;",
                clientId, accessToken, token);
            if (response.RootElement.GetArrayLength() == 500)
                throw new JsonException("Muitos resultados para confirmação inequívoca por título.");
            var games = response.RootElement.EnumerateArray().Where(game => Text(game, "name") is not null)
                .ToLookup(game => Text(game, "name")!, StringComparer.OrdinalIgnoreCase);
            foreach (var game in byTitle)
            {
                var matches = games[game.Title];
                if (EmulatorProfile.IsSwitch2(game.Platform))
                    matches = matches.Where(data => Items(data, "platforms").Any(platform =>
                        Text(platform, "name") is { } name && EmulatorProfile.IsSwitch2(name)));
                var confirmed = matches.Take(2).ToArray();
                if (confirmed.Length == 1)
                    profiles[game.Id] = BuildProfile(confirmed[0]);
            }
        }

        return profiles;
    }

    private async Task<JsonDocument> RequestAsync(string endpoint, string query, string clientId, string accessToken,
        CancellationToken token)
    {
        await Task.Delay(350, token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.igdb.com/v4/" + endpoint);
        request.Headers.Add("Client-ID", clientId);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(query, Encoding.UTF8, "text/plain");
        using var response = await client.SendAsync(request, token);
        ProviderRateLimitException.Check(response);
        response.EnsureSuccessStatusCode();
        var payload = await ReadJsonAsync(response, token);
        if (payload.RootElement.ValueKind == JsonValueKind.Array)
            return payload;
        payload.Dispose();
        throw new JsonException("Resposta IGDB inválida.");
    }

    internal static StoreProfile BuildProfile(JsonElement data)
    {
        var sections = new List<StoreSection>();
        var media = new List<StoreMediaGroup>();
        void Add(string title, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                sections.Add(new(title, value));
        }
        void AddNames(string title, string field) => Add(title, Join(Items(data, field).Select(item => Text(item, "name"))));
        void AddImages(string title, string label, IEnumerable<JsonElement> entries, string full, string thumbnail)
        {
            var items = entries.Select(item => Text(item, "image_id")).OfType<string>()
                .Where(IsAssetId).Distinct().Select((id, index) => new StoreMedia($"{label} {index + 1}",
                    Image(full, id), Image(thumbnail, id))).ToArray();
            if (items.Length > 0)
                media.Add(new(title, items));
        }

        Add("Resumo · IGDB", Text(data, "summary"));
        Add("Enredo · IGDB", Text(data, "storyline"));
        if (Number(data, "first_release_date") is { } unix)
            Add("Primeiro lançamento", DateTimeOffset.FromUnixTimeSeconds(unix).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
        AddNames("Gêneros", "genres");
        AddNames("Plataformas", "platforms");
        AddNames("Modos de jogo", "game_modes");
        AddNames("Perspectivas", "player_perspectives");
        AddNames("Temas", "themes");
        AddNames("Motores gráficos", "game_engines");
        AddNames("Franquias", "franchises");
        var companies = Items(data, "involved_companies");
        Add("Desenvolvedora", Join(companies.Where(item => Field(item, "developer").ValueKind == JsonValueKind.True)
            .Select(item => Text(Field(item, "company"), "name"))));
        Add("Publicadora", Join(companies.Where(item => Field(item, "publisher").ValueKind == JsonValueKind.True)
            .Select(item => Text(Field(item, "company"), "name"))));
        AddRating("Nota da comunidade", "rating", "rating_count");
        AddRating("Nota da crítica", "aggregated_rating", "aggregated_rating_count");

        void AddRating(string title, string score, string count)
        {
            var value = Field(data, score);
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var rating))
                Add(title, $"{rating.ToString("0.#", CultureInfo.GetCultureInfo("pt-BR"))}/100" +
                    (Number(data, count) is { } votes ? $" · {votes} avaliações" : ""));
        }

        AddImages("Capa", "Capa", [Field(data, "cover")], "cover_big", "cover_small");
        AddImages("Capturas de tela", "Captura", Items(data, "screenshots"), "1080p", "screenshot_med");
        AddImages("Artes", "Arte", Items(data, "artworks"), "1080p", "screenshot_med");
        var videos = Items(data, "videos").Select(item => (Id: Text(item, "video_id"), Title: Text(item, "name")))
            .Where(item => item.Id is { Length: 11 } id && IsAssetId(id))
            .Select(item => new StoreMedia(item.Title ?? "Vídeo", $"https://www.youtube.com/watch?v={item.Id}",
                $"https://i.ytimg.com/vi/{item.Id}/mqdefault.jpg")).ToArray();
        if (videos.Length > 0)
            media.Add(new("Vídeos", videos));

        var links = new List<StoreMedia>();
        if (StoreProfile.WebUrl(Text(data, "url")) is { } source)
            links.Add(new("Dados e imagens · IGDB", source, null));
        foreach (var website in Items(data, "websites").Select(item => StoreProfile.WebUrl(Text(item, "url")))
            .OfType<string>().Distinct())
            links.Add(new(new Uri(website).Host, website, null));
        if (links.Count > 0)
            media.Add(new("Fontes e links", links.ToArray()));
        var players = Items(data, "multiplayer_modes").SelectMany(mode => new[]
            { Number(mode, "onlinemax") ?? 0, Number(mode, "offlinemax") ?? 0 }).DefaultIfEmpty(0).Max();
        var releases = new List<StorePlatformRelease>();
        foreach (var release in Items(data, "release_dates"))
        {
            var platform = Field(release, "platform");
            var format = Text(Field(release, "date_format"), "format")?.ToUpperInvariant();
            var date = Field(release, "date");
            if (format is not ("YYYYMMMMDD" or "YYYYMMDD" or "FULL DATE") ||
                Text(platform, "name") is not { } platformName ||
                date.ValueKind != JsonValueKind.Number || !date.TryGetInt64(out var timestamp) ||
                timestamp is not (>= -62135596800L and <= 253402300799L))
                continue;
            releases.Add(new(platformName, Text(platform, "abbreviation"), Text(Field(release, "release_region"), "region"),
                DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(timestamp).UtcDateTime)));
        }
        return new(sections.ToArray(), media.ToArray(), new()
        {
            ["ContentType"] = GameMetadata.ContentType(Text(Field(data, "game_type"), "type")),
            ["ReleaseStatus"] = GameMetadata.ReleaseStatus(Text(Field(data, "game_status"), "status")),
            ["Aliases"] = Join(Items(data, "alternative_names").Select(item => Text(item, "name"))),
            ["Edition"] = Text(data, "version_title"),
            ["PlayerLimit"] = players > 0 ? players.ToString(CultureInfo.InvariantCulture) : null
        }, releases.ToArray());
    }

    private static bool IsAssetId(string id) => id.Length is > 0 and <= 80 &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static string Image(string size, string id) => $"https://images.igdb.com/igdb/image/upload/t_{size}/{id}.jpg";

    private static string Quote(string text) => JsonSerializer.Serialize(text, QueryText);

    private static string? Join(IEnumerable<string?> names)
    {
        var items = names.OfType<string>().Distinct().ToArray();
        return items.Length > 0 ? string.Join(", ", items) : null;
    }

    private static JsonElement Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) ? field : default;

    private static string? Text(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.String } field ? field.GetString()?.Trim() : null;

    private static int? Number(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var number) ? number : null;

    private static JsonElement[] Items(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.Array } field ? field.EnumerateArray().ToArray() : [];

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token);
    }
}
