using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace GameHub;

public partial class MainWindow
{
    private const int MaxPreviewBytes = 8 * 1024 * 1024;
    private static readonly HttpClient PreviewClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = MaxPreviewBytes
    };
    private static readonly SemaphoreSlim PreviewSlots = new(4);
    private readonly Dictionary<Image, CancellationTokenSource> thumbnailRequests = new();
    private CancellationTokenSource? gamePreviewRequest;

    private async void GamePreviewEntered(object sender, RoutedEventArgs e)
    {
        CloseGamePreview();
        if (sender is not FrameworkElement { DataContext: Game game } card || !IsActive)
            return;

        using var request = new CancellationTokenSource();
        gamePreviewRequest = request;
        GamePreview.PlacementTarget = card;
        var token = request.Token;
        try
        {
            await Task.Delay(450, token);
            var order = detailsOptions.Order;
            var urls = await Task.Run(() => ReadPreviewUrls(game, order), token);
            var frames = new List<BitmapSource>();
            foreach (var url in urls.Take(8))
            {
                var frame = await LoadPreviewFrameAsync(url, token);
                token.ThrowIfCancellationRequested();
                if (frame is null)
                    continue;

                if (frames.Count > 0)
                    await Task.Delay(2200, token);
                frames.Add(frame);
                GamePreviewTitle.Text = game.Title;
                GamePreviewImage.Source = frame;
                GamePreview.IsOpen = true;
            }

            while (frames.Count > 1)
            {
                foreach (var frame in frames)
                {
                    await Task.Delay(2200, token);
                    GamePreviewImage.Source = frame;
                }
            }
            if (frames.Count == 1)
                await Task.Delay(Timeout.Infinite, token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or Microsoft.Data.Sqlite.SqliteException
            or System.Text.Json.JsonException)
        {
        }
        finally
        {
            if (gamePreviewRequest == request)
                CloseGamePreview();
        }
    }

    private string[] ReadPreviewUrls(Game game, string[] order) =>
        ReadPreviewUrls(game, order, game.Overrides.ContainsKey("Screenshots") ? default : database.ReadProfiles(game.Id));

    private static string[] ReadPreviewUrls(Game game, string[] order,
        (StoreProfile? Steam, StoreProfile? Community, StoreProfile? Igdb) profiles)
    {
        var local = LocalGameImages.Files(game).Select(file => LocalGameImages.ToUri(game, file).AbsoluteUri);
        if (game.Overrides.ContainsKey("Screenshots"))
            return local.Concat(PreviewUrls(game.ManualMedia)).ToArray();

        var (steam, community, igdb) = profiles;
        var remote = order.Select(source => PreviewUrls(source switch
        {
            "Steam" => steam,
            "IGDB" => igdb,
            _ => community
        })).FirstOrDefault(urls => urls.Length > 0) ?? [];
        return local.Concat(remote).ToArray();
    }

    private static string[] PreviewUrls(StoreProfile? profile) =>
        profile?.Media.Where(group => group.Title.StartsWith("Capturas de tela", StringComparison.Ordinal))
            .SelectMany(group => group.Items)
            .Select(item => StoreProfile.WebUrl(item.Thumbnail) ?? StoreProfile.WebUrl(item.Url))
            .OfType<string>().Distinct().ToArray() ?? [];

    private static async Task<BitmapSource?> LoadPreviewFrameAsync(string url, CancellationToken token, int size = 640)
    {
        await PreviewSlots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var address = new Uri(url);
            if (address.IsFile)
            {
                if (address.IsUnc)
                    return null;
                return await Task.Run(() =>
                {
                    using var stream = File.OpenRead(address.LocalPath);
                    return DecodePreview(stream, size);
                }, token).ConfigureAwait(false);
            }

            for (var redirects = 0; redirects <= 3 && GameMediaWindow.IsImageHost(address); redirects++)
            {
                using var response = await PreviewClient.GetAsync(address, token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not { } location || !Uri.TryCreate(address, location, out var next))
                        return null;
                    address = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode ||
                    response.Content.Headers.ContentType?.MediaType is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif" or "image/bmp"))
                    return null;

                using var content = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                return await Task.Run(() => DecodePreview(content, size), token).ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or FormatException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException
            || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            PreviewSlots.Release();
        }
    }

    private static BitmapSource? DecodePreview(Stream stream, int size)
    {
        if (stream.Length > MaxPreviewBytes)
            return null;

        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 32_000_000)
            return null;

        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (width >= height)
            bitmap.DecodePixelWidth = Math.Min(size, width);
        else
            bitmap.DecodePixelHeight = Math.Min(size, height);
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private async void MediaThumbnailLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image { DataContext: StoreMedia { Thumbnail: { } thumbnail } media } image ||
            thumbnailRequests.ContainsKey(image))
            return;

        var url = StoreProfile.WebUrl(thumbnail);
        if (media.Kind == "local-img" && SelectionDetailsPanel.DataContext is Game game)
            url = LocalGameImages.Files(game).Select(file => LocalGameImages.ToUri(game, file).AbsoluteUri)
                .FirstOrDefault(address => address == thumbnail);
        if (url is null)
            return;

        using var request = new CancellationTokenSource();
        thumbnailRequests.Add(image, request);
        try
        {
            var bitmap = await LoadPreviewFrameAsync(url, request.Token, 320);
            if (!request.IsCancellationRequested && ReferenceEquals(image.DataContext, media))
                image.Source = bitmap;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        finally
        {
            if (thumbnailRequests.GetValueOrDefault(image) == request)
                thumbnailRequests.Remove(image);
        }
    }

    private void MediaThumbnailUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image)
            return;
        if (thumbnailRequests.Remove(image, out var request))
            request.Cancel();
        image.Source = null;
    }
    private void GamePreviewLeft(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(GamePreview?.PlacementTarget, sender))
            CloseGamePreview();
    }

    private void GamePreviewVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (ReferenceEquals(GamePreview?.PlacementTarget, sender))
            CloseGamePreview();
    }

    private void GamePreviewScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.HorizontalChange != 0)
            CloseGamePreview();
    }

    private void CloseGamePreview()
    {
        var request = gamePreviewRequest;
        gamePreviewRequest = null;
        request?.Cancel();
        if (GamePreview is null)
            return;
        GamePreview.IsOpen = false;
        GamePreview.PlacementTarget = null;
        GamePreviewImage.Source = null;
    }
}
