using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;

namespace GameHub;

internal static class SteamManual
{
    private const int MaxBytes = 128 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public static string LocalPath(uint appId) => Path.Combine(LibraryDatabase.DataDirectory, "manuals",
        appId.ToString(CultureInfo.InvariantCulture) + ".pdf");

    public static async Task<Uri?> FindAsync(uint appId, CancellationToken token)
    {
        var id = appId.ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Head, $"https://store.steampowered.com/manual/{id}");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
            HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect or HttpStatusCode.SeeOther)
            return IsSteamPdf(response.Headers.Location, id) ? response.Headers.Location : null;

        if (response.StatusCode != HttpStatusCode.NotFound)
            response.EnsureSuccessStatusCode();

        return null;
    }

    internal static bool IsSteamPdf(Uri? uri, string id) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } &&
        uri.UserInfo.Length == 0 && uri.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) &&
        (uri.AbsolutePath.StartsWith($"/store_item_assets/steam/apps/{id}/manuals/", StringComparison.Ordinal) ||
         uri.AbsolutePath.StartsWith($"/steam/apps/{id}/manuals/", StringComparison.Ordinal)) &&
        uri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    internal static FileStream? OpenValidPdf(uint appId)
    {
        var path = LocalPath(appId);
        FileStream? stream = null;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return null;
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> signature = stackalloc byte[5];
            if (stream.Length <= MaxBytes && stream.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false) == signature.Length &&
                signature.SequenceEqual("%PDF-"u8))
            {
                var valid = stream;
                stream = null;
                return valid;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            stream?.Dispose();
        }

        return null;
    }

    internal static bool HasValidPdf(uint appId)
    {
        using var pdf = OpenValidPdf(appId);
        return pdf is not null;
    }

    public static async Task DownloadAsync(uint appId, Uri source, CancellationToken token)
    {
        var path = LocalPath(appId);
        if (HasValidPdf(appId))
            return;
        if (!IsSteamPdf(source, appId.ToString(CultureInfo.InvariantCulture)))
            throw new InvalidDataException("Endereço do manual inválido.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var downloadToken = timeout.Token;
        using var response = await Client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, downloadToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes)
            throw new InvalidDataException("O PDF excede o limite de download.");

        using var input = await response.Content.ReadAsStreamAsync(downloadToken);
        var signature = new byte[5];
        await input.ReadExactlyAsync(signature, downloadToken);
        if (!signature.AsSpan().SequenceEqual("%PDF-"u8))
            throw new InvalidDataException("A Steam não retornou um PDF.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryFile = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await output.WriteAsync(signature, downloadToken);
                var total = signature.Length;
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, downloadToken)) > 0)
                {
                    total += read;
                    if (total > MaxBytes)
                        throw new InvalidDataException("O PDF excede o limite de download.");
                    await output.WriteAsync(buffer.AsMemory(0, read), downloadToken);
                }
                if (response.Content.Headers.ContentLength is { } expected && total != expected)
                    throw new InvalidDataException("O download do PDF ficou incompleto.");
            }

            File.Move(temporaryFile, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryFile);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
