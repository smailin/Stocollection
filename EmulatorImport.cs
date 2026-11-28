using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GameHub;

internal sealed record EmulatorProfile(string Name, string Platform, string Executable, string Arguments, string Extensions,
    string? Id = null)
{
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
