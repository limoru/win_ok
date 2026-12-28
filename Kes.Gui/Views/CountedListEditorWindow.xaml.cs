using System.Windows;
using Kes.Gui.ViewModels.Tasks;

namespace Kes.Gui.Views;

/// <summary>「名称 + 次数」列表的编辑窗口（例如「移除卡牌列表」）。</summary>
public partial class CountedListEditorWindow : Window
{
    private readonly CountedListEditorViewModel _viewModel;

    public CountedListEditorWindow(CountedListConfigOptionViewModel source)
    {
        InitializeComponent();
        _viewModel = new CountedListEditorViewModel(source);
        DataContext = _viewModel;
        Title = $"编辑列表 - {_viewModel.DisplayName}";
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Apply();
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
        => DialogResult = false;
}
