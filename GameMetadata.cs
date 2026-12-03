using System.Globalization;
using System.Text.RegularExpressions;

namespace GameHub;

internal sealed record GameField(string Key, string Label, string Section, string Kind = "", string[]? Choices = null);

internal static class GameMetadata
{
    public const string Identification = "Identificação";
    public const string Release = "Lançamento";
    public const string Features = "Características";
    public const string Notes = "Descrição e notas";
    public const string Media = "Mídia e links";
    public const string Library = "Minha biblioteca";
    public const string Launch = "Execução";
    private static readonly string[] MediaKeys = ["Screenshots", "Artwork", "Videos", "Manuals", "Wikipedia", "Website", "Links"];

    public static readonly GameField[] Fields =
    [
        new("Title", "Título", Identification), new("SortTitle", "Título para ordenação", Identification),
        new("Aliases", "Nomes alternativos", Identification), new("Platform", "Plataforma", Identification),
        new("Edition", "Edição ou versão", Identification), new("Region", "Região", Identification),
        new("Series", "Série", Identification),
        new("ContentType", "Tipo de conteúdo", Release, Choices:
            ["Jogo", "Demo", "Playtest", "Beta", "DLC", "Expansão", "Pacote", "Outro"]),
        new("ReleaseStatus", "Situação do lançamento", Release, Choices:
            ["Anunciado", "Acesso antecipado", "Lançado", "Cancelado"]),
        new("ReleaseDate", "Lançamento nesta plataforma", Release, "date"),
        new("FirstRelease", "Primeiro lançamento em qualquer plataforma", Release, "date"),
        new("Genres", "Gêneros", Features), new("Developer", "Desenvolvedoras", Features),
        new("Publisher", "Publicadoras", Features), new("Modes", "Modos de jogo", Features),
        new("PlayerLimit", "Limite de jogadores", Features, "integer"),
        new("AgeRating", "Classificação indicativa", Features), new("Controller", "Suporte a controle", Features),
        new("Description", "Descrição curta", Notes, "text"), new("FullDescription", "Descrição completa", Notes, "text"),
        new("PersonalNotes", "Notas pessoais", Notes, "text"),
        new("Screenshots", "Capturas de tela", Media, "urls"), new("Artwork", "Artes", Media, "urls"),
        new("Videos", "Vídeos", Media, "urls"), new("Manuals", "Manuais", Media, "urls"),
        new("Wikipedia", "Wikipédia", Media, "url"), new("Website", "Site oficial", Media, "url"),
        new("HowLongToBeat", "Ficha no How Long to Beat", Media, "url"),
        new("Links", "Outros links", Media, "urls"),
        new("Favorite", "Favorito", Library, "bool"), new("Progress", "Progresso", Library),
        new("Rating", "Avaliação pessoal (0 a 5)", Library, "rating"),
        new("Hidden", "Ocultar da biblioteca", Library, "bool"),
        new("Executable", "Caminho do executável", Launch), new("Arguments", "Argumentos", Launch),
        new("RomPath", "Arquivo do jogo", Launch)
    ];

    private static readonly Regex TestName = new(
        @"\b(?:play[\s-]*tests?|(?:public|technical)[\s-]+tests?(?:[\s-]+server)?|teste[\s-]+técnico)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex BetaName = new(
        @"\b(?:beta[\s-]+(?:tests?|client)|(?:open|closed|public)[\s-]+beta|teste[\s-]+beta)\b|\bbeta\s*\)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex DemoName = new(@"\b(?:demo|prologue|prolouge|prólogo|tutorial)\s*\)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex DemoDescription = new(
        @"^.{0,90}\b(?:is (?:a|the) (?:free )?prologue|(?:é|e) (?:um|o) prólogo)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string? InferType(string title, string? description = null) => TestName.IsMatch(title) ? "Playtest" :
        BetaName.IsMatch(title) ? "Beta" : DemoName.IsMatch(title) ||
            (description is not null && DemoDescription.IsMatch(description)) ? "Demo" : null;

    public static string? ContentType(string? raw) => raw?.ToLowerInvariant() switch
    {
        "game" or "main game" or "remake" or "remaster" or "port" or "enhanced edition" => "Jogo",
        "demo" => "Demo", "playtest" or "play test" => "Playtest", "beta" => "Beta",
        "dlc" or "dlc addon" or "dlc add-on" => "DLC",
        "expansion" or "standalone expansion" => "Expansão",
        "bundle" or "pack" => "Pacote",
        "mod" or "music" or "application" or "tool" or "video" => "Outro",
        _ => null
    };

    public static string? ReleaseStatus(string? raw) => raw?.ToLowerInvariant() switch
    {
        "announced" or "coming soon" => "Anunciado",
        "early access" => "Acesso antecipado",
        "released" => "Lançado",
        "canceled" or "cancelled" => "Cancelado",
        _ => null
    };

    public static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(value, ["yyyy-MM-dd", "dd/MM/yyyy"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

    public static string? FormatDate(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static StoreProfile? ManualMedia(Game game)
    {
        var groups = MediaKeys.Where(game.Overrides.ContainsKey)
            .Select(key =>
            {
                var field = Fields.First(item => item.Key == key);
                var urls = game.Overrides[key]?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
                var kind = key is "Screenshots" or "Artwork" ? "img" : key == "Videos" ? "video" : null;
                return new StoreMediaGroup(field.Label, urls.Select((url, index) =>
                    new StoreMedia(urls.Length == 1 ? field.Label : $"{field.Label} {index + 1}", url,
                        kind == "img" ? url : null, kind)).ToArray());
            })
            .Where(group => group.Items.Length > 0).ToList();
        var localImages = LocalGameImages.Files(game).Select(file =>
        {
            var address = LocalGameImages.ToUri(game, file).AbsoluteUri;
            return new StoreMedia(LocalGameImages.Label(file), address, address, "local-img");
        }).ToArray();
        if (localImages.Length > 0)
            groups.Add(new("Imagens adicionadas", localImages));
        return groups.Count == 0 ? null : new([], groups.ToArray());
    }

    public static StoreProfile? ForDisplay(StoreProfile? profile, Game? game)
    {
        if (profile is null || game is null)
            return profile;

        var groups = profile.Media.Where(group => !ReplacedGroup(group.Title, game))
            .Select(group => group with { Items = group.Items.Where(item =>
                group.Title is not ("Links" or "Fontes e links") || !ReplacedLink(item, game)).ToArray() })
            .Where(group => group.Items.Length > 0).ToArray();
        var sections = profile.Sections.Where(section =>
            !section.Title.StartsWith("Sobre o jogo", StringComparison.Ordinal) &&
            (section.Title != "Lançamento" || (Get(game, "FirstRelease") is null && !game.Overrides.ContainsKey("FirstRelease"))) &&
            section.Title is not ("Enredo · IGDB" or "Resumo · IGDB" or "Primeiro lançamento" or
                "Desenvolvedora" or "Publicadora" or "Gêneros" or "Modos de jogo" or
                "Classificação indicativa" or "Suporte a controle" or "Série" or "Franquias")).ToArray();
        return sections.Length == 0 && groups.Length == 0 ? null : profile with { Sections = sections, Media = groups };
    }

    private static bool ReplacedGroup(string title, Game game) =>
        (game.Overrides.ContainsKey("Screenshots") && title.StartsWith("Capturas de tela", StringComparison.Ordinal)) ||
        (game.Overrides.ContainsKey("Artwork") && title is "Artes" or "Wikimedia Commons") ||
        (game.Overrides.ContainsKey("Videos") && title is "Trailers" or "Vídeos");

    private static bool ReplacedLink(StoreMedia item, Game game)
    {
        if (item.Title.StartsWith("Artigo e créditos", StringComparison.Ordinal))
            return false;
        if (item.Title == "Site oficial")
            return game.Overrides.ContainsKey("Website");
        if (item.Title.StartsWith("Manual", StringComparison.OrdinalIgnoreCase))
            return game.Overrides.ContainsKey("Manuals");
        return game.Overrides.ContainsKey("Links") && item.Thumbnail is null &&
            item.Title is not ("Ficha na Wikidata" or "Licença CC BY-SA" or "Dados e imagens · IGDB" or "Página na Steam");
    }

    public static string? Get(Game game, string key) => key switch
    {
        "Title" => game.Title, "Platform" => game.Platform, "ReleaseDate" => FormatDate(game.ReleaseDate),
        "Developer" => game.Developer, "Publisher" => game.Publisher, "Genres" => game.Genres,
        "Description" => game.Description, "Favorite" => game.IsFavorite ? "1" : "0",
        "Progress" => game.Progress, "Hidden" => game.IsHidden ? "1" : "0",
        _ => game.Metadata.GetValueOrDefault(key)
    };

    public static Game Apply(Game game, IReadOnlyDictionary<string, string?> values) => game with
    {
        Title = values.TryGetValue("Title", out var title) ? title ?? game.Title : game.Title,
        Platform = ConsolePlatforms.Normalize(values.GetValueOrDefault("Platform") ?? game.Platform),
        ReleaseDate = values.TryGetValue("ReleaseDate", out var date) ? Date(date) : game.ReleaseDate,
        Developer = values.TryGetValue("Developer", out var developer) ? developer : game.Developer,
        Publisher = values.TryGetValue("Publisher", out var publisher) ? publisher : game.Publisher,
        Genres = values.TryGetValue("Genres", out var genres) ? genres : game.Genres,
        Description = values.TryGetValue("Description", out var description) ? description ?? "" : game.Description,
        IsFavorite = values.TryGetValue("Favorite", out var favorite) ? favorite == "1" : game.IsFavorite,
        Progress = values.TryGetValue("Progress", out var progress) ? progress : game.Progress,
        IsHidden = values.TryGetValue("Hidden", out var hidden) ? hidden == "1" : game.IsHidden,
        Metadata = values
    };

    public static Game Merge(Game game, IEnumerable<StoreProfile?> profiles, IReadOnlyDictionary<string, string?> overrides,
        SteamReleaseInfo? steamRelease = null)
    {
        var fields = new Dictionary<string, string?>();
        var platform = ConsolePlatforms.Normalize(overrides.GetValueOrDefault("Platform") ?? game.Platform);
        var region = overrides.GetValueOrDefault("Region");
        foreach (var profile in profiles.OfType<StoreProfile>())
        {
            foreach (var (key, value) in FromProfile(profile))
                if (!string.IsNullOrWhiteSpace(value))
                    fields.TryAdd(key, value);
            if (PlatformDate(profile, platform, region) is { } date)
                fields.TryAdd("ReleaseDate", FormatDate(date));
        }

        if (steamRelease is not null)
        {
            if (steamRelease.Date is { } date)
                fields["ReleaseDate"] = FormatDate(date);
            if (steamRelease.ContentType is { } type)
                fields["ContentType"] = type;
            if (steamRelease.Status is { } status)
                fields["ReleaseStatus"] = status;
        }

        if (InferType(game.Title, fields.GetValueOrDefault("Description") ?? game.Description) is { } inferred &&
            fields.GetValueOrDefault("ContentType") is null or "Jogo")
            fields["ContentType"] = inferred;
        foreach (var (key, value) in overrides)
            fields[key] = value;
        return Apply(game, fields) with { Overrides = overrides };
    }

    private static DateOnly? PlatformDate(StoreProfile profile, string platform, string? region)
    {
        if (profile.PlatformReleases is not { Length: > 0 } releases ||
            platform.Equals("Steam", StringComparison.OrdinalIgnoreCase))
            return null;

        var matching = releases.Where(release => platform.Equals(ConsolePlatforms.Normalize(release.Platform), StringComparison.OrdinalIgnoreCase) ||
            platform.Equals(release.Abbreviation, StringComparison.OrdinalIgnoreCase) ||
            (platform.Equals("Windows", StringComparison.OrdinalIgnoreCase) &&
                release.Platform.Equals("PC (Microsoft Windows)", StringComparison.OrdinalIgnoreCase))).ToArray();
        if (region is not null)
        {
            var selectedRegion = region.Equals("Brasil", StringComparison.OrdinalIgnoreCase) ? "Brazil" : region;
            var regional = matching.Where(release => selectedRegion.Equals(release.Region, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (regional.Length > 0)
                return regional.Min(release => release.Date);
        }

        var worldwide = matching.Where(release => string.Equals(release.Region, "Worldwide", StringComparison.OrdinalIgnoreCase))
            .Select(release => release.Date).ToArray();
        return worldwide.Length > 0 ? worldwide.Min() :
            matching.Select(release => release.Date).Distinct().ToArray() is [var only] ? only : null;
    }

    private static Dictionary<string, string?> FromProfile(StoreProfile profile)
    {
        var fields = new Dictionary<string, string?>(profile.Fields ?? new());
        string? Section(params string[] labels) => profile.Sections.FirstOrDefault(section =>
            labels.Contains(section.Title))?.Text;
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                fields.TryAdd(key, value);
        }

        Add("Developer", Section("Desenvolvedora"));
        Add("Publisher", Section("Publicadora"));
        Add("Genres", Section("Gêneros"));
        Add("Series", Section("Franquias", "Série"));
        Add("Modes", Section("Modos de jogo"));
        Add("Controller", Section("Suporte a controle"));
        Add("AgeRating", Section("Classificação indicativa"));
        Add("Description", Section("Resumo · IGDB"));
        Add("FullDescription", Section("Sobre o jogo", "Sobre o jogo · Wikipédia", "Sobre o jogo · Wikipédia em inglês",
            "Enredo · IGDB", "Resumo · IGDB"));
        Add("FirstRelease", FormatDate(Date(Section("Primeiro lançamento"))));
        if (Section("Lançamento") is { } dates)
        {
            var earliest = dates.Split(',', StringSplitOptions.TrimEntries).Select(Date).OfType<DateOnly>()
                .Order().FirstOrDefault();
            if (earliest != default)
                Add("FirstRelease", FormatDate(earliest));
        }
        var media = profile.Media.SelectMany(group => group.Items).ToArray();
        Add("Wikipedia", media.FirstOrDefault(item => item.Title.StartsWith("Artigo e créditos", StringComparison.Ordinal))?.Url);
        Add("Website", media.FirstOrDefault(item => item.Title == "Site oficial")?.Url);
        Add("Manuals", UrlList(media.Where(item => item.Title.StartsWith("Manual", StringComparison.OrdinalIgnoreCase))));
        Add("Screenshots", GroupUrls(profile, "Capturas de tela"));
        Add("Artwork", GroupUrls(profile, "Artes", "Wikimedia Commons"));
        Add("Videos", GroupUrls(profile, "Trailers", "Vídeos"));
        Add("Links", GroupUrls(profile, "Fontes e links", "Links"));
        return fields;
    }

    private static string? GroupUrls(StoreProfile profile, params string[] prefixes) =>
        UrlList(profile.Media.Where(group => prefixes.Any(prefix => group.Title.StartsWith(prefix, StringComparison.Ordinal)))
            .SelectMany(group => group.Items));

    private static string? UrlList(IEnumerable<StoreMedia> media)
    {
        var urls = media.Select(item => item.Url).Distinct().ToArray();
        return urls.Length == 0 ? null : string.Join('\n', urls);
    }
}
