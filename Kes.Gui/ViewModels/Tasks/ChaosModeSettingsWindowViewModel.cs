using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Automation.Core.Configuration;
using Automation.Core.Frames;
using Kes.Tasks.Configuration;

namespace Kes.Gui.ViewModels.Tasks;

public sealed class ChaosModeSettingsWindowViewModel : ObservableObject
{
    private readonly Action<TaskConfigProfile>? _onProfileSaved;
    private TaskConfigProfile? _selectedProfile;
    private string _profileName;
    private string _saveStatusText = string.Empty;

    // 「有未保存的修改」：与上次载入 / 保存时的快照比较（只用于提示，不改变保存逻辑）。
    private IReadOnlyDictionary<string, object>? _baseline;
    private bool _hasUnsavedChanges;
    private bool _detached;

    public ChaosModeSettingsWindowViewModel(
        ChaosModeSettingsViewModel settings,
        TaskConfigProfileStore profileStore,
        TaskConfigProfile? selectedProfile = null,
        Action<TaskConfigProfile>? onProfileSaved = null)
    {
        Settings = settings;
        ProfileStore = profileStore;
        _onProfileSaved = onProfileSaved;
        _selectedProfile = selectedProfile;
        _profileName = selectedProfile?.Name ?? settings.DefaultProfileName;
        if (selectedProfile is not null)
        {
            Settings.LoadSnapshot(selectedProfile.Values);
        }

        SaveProfileCommand = new RelayCommand(SaveProfile);
        DeleteProfileCommand = new RelayCommand(DeleteProfile, () => HasSelectedProfile);
        NewProfileCommand = new RelayCommand(NewProfile);
        RemoveAvatarCommand = new RelayCommand(RemoveAvatar, parameter => parameter is TargetMemberAvatarPreviewViewModel);
        RefreshAvatarPreviews();
        _baseline = Settings.Snapshot;
        AttachChangeTracking();
        RefreshChangeState();
    }

    public ChaosModeSettingsViewModel Settings { get; }
    public TaskConfigProfileStore ProfileStore { get; }
    public ObservableCollection<TaskConfigProfile> Profiles => ProfileStore.Profiles;
    public ObservableCollection<TargetMemberAvatarPreviewViewModel> AvatarPreviews { get; } = [];
    public RelayCommand SaveProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand NewProfileCommand { get; }
    public RelayCommand RemoveAvatarCommand { get; }

    public TaskConfigProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (!SetProperty(ref _selectedProfile, value))
            {
                return;
            }

            if (value is not null)
            {
                Settings.LoadSnapshot(value.Values);
                ProfileName = value.Name;
            }

            OnPropertyChanged(nameof(HasSelectedProfile));
            OnPropertyChanged(nameof(CanAddAvatar));
            OnPropertyChanged(nameof(DeleteProfileHint));
            DeleteProfileCommand.RaiseCanExecuteChanged();
            RefreshAvatarPreviews();
            ResetBaseline();
        }
    }

    public bool HasSelectedProfile => SelectedProfile is not null;
    public bool CanAddAvatar => HasSelectedProfile && !string.IsNullOrWhiteSpace(GetTargetMemberName());
    public bool HasNoAvatars => AvatarPreviews.Count == 0;
    public string AvatarCountText => string.Concat(
        AvatarPreviews.Count,
        "/",
        TaskConfigProfileStore.MaxRuntimeTemplatesPerFeature);

    /// <summary>「添加头像」的 ToolTip：禁用时说明还差什么。</summary>
    public string AddAvatarHint
        => !HasSelectedProfile
            ? "先保存或选择一个方案：头像跟着方案保存。"
            : string.IsNullOrWhiteSpace(GetTargetMemberName())
                ? "先在「刷取目标」里填写刷存档主战员。"
                : $"添加「{GetTargetMemberName()}」的头像图片（最多 {TaskConfigProfileStore.MaxRuntimeTemplatesPerFeature} 张）。";

    public string DeleteProfileHint
        => SelectedProfile is { } profile
            ? $"删除方案「{profile.Name}」"
            : "先在「已保存方案」里选一个方案。";

    /// <summary>与上次载入或保存时相比有没有改动（没选中方案时总是 true：当前设置还不是一个方案）。</summary>
    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        private set => SetProperty(ref _hasUnsavedChanges, value);
    }

    public string SaveStateText
        => SelectedProfile is null
            ? "当前设置还没有保存为方案"
            : HasUnsavedChanges
                ? "有未保存的修改"
                : "没有未保存的修改";

    /// <summary>「保存方案」「保存并关闭」会写到哪个方案（规则同 TaskConfigProfileStore.Save）。</summary>
    public string SaveTargetText
        => TaskConfigProfileSaveHint.Describe(
            SelectedProfile?.Name,
            ProfileName,
            Profiles.Select(profile => profile.Name));

    public string ProfileName
    {
        get => _profileName;
        set
        {
            if (SetProperty(ref _profileName, value))
            {
                RefreshChangeState();
            }
        }
    }

    /// <summary>窗口关闭时调用：设置对象比窗口活得久，解除监听。</summary>
    public void Detach()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        foreach (var option in Settings.Groups.SelectMany(group => group.Options))
        {
            option.PropertyChanged -= OnOptionChanged;
            if (option is RoutePriorityConfigOptionViewModel route)
            {
                route.Items.CollectionChanged -= OnOptionItemsChanged;
            }
        }

        Profiles.CollectionChanged -= OnOptionItemsChanged;
    }

    private void AttachChangeTracking()
    {
        foreach (var option in Settings.Groups.SelectMany(group => group.Options))
        {
            option.PropertyChanged += OnOptionChanged;
            // 路线优先级拖动排序只改集合顺序，不触发属性变化。
            if (option is RoutePriorityConfigOptionViewModel route)
            {
                route.Items.CollectionChanged += OnOptionItemsChanged;
            }
        }

        Profiles.CollectionChanged += OnOptionItemsChanged;
    }

    private void OnOptionChanged(object? sender, PropertyChangedEventArgs e) => RefreshChangeState();

    private void OnOptionItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshChangeState();

    private void ResetBaseline()
    {
        _baseline = Settings.Snapshot;
        RefreshChangeState();
    }

    private void RefreshChangeState()
    {
        if (_baseline is null || _detached)
        {
            return;
        }

        HasUnsavedChanges = SelectedProfile is not { } profile
                            || !string.Equals(profile.Name, ProfileName?.Trim(), StringComparison.Ordinal)
                            || !TaskConfigSnapshotComparer.AreEquivalent(_baseline, Settings.Snapshot);
        OnPropertyChanged(nameof(SaveStateText));
        OnPropertyChanged(nameof(SaveTargetText));
        OnPropertyChanged(nameof(CanAddAvatar));
        OnPropertyChanged(nameof(AddAvatarHint));
    }

    public string SaveStatusText
    {
        get => _saveStatusText;
        private set => SetProperty(ref _saveStatusText, value);
    }

    public void AddAvatarFiles(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var selectedProfile = SelectedProfile;
        var targetName = GetTargetMemberName();
        if (selectedProfile is null || string.IsNullOrWhiteSpace(targetName))
        {
            SaveStatusText = "请先选择任务方案并填写刷存档主战员。";
            return;
        }

        var added = 0;
        var duplicates = 0;
        var failed = 0;
        foreach (var path in paths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            try
            {
                var avatar = LoadAvatarFrame(path);
                if (TargetMemberAvatarCatalog.AddAvatar(
                        ProfileStore,
                        selectedProfile.Id,
                        targetName,
                        avatar))
                {
                    added++;
                }
                else
                {
                    duplicates++;
                }
            }
            catch
            {
                failed++;
            }
        }

        RefreshAvatarPreviews();
        SaveStatusText = failed > 0
            ? $"已添加 {added} 个，重复 {duplicates} 个，失败 {failed} 个。"
            : duplicates > 0
                ? $"已添加 {added} 个，重复 {duplicates} 个。"
                : $"已添加 {added} 个头像。";
    }

    /// <summary>
    /// Saves the current values. Returns false when nothing was written (no profile name or an
    /// error), so the caller can keep the window open instead of losing the edits.
    /// </summary>
    private bool TrySaveProfile()
    {
        if (string.IsNullOrWhiteSpace(ProfileName))
        {
            SaveStatusText = "请输入配置方案名称。";
            return false;
        }

        try
        {
            var profile = ProfileStore.Save(
                "ChaosMode",
                ProfileName,
                Settings.Snapshot,
                SelectedProfile?.Id);
            SelectedProfile = profile;
            ProfileName = profile.Name;
            RefreshAvatarPreviews();
            ResetBaseline();
            SaveStatusText = $"已保存：{profile.Name}（{profile.UpdatedAt:HH:mm:ss}）";
            _onProfileSaved?.Invoke(profile);
            return true;
        }
        catch (Exception exception)
        {
            SaveStatusText = $"保存失败：{exception.Message}";
            return false;
        }
    }

    private void SaveProfile()
        => TrySaveProfile();

    /// <summary>保存并关闭：窗口底部的按钮用它，失败时窗口保持打开。</summary>
    public bool SaveAndClose()
        => TrySaveProfile();

    private void DeleteProfile()
    {
        var profile = SelectedProfile;
        if (profile is null)
        {
            SaveStatusText = "请先选择要删除的方案。";
            return;
        }

        try
        {
            if (!ProfileStore.Delete(profile.Id))
            {
                SaveStatusText = "方案不存在或已经删除。";
                return;
            }

            SelectedProfile = null;
            ProfileName = Settings.DefaultProfileName;
            RefreshAvatarPreviews();
            SaveStatusText = $"已删除：{profile.Name}";
        }
        catch (Exception exception)
        {
            SaveStatusText = $"删除失败：{exception.Message}";
        }
    }

    /// <summary>
    /// 新建一个空白方案：解除当前选中、把所有配置项恢复成默认值、给一个不重名的名字。
    /// 不立即写入存储——用户改完后点「保存方案」才会生成新的方案。
    /// </summary>
    private void NewProfile()
    {
        SelectedProfile = null;
        var defaults = new ChaosModeSettingsViewModel();
        Settings.LoadSnapshot(defaults.Snapshot);
        ProfileName = NextNewProfileName();
        SaveStatusText = $"已新建空白方案「{ProfileName}」（默认值）。修改后点击「保存方案」另存为新方案。";
        RefreshAvatarPreviews();
        ResetBaseline();
    }

    private string NextNewProfileName()
    {
        const string baseName = "新方案";
        if (!Profiles.Any(profile => string.Equals(profile.Name, baseName, StringComparison.OrdinalIgnoreCase)))
        {
            return baseName;
        }

        for (var index = 2; ; index++)
        {
            var name = $"{baseName} {index}";
            if (!Profiles.Any(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return name;
            }
        }
    }

    private void RemoveAvatar(object? parameter)
    {
        if (SelectedProfile is null
            || string.IsNullOrWhiteSpace(GetTargetMemberName())
            || parameter is not TargetMemberAvatarPreviewViewModel preview)
        {
            return;
        }

        try
        {
            if (TargetMemberAvatarCatalog.RemoveAvatarAt(
                    ProfileStore,
                    SelectedProfile.Id,
                    GetTargetMemberName(),
                    preview.Index))
            {
                SaveStatusText = $"已删除头像 {preview.Index + 1}。";
                RefreshAvatarPreviews();
            }
        }
        catch (Exception exception)
        {
            SaveStatusText = $"删除头像失败：{exception.Message}";
        }
    }

    private void RefreshAvatarPreviews()
    {
        AvatarPreviews.Clear();
        if (SelectedProfile is { } profile)
        {
            var targetName = GetTargetMemberName();
            foreach (var template in TargetMemberAvatarCatalog.Load(profile, targetName))
            {
                AvatarPreviews.Add(new TargetMemberAvatarPreviewViewModel(
                    template.Index,
                    CreatePreview(template)));
            }
        }

        OnPropertyChanged(nameof(HasNoAvatars));
        OnPropertyChanged(nameof(AvatarCountText));
        OnPropertyChanged(nameof(CanAddAvatar));
        OnPropertyChanged(nameof(AddAvatarHint));
        RemoveAvatarCommand.RaiseCanExecuteChanged();
    }

    private string GetTargetMemberName()
        => (Settings.GetValue("刷存档主战员") as string)?.Trim() ?? string.Empty;

    private static BgraFrame LoadAvatarFrame(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0)
        {
            throw new InvalidDataException("图片不包含可用帧。");
        }

        var converted = new FormatConvertedBitmap(
            decoder.Frames[0],
            PixelFormats.Bgra32,
            null,
            0);
        var stride = checked(converted.PixelWidth * 4);
        var pixels = new byte[checked(stride * converted.PixelHeight)];
        converted.CopyPixels(pixels, stride, 0);
        return new BgraFrame(converted.PixelWidth, converted.PixelHeight, pixels);
    }

    private static ImageSource CreatePreview(TargetMemberAvatarTemplate template)
    {
        var image = BitmapSource.Create(
            template.Width,
            template.Height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            template.Pixels,
            template.Width * 4);
        image.Freeze();
        return image;
    }
}

public sealed class TargetMemberAvatarPreviewViewModel
{
    public TargetMemberAvatarPreviewViewModel(int index, ImageSource preview)
    {
        Index = index;
        Preview = preview;
    }

    public int Index { get; }
    public ImageSource Preview { get; }
    public string Label => $"头像 {Index + 1}";
}
