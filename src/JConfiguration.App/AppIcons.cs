using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using JConfiguration.Core;

namespace JConfiguration.App;

/// <summary>Loghi dei profili: immagine scelta dall'utente oppure icona letta dal file .exe su disco, mai dal processo.</summary>
public static class AppIcons
{
    private static readonly Dictionary<string, Task<ImageSource?>> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static Task<ImageSource?> For(Profile p)
    {
        if (ProfileLogo.IsValid(p.Logo) && Decode(p.Logo) is { } custom) return Task.FromResult<ImageSource?>(custom);
        if (ProfileLogo.Executable(p) is not { } path) return Task.FromResult<ImageSource?>(null);
        if (!Cache.TryGetValue(path, out var t)) Cache[path] = t = Task.Run(() => (ImageSource?)FromExe(path, 64));
        return t;
    }

    /// <summary>Converte un'immagine o l'icona di un programma in un PNG piccolo, da salvare dentro il profilo. Null se il file non è leggibile.</summary>
    public static string? Import(string file)
    {
        try
        {
            BitmapSource? image;
            if (Path.GetExtension(file).Equals(".exe", StringComparison.OrdinalIgnoreCase)) image = FromExe(file, ProfileLogo.Size);
            else
            {
                using var s = File.OpenRead(file);
                // Un file .ico contiene più misure: serve la più grande.
                image = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.MaxBy(f => f.PixelWidth * (long)f.PixelHeight);
            }
            if (image is null) return null;
            double scale = (double)ProfileLogo.Size / Math.Max(image.PixelWidth, image.PixelHeight);
            if (scale < 1) image = new TransformedBitmap(image, new ScaleTransform(Fit(image.PixelWidth), Fit(image.PixelHeight)));
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0), null, null, null));
            using var m = new MemoryStream();
            png.Save(m);
            var text = Convert.ToBase64String(m.ToArray());
            return ProfileLogo.IsValid(text) ? text : null;

            // Misure intere: un'immagine molto allungata conserva almeno un pixel per lato.
            double Fit(int side) => Math.Max(1, Math.Round(side * scale)) / side;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException or ArgumentException or InvalidOperationException or OverflowException or COMException or OutOfMemoryException) { return null; }
    }

    private static ImageSource? Decode(string logo)
    {
        try
        {
            var frame = new PngBitmapDecoder(new MemoryStream(Convert.FromBase64String(logo)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException or ArgumentException or InvalidOperationException or COMException) { return null; }
    }

    private static BitmapSource? FromExe(string path, uint size)
    {
        if (!File.Exists(path) || SHDefExtractIcon(path, 0, 0, out var icon, 0, size) != 0 || icon == 0) return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally { DestroyIcon(icon); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHDefExtractIconW")] private static extern int SHDefExtractIcon(string file, int index, uint flags, out nint large, nint small, uint size);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
