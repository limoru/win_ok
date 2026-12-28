using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 商店刻印角标模板（Python _load_engraving_badge_templates, utils.py:5105）：
/// Assets/ChaosFeatures/images/engraving_badge_light.png、engraving_badge_dark.png，不在 coco_annotations.json 里。
/// 进程内只读一次磁盘（对应 Python 的全局缓存），再按特征名 engraving_badge_light / engraving_badge_dark
/// 注册进运行时特征匹配器（OpenCV TM_CCOEFF_NORMED，与 Python cv2.matchTemplate 同一方法）。
/// </summary>
internal static class ChaosEngravingBadgeTemplates
{
    public const string LightFeatureName = "engraving_badge_light";
    public const string DarkFeatureName = "engraving_badge_dark";

    /// <summary>按 Python 的加载顺序（光、暗）：短标签 light / dark → 特征名。</summary>
    public static IReadOnlyList<(string Type, string FeatureName)> Features { get; } =
    [
        (ChaosEngravingLogic.LightType, LightFeatureName),
        (ChaosEngravingLogic.DarkType, DarkFeatureName)
    ];

    private static readonly object Gate = new();
    private static IReadOnlyList<RuntimeFeatureTemplate>? _cached;
    private static readonly ConditionalWeakTable<IRuntimeFeatureMatcher, object> Registered = new();

    /// <summary>
    /// 把两张模板注册进匹配器（同一个匹配器只注册一次）。匹配器不支持运行时模板时直接返回 true，
    /// 由它自己认这两个特征名（测试替身）；模板读不出来时返回 false，调用方按「没有可用模板」处理。
    /// </summary>
    public static bool EnsureRegistered(IFeatureMatcher matcher, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(matcher);
        if (matcher is not IRuntimeFeatureMatcher runtime)
        {
            return true;
        }

        lock (Gate)
        {
            if (Registered.TryGetValue(runtime, out _))
            {
                return true;
            }

            var templates = Load(ChaosFeatureAssets.GetDefaultPath(), warn);
            if (templates.Count == 0)
            {
                return false;
            }

            foreach (var template in templates)
            {
                runtime.RegisterRuntimeTemplate(template.FeatureName, template);
            }

            Registered.Add(runtime, new object());
            return true;
        }
    }

    /// <summary>读两张模板（进程内缓存）；读不出的那张跳过并告警，对应 Python「模板加载失败/解码失败」。</summary>
    public static IReadOnlyList<RuntimeFeatureTemplate> Load(string assetRoot, Action<string>? warn = null)
    {
        lock (Gate)
        {
            if (_cached is not null)
            {
                return _cached;
            }

            var templates = new List<RuntimeFeatureTemplate>(2);
            foreach (var (_, featureName) in Features)
            {
                var path = Path.Combine(assetRoot, "images", featureName + ".png");
                try
                {
                    var (width, height, pixels) = DecodePng(File.ReadAllBytes(path));
                    templates.Add(new RuntimeFeatureTemplate(featureName, width, height, pixels));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    warn?.Invoke($"[刻印角标] 模板加载失败: {path}（{exception.Message}）");
                }
            }

            _cached = templates;
            return templates;
        }
    }

    /// <summary>
    /// 最小 PNG 解码：8 位、非隔行、灰度 / RGB / 灰度+Alpha / RGBA，输出 BGRA（Alpha 丢弃置 255，
    /// 对应 Python cv2.imdecode(..., IMREAD_COLOR)）。
    /// </summary>
    internal static (int Width, int Height, byte[] Bgra) DecodePng(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(signature))
        {
            throw new InvalidDataException("不是 PNG 文件。");
        }

        var width = 0;
        var height = 0;
        var channels = 0;
        using var compressed = new MemoryStream();
        var offset = 8;
        while (offset + 8 <= data.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset, 4));
            var type = System.Text.Encoding.ASCII.GetString(data, offset + 4, 4);
            var body = offset + 8;
            if (length < 0 || body + length > data.Length)
            {
                throw new InvalidDataException("PNG 数据块长度无效。");
            }

            switch (type)
            {
                case "IHDR":
                    width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(body, 4));
                    height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(body + 4, 4));
                    var bitDepth = data[body + 8];
                    var colorType = data[body + 9];
                    var interlace = data[body + 12];
                    channels = colorType switch
                    {
                        0 => 1,
                        2 => 3,
                        4 => 2,
                        6 => 4,
                        _ => 0
                    };
                    if (bitDepth != 8 || channels == 0 || interlace != 0 || width <= 0 || height <= 0)
                    {
                        throw new InvalidDataException("只支持 8 位、非隔行的灰度/RGB/RGBA PNG。");
                    }

                    break;
                case "IDAT":
                    compressed.Write(data, body, length);
                    break;
                case "IEND":
                    offset = data.Length;
                    continue;
            }

            offset = body + length + 4;
        }

        if (channels == 0)
        {
            throw new InvalidDataException("PNG 缺少 IHDR。");
        }

        var stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        compressed.Position = 0;
        using (var zlib = new ZLibStream(compressed, CompressionMode.Decompress))
        {
            var read = 0;
            while (read < raw.Length)
            {
                var count = zlib.Read(raw, read, raw.Length - read);
                if (count == 0)
                {
                    throw new InvalidDataException("PNG 图像数据不完整。");
                }

                read += count;
            }
        }

        var pixels = new byte[stride * height];
        for (var row = 0; row < height; row++)
        {
            var filter = raw[row * (stride + 1)];
            var source = (row * (stride + 1)) + 1;
            var target = row * stride;
            for (var column = 0; column < stride; column++)
            {
                var value = raw[source + column];
                var left = column >= channels ? pixels[target + column - channels] : 0;
                var up = row > 0 ? pixels[target - stride + column] : 0;
                var upLeft = row > 0 && column >= channels ? pixels[target - stride + column - channels] : 0;
                pixels[target + column] = filter switch
                {
                    0 => value,
                    1 => (byte)(value + left),
                    2 => (byte)(value + up),
                    3 => (byte)(value + ((left + up) / 2)),
                    4 => (byte)(value + Paeth(left, up, upLeft)),
                    _ => throw new InvalidDataException($"未知的 PNG 行过滤类型 {filter}。")
                };
            }
        }

        var bgra = new byte[width * height * 4];
        for (var index = 0; index < width * height; index++)
        {
            var source = index * channels;
            byte red;
            byte green;
            byte blue;
            if (channels <= 2)
            {
                red = green = blue = pixels[source];
            }
            else
            {
                red = pixels[source];
                green = pixels[source + 1];
                blue = pixels[source + 2];
            }

            bgra[(index * 4) + 0] = blue;
            bgra[(index * 4) + 1] = green;
            bgra[(index * 4) + 2] = red;
            bgra[(index * 4) + 3] = 255;
        }

        return (width, height, bgra);
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        var distanceLeft = Math.Abs(estimate - left);
        var distanceUp = Math.Abs(estimate - up);
        var distanceUpLeft = Math.Abs(estimate - upLeft);
        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft)
        {
            return left;
        }

        return distanceUp <= distanceUpLeft ? up : upLeft;
    }
}
