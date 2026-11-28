using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GameHub;

internal sealed record EmulatorProfile(string Name, string Platform, string Executable, string Arguments, string Extensions,
    string? Id = null)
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
