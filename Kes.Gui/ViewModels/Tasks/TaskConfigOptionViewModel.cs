using System.Collections.ObjectModel;
using System.Globalization;
using Automation.Core.Configuration;
using Kes.Gui.ViewModels;

namespace Kes.Gui.ViewModels.Tasks;

public abstract class TaskConfigOptionViewModel : ObservableObject
{
    protected TaskConfigOptionViewModel(TaskConfigOptionDescriptor descriptor)
    {
        Descriptor = descriptor;
    }

    public TaskConfigOptionDescriptor Descriptor { get; }
    public string Key => Descriptor.Key;
    public string DisplayName => Descriptor.DisplayName;
    public string Description => Descriptor.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public abstract object GetValue();
}

public sealed class BooleanConfigOptionViewModel : TaskConfigOptionViewModel
{
    private bool _value;

    public BooleanConfigOptionViewModel(TaskConfigOptionDescriptor descriptor)
        : base(descriptor)
    {
        _value = descriptor.DefaultValue is bool value && value;
    }

    public bool Value
    {
        get => _value;
        set => SetProperty(ref _value, value);
    }

    public override object GetValue() => Value;
}

public sealed class IntegerConfigOptionViewModel : TaskConfigOptionViewModel
{
    private int _value;
    private string _valueText;
    private bool _hasError;

    public IntegerConfigOptionViewModel(TaskConfigOptionDescriptor descriptor)
        : base(descriptor)
    {
        _value = Convert.ToInt32(descriptor.DefaultValue, CultureInfo.InvariantCulture);
        _valueText = _value.ToString(CultureInfo.InvariantCulture);
    }

    public int Value => _value;
    public int? Minimum => Descriptor.Minimum;
    public int? Maximum => Descriptor.Maximum;

    /// <summary>数字框旁边的范围提示（例如「范围 1–9」），没有范围时为空。</summary>
    public string RangeText => TaskConfigIntegerRange.Describe(Minimum, Maximum);
    public bool HasRange => RangeText.Length > 0;

    /// <summary>输入无效时数字框下面的提示：无效输入不会保存，保存的是最后一次有效值。</summary>
    public string ErrorText => TaskConfigIntegerRange.ErrorText(Minimum, Maximum);

    public string ValueText
    {
        get => _valueText;
        set
        {
            if (!SetProperty(ref _valueText, value))
            {
                return;
            }

            var isValid = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                          && (!Minimum.HasValue || parsed >= Minimum.Value)
                          && (!Maximum.HasValue || parsed <= Maximum.Value);
            if (isValid)
            {
                if (SetProperty(ref _value, parsed, nameof(Value)))
                {
                    OnPropertyChanged(nameof(ValueText));
                }

                HasError = false;
            }
            else
            {
                HasError = true;
            }
        }
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public override object GetValue() => Value;
}

public sealed class TextConfigOptionViewModel : TaskConfigOptionViewModel
{
    private string _value;

    public TextConfigOptionViewModel(TaskConfigOptionDescriptor descriptor)
        : base(descriptor)
    {
        _value = descriptor.DefaultValue as string ?? string.Empty;
    }

    public string Value
    {
        get => _value;
        set => SetProperty(ref _value, value);
    }

    public override object GetValue() => Value;
}

public sealed class ChoiceConfigOptionViewModel : TaskConfigOptionViewModel
{
    private string _value;

    public ChoiceConfigOptionViewModel(TaskConfigOptionDescriptor descriptor)
        : base(descriptor)
    {
        Choices = descriptor.Choices ?? [];
        _value = descriptor.DefaultValue as string ?? Choices.FirstOrDefault() ?? string.Empty;
    }

    public IReadOnlyList<string> Choices { get; }

    public string Value
    {
        get => _value;
        set
        {
            if (value is not null)
            {
                SetProperty(ref _value, value);
            }
        }
    }

    public override object GetValue() => Value;
}

public sealed class StringListConfigOptionViewModel : TaskConfigOptionViewModel
{
    public StringListConfigOptionViewModel(TaskConfigOptionDescriptor descriptor)
        : base(descriptor)
    {
        Items = new ObservableCollection<StringListItemViewModel>();
        ReplaceItems(descriptor.DefaultValue as IEnumerable<string> ?? []);
    }

    public ObservableCollection<StringListItemViewModel> Items { get; }
    public int ItemCount => Items.Count;
    public string Summary
    {
        get
        {
            if (Items.Count == 0)
            {
                return "未配置";
            }

            var preview = string.Join(" / ", Items.Take(2).Select(item => item.Value));
            return Items.Count > 2
                ? $"{preview} 等 {Items.Count} 项"
                : preview;
        }
    }

    /// <summary>鼠标悬停时显示的完整列表（每项一行），不用点进编辑窗口就能看到配置了什么。</summary>
    public string ToolTipText => Items.Count == 0
        ? "未配置"
        : string.Join("\n", Items.Select(item => item.Value));

    public void ReplaceItems(IEnumerable<string> values)
    {
        Items.Clear();
        foreach (var value in values)
        {
            Items.Add(new StringListItemViewModel(value));
        }

        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ToolTipText));
    }

    public override object GetValue() => Items.Select(item => item.Value).ToArray();
}

/// <summary>
/// 「名称 + 次数」列表（<see cref="TaskConfigValueKind.CountedList"/>，例如「移除卡牌列表」）。
/// 值是 <see cref="CountedListItem"/> 数组；载入旧方案的字符串列表时每项 1 次。
/// </summary>
public sealed class CountedListConfigOptionViewModel : TaskConfigOptionViewModel
{
    public CountedListConfigOptionViewModel(TaskConfigOptionDescriptor descriptor)
        : base(descriptor)
    {
        Maximum = Math.Max(CountedListValue.MinimumCount, descriptor.Maximum ?? 9);
        Items = new ObservableCollection<CountedListItemViewModel>();
        ReplaceItems(CountedListValue.TryRead(descriptor.DefaultValue, out var defaults) ? defaults : []);
    }

    /// <summary>每项次数的上限（下限 1）。</summary>
    public int Maximum { get; }

    public ObservableCollection<CountedListItemViewModel> Items { get; }
    public int ItemCount => Items.Count;
    public int TotalCount => Items.Sum(item => item.Count);

    public string Summary
    {
        get
        {
            if (Items.Count == 0)
            {
                return "未配置";
            }

            var preview = string.Join(" / ", Items.Take(2).Select(item => $"{item.Name}×{item.Count}"));
            return Items.Count > 2
                ? $"{preview} 等 {Items.Count} 项"
                : preview;
        }
    }

    /// <summary>鼠标悬停时显示的完整列表（名称×次数，每项一行）。</summary>
    public string ToolTipText => Items.Count == 0
        ? "未配置"
        : string.Join("\n", Items.Select(item => $"{item.Name} × {item.Count}"));

    public void ReplaceItems(IEnumerable<CountedListItem> values)
    {
        Items.Clear();
        foreach (var value in values)
        {
            Items.Add(new CountedListItemViewModel(value.Name, value.Count, Maximum));
        }

        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ToolTipText));
    }

    public override object GetValue()
        => Items.Select(item => new CountedListItem(item.Name, item.Count)).ToArray();
}

/// <summary>「名称 + 次数」列表的一行：名称文本框 + 次数数字框（1 到上限）。</summary>
public sealed class CountedListItemViewModel : ObservableObject
{
    private string _name;
    private int _count;
    private string _countText;
    private bool _hasError;

    public CountedListItemViewModel(string name, int count, int maximum)
    {
        _name = name ?? string.Empty;
        Maximum = Math.Max(CountedListValue.MinimumCount, maximum);
        _count = Math.Clamp(count, CountedListValue.MinimumCount, Maximum);
        _countText = _count.ToString(CultureInfo.InvariantCulture);
    }

    public int Maximum { get; }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value ?? string.Empty);
    }

    /// <summary>最后一次有效的次数；输入无效时保持不变并标记 <see cref="HasError"/>。</summary>
    public int Count => _count;

    public string CountText
    {
        get => _countText;
        set
        {
            if (!SetProperty(ref _countText, value))
            {
                return;
            }

            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                && parsed >= CountedListValue.MinimumCount
                && parsed <= Maximum)
            {
                SetCount(parsed);
                HasError = false;
            }
            else
            {
                HasError = true;
            }
        }
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public bool CanIncrease => _count < Maximum;
    public bool CanDecrease => _count > CountedListValue.MinimumCount;

    public void Increase() => ApplyCount(_count + 1);

    public void Decrease() => ApplyCount(_count - 1);

    private void ApplyCount(int value)
    {
        var clamped = Math.Clamp(value, CountedListValue.MinimumCount, Maximum);
        SetCount(clamped);
        _countText = clamped.ToString(CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(CountText));
        HasError = false;
    }

    private void SetCount(int value)
    {
        if (SetProperty(ref _count, value, nameof(Count)))
        {
            OnPropertyChanged(nameof(CanIncrease));
            OnPropertyChanged(nameof(CanDecrease));
        }
    }
}

public sealed class StringListItemViewModel : ObservableObject
{
    private string _value;

    public StringListItemViewModel(string value)
    {
        _value = value;
    }

    public string Value
    {
        get => _value;
        set => SetProperty(ref _value, value);
    }
}
public sealed class RoutePriorityConfigOptionViewModel : TaskConfigOptionViewModel
{
    public RoutePriorityConfigOptionViewModel(TaskConfigOptionDescriptor descriptor)
        : base(descriptor)
    {
        var values = descriptor.DefaultValue as IEnumerable<string> ?? [];
        Items = new ObservableCollection<RoutePriorityItemViewModel>(
            values.Select(value => new RoutePriorityItemViewModel(value)));
    }

    public ObservableCollection<RoutePriorityItemViewModel> Items { get; }

    public void ReplaceItems(IEnumerable<string> values)
    {
        Items.Clear();
        foreach (var value in values)
        {
            Items.Add(new RoutePriorityItemViewModel(value));
        }
    }

    public override object GetValue() => Items.Select(item => item.Value).ToArray();
}

public sealed class RoutePriorityItemViewModel
{
    public RoutePriorityItemViewModel(string value)
    {
        Value = value;
    }

    public string Value { get; }
}