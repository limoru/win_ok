using Automation.Core.Runtime;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// Per-feature switches for the chaos task. Empty 启用的特性 keeps every feature on (existing
/// profiles keep working); a non-empty list is a whitelist. Features listed in
/// <see cref="DefaultDisabled"/> stay off until they are named explicitly, so a newly added
/// feature cannot change the behaviour of an existing profile by itself.
/// </summary>
public static class ChaosFeatureFlags
{
    public const string CopyCard = "复制卡牌";

    public const string SnowSeason = "雪季";

    public const string EventGlyphIcon = "事件图标";

    /// <summary>Features that are off unless 启用的特性 names them.</summary>
    private static readonly HashSet<string> DefaultDisabled = new(StringComparer.Ordinal);

    public static bool IsEnabled(TaskContext context, string featureId)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(featureId))
        {
            return true;
        }

        var enabled = context.Config
            .GetStringList(ChaosModeConfigSchema.FeatureFlagsKey)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToArray();
        if (enabled.Length > 0)
        {
            return enabled.Contains(featureId, StringComparer.Ordinal);
        }

        return !DefaultDisabled.Contains(featureId);
    }
}
