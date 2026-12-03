using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GameHub;

internal sealed record EmulatorDownloadOption(string Name, string Repository, string AssetPattern, string Executable,
    string Platform, string Extensions, string? ReleaseTag = null, string Arguments = EmulatorProfile.ImagePathToken)
{
    public string Website => $"https://github.com/{Repository}";
    public string ProfileId => $"download:{Repository}:{Platform}";
}

internal static class EmulatorDownloads
{
    private const long MaximumArchiveSize = 256L * 1024 * 1024;
    private const long MaximumExtractedSize = 1024L * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    static EmulatorDownloads() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("Stocollection");

    public static EmulatorDownloadOption[] ForPlatform(string platform)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        if (!arm && RuntimeInformation.OSArchitecture != Architecture.X64)
            return [];

        var architecture = arm ? "arm64" : "x64";
        var dsArchitecture = arm ? "aarch64" : "x86_64";
        var pspExecutable = arm ? "PPSSPPWindowsArm64.exe" : "PPSSPPWindows64.exe";
        var psExecutable = arm ? "duckstation-qt-ARM64-ReleaseLTCG.exe" : "duckstation-qt-x64-ReleaseLTCG.exe";
        EmulatorDownloadOption[] native = platform switch
        {
            "Nintendo DS" => [new("melonDS", "melonDS-emu/melonDS", $@"^melonDS-.+-windows-{dsArchitecture}\.zip$",
                "melonDS.exe", platform, "nds")],
            "PlayStation Portable" => [new("PPSSPP", "hrydgard/ppsspp", $@"^PPSSPP-.+-Windows-{architecture}\.zip$",
                pspExecutable, platform, "iso, cso, chd, pbp")],
            "PlayStation" => [new("DuckStation", "stenzek/duckstation", $@"^duckstation-windows-{architecture}-release\.zip$",
                psExecutable, platform, "cue, chd, m3u, pbp", "latest")],
            "Xbox" => [new("xemu", "xemu-project/xemu", $@"^xemu-[0-9.]+-windows-{(arm ? "arm64" : "x86_64")}\.zip$",
                "xemu.exe", platform, "iso", Arguments: "-dvd_path {ImagePath}")],
            "Nintendo 3DS" when !arm => [new("Azahar", "azahar-emu/azahar", @"^azahar-windows-msvc-.+\.zip$",
                "azahar.exe", platform, "3ds, cci, cxi, 3dsx")],
            "Sega Dreamcast" when !arm => [new("Flycast", "flyinghead/flycast", @"^flycast-win64-.+\.zip$",
                "flycast.exe", platform, "cdi, gdi, chd")],
            "ColecoVision" => [new("Gearcoleco", "drhelius/Gearcoleco", $@"^Gearcoleco-.+-desktop-windows-{architecture}\.zip$",
                "Gearcoleco.exe", platform, "col")],
            "Game Boy" or "Game Boy Color" => [new("Gearboy", "drhelius/Gearboy", $@"^Gearboy-.+-desktop-windows-{architecture}\.zip$",
                "Gearboy.exe", platform, platform == "Game Boy" ? "gb" : "gbc")],
            "Sega Master System" or "Sega Game Gear" or "Sega SG-1000" =>
                [new("Gearsystem", "drhelius/Gearsystem", $@"^Gearsystem-.+-desktop-windows-{architecture}\.zip$",
                    "Gearsystem.exe", platform, platform switch { "Sega Master System" => "sms", "Sega Game Gear" => "gg", _ => "sg" })],
            _ => []
        };

        var aresExtensions = platform switch
        {
            "Nintendo 64" => "z64, n64, v64",
            "Sega Mega Drive / Genesis" => "md, gen",
            "Sega CD / Mega-CD" => "cue, chd",
            "Sega 32X" => "32x",
            "Super Nintendo" => "sfc, smc",
            "Nintendo Entertainment System" => "nes",
            "Game Boy" => "gb",
            "Game Boy Color" => "gbc",
            "Game Boy Advance" => "gba",
            "Neo Geo Pocket" => "ngp",
            "Neo Geo Pocket Color" => "ngc",
            "WonderSwan" => "ws",
            "WonderSwan Color" => "wsc",
            _ => null
        };
        if (aresExtensions is not null)
            native = [.. native, new("ares", "ares-emulator/ares",
                arm ? @"^ares-windows-clang-cl-arm64\.zip$" : @"^ares-windows-x64\.zip$", "ares.exe", platform, aresExtensions)];

        if (!arm && platform is "Nintendo 64" or "Sega Saturn" or "Atari 2600" or "Atari Lynx" or "Virtual Boy"
                or "Super Nintendo" or "Nintendo Entertainment System" or "Game Boy Advance")
        {
            var bizHawkExtensions = platform switch
            {
                "Sega Saturn" => "cue",
                "Atari 2600" => "a26",
                "Atari Lynx" => "lnx",
                "Virtual Boy" => "vb",
                _ => aresExtensions!
            };
            native = [.. native, new("BizHawk", "TASEmulators/BizHawk", @"^BizHawk-.+-win-x64\.zip$",
                "EmuHawk.exe", platform, bizHawkExtensions)];
        }

        var extensions = platform switch
        {
            "Nintendo Entertainment System" or "Famicom Disk System" => "nes, fds, unf, unif",
            "Super Nintendo" => "sfc, smc",
            "Game Boy" => "gb",
            "Game Boy Color" => "gbc",
            "Game Boy Advance" => "gba",
            "PC Engine / TurboGrafx-16" or "PC Engine SuperGrafx" => "pce, sgx",
            "PC Engine CD / TurboGrafx-CD" => "cue",
            "Sega Master System" => "sms",
            "Sega Game Gear" => "gg",
            "WonderSwan" or "WonderSwan Color" => "ws, wsc",
            _ => null
        };
        if (extensions is null || arm)
            return native;

        EmulatorDownloadOption[] alternatives = platform switch
        {
            "Game Boy" or "Game Boy Color" => [new("SameBoy", "LIJI32/SameBoy", @"^sameboy_winsdl_.+\.zip$",
                "sameboy.exe", platform, extensions)],
            "Nintendo Entertainment System" or "Famicom Disk System" => [new("FCEUX", "TASEmulators/fceux",
                @"^fceux-.+-win64\.zip$", "fceux64.exe", platform, extensions)],
            _ => []
        };
        return [new("Mesen CE", "nesdev-org/MesenCE", @"^Mesen_.+_Windows\.zip$", "Mesen.exe", platform, extensions),
            .. alternatives, .. native];
    }

    private sealed record Release([property: JsonPropertyName("tag_name")] string Tag,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("assets")] Asset[] Assets);

    internal sealed record Asset([property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string Url,
        [property: JsonPropertyName("size")] long? Size,
        [property: JsonPropertyName("digest")] string? Digest);

    internal sealed record Package(Asset Asset, Uri Url, string Version)
    {
        public string Digest => Asset.Digest![7..].ToLowerInvariant();
    }

    internal sealed record Installation(string Executable, string Version, string Digest);

    public static async Task<Package> CheckAsync(EmulatorDownloadOption option, CancellationToken cancellation)
    {
        var endpoint = option.ReleaseTag is { } tag ? $"tags/{tag}" : "latest";
        try
        {
            var release = await Http.GetFromJsonAsync<Release>(
                $"https://api.github.com/repos/{option.Repository}/releases/{endpoint}", cancellation).ConfigureAwait(false);
            var asset = release?.Assets.FirstOrDefault(item => MatchesAsset(option, item.Name));
            if (release is null || asset is null || asset.Size is null or <= 0 or > MaximumArchiveSize)
                throw new InvalidDataException("O projeto não disponibilizou um pacote Windows compatível.");

            return ValidatePackage(option, release.Tag, release.Name, asset);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            return await CheckReleasePageAsync(option, cancellation).ConfigureAwait(false);
        }
    }

    private static async Task<Package> CheckReleasePageAsync(EmulatorDownloadOption option, CancellationToken cancellation)
    {
        var tagPrefix = $"/{option.Repository}/releases/tag/";
        var releaseUrl = option.ReleaseTag is { } tag
            ? $"https://github.com{tagPrefix}{Uri.EscapeDataString(tag)}" : $"{option.Website}/releases/latest";
        using var response = await Http.GetAsync(releaseUrl, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var location = response.RequestMessage?.RequestUri;
        if (location is null || location.Scheme != Uri.UriSchemeHttps || location.Host != "github.com" ||
            !location.AbsolutePath.StartsWith(tagPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A página oficial não indica uma versão publicada.");

        var releaseTag = Uri.UnescapeDataString(location.AbsolutePath[tagPrefix.Length..]);
        if (!Regex.IsMatch(releaseTag, @"\A[0-9A-Za-z._-]+\z") || releaseTag is "." or "..")
            throw new InvalidDataException("Não foi possível identificar a versão na página oficial.");

        var assets = await Http.GetStringAsync(
            $"{option.Website}/releases/expanded_assets/{Uri.EscapeDataString(releaseTag)}", cancellation).ConfigureAwait(false);
        var assetPrefix = $"/{option.Repository}/releases/download/{releaseTag}/";
        var assetPattern = "href=\"" + Regex.Escape(assetPrefix) + "(?<file>[^\"/]+)\"(?<details>.*?)</li>";
        foreach (Match match in Regex.Matches(assets, assetPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var file = Uri.UnescapeDataString(WebUtility.HtmlDecode(match.Groups["file"].Value));
            if (!MatchesAsset(option, file))
                continue;

            var digest = Regex.Match(match.Groups["details"].Value, @"sha256:[0-9a-fA-F]{64}\b").Value;
            string? name = null;
            if (releaseTag == "latest")
            {
                var page = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
                var title = Regex.Match(page, "<meta property=\"og:title\" content=\"Release (.*?) · [^\"]+\"");
                name = title.Success ? WebUtility.HtmlDecode(title.Groups[1].Value) : null;
            }
            var asset = new Asset(file, $"{option.Website}/releases/download/{releaseTag}/{Uri.EscapeDataString(file)}", null, digest);
            return ValidatePackage(option, releaseTag, name, asset);
        }
        throw new InvalidDataException("A página oficial não disponibiliza um pacote Windows compatível.");
    }

    private static bool MatchesAsset(EmulatorDownloadOption option, string file) =>
        Regex.IsMatch(file, option.AssetPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static Package ValidatePackage(EmulatorDownloadOption option, string tag, string? name, Asset asset)
    {
        var expectedUrl = new Uri($"{option.Website}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(asset.Name)}");
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var url) || url != expectedUrl)
            throw new InvalidDataException("O endereço do pacote não corresponde à publicação oficial.");
        if (asset.Digest is null || !Regex.IsMatch(asset.Digest, @"^sha256:[0-9a-fA-F]{64}$"))
            throw new InvalidDataException("A publicação oficial não informa um SHA-256 válido.");

        return new(asset, url, tag == "latest" ? name ?? tag : tag);
    }

    public static async Task<Installation> InstallAsync(EmulatorDownloadOption option, Package package,
        IProgress<string> progress, CancellationToken cancellation)
    {
        var root = Path.Combine(LibraryDatabase.DataDirectory, "emulators");
        var folder = Path.Combine(root, $"{option.Repository.Split('/')[1]}-{package.Digest}");
        if (Directory.Exists(folder) && Directory.GetFiles(folder, option.Executable, SearchOption.AllDirectories)
                .SingleOrDefault() is { } existing)
            return new(existing, package.Version, package.Digest);

        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(root, $".download-{id}");
        Directory.CreateDirectory(staging);
        try
        {
            var archivePath = Path.Combine(staging, "emulator.zip");
            progress.Report($"Baixando {option.Name}…");
            await DownloadAsync(package.Url, archivePath, package.Asset, cancellation).ConfigureAwait(false);
            progress.Report("Extraindo o emulador…");
            var extracted = Path.Combine(staging, "files");
            var executable = await Task.Run(() => Extract(archivePath, extracted, option.Executable, cancellation),
                cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (Directory.Exists(folder))
                folder += $"-{id}";
            Directory.Move(extracted, folder);
            return new(Path.Combine(folder, Path.GetRelativePath(extracted, executable)), package.Version, package.Digest);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    internal static bool IsCurrent(EmulatorProfile profile, Package package) =>
        File.Exists(profile.Executable) && (profile.PackageDigest == package.Digest ||
            (profile.PackageDigest is null && PackageDigestFromPath(profile.Executable) == package.Digest));

    private static string? PackageDigestFromPath(string executable)
    {
        var root = Path.Combine(LibraryDatabase.DataDirectory, "emulators");
        var relative = Path.GetRelativePath(root, executable);
        var folder = relative.Split(Path.DirectorySeparatorChar)[0];
        var match = Regex.Match(folder, @"-([0-9a-f]{64})(?:-[0-9a-f]{32})?$");
        return match.Success && folder.Length < relative.Length ? match.Groups[1].Value : null;
    }

    private static async Task DownloadAsync(Uri url, string archivePath, Asset asset, CancellationToken cancellation)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var expectedSize = asset.Size ?? response.Content.Headers.ContentLength;
        if (expectedSize is <= 0 or > MaximumArchiveSize)
            throw new InvalidDataException("O pacote recebido excede o limite de download.");
        var sizeLimit = expectedSize ?? MaximumArchiveSize;
        await using var input = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        await using var output = File.Create(archivePath);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > sizeLimit)
                throw new InvalidDataException("O pacote recebido excede o tamanho publicado.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
        }
        if ((expectedSize.HasValue && total != expectedSize.Value) || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Digest![7..],
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("O pacote recebido não corresponde ao publicado.");
    }

    private static string Extract(string archivePath, string destination, string executable, CancellationToken cancellation)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Sum(entry => entry.Length) > MaximumExtractedSize)
            throw new InvalidDataException("O pacote excede o tamanho permitido para extração.");

        var entry = archive.Entries.Where(item => item.Name.Equals(executable, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (entry.Length != 1)
            throw new InvalidDataException("O executável esperado não foi encontrado no pacote.");

        cancellation.ThrowIfCancellationRequested();
        archive.ExtractToDirectory(destination);
        return Path.Combine(destination, entry[0].FullName);
    }
}
