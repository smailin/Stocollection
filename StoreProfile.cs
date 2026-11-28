using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameHub;

internal sealed record StoreSection(string Title, string Text);
internal sealed record StoreMedia(string Title, string Url, string? Thumbnail, string? Kind = null);
internal sealed record StoreMediaGroup(string Title, StoreMedia[] Items);
internal sealed record StorePlatformRelease(string Platform, string? Abbreviation, string? Region, DateOnly Date);

internal sealed record StoreProfile(StoreSection[] Sections, StoreMediaGroup[] Media,
    Dictionary<string, string?>? Fields = null, StorePlatformRelease[]? PlatformReleases = null)
{
    public static StoreProfile FromSteam(JsonElement data, string id)
    {
        var sections = new List<StoreSection>();
        var media = new List<StoreMediaGroup>();
        var store = $"https://store.steampowered.com/app/{id}/";
        void Add(string title, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                sections.Add(new(title, text));
        }
        void AddGroup(string title, IEnumerable<StoreMedia> entries)
        {
            var items = entries.ToArray();
            if (items.Length > 0)
                media.Add(new(title, items));
        }

        var screenshots = new List<StoreMedia>();
        foreach (var shot in Items(data, "screenshots"))
        {
            var full = SteamAsset(String(shot, "path_full"));
            var thumb = SteamAsset(String(shot, "path_thumbnail"));
            if ((full ?? thumb) is { } url)
                screenshots.Add(new($"Captura {screenshots.Count + 1}", url, thumb));
        }
        var distinctScreenshots = screenshots.DistinctBy(item => item.Url).ToArray();
        AddGroup($"Capturas de tela ({distinctScreenshots.Length})", distinctScreenshots);

        var trailers = new List<StoreMedia>();
        foreach (var movie in Items(data, "movies"))
        {
            var video = SteamAsset(String(Property(movie, "mp4"), "max")) ??
                SteamAsset(String(Property(movie, "webm"), "max")) ?? store + "#game_highlights";
            var title = String(movie, "name") ?? $"Trailer {trailers.Count + 1}";
            trailers.Add(new(title, video, SteamAsset(String(movie, "thumbnail"))));
        }
        AddGroup("Trailers", trailers);

        Add("Sobre o jogo", PlainText(String(data, "about_the_game") ?? String(data, "detailed_description")));
        Add("Trechos de críticas", PlainText(String(data, "reviews")));
        Add("Recursos", Join(Items(data, "categories").Select(item => String(item, "description"))));
        Add("Idiomas", PlainText(String(data, "supported_languages")));

        var systems = new List<string>();
        foreach (var (flag, title) in new[] { ("windows", "Windows"), ("mac", "macOS"), ("linux", "SteamOS / Linux") })
            if (Property(Property(data, "platforms"), flag).ValueKind == JsonValueKind.True)
                systems.Add(title);
        Add("Sistemas compatíveis", Join(systems));
        Add("Suporte a controle", String(data, "controller_support") switch
        {
            "full" => "Suporte completo",
            "partial" => "Suporte parcial",
            _ => null
        });

        foreach (var (key, system) in new[] { ("pc_requirements", "Windows"),
            ("mac_requirements", "macOS"), ("linux_requirements", "SteamOS / Linux") })
        {
            var requirements = Property(data, key);
            Add($"Requisitos · {system} · Mínimos", PlainText(String(requirements, "minimum")));
            Add($"Requisitos · {system} · Recomendados", PlainText(String(requirements, "recommended")));
        }

        var rating = Property(Property(data, "ratings"), "dejus");
        Add("Classificação indicativa", Join([String(rating, "rating") ??
            (Number(data, "required_age") is > 0 and var age ? $"{age} anos" : null),
            String(rating, "descriptors")], " · "));
        Add("Metacritic", Number(Property(data, "metacritic"), "score") is { } score ? $"{score}/100" : null);
        Add("Recomendações na Steam", Number(Property(data, "recommendations"), "total")?.ToString("N0",
            CultureInfo.GetCultureInfo("pt-BR")));

        var achievements = Property(data, "achievements");
        var highlighted = Join(Items(achievements, "highlighted").Select(item => String(item, "name")), " · ");
        if (Number(achievements, "total") is { } total)
            Add("Conquistas", highlighted is null ? $"{total} no total" : $"{total} no total\nDestaques: {highlighted}");

        var price = Property(data, "price_overview");
        if (Property(data, "is_free").ValueKind == JsonValueKind.True)
            Add("Preço na consulta", "Gratuito");
        else if (String(price, "final_formatted") is { } amount)
            Add("Preço na consulta", Join([amount, String(price, "currency")], " · "));

        Add("Avisos de conteúdo", PlainText(String(Property(data, "content_descriptors"), "notes")));
        Add("E-mail de suporte", String(Property(data, "support_info"), "email"));
        Add("Avisos legais", PlainText(String(data, "legal_notice")));

        var extras = new List<StoreMedia>();
        foreach (var item in Items(data, "dlc"))
            if (item.ValueKind == JsonValueKind.Number && item.TryGetUInt32(out var dlc) && dlc > 0)
                extras.Add(new($"DLC · {dlc}", $"https://store.steampowered.com/app/{dlc}/", null));
        foreach (var demo in Items(data, "demos"))
            if (Number(demo, "appid") is > 0 and var appId)
                extras.Add(new(String(demo, "description") ?? "Demo", $"https://store.steampowered.com/app/{appId}/", null));
        var baseGame = Property(data, "fullgame");
        if (String(baseGame, "appid") is { } baseId &&
            uint.TryParse(baseId, NumberStyles.None, CultureInfo.InvariantCulture, out var parent) && parent > 0)
            extras.Add(new(String(baseGame, "name") ?? "Jogo base", $"https://store.steampowered.com/app/{parent}/", null));
        AddGroup("Conteúdo relacionado", extras.DistinctBy(item => item.Url));

        var links = new List<StoreMedia> { new("Página na Steam", store, null) };
        foreach (var (title, url) in new[]
        {
            ("Site oficial", String(data, "website")),
            ("Suporte", String(Property(data, "support_info"), "url")),
            ("Críticas no Metacritic", String(Property(data, "metacritic"), "url")),
            ("Arte de fundo", SteamAsset(String(data, "background_raw"))), ("Comunidade Steam", $"https://steamcommunity.com/app/{id}/")
        })
            if (WebUrl(url) is { } valid)
                links.Add(new(title, valid, null));
        AddGroup("Links", links.DistinctBy(item => item.Url));

        return new(sections.ToArray(), media.ToArray());
    }

    internal static string? WebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    private static string? SteamAsset(string? value) =>
        WebUrl(value) is { } url && new Uri(url).Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase)
            ? url : null;

    private static string? PlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var text = Regex.Replace(html, @"<(br\b[^>]*|/p|/div|/h[1-6]|/li|/ul|/ol|/tr)\s*>", "\n",
            RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
        text = Regex.Replace(text, @"<li\b[^>]*>", "• ", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
        text = WebUtility.HtmlDecode(Regex.Replace(text, @"<[^>]*>", "", RegexOptions.NonBacktracking));
        return string.Join("\n", text.Replace("\r", "").Split('\n')
            .Select(line => line.Trim()).Where(line => line.Length > 0));
    }

    private static string? Join(IEnumerable<string?> values, string separator = ", ")
    {
        var words = values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray();
        return words.Length == 0 ? null : string.Join(separator, words);
    }

    private static JsonElement Property(JsonElement parent, string key) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var item) ? item : default;

    private static IEnumerable<JsonElement> Items(JsonElement parent, string key) =>
        Property(parent, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    private static string? String(JsonElement parent, string key) =>
        Property(parent, key) is { ValueKind: JsonValueKind.String } property ? property.GetString()?.Trim() : null;

    private static int? Number(JsonElement parent, string key) =>
        Property(parent, key) is { ValueKind: JsonValueKind.Number } property && property.TryGetInt32(out var value)
            ? value : null;
}
