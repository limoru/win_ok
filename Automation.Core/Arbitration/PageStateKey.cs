using System.Security.Cryptography;
using System.Text;
using Automation.Core.Vision;

namespace Automation.Core.Arbitration;

/// <summary>
/// Identity of a *page state* rather than of a page. Unlike <see cref="PageFingerprint"/>,
/// which collapses every digit into a single placeholder, this keeps digit values so a counter
/// change ("3/4" -&gt; "2/4") or a price change ("35" -&gt; "96") produces a different key.
///
/// It still ignores pixel-level motion: only OCR text plus coarse 10x10 position buckets feed
/// the hash, so breathing animations, particle effects and cursor blinking do not change it.
/// </summary>
public readonly record struct PageStateKey(string Value)
{
    public static PageStateKey Empty { get; } = new(string.Empty);

    public bool IsEmpty => string.IsNullOrEmpty(Value);

    public static PageStateKey FromOcr(OcrFrameResult recognition, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(recognition);
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        var lines = recognition.Lines
            .Where(line => !string.IsNullOrWhiteSpace(line.Text))
            .Select(line => new StateLine(
                Text: Normalize(line.Text),
                XBucket: Math.Clamp((line.Region.X + (line.Region.Width / 2)) * 10 / width, 0, 9),
                YBucket: Math.Clamp((line.Region.Y + (line.Region.Height / 2)) * 10 / height, 0, 9)))
            .Where(line => line.Text.Length > 0)
            .OrderBy(line => line.YBucket)
            .ThenBy(line => line.XBucket)
            .ThenBy(line => line.Text, StringComparer.Ordinal)
            .Select(line => $"{line.YBucket}:{line.XBucket}:{line.Text}")
            .ToArray();

        var canonical = lines.Length == 0
            ? $"empty:{width}x{height}"
            : string.Join('\n', lines);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return new PageStateKey(Convert.ToHexString(hash));
    }

    /// <summary>Lower-cases letters and keeps digits verbatim; drops punctuation and spacing.</summary>
    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.IsLetter(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
            else if (char.IsDigit(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private readonly record struct StateLine(string Text, int XBucket, int YBucket);
}
