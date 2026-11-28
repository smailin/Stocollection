using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace GameHub;

internal sealed record SteamLocalScan(bool Found, bool Partial, IReadOnlyDictionary<uint, SteamGame> Games);

internal static class SteamLocalLibrary
{
    public static SteamLocalScan Scan()
    {
        var roots = new[]
        {
            ReadRegistry(RegistryHive.CurrentUser, RegistryView.Default, "SteamPath"),
            ReadRegistry(RegistryHive.LocalMachine, RegistryView.Registry32, "InstallPath"),
            ReadRegistry(RegistryHive.LocalMachine, RegistryView.Registry64, "InstallPath"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
        };

        return Scan(roots.OfType<string>());
    }

    internal static SteamLocalScan Scan(IEnumerable<string> roots)
    {
        var installations = roots.Where(root => Path.IsPathFullyQualified(root) &&
            Directory.Exists(Path.Combine(root, "steamapps"))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var libraries = new HashSet<string>(installations, StringComparer.OrdinalIgnoreCase);
        var partial = false;
        foreach (var root in installations)
        {
            var index = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(index))
                continue;

            try
            {
                var folders = ReadVdf(index).Block("libraryfolders");
                if (folders is null)
                {
                    partial = true;
                    continue;
                }

                foreach (var (key, value) in folders.Entries)
                {
                    if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                        continue;

                    var path = value is VdfBlock block ? block.Text("path") : value as string;
                    if (path is not null && Path.IsPathFullyQualified(path))
                        libraries.Add(path);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException)
            {
                partial = true;
            }
        }

        var games = new Dictionary<uint, SteamGame>();
        foreach (var library in libraries)
        {
            var steamApps = Path.Combine(library, "steamapps");
            try
            {
                foreach (var manifest in Directory.EnumerateFiles(steamApps, "appmanifest_*.acf"))
                {
                    try
                    {
                        var game = ReadInstalledGame(manifest, steamApps);
                        if (game is not null)
                            games.TryAdd(game.AppId, game);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException)
                    {
                        partial = true;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                partial = true;
            }
        }

        return new(installations.Length > 0, partial, games);
    }

    public static string LaunchAddress(uint appId) => $"steam://run/{appId.ToString(CultureInfo.InvariantCulture)}";
    public static string InstallAddress(uint appId) => $"steam://install/{appId.ToString(CultureInfo.InvariantCulture)}";

    private static SteamGame? ReadInstalledGame(string manifest, string steamApps)
    {
        const string prefix = "appmanifest_";
        const uint fullyInstalled = 4;
        const uint steamworksRedistributables = 228980;
        var name = Path.GetFileNameWithoutExtension(manifest);
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var fileId))
            return null;

        var state = ReadVdf(manifest).Block("AppState");
        if (state is null ||
            !uint.TryParse(state.Text("appid"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id is 0 or steamworksRedistributables || id != fileId ||
            !uint.TryParse(state.Text("StateFlags"), NumberStyles.None, CultureInfo.InvariantCulture, out var flags) ||
            (flags & fullyInstalled) == 0)
            return null;

        var folder = state.Text("installdir");
        if (string.IsNullOrWhiteSpace(folder) || folder is "." or ".." ||
            folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !Directory.Exists(Path.Combine(steamApps, "common", folder)))
            return null;

        var title = state.Text("name")?.Trim();
        return new(id, string.IsNullOrWhiteSpace(title) ? null : title);
    }

    private static string? ReadRegistry(RegistryHive hive, RegistryView view, string value)
    {
        try
        {
            using var registry = RegistryKey.OpenBaseKey(hive, view);
            using var key = registry.OpenSubKey(@"Software\Valve\Steam");
            return key?.GetValue(value) as string;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private static VdfBlock ReadVdf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return new VdfParser(reader.ReadToEnd()).ReadBlock(nested: false);
    }

    private sealed class VdfBlock
    {
        public Dictionary<string, object> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Text(string key) => Entries.GetValueOrDefault(key) as string;
        public VdfBlock? Block(string key) => Entries.GetValueOrDefault(key) as VdfBlock;
    }

    private sealed class VdfParser(string text)
    {
        private int position;

        public VdfBlock ReadBlock(bool nested, int depth = 0)
        {
            if (depth > 32)
                throw new FormatException("Arquivo da Steam com blocos em excesso.");

            var block = new VdfBlock();
            while (ReadToken() is { } key)
            {
                if (key == "}" && nested)
                    return block;
                if (key is "{" or "}")
                    throw new FormatException("Estrutura Steam inválida.");

                var value = ReadToken();
                block.Entries[key] = value switch
                {
                    "{" => ReadBlock(nested: true, depth + 1),
                    null or "}" => throw new FormatException("Valor Steam inválido."),
                    _ => value
                };
            }

            if (nested)
                throw new FormatException("Bloco Steam incompleto.");
            return block;
        }

        private string? ReadToken()
        {
            while (position < text.Length)
            {
                if (char.IsWhiteSpace(text[position]))
                {
                    position++;
                    continue;
                }
                if (text[position] == '/' && position + 1 < text.Length && text[position + 1] == '/')
                {
                    while (position < text.Length && text[position] != '\n')
                        position++;
                    continue;
                }
                break;
            }

            if (position == text.Length)
                return null;
            var token = text[position++];
            if (token is '{' or '}')
                return token.ToString();
            if (token != '"')
            {
                var start = position - 1;
                while (position < text.Length && !char.IsWhiteSpace(text[position]) && text[position] is not ('{' or '}'))
                    position++;
                return text[start..position];
            }

            var value = new StringBuilder();
            while (position < text.Length)
            {
                var current = text[position++];
                if (current == '"')
                    return value.ToString();
                if (current == '\\' && position < text.Length && text[position] is '\\' or '"')
                    current = text[position++];
                value.Append(current);
            }

            throw new FormatException("Texto Steam incompleto.");
        }
    }
}
