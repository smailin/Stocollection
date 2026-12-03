using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GameHub;

internal sealed record EmulatorProfile(string Name, string Platform, string Executable, string Arguments, string Extensions,
    string? Id = null, string? Version = null, string? PackageDigest = null)
{
    internal static bool IsSwitch2(string platform) =>
        platform.Equals("Switch 2", StringComparison.OrdinalIgnoreCase) ||
        platform.Equals("Nintendo Switch 2", StringComparison.OrdinalIgnoreCase);

    internal static string LookupTitle(string title)
    {
        var clean = Regex.Replace(title, @"(?:\s*\[(?:[0-9a-f]{16}|v\d+|base|nsp|xci)\])+\s*$",
            "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        return clean.Length == 0 ? title : clean;
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string InstalledVersion
    {
        get
        {
            if (!File.Exists(Executable))
                return "Executável ausente";
            if (!string.IsNullOrWhiteSpace(Version))
                return Version;
            try
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(Executable);
                return info.ProductVersion ?? info.FileVersion ?? "Não identificada";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return "Não identificada";
            }
        }
    }

    private static readonly Regex DiscTag = new(@"[\(\[](?:Disc|Disk|Disco|CD)\s*(\d+)(?:\s*(?:of|de|/)\s*\d+)?[\)\]]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string? DiscNumber(string title) =>
        DiscTag.Match(title) is { Success: true } match ? match.Groups[1].Value.TrimStart('0') : null;

    private static readonly Regex MetadataSuffix = new(
        @"(?:\s*\((?:World|USA|Europe|Japan|Brazil|Australia|Canada|Korea|China|Taiwan|Asia|UK|France|Germany|Spain|Italy|Russia|Sweden|Netherlands|En|Fr|De|Es|It|Ja|Pt|Ko|Zh|Nl|Ru|Sv)(?:\s*,\s*(?:[A-Z]{2}|USA|Europe|Japan|Canada))*\)|\s*\((?:Rev|Ver)\s*[0-9A-Z.]+\)|\s*[\(\[](?:Disc|Disk|Disco|CD)\s*\d+(?:\s*(?:of|de|/)\s*\d+)?[\)\]])+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string MetadataTitle(string title)
    {
        var name = title.Trim();
        while (name.Length > 0)
        {
            var stripped = MetadataSuffix.Replace(LookupTitle(name), "").Trim();
            if (stripped.Length == 0 || stripped == name)
                break;
            name = stripped;
        }
        return name.Length == 0 ? title : name;
    }

    public const string ImagePathToken = "{ImagePath}";
    public override string ToString() => Name;

    public HashSet<string> SupportedExtensions() => Extensions
        .Split([',', ';', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(value => "." + value.TrimStart('.'))
        .Where(value => value.Length > 1 && value[1..].All(char.IsLetterOrDigit))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Platform) ? "Informe a plataforma dos jogos." :
        !Path.IsPathFullyQualified(Executable) || !Path.GetExtension(Executable).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Executable) ? "Selecione um executável de emulador válido." :
        !Arguments.Contains(ImagePathToken, StringComparison.Ordinal) ? "Inclua {ImagePath} nos argumentos do emulador." : null;

    public static string GameId(string romPath) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(romPath).ToUpperInvariant()))).ToLowerInvariant();

    public static string LaunchArguments(string? arguments, string romPath) => (arguments ?? ImagePathToken)
        .Replace($"\"{ImagePathToken}\"", ImagePathToken, StringComparison.Ordinal)
        .Replace(ImagePathToken, $"\"{romPath}\"", StringComparison.Ordinal);
}
