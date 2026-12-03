using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GameHub;

internal static class SteamGridDb
{
    internal const string Name = "SteamGridDB";
    internal const string CredentialTarget = "GameHub:SteamGridDB";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    internal static async Task TestAsync(string key, CancellationToken token)
    {
        if ((await RequestAsync("search/autocomplete/Portal%202", key, token)).Length == 0)
            throw new JsonException("O SteamGridDB não retornou o jogo de teste.");
    }

    internal static async Task<(byte[] Bytes, string Extension)?> FindCoverAsync(
        string title, uint? appId, string key, CancellationToken token)
    {
        string path;
        if (appId is uint app)
            path = $"grids/steam/{app.ToString(CultureInfo.InvariantCulture)}";
        else
        {
            var search = await RequestAsync($"search/autocomplete/{Uri.EscapeDataString(title)}", key, token);
            var ids = search.Where(item => item.TryGetProperty("name", out var name) &&
                    string.Equals(name.GetString(), title, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.GetProperty("id").GetInt32()).Distinct().Take(2).ToArray();
            if (ids.Length != 1)
                return null;
            path = $"grids/game/{ids[0].ToString(CultureInfo.InvariantCulture)}";
        }

        var images = await RequestAsync($"{path}?dimensions=600x900&types=static&nsfw=false&humor=false&epilepsy=false", key, token);
        foreach (var image in images.Take(5))
        {
            if (!image.TryGetProperty("url", out var address) || !Uri.TryCreate(address.GetString(), UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                !IsGridImage(url))
                continue;

            using var response = await Client.GetAsync(url, token);
            ProviderRateLimitException.Check(response);
            if (!response.IsSuccessStatusCode)
                continue;
            var extension = response.Content.Headers.ContentType?.MediaType switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                _ => null
            };
            if (extension is null)
                continue;
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            using var stream = new MemoryStream(bytes);
            if (CoverImageConverter.Fits(stream))
                return (bytes, extension);
        }
        return null;
    }

    private static bool IsGridImage(Uri url) =>
        (url.Host is "cdn.steamgriddb.com" or "cdn2.steamgriddb.com") &&
            url.AbsolutePath.StartsWith("/grid/", StringComparison.Ordinal) ||
        url.Host == "s3.amazonaws.com" && url.AbsolutePath.StartsWith("/steamgriddb/grid/", StringComparison.Ordinal);

    private static async Task<JsonElement[]> RequestAsync(string path, string key, CancellationToken token)
    {
        await Task.Delay(350, token);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.steamgriddb.com/api/v2/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await Client.SendAsync(request, token);
        ProviderRateLimitException.Check(response);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return [];
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = json.RootElement;
        if (!root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new JsonException("A resposta do SteamGridDB é inválida.");
        return data.EnumerateArray().Select(item => item.Clone()).ToArray();
    }
}
