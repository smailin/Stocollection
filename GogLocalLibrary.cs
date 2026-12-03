using System.IO;
using Microsoft.Win32;

namespace GameHub;

internal sealed record GogGame(string Id, string Title, string? Executable, string? Arguments);

internal static class GogLocalLibrary
{
    internal static GogGame[] Scan()
    {
        var games = new Dictionary<string, GogGame>(StringComparer.Ordinal);
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var library = machine.OpenSubKey(@"SOFTWARE\GOG.com\Games");
            foreach (var id in library?.GetSubKeyNames() ?? [])
            {
                using var game = library!.OpenSubKey(id);
                if (game?.GetValue("gameName") is not string title || string.IsNullOrWhiteSpace(title) ||
                    game.GetValue("path") is not string directory || !Path.IsPathFullyQualified(directory) ||
                    !Directory.Exists(directory) || id.Length == 0 || !id.All(char.IsAsciiDigit))
                    continue;

                var executable = ResolveExecutable(directory, game.GetValue("exe") as string);
                var entry = new GogGame(id, title.Trim(), executable, game.GetValue("launchParam") as string);
                if (!games.TryGetValue(id, out var previous) || previous.Executable is null && executable is not null)
                    games[id] = entry;
            }
        }

        return games.Values.ToArray();
    }

    internal static string? ResolveRegisteredExecutable(string? id, string executable)
    {
        if (string.IsNullOrEmpty(id) || !id.All(char.IsAsciiDigit))
            return null;

        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var game = machine.OpenSubKey($@"SOFTWARE\GOG.com\Games\{id}");
            if (game?.GetValue("path") is string directory && ResolveExecutable(directory, executable) is { } resolved)
                return resolved;
        }

        return null;
    }

    internal static string? ResolveExecutable(string directory, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(directory))
            return null;

        try
        {
            var folder = Path.GetFullPath(directory);
            var path = Path.GetFullPath(candidate.Trim().Trim('"'), folder);
            var relative = Path.GetRelativePath(folder, path);
            var root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || root[1] != ':' || !char.IsAsciiLetter(root[0]) ||
                Path.IsPathRooted(relative) || relative is "." or ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                return null;

            for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return null;

            return path;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
