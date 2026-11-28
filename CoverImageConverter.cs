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

        return TryReadImage(Path.Combine(LibraryDatabase.DataDirectory, "covers", filename));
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
