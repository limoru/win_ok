// Offline OCR probe: run the production PP-OCRv5 pipeline on a saved PNG and print
// every recognised line with its pixel box. Used to diagnose page-recognition misses
// without waiting for another live run.
//
//   dotnet run --project tools/ocr-probe -- <image.png> [--grep <text>] [--top N]

using System.Globalization;
using System.Runtime.InteropServices;
using Automation.Core.Frames;
using Automation.Vision.Onnx;
using OpenCvSharp;

if (args.Length == 0)
{
    Console.Error.WriteLine("usage: ocr-probe <image.png> [--grep <text>] [--top N]");
    return 2;
}

var imagePath = args[0];
string? grep = null;
var top = 0;
for (var index = 1; index < args.Length; index++)
{
    switch (args[index])
    {
        case "--grep" when index + 1 < args.Length:
            grep = args[++index];
            break;
        case "--top" when index + 1 < args.Length:
            top = int.Parse(args[++index], CultureInfo.InvariantCulture);
            break;
    }
}

if (!File.Exists(imagePath))
{
    Console.Error.WriteLine($"image not found: {imagePath}");
    return 2;
}

if (!PpOcrEngine.TryCreateDefault(out var engine, out var status) || engine is null)
{
    Console.Error.WriteLine(status);
    return 3;
}

using var engineScope = engine;
Console.WriteLine($"engine : {status}");
Console.WriteLine($"runtime: {engine.RuntimeConfiguration}");

using var mat = Cv2.ImRead(imagePath, ImreadModes.Color);
if (mat.Empty())
{
    Console.Error.WriteLine("failed to decode image");
    return 4;
}

using var bgra = mat.CvtColor(ColorConversionCodes.BGR2BGRA);
var pixels = new byte[bgra.Width * bgra.Height * 4];
Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
var frame = new BgraFrame(bgra.Width, bgra.Height, pixels);

var started = System.Diagnostics.Stopwatch.GetTimestamp();
var result = engine.Recognize(frame);
var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
var stats = engine.LastCall;

Console.WriteLine(
    $"image  : {bgra.Width}x{bgra.Height}  ocr={elapsed:0}ms " +
    $"(det={stats.DetectMs:0} rec={stats.RecognizeMs:0} boxes={stats.BoxCount})  lines={result.Lines.Count}");
Console.WriteLine();

IEnumerable<Automation.Core.Vision.OcrTextLine> lines = result.Lines
    .OrderBy(line => line.Region.Y)
    .ThenBy(line => line.Region.X);

if (!string.IsNullOrWhiteSpace(grep))
{
    lines = lines.Where(line => line.Text.Contains(grep, StringComparison.Ordinal));
}

if (top > 0)
{
    lines = lines.Take(top);
}

Console.WriteLine("  x     y     w     h    relX   relY   score  text");
foreach (var line in lines)
{
    var relX = (line.Region.X + (line.Region.Width / 2d)) / bgra.Width;
    var relY = (line.Region.Y + (line.Region.Height / 2d)) / bgra.Height;
    Console.WriteLine(
        $"{line.Region.X,5} {line.Region.Y,5} {line.Region.Width,5} {line.Region.Height,5} " +
        $"{relX,6:0.000} {relY,6:0.000} {line.Score,6:0.00}  {line.Text}");
}

return 0;
