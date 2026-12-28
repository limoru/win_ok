using System.Runtime.InteropServices;
using Automation.Core.Frames;
using OpenCvSharp;

namespace Automation.Vision.Onnx;

public sealed record TemplateMatchOptions(
    double Threshold,
    double MinimumScale,
    double MaximumScale,
    double ScaleStep,
    int MaximumResults)
{
    public static TemplateMatchOptions SingleScale(double threshold, int maximumResults = 1)
        => new(threshold, 1.0, 1.0, 0.05, maximumResults);

    public static TemplateMatchOptions MultiScale(double threshold)
        => new(threshold, 0.80, 1.20, 0.05, 20);
}

public sealed record TemplateMatchResult(
    int X,
    int Y,
    int Width,
    int Height,
    double Score,
    bool Found,
    double Scale = 1.0);

public static class BgraTemplateMatcher
{
    private const int MaximumScales = 101;
    private const int MaximumCandidatesPerScale = 512;
    private const double IntersectionOverUnionThreshold = 0.25;

    /// <summary>
    /// Full-screen multi-scale searches run on a half-resolution pyramid first. OpenCV's
    /// <c>MatchTemplate</c> is linear in the number of source pixels, so halving both axes
    /// removes ~75% of the work; the candidate is then re-scored at full resolution in a
    /// small window, which keeps the reported box and score exact at the candidate position.
    /// Measured on a real 1616x939 frame with the 60x75 activity-flash template:
    /// 5 scales cost 945 ms directly and ~250 ms through the pyramid.
    /// </summary>
    private const long CoarseSearchMinimumArea = 600_000;
    private const int CoarseDownscale = 2;
    private const int CoarseRefineRadius = 2;
    private const int CoarseCandidatesPerScale = 24;

    public static TemplateMatchResult? Find(
        BgraFrame source,
        BgraFrame template,
        double threshold)
    {
        return FindMany(source, template, TemplateMatchOptions.SingleScale(threshold)).FirstOrDefault();
    }

    public static IReadOnlyList<TemplateMatchResult> FindMany(
        BgraFrame source,
        BgraFrame template,
        TemplateMatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(options);

        if (source.Width <= 0 || source.Height <= 0)
        {
            return [];
        }

        if (template.Width <= 0 || template.Height <= 0)
        {
            return [];
        }

        var scales = BuildScales(options);
        using var sourceMat = CreateMat(source);
        using var templateMat = CreateMat(template);

        if ((long)source.Width * source.Height >= CoarseSearchMinimumArea
            && template.Width >= 12
            && template.Height >= 12)
        {
            return FindManyCoarse(sourceMat, templateMat, options, scales);
        }

        var candidates = new List<TemplateMatchResult>();

        foreach (var scale in scales)
        {
            var width = Math.Max(1, (int)Math.Round(template.Width * scale));
            var height = Math.Max(1, (int)Math.Round(template.Height * scale));
            if (width > source.Width || height > source.Height)
            {
                continue;
            }

            using var scaledTemplate = new Mat();
            Cv2.Resize(
                templateMat,
                scaledTemplate,
                new Size(width, height),
                0,
                0,
                scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
            using var result = new Mat();
            Cv2.MatchTemplate(
                sourceMat,
                scaledTemplate,
                result,
                TemplateMatchModes.CCoeffNormed);

            candidates.AddRange(ExtractCandidates(
                result,
                width,
                height,
                scale,
                options.Threshold));
        }

        return SuppressOverlaps(candidates, Math.Clamp(options.MaximumResults, 1, 100));
    }

    private static IReadOnlyList<TemplateMatchResult> ExtractCandidates(
        Mat result,
        int width,
        int height,
        double scale,
        double threshold)
    {
        var candidates = new List<TemplateMatchResult>();
        var rows = result.Rows;
        var columns = result.Cols;
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < columns; x++)
            {
                var score = result.At<float>(y, x);
                if (float.IsNaN(score) || float.IsInfinity(score) || score < threshold)
                {
                    continue;
                }

                candidates.Add(new TemplateMatchResult(
                    x,
                    y,
                    width,
                    height,
                    score,
                    true,
                    scale));

                if (candidates.Count <= MaximumCandidatesPerScale)
                {
                    continue;
                }

                candidates.Sort(CompareCandidates);
                candidates.RemoveRange(
                    MaximumCandidatesPerScale,
                    candidates.Count - MaximumCandidatesPerScale);
            }
        }

        candidates.Sort(CompareCandidates);
        return candidates;
    }

    /// <summary>
    /// Matches only the white glyph of the template: both images are reduced to a white-pixel
    /// mask first, so the varying background behind an event icon contributes nothing. The
    /// candidate box must also contain a plausible share of white pixels, which rejects bright
    /// areas that would otherwise correlate with the glyph.
    /// </summary>
    public static IReadOnlyList<TemplateMatchResult> FindManyWhiteGlyph(
        BgraFrame source,
        BgraFrame template,
        TemplateMatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(options);

        if (source.Width <= 0 || source.Height <= 0
            || template.Width <= 0 || template.Height <= 0)
        {
            return [];
        }

        var scales = BuildScales(options);
        using var sourceMat = CreateWhiteGlyphMat(source);
        using var templateMat = CreateWhiteGlyphMat(template);
        var candidates = new List<TemplateMatchResult>();
        foreach (var scale in scales)
        {
            var width = Math.Max(1, (int)Math.Round(template.Width * scale));
            var height = Math.Max(1, (int)Math.Round(template.Height * scale));
            if (width > source.Width || height > source.Height)
            {
                continue;
            }

            using var scaledTemplate = new Mat();
            Cv2.Resize(
                templateMat,
                scaledTemplate,
                new Size(width, height),
                0,
                0,
                scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
            using var result = new Mat();
            Cv2.MatchTemplate(
                sourceMat,
                scaledTemplate,
                result,
                TemplateMatchModes.CCoeffNormed);

            foreach (var candidate in ExtractCandidates(
                         result,
                         width,
                         height,
                         scale,
                         options.Threshold))
            {
                var whiteRatio = WhiteGlyphRatio(sourceMat, candidate);
                if (whiteRatio is >= 0.04 and <= 0.55)
                {
                    candidates.Add(candidate);
                }
            }
        }

        return SuppressOverlaps(candidates, Math.Clamp(options.MaximumResults, 1, 100));
    }

    /// <summary>White = bright and almost colourless; everything else becomes black.</summary>
    private static Mat CreateWhiteGlyphMat(BgraFrame frame)
    {
        var pixels = frame.Pixels;
        var gray = new byte[frame.Width * frame.Height];
        for (var index = 0; index < gray.Length; index++)
        {
            var offset = index * 4;
            int blue = pixels[offset];
            int green = pixels[offset + 1];
            int red = pixels[offset + 2];
            var minimum = Math.Min(blue, Math.Min(green, red));
            var maximum = Math.Max(blue, Math.Max(green, red));
            gray[index] = minimum > 185 && maximum - minimum < 50 ? (byte)255 : (byte)0;
        }

        return Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC1, gray);
    }

    private static double WhiteGlyphRatio(Mat binarySource, TemplateMatchResult candidate)
    {
        var width = Math.Min(candidate.Width, binarySource.Width - candidate.X);
        var height = Math.Min(candidate.Height, binarySource.Height - candidate.Y);
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        using var window = new Mat(binarySource, new Rect(candidate.X, candidate.Y, width, height));
        var white = Cv2.CountNonZero(window);
        return white / (double)(width * height);
    }

    private static IReadOnlyList<TemplateMatchResult> FindManyCoarse(
        Mat source,
        Mat template,
        TemplateMatchOptions options,
        IReadOnlyList<double> scales)
    {
        using var coarseSource = new Mat();
        Cv2.Resize(
            source,
            coarseSource,
            new Size(
                Math.Max(1, source.Width / CoarseDownscale),
                Math.Max(1, source.Height / CoarseDownscale)),
            0,
            0,
            InterpolationFlags.Area);

        var coarseThreshold = Math.Max(0.15, options.Threshold - 0.25);
        var candidates = new List<TemplateMatchResult>();
        foreach (var scale in scales)
        {
            var width = Math.Max(1, (int)Math.Round(template.Width * scale));
            var height = Math.Max(1, (int)Math.Round(template.Height * scale));
            if (width > source.Width || height > source.Height)
            {
                continue;
            }

            using var scaledTemplate = new Mat();
            Cv2.Resize(
                template,
                scaledTemplate,
                new Size(width, height),
                0,
                0,
                scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);

            var coarseWidth = Math.Max(1, width / CoarseDownscale);
            var coarseHeight = Math.Max(1, height / CoarseDownscale);
            if (coarseWidth >= coarseSource.Width || coarseHeight >= coarseSource.Height)
            {
                continue;
            }

            using var coarseTemplate = new Mat();
            Cv2.Resize(
                scaledTemplate,
                coarseTemplate,
                new Size(coarseWidth, coarseHeight),
                0,
                0,
                InterpolationFlags.Area);
            using var coarseResult = new Mat();
            Cv2.MatchTemplate(
                coarseSource,
                coarseTemplate,
                coarseResult,
                TemplateMatchModes.CCoeffNormed);

            foreach (var (candidateX, candidateY) in FindCoarsePeaks(
                         coarseResult,
                         coarseThreshold,
                         CoarseCandidatesPerScale))
            {
                var refined = RefineAt(
                    source,
                    scaledTemplate,
                    candidateX * CoarseDownscale,
                    candidateY * CoarseDownscale,
                    options.Threshold);
                if (refined is not null)
                {
                    candidates.Add(refined with { Scale = scale });
                }
            }
        }

        return SuppressOverlaps(candidates, Math.Clamp(options.MaximumResults, 1, 100));
    }

    private static IReadOnlyList<(int X, int Y)> FindCoarsePeaks(
        Mat result,
        double threshold,
        int limit)
    {
        var peaks = new List<(double Score, int X, int Y)>();
        var rows = result.Rows;
        var columns = result.Cols;
        // Read the score map once instead of one native At() call per pixel (and eight more per
        // local-maximum check): same values, fewer interop calls.
        var scores = ReadScores(result);
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < columns; x++)
            {
                var score = scores[(y * columns) + x];
                if (float.IsNaN(score) || float.IsInfinity(score) || score < threshold)
                {
                    continue;
                }

                if (!IsLocalMaximum(scores, rows, columns, x, y, score))
                {
                    continue;
                }

                peaks.Add((score, x, y));
            }
        }

        return peaks
            .OrderByDescending(peak => peak.Score)
            .Take(limit)
            .Select(peak => (peak.X, peak.Y))
            .ToArray();
    }

    private static bool IsLocalMaximum(float[] scores, int rows, int columns, int x, int y, double score)
    {
        for (var dy = -1; dy <= 1; dy++)
        {
            var ny = y + dy;
            if (ny < 0 || ny >= rows)
            {
                continue;
            }

            for (var dx = -1; dx <= 1; dx++)
            {
                var nx = x + dx;
                if ((dx == 0 && dy == 0) || nx < 0 || nx >= columns)
                {
                    continue;
                }

                if (scores[(ny * columns) + nx] > score)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Copies a single-channel CV_32F MatchTemplate result into a row-major array.</summary>
    private static float[] ReadScores(Mat result)
    {
        var rows = result.Rows;
        var columns = result.Cols;
        var scores = new float[rows * columns];
        if (result.IsContinuous())
        {
            Marshal.Copy(result.Data, scores, 0, scores.Length);
            return scores;
        }

        for (var row = 0; row < rows; row++)
        {
            Marshal.Copy(result.Ptr(row), scores, row * columns, columns);
        }

        return scores;
    }

    private static TemplateMatchResult? RefineAt(
        Mat source,
        Mat template,
        int centerX,
        int centerY,
        double threshold)
    {
        // Score the whole (2r+1)² neighbourhood with one MatchTemplate call on the window that
        // covers it, instead of one call (plus two Mat allocations) per position: same positions,
        // same CCoeffNormed formula, same scan order (row by row, first maximum wins). Full-screen
        // searches spent most of their time here (24 peaks x 25 calls per scale).
        var left = Math.Clamp(centerX - CoarseRefineRadius, 0, source.Width - template.Width);
        var right = Math.Clamp(centerX + CoarseRefineRadius, 0, source.Width - template.Width);
        var top = Math.Clamp(centerY - CoarseRefineRadius, 0, source.Height - template.Height);
        var bottom = Math.Clamp(centerY + CoarseRefineRadius, 0, source.Height - template.Height);
        using var window = new Mat(
            source,
            new Rect(left, top, right - left + template.Width, bottom - top + template.Height));
        using var result = new Mat();
        Cv2.MatchTemplate(window, template, result, TemplateMatchModes.CCoeffNormed);
        var scores = ReadScores(result);
        var rows = result.Rows;
        var columns = result.Cols;
        var bestScore = double.NegativeInfinity;
        var bestX = centerX;
        var bestY = centerY;
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var value = scores[(row * columns) + column];
                var score = float.IsNaN(value) || float.IsInfinity(value) ? double.NegativeInfinity : value;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestX = left + column;
                    bestY = top + row;
                }
            }
        }

        return bestScore >= threshold
            ? new TemplateMatchResult(bestX, bestY, template.Width, template.Height, bestScore, true)
            : null;
    }


    private static IReadOnlyList<TemplateMatchResult> SuppressOverlaps(
        IReadOnlyList<TemplateMatchResult> candidates,
        int maximumResults)
    {
        var ordered = candidates.OrderByDescending(candidate => candidate.Score).ToArray();
        var selected = new List<TemplateMatchResult>(Math.Min(maximumResults, ordered.Length));
        foreach (var candidate in ordered)
        {
            if (selected.Any(existing => IntersectionOverUnion(existing, candidate) > IntersectionOverUnionThreshold))
            {
                continue;
            }

            selected.Add(candidate);
            if (selected.Count >= maximumResults)
            {
                break;
            }
        }

        return selected;
    }

    private static double IntersectionOverUnion(
        TemplateMatchResult first,
        TemplateMatchResult second)
    {
        var left = Math.Max(first.X, second.X);
        var top = Math.Max(first.Y, second.Y);
        var right = Math.Min(first.X + first.Width, second.X + second.Width);
        var bottom = Math.Min(first.Y + first.Height, second.Y + second.Height);
        var intersectionWidth = Math.Max(0, right - left);
        var intersectionHeight = Math.Max(0, bottom - top);
        var intersection = intersectionWidth * (double)intersectionHeight;
        if (intersection <= 0)
        {
            return 0;
        }

        var firstArea = first.Width * (double)first.Height;
        var secondArea = second.Width * (double)second.Height;
        return intersection / (firstArea + secondArea - intersection);
    }

    private static IReadOnlyList<double> BuildScales(TemplateMatchOptions options)
    {
        if (options.Threshold is < -1 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Threshold must be between -1 and 1.");
        }

        var minimum = Math.Min(options.MinimumScale, options.MaximumScale);
        var maximum = Math.Max(options.MinimumScale, options.MaximumScale);
        if (minimum <= 0 || maximum <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Scale values must be positive.");
        }

        if (options.ScaleStep <= 0.001)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Scale step must be greater than 0.001.");
        }

        var scales = new List<double>();
        var scale = minimum;
        while (scale <= maximum + 0.0001 && scales.Count < MaximumScales)
        {
            scales.Add(Math.Round(scale, 4));
            scale += options.ScaleStep;
        }

        if (scales.Count == 0 || Math.Abs(scales[^1] - maximum) > 0.0001)
        {
            scales.Add(Math.Round(maximum, 4));
        }

        return scales;
    }

    private static int CompareCandidates(TemplateMatchResult? first, TemplateMatchResult? second)
        => (second?.Score ?? double.NegativeInfinity)
            .CompareTo(first?.Score ?? double.NegativeInfinity);

    private static Mat CreateMat(BgraFrame frame)
    {
        var mat = new Mat(frame.Height, frame.Width, MatType.CV_8UC4);
        try
        {
            Marshal.Copy(frame.Pixels, 0, mat.Data, frame.Pixels.Length);
            return mat.CvtColor(ColorConversionCodes.BGRA2BGR);
        }
        finally
        {
            mat.Dispose();
        }
    }
}