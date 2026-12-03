using System.IO;
using System.Text.Json;
using System.ComponentModel;
using System.Globalization;

namespace GameHub;

internal enum LibrarySort
{
    Title,
    TitleDescending,
    ReleaseDate,
    ReleaseDateAscending,
    Import,
    ImportAscending,
    Platform,
    Favorites,
    Installed,
    Playlists
}

public sealed record CoverInformation(bool Title = true, bool Platform = false, bool Progress = false,
    bool ReleaseYear = false, bool Developer = false);

internal readonly record struct LibraryViewOptions(LibrarySort Sort, double CoverSize, CoverInformation? Information = null,
    bool SquareCovers = false, bool ShowSidebar = true, bool ShowSelectionDetails = true, bool ShowSelectionScreenshots = true,
    bool MarkTestedFromSteamAchievements = false, bool OpenLibraryOnStartup = false)
{
    public const double MinimumCoverSize = 92;
    public const double MaximumCoverSize = 220;
    public const double DefaultCoverSize = 132;
    public static IReadOnlyDictionary<LibrarySort, string> SortChoices { get; } = new Dictionary<LibrarySort, string>
    {
        [LibrarySort.Title] = "Título (A–Z)",
        [LibrarySort.TitleDescending] = "Título (Z–A)",
        [LibrarySort.ReleaseDate] = "Lançamento mais recente",
        [LibrarySort.ReleaseDateAscending] = "Lançamento mais antigo",
        [LibrarySort.Import] = "Importação mais recente",
        [LibrarySort.ImportAscending] = "Importação mais antiga",
        [LibrarySort.Platform] = "Plataforma (A–Z)",
        [LibrarySort.Favorites] = "Favoritos primeiro",
        [LibrarySort.Installed] = "Instalados primeiro",
        [LibrarySort.Playlists] = "Listas de reprodução"
    };
}

internal static class GameCatalog
{
    private static readonly StringComparer TitleOrder = StringComparer.Create(CultureInfo.GetCultureInfo("pt-BR"), true);
    private static string SortTitle(Game game) => GameMetadata.Get(game, "SortTitle") ?? game.Title;

    public static IEnumerable<Game> Order(IEnumerable<Game> games, LibrarySort sort) => sort switch
    {
        LibrarySort.TitleDescending => games.OrderByDescending(SortTitle, TitleOrder),
        LibrarySort.ReleaseDate => OrderByRelease(games, newestFirst: true),
        LibrarySort.ReleaseDateAscending => OrderByRelease(games, newestFirst: false),
        LibrarySort.Import => games.Reverse(),
        LibrarySort.ImportAscending => games,
        LibrarySort.Platform => games.OrderBy(game => game.Platform, TitleOrder).ThenBy(SortTitle, TitleOrder),
        LibrarySort.Favorites => games.OrderByDescending(game => game.IsFavorite).ThenBy(SortTitle, TitleOrder),
        _ => games.OrderBy(SortTitle, TitleOrder)
    };

    private static IEnumerable<Game> OrderByRelease(IEnumerable<Game> games, bool newestFirst) =>
        games.Select(game => (Game: game, Group: ReleaseGroup(game)))
            .OrderBy(item => item.Group)
            .ThenBy(item => item.Group == 0 ? item.Game.ReleaseDate!.Value.DayNumber * (newestFirst ? -1 : 1) : 0)
            .ThenBy(item => SortTitle(item.Game), TitleOrder)
            .Select(item => item.Game);

    private static int ReleaseGroup(Game game)
    {
        if (GameMetadata.Get(game, "ContentType") is "Demo" or "Playtest" or "Beta" or "DLC" or "Expansão" or "Pacote" or "Outro")
            return 2;
        return game.ReleaseDate is null || game.ReleaseDate > DateOnly.FromDateTime(DateTime.Today) ||
            GameMetadata.Get(game, "ReleaseStatus") is "Anunciado" or "Acesso antecipado" or "Cancelado" ? 1 : 0;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static Game[] LoadSeed()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Data", "catalog.json");
        using var stream = File.OpenRead(path);
        var games = JsonSerializer.Deserialize<Game[]>(stream, JsonOptions);

        if (games is null || games.Any(game => game is null ||
            string.IsNullOrWhiteSpace(game.Id) || string.IsNullOrWhiteSpace(game.Title) || string.IsNullOrWhiteSpace(game.Platform) ||
            string.IsNullOrWhiteSpace(game.Initials) || string.IsNullOrWhiteSpace(game.Color)) ||
            games.Select(game => game.Id).Distinct(StringComparer.Ordinal).Count() != games.Length)
            throw new JsonException("O catálogo contém jogos incompletos ou IDs duplicados.");

        return games;
    }
}

internal sealed record PrimaryGameOption(string Id, string Title, string Platform, string Origin)
{
    public string Label => $"{Title} · {Platform}";

    internal static PrimaryGameOption FromGame(Game game) =>
        new(game.Id, game.Title, game.Platform, GameMetadata.Get(game, "RomPath") ?? game.Source ?? "Local");
}

internal sealed record DiscLaunch(string Id, string Title, int Order, string? Path, string? Executable, string? Arguments);

internal sealed record DuplicateGroup(string PrimaryId, string Title, string Platform, int Count)
{
    public string Label => $"{Title} · {Platform} ({Count + 1} fichas)";
}

internal sealed record GameTitleEdit(string Id, string Previous, string Title);

internal sealed record Game(string Id, string Title, string Platform, string Initials, string Color,
    string? Description, bool IsFavoriteByDefault) : INotifyPropertyChanged
{
    private bool isFavorite;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string? CoverFile { get; init; }
    public string? CoverUrl { get; init; }
    public bool CoverOverride { get; init; }
    public IReadOnlyDictionary<string, string?> Metadata { get; init; } = new Dictionary<string, string?>();
    public IReadOnlyDictionary<string, string?> Overrides { get; init; } = new Dictionary<string, string?>();
    public string? AddedAt { get; init; }
    public string? ModifiedAt { get; init; }
    public string? FullDescription => GameMetadata.Get(this, "FullDescription");
    public string? PersonalNotes => GameMetadata.Get(this, "PersonalNotes");
    public StoreProfile? ManualMedia => GameMetadata.ManualMedia(this);
    public bool CanLaunchLocally => HasDiscs || (!SteamLibrary.TryGetAppId(this, out _) &&
        GameMetadata.Get(this, "Executable") is { } executable && Path.IsPathFullyQualified(executable));
    public IEnumerable<StoreSection> FixedDetails => GameMetadata.Fields
        .Where(field => field.Section is GameMetadata.Identification or GameMetadata.Release or GameMetadata.Features or GameMetadata.Library &&
            field.Key is not ("Title" or "Platform" or "ReleaseDate" or "Developer" or "Publisher" or "Genres" or
                "Favorite" or "Progress" or "Hidden"))
        .Select(field => new StoreSection(field.Label, field.Kind == "date"
            ? GameMetadata.Date(GameMetadata.Get(this, field.Key))?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? ""
            : GameMetadata.Get(this, field.Key) ?? ""))
        .Where(section => section.Text.Length != 0);
    public string? CoverCredit => CoverFile switch
    {
        { } name when name.StartsWith("igdb-", StringComparison.Ordinal) => "Capa · IGDB",
        { } name when name.StartsWith("steamgriddb-", StringComparison.Ordinal) => "Capa · SteamGridDB",
        _ => null
    };
    public string PlatformBadge => Platform switch
    {
        "Steam" => "◉",
        "Nintendo Switch" => "▥",
        "GOG" => "GOG",
        _ when Platform.StartsWith("PlayStation", StringComparison.OrdinalIgnoreCase) => "PS",
        _ => "▦"
    };
    public DateOnly? ReleaseDate { get; init; }
    public string? Developer { get; init; }
    public string? Publisher { get; init; }
    public string? Genres { get; init; }
    public string? Source { get; init; }
    public string? ExternalId { get; init; }
    public bool IsMetadataEdited { get; init; }
    public bool IsHidden { get; init; }
    public bool HasDuplicates { get; init; }
    public bool HasDiscs { get; init; }
    public bool CanDelete => Source is null or "manual" or "emulator" or "emulation";
    public bool IsFavorite
    {
        get => isFavorite;
        set
        {
            if (isFavorite == value)
                return;

            isFavorite = value;
            PropertyChanged?.Invoke(this, new(nameof(IsFavorite)));
            PropertyChanged?.Invoke(this, new(nameof(FavoriteAction)));
            PropertyChanged?.Invoke(this, new(nameof(FavoriteIcon)));
        }
    }
    public string FavoriteAction => IsFavorite ? "Remover dos favoritos" : "Adicionar aos favoritos";
    public string FavoriteIcon => IsFavorite ? "♥" : "♡";
    private string? progress;
    public string? Progress
    {
        get => progress;
        set
        {
            if (progress == value)
                return;
            progress = value;
            PropertyChanged?.Invoke(this, new(nameof(Progress)));
        }
    }
}
