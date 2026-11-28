using System.Net;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace GameHub;

internal sealed record StoreDetails(string? Description, DateOnly? ReleaseDate, string? Developer,
    string? Publisher, string? Genres, Uri? HeaderImage, StoreProfile Profile);

internal static class SteamStore
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    };

    public static async Task<StoreDetails?> FetchAsync(uint appId, CancellationToken cancellationToken)
    {
        var id = appId.ToString(CultureInfo.InvariantCulture);
        using var response = await Client.GetAsync(
            $"https://store.steampowered.com/api/appdetails?appids={id}&l=brazilian&cc=br", cancellationToken);
        ProviderRateLimitException.Check(response);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return Parse(json.RootElement, id);
    }

    internal static StoreDetails? Parse(JsonElement root, string id)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(id, out var entry) || entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("success", out var success))
            throw new JsonException("Resposta da loja Steam inválida.");

        if (success.ValueKind == JsonValueKind.False)
            return null;
        if (success.ValueKind != JsonValueKind.True ||
            !entry.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new JsonException("Metadados da loja Steam ausentes.");

        var release = data.TryGetProperty("release_date", out var releaseData) ? releaseData : default;
        var comingSoon = release.ValueKind == JsonValueKind.Object && release.TryGetProperty("coming_soon", out var soon)
            ? soon.ValueKind : JsonValueKind.Undefined;
        var releaseDate = comingSoon == JsonValueKind.False ? ParseReleaseDate(Text(release, "date")) : null;
        var description = Text(data, "short_description");
        var developer = Join(data, "developers");
        var publisher = Join(data, "publishers");
        var genres = Join(data, "genres", "description");
        var earlyAccess = genres?.Contains("Acesso Antecipado", StringComparison.OrdinalIgnoreCase) == true ||
            genres?.Contains("Early Access", StringComparison.OrdinalIgnoreCase) == true;

        var image = Uri.TryCreate(Text(data, "header_image"), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) ? uri : null;

        var profile = StoreProfile.FromSteam(data, id) with
        {
            Fields = new()
            {
                ["ContentType"] = GameMetadata.ContentType(Text(data, "type")),
                ["ReleaseStatus"] = comingSoon == JsonValueKind.True ? "Anunciado" :
                    earlyAccess ? "Acesso antecipado" : releaseDate is not null ? "Lançado" : null,
                ["ReleaseDate"] = GameMetadata.FormatDate(releaseDate),
                ["Description"] = description,
                ["Developer"] = developer,
                ["Publisher"] = publisher,
                ["Genres"] = genres
            }
        };
        return new(description, releaseDate, developer, publisher, genres, image, profile);
    }

    private static DateOnly? ParseReleaseDate(string? text)
    {
        if (text is null)
            return null;

        string[] formats = ["yyyy-MM-dd", "d'/'MMM'/'yyyy", "d'/'M'/'yyyy", "d MMM yyyy", "d MMMM yyyy",
            "d 'de' MMM 'de' yyyy", "d 'de' MMMM 'de' yyyy", "MMM d, yyyy", "MMMM d, yyyy", "d MMM, yyyy"];
        foreach (var language in new[] { "pt-BR", "en-US" })
            if (DateOnly.TryParseExact(text, formats, CultureInfo.GetCultureInfo(language),
                DateTimeStyles.AllowWhiteSpaces, out var date))
                return date;

        return null;
    }

    private static string? Join(JsonElement root, string property, string? itemProperty = null)
    {
        if (!root.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array)
            return null;

        var values = array.EnumerateArray()
            .Select(item => itemProperty is null ? Text(item) : Text(item, itemProperty))
            .OfType<string>().Distinct().ToArray();
        return values.Length == 0 ? null : string.Join(", ", values);
    }

    private static string? Text(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var field) ? Text(field) : null;

    private static string? Text(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        return string.IsNullOrWhiteSpace(text) ? null : WebUtility.HtmlDecode(text);
    }

    public static async Task<byte[]?> DownloadCoverAsync(uint appId, Uri? header,
        CancellationToken cancellationToken)
    {
        var id = appId.ToString(CultureInfo.InvariantCulture);
        var candidates = new List<Uri>
        {
            new($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{id}/library_600x900.jpg")
        };
        if (header is not null)
        {
            candidates.Add(new Uri(header, "library_600x900.jpg"));
        }

        foreach (var candidate in candidates.Distinct())
        {
            using var response = await Client.GetAsync(candidate, cancellationToken);
            ProviderRateLimitException.Check(response);

            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "image/jpeg")
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                using var stream = new System.IO.MemoryStream(bytes);
                if (CoverImageConverter.Fits(stream))
                    return bytes;
            }
        }

        return null;
    }
}
