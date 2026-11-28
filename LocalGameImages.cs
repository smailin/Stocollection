using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GameHub;

internal static class LocalGameImages
{
    public const string MetadataKey = "LocalScreenshots";

    public static string Folder(string gameId) => Path.Combine(LibraryDatabase.DataDirectory, "media",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(gameId))).ToLowerInvariant(), "screenshots");

    public static string[] Files(Game game) =>
        game.Overrides.GetValueOrDefault(MetadataKey)?.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(name => name.Length > 33 && name[32] == '_' && Guid.TryParseExact(name[..32], "N", out _) &&
                name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];

    public static string Label(string filename) => filename[33..];

    public static Uri ToUri(Game game, string filename) => new(Path.Combine(Folder(game.Id), filename));

    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
