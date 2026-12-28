using Microsoft.Win32;
using System.Windows;
using Kes.Gui.ViewModels.Tasks;
using Kes.Tasks.Configuration;

namespace Kes.Gui.Views;

public partial class ChaosModeSettingsWindow : Window
{
    public ChaosModeSettingsWindow(
        ChaosModeSettingsViewModel settings,
        TaskConfigProfileStore profileStore,
        TaskConfigProfile? selectedProfile = null,
        Action<TaskConfigProfile>? onProfileSaved = null)
    {
        InitializeComponent();
        var viewModel = new ChaosModeSettingsWindowViewModel(
            settings,
            profileStore,
            selectedProfile,
            onProfileSaved);
        DataContext = viewModel;
        // 设置对象（会话的 ChaosModeSettings）比窗口活得久：关窗时解除「未保存修改」的监听。
        Closed += (_, _) => viewModel.Detach();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        // 保存并关闭：只有保存成功才关窗，失败（例如没填方案名）时留在窗口里提示。
        if (DataContext is ChaosModeSettingsWindowViewModel viewModel && !viewModel.SaveAndClose())
        {
            return;
        }

        Close();
    }

    private void AddAvatarButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ChaosModeSettingsWindowViewModel viewModel)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择干员头像",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp|所有文件|*.*",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            viewModel.AddAvatarFiles(dialog.FileNames);
        }
    }
}
