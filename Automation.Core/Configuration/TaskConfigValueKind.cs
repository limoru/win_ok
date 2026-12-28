namespace Automation.Core.Configuration;

public enum TaskConfigValueKind
{
    Boolean,
    Integer,
    Text,
    Choice,
    StringList,

    /// <summary>「名称 + 次数」列表，值是 <see cref="CountedListItem"/> 数组（读取规则见 <see cref="CountedListValue"/>）。</summary>
    CountedList
}
