using System.Globalization;
using System.Net.Http;
using System.Web;

namespace GameHub;

internal sealed class SteamOpenId
{
    private const string Namespace = "http://specs.openid.net/auth/2.0";
    private const string IdentifierSelect = Namespace + "/identifier_select";
    private const string Endpoint = "https://steamcommunity.com/openid/login";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private readonly Uri returnTo = new($"http://127.0.0.1:48911/stocollection/steam/{Guid.NewGuid():N}");

    public string LoginAddress
    {
        get
        {
            var query = HttpUtility.ParseQueryString("");
            query["openid.ns"] = Namespace;
            query["openid.mode"] = "checkid_setup";
            query["openid.identity"] = IdentifierSelect;
            query["openid.claimed_id"] = IdentifierSelect;
            query["openid.realm"] = returnTo.GetLeftPart(UriPartial.Authority) + "/";
            query["openid.return_to"] = returnTo.AbsoluteUri;
            return $"{Endpoint}?{query}";
        }
    }

    public bool IsCallback(Uri address) => address.Scheme == returnTo.Scheme &&
        address.Authority == returnTo.Authority && address.AbsolutePath == returnTo.AbsolutePath;

    public async Task<string?> VerifyAsync(Uri callback, CancellationToken token)
    {
        if (!IsCallback(callback) || callback.Query.Length > 8192)
            return null;
        var query = HttpUtility.ParseQueryString(callback.Query);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in query.AllKeys)
        {
            if (key is null || !key.StartsWith("openid.", StringComparison.Ordinal) ||
                query.GetValues(key) is not [string value] || !fields.TryAdd(key, value))
                return null;
        }

        var claimed = fields.GetValueOrDefault("openid.claimed_id");
        if (fields.GetValueOrDefault("openid.mode") != "id_res" ||
            fields.GetValueOrDefault("openid.ns") != Namespace ||
            fields.GetValueOrDefault("openid.op_endpoint") != Endpoint ||
            fields.GetValueOrDefault("openid.return_to") != returnTo.AbsoluteUri ||
            claimed != fields.GetValueOrDefault("openid.identity") ||
            !Uri.TryCreate(claimed, UriKind.Absolute, out var identity) ||
            identity.Scheme is not ("http" or "https") || identity.Authority != "steamcommunity.com" ||
            !identity.AbsolutePath.StartsWith("/openid/id/", StringComparison.Ordinal) ||
            identity.Query.Length != 0 || identity.Fragment.Length != 0 || identity.UserInfo.Length != 0)
            return null;

        var steamId = identity.AbsolutePath["/openid/id/".Length..];
        var nonce = fields.GetValueOrDefault("openid.response_nonce");
        var signed = fields.GetValueOrDefault("openid.signed")?.Split(',');
        string[] required = ["op_endpoint", "return_to", "response_nonce", "assoc_handle", "claimed_id", "identity"];
        if (steamId.Length != 17 || !ulong.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            nonce is not { Length: >= 20 and <= 255 } || !DateTimeOffset.TryParseExact(nonce[..20], "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var issuedAt) ||
            (DateTimeOffset.UtcNow - issuedAt).Duration() > TimeSpan.FromMinutes(5) ||
            signed is null || !required.All(field => signed.Contains(field, StringComparer.Ordinal)))
            return null;

        fields["openid.mode"] = "check_authentication";
        using var body = new FormUrlEncodedContent(fields);
        using var response = await Client.PostAsync(Endpoint, body, token);
        response.EnsureSuccessStatusCode();
        var verification = await response.Content.ReadAsStringAsync(token);
        return verification.Split('\n').Any(line => line.TrimEnd('\r') == "is_valid:true") ? steamId : null;
    }
}
