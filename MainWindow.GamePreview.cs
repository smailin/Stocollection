using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace GameHub;

public partial class MainWindow
{
    private static readonly HttpClient PreviewClient = new() { Timeout = TimeSpan.FromSeconds(8) };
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
            foreach (var url in urls)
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

    private static async Task<BitmapSource?> LoadPreviewFrameAsync(string url, CancellationToken token)
    {
        try
        {
            if (new Uri(url) is { IsFile: true } local)
                return await Task.Run(() => CoverImageConverter.TryReadImage(local.LocalPath, 640), token)
                    .ConfigureAwait(false);

            var bytes = await PreviewClient.GetByteArrayAsync(url, token).ConfigureAwait(false);
            return await Task.Run(() =>
            {
                using var stream = new MemoryStream(bytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 640;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or FormatException
            or NotSupportedException or ArgumentException or InvalidOperationException
            || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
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
