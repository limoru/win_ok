using System.Collections;

namespace Automation.Core.Configuration;

/// <summary>
/// 配置窗口「有未保存的修改」用的比较：两份任务配置快照（键 → 值）是否相同。
/// 值是 bool / int / string、字符串数组或 <see cref="CountedListItem"/> 数组（列表按顺序比较，顺序就是优先级）。
/// </summary>
public static class TaskConfigSnapshotComparer
{
    public static bool AreEquivalent(
        IReadOnlyDictionary<string, object>? left,
        IReadOnlyDictionary<string, object>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !ValuesEqual(value, other))
            {
                return false;
            }
        }

        return true;
    }

    public static bool ValuesEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is string || right is string)
        {
            return left is string leftText
                   && right is string rightText
                   && string.Equals(leftText, rightText, StringComparison.Ordinal);
        }

        if (left is IEnumerable leftItems && right is IEnumerable rightItems)
        {
            var leftArray = leftItems.Cast<object?>().ToArray();
            var rightArray = rightItems.Cast<object?>().ToArray();
            if (leftArray.Length != rightArray.Length)
            {
                return false;
            }

            for (var index = 0; index < leftArray.Length; index++)
            {
                if (!ValuesEqual(leftArray[index], rightArray[index]))
                {
                    return false;
                }
            }

            return true;
        }

        return left.Equals(right);
    }
}

/// <summary>
/// 配置窗口底栏「保存到哪里」的提示。规则与 <c>TaskConfigProfileStore.Save</c> 一致：
/// 选中了方案就更新它（名称改了就改名）；没选中时名称与已有方案相同（不区分大小写）就覆盖它，否则新建。
/// </summary>
public static class TaskConfigProfileSaveHint
{
    public static string Describe(string? selectedProfileName, string? typedName, IEnumerable<string> existingNames)
    {
        ArgumentNullException.ThrowIfNull(existingNames);
        var name = typedName?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return "请先填写方案名称。";
        }

        if (selectedProfileName is not null)
        {
            return string.Equals(selectedProfileName, name, StringComparison.Ordinal)
                ? $"保存到当前方案「{name}」。"
                : $"保存到当前方案「{selectedProfileName}」，并改名为「{name}」。";
        }

        var existing = existingNames.FirstOrDefault(
            item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
        return existing is null
            ? $"将新建方案「{name}」。"
            : $"将覆盖已有方案「{existing}」。";
    }
}

/// <summary>整数配置项的取值范围提示和输入错误提示。</summary>
public static class TaskConfigIntegerRange
{
    public static string Describe(int? minimum, int? maximum)
        => (minimum, maximum) switch
        {
            ({ } low, { } high) => $"范围 {low}–{high}",
            ({ } low, null) => $"不小于 {low}",
            (null, { } high) => $"不大于 {high}",
            _ => string.Empty
        };

    public static string ErrorText(int? minimum, int? maximum)
    {
        var range = Describe(minimum, maximum);
        return range.Length == 0
            ? "请输入整数，当前输入不会保存。"
            : $"请输入整数（{range}），当前输入不会保存。";
    }
}
