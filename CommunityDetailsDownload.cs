using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace GameHub;

internal sealed record CommunityGame(string Id, uint? SteamId, string Title, string Platform);
internal sealed record CommunityDetailsUpdate(string GameId, StoreProfile Profile);

internal static class CommunityDetailsDownload
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    private static readonly JsonSerializerOptions QueryText = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    static CommunityDetailsDownload()
    {
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("Stocollection/0.1 (Windows game library; Wikimedia metadata)");
    }

    public static async Task<ProviderResult> RunAsync(LibraryDatabase database, string? gameId, bool onlyUncovered,
        IProgress<SteamDownloadProgress> progress, CancellationToken token, ImportedDetailsScope? imports = null)
    {
        var updated = 0;
        var unavailable = 0;
        try
        {
            var games = database.CommunityCandidates(gameId, onlyUncovered, imports);
            if (games.Length == 0)
                return "Nenhum jogo está pendente de consulta à Wikidata.";

            var processed = 0;
            progress.Report(new(0, games.Length));
            foreach (var batch in games.Chunk(12))
            {
                token.ThrowIfCancellationRequested();
                var profiles = await FetchAsync(batch, token);
                foreach (var game in batch)
                {
                    token.ThrowIfCancellationRequested();
                    var profile = profiles.GetValueOrDefault(game.Id);
                    if (!database.SaveCommunityProfile(game.Id, profile))
                    {
                        progress.Report(new(++processed, games.Length));
                        continue;
                    }
                    if (profile is null)
                        unavailable++;
                    else
                        updated++;

                    progress.Report(new(++processed, games.Length,
                        CommunityUpdate: profile is null ? null : new(game.Id, profile)));
                }

                if (processed < games.Length)
                    await Task.Delay(750, token);
            }

            return $"Wikidata · {updated} jogos atualizados. {unavailable} sem correspondência confirmada.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return $"Consulta interrompida. Jogos atualizados: {updated}.";
        }
        catch (ProviderRateLimitException error)
        {
            return new($"Limite temporário da fonte. Jogos atualizados: {updated}.", error.RetryAt);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException or KeyNotFoundException or InvalidOperationException)
        {
            return $"Não foi possível concluir a consulta à Wikimedia. Jogos atualizados: {updated}.";
        }
        catch (SqliteException)
        {
            return new($"Não foi possível salvar os dados da Wikimedia. Jogos atualizados: {updated}.", LocalFailure: true);
        }
    }

    public static async Task TestConnectionAsync(CancellationToken token)
    {
        var query = Uri.EscapeDataString("""SELECT ?game WHERE { ?game wdt:P1733 "620". } LIMIT 1""");
        using var results = await GetJsonAsync($"https://query.wikidata.org/sparql?format=json&query={query}", token);
        if (Property(Property(results.RootElement, "results"), "bindings") is not { ValueKind: JsonValueKind.Array } rows ||
            rows.GetArrayLength() == 0)
            throw new JsonException("O Wikidata não retornou o jogo de teste.");

        var article = new Uri("https://pt.wikipedia.org/wiki/Portal_2");
        var extracts = await ReadExcerptsAsync([article], token);
        if (extracts.Count == 0)
            throw new JsonException("A Wikipédia não retornou o resumo de teste.");
    }

    internal static async Task<Uri?> FindHowLongToBeatAsync(Game game, CancellationToken token)
    {
        var match = SteamLibrary.TryGetAppId(game, out var appId)
            ? $"?game wdt:P1733 \"{appId.ToString(CultureInfo.InvariantCulture)}\"."
            : $"VALUES ?title {{ {JsonSerializer.Serialize(game.Title, QueryText)}@en {JsonSerializer.Serialize(game.Title, QueryText)}@pt }} " +
                "?game rdfs:label ?title; wdt:P31 wd:Q7889.";
        var query = $"SELECT DISTINCT ?id WHERE {{ {match} ?game wdt:P2816 ?id. }} LIMIT 2";
        using var json = await GetJsonAsync("https://query.wikidata.org/sparql?format=json&query=" + Uri.EscapeDataString(query), token);
        var rows = json.RootElement.GetProperty("results").GetProperty("bindings");
        return rows.GetArrayLength() == 1
            ? HowLongToBeat.GamePage($"https://howlongtobeat.com/game/{Binding(rows[0], "id")}") : null;
    }

    internal static async Task<StoreProfile?> FindByTitleAsync(CommunityGame game, CancellationToken token) =>
        (await FetchAsync([game], token)).GetValueOrDefault(game.Id);

    private static async Task<string[]> FindTitleCandidatesAsync(string title, string language, CancellationToken token)
    {
        using var search = await GetJsonAsync("https://www.wikidata.org/w/api.php?action=wbsearchentities&format=json&limit=50" +
            $"&language={language}&uselang={language}&search={Uri.EscapeDataString(title)}", token);
        return search.RootElement.GetProperty("search").EnumerateArray()
            .Where(item => string.Equals(Text(item, "label"), title, StringComparison.OrdinalIgnoreCase))
            .Select(item => Text(item, "id")).OfType<string>()
            .Where(id => id.Length > 1 && id[0] == 'Q' && id[1..].All(char.IsAsciiDigit)).ToArray();
    }

    private static async Task<Dictionary<string, StoreProfile>> FetchAsync(CommunityGame[] games, CancellationToken token)
    {
        static string Quote(string text) => JsonSerializer.Serialize(text, QueryText);

        var steam = string.Join(" ", games.Where(game => game.SteamId.HasValue).Select(game =>
            $"({Quote(game.Id)} \"{game.SteamId!.Value.ToString(CultureInfo.InvariantCulture)}\")"));
        var titleMatches = new List<string>();
        foreach (var group in games.Where(game => !game.SteamId.HasValue).GroupBy(game => game.Title, StringComparer.OrdinalIgnoreCase))
        {
            var ids = await Task.WhenAll(FindTitleCandidatesAsync(group.Key, "pt", token),
                FindTitleCandidatesAsync(group.Key, "en", token));
            foreach (var id in ids.SelectMany(values => values).Distinct())
                titleMatches.AddRange(group.Select(game => $"({Quote(game.Id)} wd:{id})"));
        }

        if (steam.Length == 0 && titleMatches.Count == 0)
            return [];

        var titles = string.Join(" ", titleMatches);
        var query = $$"""
            SELECT DISTINCT ?key ?game WHERE {
              { VALUES (?key ?app) { {{steam}} } ?game wdt:P1733 ?app. }
              UNION
              { VALUES (?key ?game) { {{titles}} } ?game wdt:P31 wd:Q7889. }
            }
            """;

        var uri = "https://query.wikidata.org/sparql?format=json&query=" + Uri.EscapeDataString(query);
        using var json = await GetJsonAsync(uri, token);
        var rows = json.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray()
            .Select(item => (Key: Binding(item, "key"), Entity: Binding(item, "game").Split('/').Last()));
        var matches = rows.GroupBy(row => row.Key)
            .Where(group => group.Select(item => item.Entity).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Entity);
        if (matches.Count == 0)
            return [];

        return await ReadProfilesAsync(matches, token);
    }

    private static async Task<Dictionary<string, StoreProfile>> ReadProfilesAsync(
        Dictionary<string, string> matches, CancellationToken token)
    {
        var ids = JoinIds(matches.Values.Distinct());
        using var documents = await GetJsonAsync(
            $"https://www.wikidata.org/w/api.php?action=wbgetentities&format=json&props=claims%7Csitelinks&sitefilter=ptwiki%7Cenwiki&ids={ids}",
            token);
        var entities = documents.RootElement.GetProperty("entities");
        var articles = matches.ToDictionary(pair => pair.Key, pair => Article(Property(entities, pair.Value)));
        var excerpts = await ReadExcerptsAsync(articles.Values.OfType<Uri>(), token);
        var labelIds = matches.Values.Distinct().SelectMany(entity => Fields
            .SelectMany(field => Values(Property(entities, entity), field.Property)).Select(value => Text(value, "id")))
            .OfType<string>().Distinct().ToArray();
        var labels = new Dictionary<string, string>();
        foreach (var batch in labelIds.Chunk(50))
        {
            using var labelDocument = await GetJsonAsync(
                $"https://www.wikidata.org/w/api.php?action=wbgetentities&format=json&props=labels&languages=pt%7Cen&ids={JoinIds(batch)}",
                token);
            foreach (var entry in labelDocument.RootElement.GetProperty("entities").EnumerateObject())
            {
                var translations = Property(entry.Value, "labels");
                if ((Text(Property(translations, "pt"), "value") ?? Text(Property(translations, "en"), "value")) is { } label)
                    labels[entry.Name] = label;
            }
        }

        var profiles = new Dictionary<string, StoreProfile>();
        foreach (var (key, id) in matches)
        {
            var entity = Property(entities, id);
            var article = articles[key];
            excerpts.TryGetValue(article is null ? "" : ArticleKey(article), out var extract);
            var sections = new List<StoreSection>();
            if (!string.IsNullOrWhiteSpace(extract))
                sections.Add(new(article!.Host == "pt.wikipedia.org" ? "Sobre o jogo · Wikipédia" :
                    "Sobre o jogo · Wikipédia em inglês", extract));

            foreach (var (property, title) in Fields)
            {
                var values = Values(entity, property).Select(value => property == "P577" ? Date(value) :
                        labels.GetValueOrDefault(Text(value, "id") ?? ""))
                    .OfType<string>().Distinct().ToArray();
                if (values.Length > 0)
                    sections.Add(new(title, string.Join(", ", values)));
            }

            var links = new List<StoreMedia> { new("Ficha na Wikidata", $"https://www.wikidata.org/wiki/{id}", null) };
            if (article is not null)
            {
                links.Add(new("Artigo e créditos na Wikipédia", article.AbsoluteUri, null));
                if (!string.IsNullOrWhiteSpace(extract))
                    links.Add(new("Licença CC BY-SA", "https://creativecommons.org/licenses/by-sa/4.0/", null));
            }

            foreach (var site in Values(entity, "P856").Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => StoreProfile.WebUrl(value.GetString())).OfType<string>().Distinct())
                links.Add(new("Site oficial", site, null));

            var media = new List<StoreMediaGroup> { new("Fontes e links", links.ToArray()) };
            var pictures = Values(entity, "P18").Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()).OfType<string>().Distinct().Select(file =>
                {
                    var escaped = Uri.EscapeDataString(file.Replace(' ', '_'));
                    var source = $"https://commons.wikimedia.org/wiki/File:{escaped}";
                    var thumb = $"https://commons.wikimedia.org/wiki/Special:FilePath/{escaped}?width=320";
                    return new StoreMedia("Imagem · autoria e licença", source, thumb);
                }).ToArray();
            if (pictures.Length > 0)
                media.Add(new("Wikimedia Commons", pictures));
            var firstRelease = Values(entity, "P577").Select(Date)
                .Select(GameMetadata.Date).OfType<DateOnly>().Order().FirstOrDefault();
            var durationPages = Values(entity, "P2816").Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => HowLongToBeat.GamePage($"https://howlongtobeat.com/game/{value.GetString()}"))
                .OfType<Uri>().Distinct().ToArray();
            profiles[key] = new(sections.ToArray(), media.ToArray(), new()
            {
                ["FirstRelease"] = firstRelease == default ? null : GameMetadata.FormatDate(firstRelease),
                ["HowLongToBeat"] = durationPages is [var page] ? page.AbsoluteUri : null
            });
        }

        return profiles;
    }

    private static readonly (string Property, string Title)[] Fields =
    [
        ("P577", "Lançamento"), ("P178", "Desenvolvedora"), ("P123", "Publicadora"),
        ("P136", "Gêneros"), ("P400", "Plataformas"), ("P404", "Modos de jogo"),
        ("P408", "Motor gráfico"), ("P179", "Série"), ("P57", "Direção"), ("P287", "Design"),
        ("P86", "Composição musical"), ("P58", "Roteiro"), ("P750", "Disponível em"), ("P166", "Prêmios")
    ];

    private static string JoinIds(IEnumerable<string> ids) => Uri.EscapeDataString(string.Join("|", ids));

    private static IEnumerable<JsonElement> Values(JsonElement entity, string property)
    {
        var claims = Property(Property(entity, "claims"), property);
        if (claims.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var claim in claims.EnumerateArray())
        {
            var value = Property(Property(Property(claim, "mainsnak"), "datavalue"), "value");
            if (Text(claim, "rank") != "deprecated" && value.ValueKind != JsonValueKind.Undefined)
                yield return value;
        }
    }

    private static string? Date(JsonElement value)
    {
        var iso = Text(value, "time")?.TrimStart('+').Split('T')[0];
        if (!DateOnly.TryParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return null;

        var precision = Property(value, "precision");
        var format = precision.ValueKind == JsonValueKind.Number && precision.TryGetInt32(out var digits) && digits < 11 ? digits < 10 ? "yyyy" : "MM/yyyy" : "dd/MM/yyyy";
        return date.ToString(format, CultureInfo.InvariantCulture);
    }

    private static Uri? Article(JsonElement entity)
    {
        var sitelinks = Property(entity, "sitelinks");
        foreach (var language in new[] { "pt", "en" })
            if (Text(Property(sitelinks, language + "wiki"), "title") is { } title)
                return new($"https://{language}.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}");

        return null;
    }

    private static JsonElement Property(JsonElement parent, string key) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement parent, string key) =>
        Property(parent, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static async Task<Dictionary<string, string>> ReadExcerptsAsync(IEnumerable<Uri> articles, CancellationToken token)
    {
        var excerpts = new Dictionary<string, string>();
        foreach (var group in articles.Distinct().GroupBy(article => article.Host))
        {
            var titles = string.Join("|", group.Select(article => Uri.UnescapeDataString(article.AbsolutePath[6..])));
            var query = $"https://{group.Key}/w/api.php?action=query&format=json&formatversion=2&prop=extracts%7Cinfo" +
                $"&inprop=url&exintro=1&explaintext=1&exlimit=max&exchars=1800&titles={Uri.EscapeDataString(titles)}";
            using var json = await GetJsonAsync(query, token);
            foreach (var page in json.RootElement.GetProperty("query").GetProperty("pages").EnumerateArray())
                if (page.TryGetProperty("fullurl", out var url) && page.TryGetProperty("extract", out var extract) &&
                    Uri.TryCreate(url.GetString(), UriKind.Absolute, out var canonical) && extract.GetString() is { } text)
                    excerpts[ArticleKey(canonical)] = text.Trim();
        }
        return excerpts;
    }

    private static string ArticleKey(Uri article) =>
        article.Host + Uri.UnescapeDataString(article.AbsolutePath).Replace(' ', '_');

    private static string Binding(JsonElement element, string key) =>
        element.TryGetProperty(key, out var node) && node.TryGetProperty("value", out var value)
            ? value.GetString() ?? "" : "";

    private static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken token)
    {
        using var response = await Client.GetAsync(url, token);
        ProviderRateLimitException.Check(response);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token);
        var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        if (document.RootElement.ValueKind == JsonValueKind.Object && !document.RootElement.TryGetProperty("error", out _))
            return document;

        document.Dispose();
        throw new JsonException("Resposta da Wikimedia inválida.");
    }

}
