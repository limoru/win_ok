using Automation.Core.Frames;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <param name="Selected">
/// 卡组列表里外框亮金边（已选中）。只有 <see cref="ChaosCardRecognition.RecognizeDeck"/> 会判断，
/// 对应 Python card["selected"]（_mark_selected_card_by_gold_border）。
/// </param>
public sealed record ChaosCardInfo(
    string Name,
    string Type,
    string Description,
    string FeatureName,
    double Confidence,
    double X,
    double Y,
    double FeatureX,
    bool Selected = false,
    double GoldBorderScore = 0);

/// <summary>
/// 普通卡牌选择页面的 OCR/特征识别（Python r.card-recognition）。只处理当前可见卡牌，
/// 滚动、冥想和配置规则在 ChaosModeTask.CardFlow.cs。
/// </summary>
public static class ChaosCardRecognition
{
    /// <summary>Python _mark_selected_card_by_gold_border 的 threshold 默认值。</summary>
    private const double GoldBorderThreshold = 0.25;

    private const double GoldBorderStrongEdge = 0.08;

    /// <summary>Python recognize_cards_in_deck 的 name_only_feature_thresholds（咒术卡只看名称）。</summary>
    private static readonly IReadOnlyDictionary<string, double> DeckNameOnlyThresholds =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["hex_in_deck"] = 0.90,
            ["hex_in_deck_tw"] = 0.90
        };

    private static readonly FeatureSearchRegion DefaultRegion = new(0.021, 0.172, 0.988, 0.432);
    private static readonly FeatureSearchRegion DeckRegion = new(0.274, 0.108, 0.929, 0.874);

    private static readonly IReadOnlyDictionary<string, string> FeatureTypes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["attack"] = "攻击/基础攻击",
            ["skill"] = "技能/基础技能",
            ["enhance"] = "强化",
            ["hex"] = "咒术",
            ["abnormal"] = "状态异常"
        };

    private static readonly IReadOnlyDictionary<string, string> DeckFeatureTypes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["attack_in_deck"] = "攻击/基础攻击",
            ["skill_in_deck"] = "技能/基础技能",
            ["enhance_in_deck"] = "强化",
            ["hex_in_deck"] = "咒术",
            ["hex_in_deck_tw"] = "诅咒"
        };

    public static IReadOnlyList<ChaosCardInfo> Recognize(
        BgraFrame frame,
        OcrFrameResult recognized,
        IFeatureMatcher featureMatcher,
        FeatureSearchRegion? region = null)
        => RecognizeCore(
            frame,
            recognized,
            featureMatcher,
            region ?? DefaultRegion,
            FeatureTypes,
            minimumFeatureDistance: 0.1640121936,
            nameOffsets: (-0.0150, -0.0635, 0.1450, -0.0175),
            typeOffsets: (0.0120, -0.0205, 0.1090, 0.0245),
            descriptionOffsets: (-0.0565, 0.1190, 0.1495, 0.4900),
            // 有意差异：Python recognize_cards (utils.py:620) 没有「类型可空」阈值；C# 的 OCR 在实机
            // 闪光页截图上读不出类型文字（ChaosModeTaskScreenshotFrameBusTests 的截图），保留 0.90。
            allowEmptyTypeThreshold: 0.90);

    /// <param name="readMissingName">
    /// 卡名区域在整屏 OCR 里没有文字时，用它再读一次（调用方把那一条放大后单独识别）；返回空串表示放弃。
    /// 实机 12-31 12:01：冥想后的「赋予闪光」页上「主厨的御用助手」两帧都没读出卡名，这张卡被丢掉，
    /// 选卡页点了「取消」，冥想白花 200 信用点。
    /// </param>
    public static IReadOnlyList<ChaosCardInfo> RecognizeDeck(
        BgraFrame frame,
        OcrFrameResult recognized,
        IFeatureMatcher featureMatcher,
        FeatureSearchRegion? region = null,
        Func<FeatureSearchRegion, string>? readMissingName = null)
        => RecognizeCore(
            frame,
            recognized,
            featureMatcher,
            region ?? DeckRegion,
            DeckFeatureTypes,
            minimumFeatureDistance: Math.Sqrt(Math.Pow(0.464 - 0.326, 2)),
            nameOffsets: (-0.0090, -0.0435, 0.0900, -0.0105),
            typeOffsets: (0.0070, -0.0175, 0.0880, 0.0175),
            descriptionOffsets: (-0.0370, 0.0515, 0.1000, 0.3295),
            allowEmptyTypeThreshold: 0.90,
            nameOnlyThresholds: DeckNameOnlyThresholds,
            markGoldBorder: true,
            readMissingName: readMissingName);

    /// <summary>一帧里最多补读几张卡的卡名（每次约几十毫秒）。</summary>
    internal const int MissingNameRereadLimit = 4;

    private static IReadOnlyList<ChaosCardInfo> RecognizeCore(
        BgraFrame frame,
        OcrFrameResult recognized,
        IFeatureMatcher featureMatcher,
        FeatureSearchRegion searchRegion,
        IReadOnlyDictionary<string, string> featureTypes,
        double minimumFeatureDistance,
        (double Left, double Top, double Right, double Bottom) nameOffsets,
        (double Left, double Top, double Right, double Bottom) typeOffsets,
        (double Left, double Top, double Right, double Bottom) descriptionOffsets,
        double? allowEmptyTypeThreshold = null,
        IReadOnlyDictionary<string, double>? nameOnlyThresholds = null,
        bool markGoldBorder = false,
        Func<FeatureSearchRegion, string>? readMissingName = null)
    {
        var rereads = 0;
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(recognized);
        ArgumentNullException.ThrowIfNull(featureMatcher);

        var candidates = new List<(string FeatureName, string FeatureType, FeatureBox Box)>();
        foreach (var (featureName, featureType) in featureTypes)
        {
            foreach (var box in featureMatcher.Find(frame, featureName, searchRegion, 0.65))
            {
                candidates.Add((featureName, featureType, box));
            }
        }

        var filtered = new List<(string FeatureName, string FeatureType, FeatureBox Box)>();
        foreach (var candidate in candidates.OrderByDescending(item => item.Box.Confidence))
        {
            if (filtered.Any(kept => FeatureDistance(frame, candidate.Box, kept.Box) < minimumFeatureDistance))
            {
                continue;
            }

            filtered.Add(candidate);
        }

        var cards = new List<ChaosCardInfo>();
        foreach (var candidate in filtered)
        {
            var centerX = candidate.Box.CenterX(frame.Width);
            var centerY = candidate.Box.CenterY(frame.Height);
            var nameRegion = OffsetRegion(
                centerX,
                centerY,
                nameOffsets.Left,
                nameOffsets.Top,
                nameOffsets.Right,
                nameOffsets.Bottom);
            var typeRegion = OffsetRegion(
                centerX,
                centerY,
                typeOffsets.Left,
                typeOffsets.Top,
                typeOffsets.Right,
                typeOffsets.Bottom);
            var descriptionRegion = OffsetRegion(
                centerX,
                centerY,
                descriptionOffsets.Left,
                descriptionOffsets.Top,
                descriptionOffsets.Right,
                descriptionOffsets.Bottom);
            var name = RegionText(recognized, frame, nameRegion).Trim();
            if (name.Length == 0 && readMissingName is not null && rereads < MissingNameRereadLimit)
            {
                rereads++;
                name = readMissingName(nameRegion).Trim();
            }

            if (name.Length == 0)
            {
                continue;
            }

            var type = RegionText(recognized, frame, typeRegion).Trim();
            var description = RegionText(recognized, frame, descriptionRegion).Trim();
            // Python _recognize_cards_by_features (utils.py:571-592)：「只看名称」名单里的特征
            // 置信度够高时，类型、描述缺失也保留；否则描述为空，或类型为空且不是「类型可空」就排除。
            var allowNameOnly = nameOnlyThresholds is not null
                                && nameOnlyThresholds.TryGetValue(candidate.FeatureName, out var nameOnlyThreshold)
                                && candidate.Box.Confidence > nameOnlyThreshold;
            var allowEmptyType = allowEmptyTypeThreshold is not null
                                 && candidate.Box.Confidence > allowEmptyTypeThreshold.Value;
            if (!allowNameOnly
                && (description.Length == 0 || (type.Length == 0 && !allowEmptyType)))
            {
                continue;
            }

            var goldScore = 0d;
            var selected = false;
            if (markGoldBorder)
            {
                (goldScore, selected) = MeasureGoldBorder(frame, candidate.Box);
            }

            cards.Add(new ChaosCardInfo(
                name,
                type,
                description,
                candidate.FeatureName,
                candidate.Box.Confidence,
                (nameRegion.Left + nameRegion.Right) / 2,
                (nameRegion.Top + nameRegion.Bottom) / 2,
                candidate.Box.X,
                selected,
                goldScore));
        }

        return cards.OrderBy(card => card.FeatureX).ToArray();
    }

    /// <summary>
    /// Python _mark_selected_card_by_gold_border (utils.py:1277)：由特征框中心推出卡牌外框，
    /// 只量左右两条竖边的金色占比；得分 ≥ 0.25 且两条边都 ≥ 0.08 记为已选中。
    /// </summary>
    private static (double Score, bool Selected) MeasureGoldBorder(BgraFrame frame, FeatureBox box)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length == 0)
        {
            return (0, false);
        }

        var width = frame.Width;
        var height = frame.Height;
        var bandX = Math.Max(2, (int)Math.Round(width * 0.004));
        var centerX = box.X + (box.Width / 2d);
        var centerY = box.Y + (box.Height / 2d);
        var left = centerX - (width * 0.047);
        var right = centerX + (width * 0.103);
        var top = centerY - (height * 0.061);
        var bottom = centerY + (height * 0.330);
        var leftRatio = GoldRatio(frame, left - bandX, top, left + bandX, bottom);
        var rightRatio = GoldRatio(frame, right - bandX, top, right + bandX, bottom);
        var score = (leftRatio + rightRatio) / 2;
        var strongEdges = (leftRatio >= GoldBorderStrongEdge ? 1 : 0)
                          + (rightRatio >= GoldBorderStrongEdge ? 1 : 0);
        return (score, score >= GoldBorderThreshold && strongEdges == 2);
    }

    /// <summary>
    /// 矩形里金色像素的占比：OpenCV HSV（H 0–180）里 H 8–38、S 100–255、V 160–255。
    /// 四边按 Python round 取整（银行家舍入，与 Math.Round 默认一致）并裁到画面内。
    /// </summary>
    private static double GoldRatio(BgraFrame frame, double left, double top, double right, double bottom)
    {
        var x1 = Math.Clamp((int)Math.Round(left), 0, frame.Width);
        var x2 = Math.Clamp((int)Math.Round(right), 0, frame.Width);
        var y1 = Math.Clamp((int)Math.Round(top), 0, frame.Height);
        var y2 = Math.Clamp((int)Math.Round(bottom), 0, frame.Height);
        if (x2 <= x1 || y2 <= y1)
        {
            return 0;
        }

        var gold = 0;
        for (var y = y1; y < y2; y++)
        {
            var offset = (y * frame.Stride) + (x1 * 4);
            for (var x = x1; x < x2; x++)
            {
                if (IsGoldPixel(frame.Pixels[offset], frame.Pixels[offset + 1], frame.Pixels[offset + 2]))
                {
                    gold++;
                }

                offset += 4;
            }
        }

        return (double)gold / ((x2 - x1) * (y2 - y1));
    }

    private static bool IsGoldPixel(byte blue, byte green, byte red)
    {
        var max = Math.Max(red, Math.Max(green, blue));
        var min = Math.Min(red, Math.Min(green, blue));
        if (max < 160 || max == 0)
        {
            return false;
        }

        var delta = max - min;
        var saturation = (int)Math.Round(255d * delta / max);
        if (saturation < 100 || delta == 0)
        {
            return false;
        }

        double hue;
        if (max == red)
        {
            hue = 60d * (green - blue) / delta;
        }
        else if (max == green)
        {
            hue = 120d + (60d * (blue - red) / delta);
        }
        else
        {
            hue = 240d + (60d * (red - green) / delta);
        }

        if (hue < 0)
        {
            hue += 360;
        }

        var opencvHue = (int)Math.Round(hue / 2);
        return opencvHue is >= 8 and <= 38;
    }

    public static ChaosCardInfo? ChooseByFlashPriority(
        IReadOnlyList<ChaosCardInfo> cards,
        IReadOnlyList<string> flashPriority)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(flashPriority);

        var normalizedPriority = flashPriority
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Select(keyword => string.Concat(keyword.Where(character => !char.IsWhiteSpace(character))))
            .Where(keyword => keyword.Length > 0)
            .ToArray();

        foreach (var keyword in normalizedPriority)
        {
            foreach (var card in cards)
            {
                if (MatchesFlashPriority(card, keyword))
                {
                    return card;
                }
            }
        }

        return null;
    }

    public static bool MatchesFlashPriority(ChaosCardInfo card, string? flashPriority)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (string.IsNullOrWhiteSpace(flashPriority))
        {
            return false;
        }

        var keyword = string.Concat(flashPriority.Where(character => !char.IsWhiteSpace(character)));
        return keyword.Length > 0 && IsSubsequence(keyword, $"{card.Name}：:{card.Description}");
    }

    public static bool IsSubsequence(string first, string second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var secondIndex = 0;
        foreach (var character in first)
        {
            while (secondIndex < second.Length && second[secondIndex] != character)
            {
                secondIndex++;
            }

            if (secondIndex >= second.Length)
            {
                return false;
            }

            secondIndex++;
        }

        return true;
    }

    private static FeatureSearchRegion OffsetRegion(
        double centerX,
        double centerY,
        double left,
        double top,
        double right,
        double bottom)
        => new(
            Math.Clamp(centerX + left, 0, 1),
            Math.Clamp(centerY + top, 0, 1),
            Math.Clamp(centerX + right, 0, 1),
            Math.Clamp(centerY + bottom, 0, 1));

    private static string RegionText(
        OcrFrameResult recognized,
        BgraFrame frame,
        FeatureSearchRegion region)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var line in recognized.Lines)
        {
            var centerX = (line.Region.X + (line.Region.Width / 2d)) / frame.Width;
            var centerY = (line.Region.Y + (line.Region.Height / 2d)) / frame.Height;
            if (centerX >= region.Left
                && centerX <= region.Right
                && centerY >= region.Top
                && centerY <= region.Bottom)
            {
                builder.Append(line.Text.Trim());
            }
        }

        return builder.ToString();
    }

    private static double FeatureDistance(BgraFrame frame, FeatureBox first, FeatureBox second)
        => Math.Sqrt(
            Math.Pow(first.CenterX(frame.Width) - second.CenterX(frame.Width), 2)
            + Math.Pow(first.CenterY(frame.Height) - second.CenterY(frame.Height), 2));
}
