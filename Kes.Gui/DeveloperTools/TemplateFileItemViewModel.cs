using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Automation.Core.DeveloperTools;

namespace Kes.Gui.DeveloperTools;

/// <summary>One row of 「最近截图」: a small thumbnail, the file name and size/time.</summary>
public sealed class TemplateFileItemViewModel
{
    private const int ThumbnailHeight = 40;

    private TemplateFileItemViewModel(ScreenshotTemplateFile file, BitmapSource? thumbnail, string detail)
    {
        File = file;
        Thumbnail = thumbnail;
        Detail = detail;
    }

    public ScreenshotTemplateFile File { get; }

    public string Path => File.Path;

    public string FileName => File.FileName;

    public string Detail { get; }

    public BitmapSource? Thumbnail { get; }

    /// <summary>Reads only the image header for the size and decodes a 40 px high thumbnail; the file is not kept open.</summary>
    public static TemplateFileItemViewModel Create(ScreenshotTemplateFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var time = file.LastWriteTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        try
        {
            int width;
            int height;
            using (var stream = System.IO.File.OpenRead(file.Path))
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                width = decoder.Frames[0].PixelWidth;
                height = decoder.Frames[0].PixelHeight;
            }

            var thumbnail = new BitmapImage();
            thumbnail.BeginInit();
            thumbnail.CacheOption = BitmapCacheOption.OnLoad;
            thumbnail.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
            thumbnail.UriSource = new Uri(file.Path, UriKind.Absolute);
            if (height > ThumbnailHeight)
            {
                thumbnail.DecodePixelHeight = ThumbnailHeight;
            }

            thumbnail.EndInit();
            thumbnail.Freeze();
            return new TemplateFileItemViewModel(
                file,
                thumbnail,
                string.Create(CultureInfo.InvariantCulture, $"{width}x{height} · {time}"));
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or NotSupportedException
                                              or ArgumentException
                                              or InvalidOperationException
                                              or COMException
                                              or FileFormatException)
        {
            return new TemplateFileItemViewModel(file, null, $"无法读取 · {time}");
        }
    }
}
