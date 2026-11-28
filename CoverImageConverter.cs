using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace GameHub;

public sealed class CoverImageConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string filename || string.IsNullOrWhiteSpace(filename) ||
            filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || filename is "." or "..")
            return null;

        var image = TryReadImage(Path.Combine(LibraryDatabase.DataDirectory, "covers", filename));
        return image is not null && Fits(image) ? image : null;
    }

    private const double PortraitAspect = 2.0 / 3.0;

    internal static bool Fits(BitmapSource image, double targetAspect = PortraitAspect)
    {
        var aspect = (double)image.PixelWidth / image.PixelHeight;
        return Math.Min(aspect / targetAspect, targetAspect / aspect) >= 0.65;
    }

    internal static bool Fits(Stream stream)
    {
        try
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return Fits(decoder.Frames[0]);
        }
        catch (Exception error) when (error is IOException or FormatException or NotSupportedException)
        {
            return false;
        }
    }

    internal static BitmapImage? TryReadImage(string path, int decodeWidth = 280)
    {
        try
        {
            return ReadImage(path, decodeWidth);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            return null;
        }
    }

    internal static BitmapImage ReadImage(string path, int decodeWidth = 280)
    {
        using var stream = File.OpenRead(path);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = decodeWidth;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class CoverLaunchActionConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not Game game)
            return null;
        if (SteamLibrary.TryGetAppId(game, out var appId))
            return values[1] is SteamLocalScan { Found: true } scan
                ? scan.Games.ContainsKey(appId) ? "Jogar" : "Instalar"
                : null;
        return game.CanLaunchLocally ? "Jogar" : null;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
