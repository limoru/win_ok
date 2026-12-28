using System.Collections.ObjectModel;
using Automation.Core.Configuration;
using Kes.Gui.ViewModels;

namespace Kes.Gui.ViewModels.Tasks;

/// <summary>
/// 「名称 + 次数」列表的编辑窗口：每行一个名称文本框和一个次数数字框（1 到上限），
/// 保存时写回 <see cref="CountedListConfigOptionViewModel"/>，取消时不改动。
/// </summary>
public sealed class CountedListEditorViewModel : ObservableObject
{
    private readonly CountedListConfigOptionViewModel _source;

    public CountedListEditorViewModel(CountedListConfigOptionViewModel source)
    {
        _source = source;
        DisplayName = source.DisplayName;
        Description = source.Description;
        Maximum = source.Maximum;
        Items = new ObservableCollection<CountedListItemViewModel>(
            source.Items.Select(item => new CountedListItemViewModel(item.Name, item.Count, Maximum)));
        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ItemCount));
            RaiseCommandStates();
        };

        AddCommand = new RelayCommand(AddItem);
        RemoveCommand = new RelayCommand(
            RemoveItem,
            item => item is CountedListItemViewModel);
        MoveUpCommand = new RelayCommand(
            item => MoveItem(item, -1),
            item => item is CountedListItemViewModel target && Items.IndexOf(target) > 0);
        MoveDownCommand = new RelayCommand(
            item => MoveItem(item, 1),
            item => item is CountedListItemViewModel target
                    && Items.IndexOf(target) is var index
                    && index >= 0
                    && index < Items.Count - 1);
        IncreaseCommand = new RelayCommand(
            item => (item as CountedListItemViewModel)?.Increase(),
            item => item is CountedListItemViewModel { CanIncrease: true });
        DecreaseCommand = new RelayCommand(
            item => (item as CountedListItemViewModel)?.Decrease(),
            item => item is CountedListItemViewModel { CanDecrease: true });
        foreach (var item in Items)
        {
            Track(item);
        }
    }

    public string DisplayName { get; }
    public string Description { get; }
    public int Maximum { get; }
    public string CountRangeText => $"次数 {CountedListValue.MinimumCount}-{Maximum}";
    public ObservableCollection<CountedListItemViewModel> Items { get; }
    public int ItemCount => Items.Count;

    public RelayCommand AddCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand MoveUpCommand { get; }
    public RelayCommand MoveDownCommand { get; }
    public RelayCommand IncreaseCommand { get; }
    public RelayCommand DecreaseCommand { get; }

    /// <summary>写回设置：每项用最后一次有效的次数（无效输入不保存）。</summary>
    public void Apply()
        => _source.ReplaceItems(Items.Select(item => new CountedListItem(item.Name, item.Count)));

    private void AddItem()
    {
        var item = new CountedListItemViewModel(string.Empty, CountedListValue.MinimumCount, Maximum);
        Track(item);
        Items.Add(item);
    }

    /// <summary>次数变了就刷新 +/- 按钮是否可用。</summary>
    private void Track(CountedListItemViewModel item)
        => item.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CountedListItemViewModel.Count))
            {
                IncreaseCommand.RaiseCanExecuteChanged();
                DecreaseCommand.RaiseCanExecuteChanged();
            }
        };

    private void RemoveItem(object? parameter)
    {
        if (parameter is CountedListItemViewModel item)
        {
            Items.Remove(item);
        }
    }

    private void MoveItem(object? parameter, int offset)
    {
        if (parameter is not CountedListItemViewModel item)
        {
            return;
        }

        var oldIndex = Items.IndexOf(item);
        var newIndex = oldIndex + offset;
        if (oldIndex < 0 || newIndex < 0 || newIndex >= Items.Count)
        {
            return;
        }

        Items.Move(oldIndex, newIndex);
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        RemoveCommand.RaiseCanExecuteChanged();
        MoveUpCommand.RaiseCanExecuteChanged();
        MoveDownCommand.RaiseCanExecuteChanged();
    }
}
