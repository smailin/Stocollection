using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameHub;

internal sealed record HowLongToBeatTimes(int Story, int Extras, int Completionist)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] Lines => new[]
    {
        Format("História principal", Story), Format("História + extras", Extras), Format("100%", Completionist)
    }.OfType<string>().ToArray();

    private static string? Format(string label, int seconds)
    {
        if (seconds <= 0)
            return null;
        var minutes = Math.Max(1, Math.Round(seconds / 60d));
        var hours = (int)(minutes / 60);
        var remainder = (int)minutes % 60;
        var duration = hours == 0 ? $"{remainder} min" : remainder == 0 ? $"{hours} h" : $"{hours} h {remainder} min";
        return $"{label} · {duration}";
    }
}

internal sealed record SavedHowLongToBeat(string Page, HowLongToBeatTimes Times);

internal static class HowLongToBeat
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
    private static readonly Regex PageData = new("""<script[^>]*\bid=["']__NEXT_DATA__["'][^>]*>(.*?)</script>""",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static Uri Search(string title) => new($"https://howlongtobeat.com/?q={Uri.EscapeDataString(title.Trim())}");

    public static Uri? GamePage(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address) || !IsSite(address) ||
            !address.AbsolutePath.StartsWith("/game/", StringComparison.Ordinal))
            return null;

        var id = address.AbsolutePath["/game/".Length..];
        return id.Length > 0 && id.All(char.IsAsciiDigit) && id[0] != '0'
            ? new Uri($"https://howlongtobeat.com/game/{id}") : null;
    }

    public static bool IsSite(Uri address) => address.IsAbsoluteUri &&
        address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort && address.UserInfo.Length == 0 &&
        address.Host is "howlongtobeat.com" or "www.howlongtobeat.com";

    public static bool CanNavigate(Uri address) =>
        IsSite(address) && (address.AbsolutePath == "/" || GamePage(address.AbsoluteUri) is not null);

    public static async Task<HowLongToBeatTimes?> ReadTimesAsync(Uri address, CancellationToken token)
    {
        if (GamePage(address.AbsoluteUri) is not { } page)
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, page);
        request.Headers.UserAgent.ParseAdd("Stocollection/0.1 (+https://github.com/smailin/Stocollection)");
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await Client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(token);
        var match = PageData.Match(html);
        if (!match.Success)
            return null;

        using var json = JsonDocument.Parse(match.Groups[1].Value);
        var entry = json.RootElement;
        foreach (var key in new[] { "props", "pageProps", "game", "data", "game" })
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty(key, out entry))
                return null;
        if (entry.ValueKind == JsonValueKind.Array)
            entry = entry.EnumerateArray().FirstOrDefault();
        if (entry.ValueKind != JsonValueKind.Object)
            return null;

        int Seconds(string key) => entry.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var amount) && amount > 0 ? amount : 0;
        var times = new HowLongToBeatTimes(Seconds("comp_main"), Seconds("comp_plus"), Seconds("comp_100"));
        return times.Story > 0 || times.Extras > 0 || times.Completionist > 0 ? times : null;
    }
}
