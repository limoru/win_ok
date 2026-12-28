using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Windows.Shapes.Rectangle;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;
using Automation.Vision.Onnx;
using Kes.Gui.DeveloperTools;
using Microsoft.Win32;

namespace Kes.Gui;

/// <summary>
/// 「找图」: finds an existing template on the current picture. Templates come from the program's feature
/// library (the same catalog and matcher a session uses), from any image file, or from the screenshots
/// saved with 「截图」. Optionally only inside the selection / selected region annotation. Loading the library
/// and matching run on worker threads; results are drawn on the image and listed.
/// </summary>
public partial class DeveloperPreviewWindow
{
    private enum TemplateSource
    {
        Feature,
        File,
        Recent
    }

    private const int MaximumThumbnails = 6;

    private readonly ObservableCollection<TemplateFileItemViewModel> _recentTemplates = [];
    private TemplateSource _templateSource = TemplateSource.Feature;
    private FeatureTemplateLibrary? _featureLibrary;
    private bool _featureLibraryLoading;
    private (string Path, BgraFrame Frame)? _fileTemplate;
    private (string Path, BgraFrame Frame)? _recentTemplate;
    private IReadOnlyList<TemplateSearchHit> _matchHits = [];
    private bool _isSearching;
    private bool _recentTemplatesLoaded;
    private bool _refreshingRecentTemplates;

    private void InitializeSearch()
    {
        RecentTemplateList.ItemsSource = _recentTemplates;
        FeatureSourceRadio.IsChecked = true;
        UpdateTemplateSourceUi();
    }

    private void SidebarTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectionChanged bubbles up from the list boxes inside the tabs.
        if (!_uiReady || !ReferenceEquals(e.OriginalSource, SidebarTabs))
        {
            return;
        }

        if (ReferenceEquals(SidebarTabs.SelectedItem, SearchTab))
        {
            _ = EnsureFeatureLibraryAsync();
            if (_templateSource == TemplateSource.Recent || !_recentTemplatesLoaded)
            {
                RefreshRecentTemplates();
            }
        }
    }

    private void TemplateSource_Checked(object sender, RoutedEventArgs e)
    {
        _templateSource = ReferenceEquals(sender, FileSourceRadio)
            ? TemplateSource.File
            : ReferenceEquals(sender, RecentSourceRadio) ? TemplateSource.Recent : TemplateSource.Feature;
        if (!_uiReady)
        {
            return;
        }

        UpdateTemplateSourceUi();
        if (_templateSource == TemplateSource.Recent)
        {
            RefreshRecentTemplates();
        }
        else if (_templateSource == TemplateSource.Feature)
        {
            _ = EnsureFeatureLibraryAsync();
        }
    }

    private void UpdateTemplateSourceUi()
    {
        FeatureSourcePanel.Visibility = _templateSource == TemplateSource.Feature ? Visibility.Visible : Visibility.Collapsed;
        FileSourcePanel.Visibility = _templateSource == TemplateSource.File ? Visibility.Visible : Visibility.Collapsed;
        RecentSourcePanel.Visibility = _templateSource == TemplateSource.Recent ? Visibility.Visible : Visibility.Collapsed;
        // The program matches features at scale 1 (after scaling to the frame size), so only image templates get a scale range.
        MatchScalePanel.Visibility = _templateSource == TemplateSource.Feature ? Visibility.Collapsed : Visibility.Visible;
        MatchThresholdBox.Tag = _templateSource == TemplateSource.Feature
            ? string.Create(CultureInfo.InvariantCulture, $"留空 = 程序默认 {FeatureTemplateLibrary.ProgramDefaultThreshold:0.00}")
            : string.Create(CultureInfo.InvariantCulture, $"留空 = {FeatureTemplateLibrary.ProgramDefaultThreshold:0.00}");
        UpdateFindButton();
    }

    private void UpdateFindButton()
    {
        FindTemplateButton.IsEnabled = !_isSearching
                                       && !(_templateSource == TemplateSource.Feature && _featureLibraryLoading);
        FindTemplateButton.Content = _isSearching ? "正在查找…" : "在当前图片上查找";
    }

    // ---- (a) the program's feature library ------------------------------------------------

    private async Task<FeatureTemplateLibrary?> EnsureFeatureLibraryAsync()
    {
        if (_featureLibrary is not null)
        {
            return _featureLibrary;
        }

        _featureLibraryLoading = true;
        FeatureLibraryStatusText.Text = "正在加载特征库…";
        UpdateFindButton();
        var result = await FeatureTemplateLibrary.LoadSharedAsync();
        _featureLibraryLoading = false;
        if (_closed)
        {
            return null;
        }

        FeatureLibraryStatusText.Text = result.Message;
        if (result.Library is { } library && _featureLibrary is null)
        {
            _featureLibrary = library;
            ApplyFeatureFilter();
        }

        UpdateFindButton();
        return _featureLibrary;
    }

    private void FeatureFilterBox_TextChanged(object sender, TextChangedEventArgs e)
        => ApplyFeatureFilter();

    private void ApplyFeatureFilter()
    {
        if (_featureLibrary is not { } library)
        {
            return;
        }

        var filter = FeatureFilterBox.Text.Trim();
        var selected = FeatureList.SelectedItem as string;
        var names = filter.Length == 0
            ? library.FeatureNames.ToArray()
            : library.FeatureNames.Where(name => name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        FeatureList.ItemsSource = names;
        if (selected is not null && names.Contains(selected))
        {
            FeatureList.SelectedItem = selected;
        }

        FeatureLibraryStatusText.Text = filter.Length == 0
            ? $"特征库：{library.FeatureNames.Count} 个特征（程序实际使用的模板）"
            : $"特征库：{names.Length}/{library.FeatureNames.Count} 个特征含「{filter}」";
    }

    private void FeatureList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        FeatureThumbnailPanel.Children.Clear();
        if (_featureLibrary is not { } library || FeatureList.SelectedItem is not string name)
        {
            FeatureInfoText.Text = "选一个特征，这里显示它的模板图。";
            return;
        }

        var templates = library.Catalog.GetTemplates(name);
        foreach (var template in templates.Take(MaximumThumbnails))
        {
            FeatureThumbnailPanel.Children.Add(new Image
            {
                Source = ScreenshotAnnotationRenderer.CreateBitmap(template.Image),
                MaxHeight = 72,
                MaxWidth = 150,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                Margin = new Thickness(0, 0, 6, 4),
                ToolTip = string.Create(CultureInfo.InvariantCulture, $"{template.Image.Width}x{template.Image.Height}")
            });
        }

        var first = templates.FirstOrDefault();
        var size = first is null
            ? string.Empty
            : string.Create(CultureInfo.InvariantCulture, $" · {first.Image.Width}x{first.Image.Height}");
        var scaling = first is { SourceImageWidth: > 0, SourceImageHeight: > 0 }
            ? string.Create(CultureInfo.InvariantCulture, $"，取自 {first.SourceImageWidth}x{first.SourceImageHeight} 的截图，查找时按当前图片尺寸缩放")
            : "，按原尺寸匹配";
        FeatureInfoText.Text = $"{name} · {templates.Count} 个模板{size}{scaling}{(first?.WhiteGlyph == true ? "，只比对白色图形" : string.Empty)}。";
    }

    private async void FeatureList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FeatureList.SelectedItem is string)
        {
            await FindTemplateAsync();
        }
    }

    // ---- (b) an image file ----------------------------------------------------------------

    private void ChooseTemplateFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择模板图片",
            Filter = "PNG 图片|*.png|图片文件|*.png;*.jpg;*.jpeg;*.bmp|所有文件|*.*",
            CheckFileExists = true
        };
        var initial = new[] { TemplatesRoot, ScreenshotAnnotationPaths.DiagnosticsDirectory(AppContext.BaseDirectory) }
            .FirstOrDefault(Directory.Exists);
        if (initial is not null)
        {
            dialog.InitialDirectory = initial;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        if (TryLoadTemplate(dialog.FileName, out var bitmap, out var frame))
        {
            _fileTemplate = (dialog.FileName, frame);
            FileTemplateImage.Source = bitmap;
            FileTemplateText.Text = string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(dialog.FileName)} · {frame.Width}x{frame.Height}");
            SetMatchStatus("模板已选好，点「在当前图片上查找」。");
        }
    }

    private bool TryLoadTemplate(string path, out BitmapSource bitmap, out BgraFrame frame)
    {
        try
        {
            (bitmap, frame) = ScreenshotAnnotationRenderer.LoadImage(path);
            if (frame.Width > 0 && frame.Height > 0)
            {
                return true;
            }

            SetMatchStatus($"图片尺寸无效：{path}");
        }
        catch (Exception exception) when (IsImageFileException(exception))
        {
            SetMatchStatus($"无法打开模板图片 {Path.GetFileName(path)}：{exception.Message}");
        }

        bitmap = null!;
        frame = null!;
        return false;
    }

    // ---- (c) screenshots saved with 「截图」 ------------------------------------------------

    private void RefreshRecentTemplatesButton_Click(object sender, RoutedEventArgs e)
        => RefreshRecentTemplates();

    private void RefreshRecentTemplates()
    {
        _recentTemplatesLoaded = true;
        var selectedPath = (RecentTemplateList.SelectedItem as TemplateFileItemViewModel)?.Path;
        _refreshingRecentTemplates = true;
        try
        {
            _recentTemplates.Clear();
            foreach (var file in ScreenshotTemplateFiles.List(TemplatesRoot))
            {
                _recentTemplates.Add(TemplateFileItemViewModel.Create(file));
            }

            if (selectedPath is not null
                && _recentTemplates.FirstOrDefault(item => string.Equals(item.Path, selectedPath, StringComparison.OrdinalIgnoreCase)) is { } again)
            {
                RecentTemplateList.SelectedItem = again;
            }
        }
        finally
        {
            _refreshingRecentTemplates = false;
        }

        RecentTemplateText.Text = _recentTemplates.Count == 0
            ? $"还没有截图：在图上框选后点浮层里的「截图」。文件夹：{TemplatesRoot}"
            : $"{_recentTemplates.Count} 张 · {TemplatesRoot}";
    }

    /// <summary>A capture was just saved: the 「最近截图」 list includes it (the status bar keeps showing the saved path).</summary>
    private void OnTemplateSaved(string path)
    {
        if (_recentTemplatesLoaded)
        {
            RefreshRecentTemplates();
        }
    }

    private void RecentTemplateList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RecentTemplateList.SelectedItem is not TemplateFileItemViewModel item)
        {
            return;
        }

        if (_recentTemplate is { } current && string.Equals(current.Path, item.Path, StringComparison.OrdinalIgnoreCase) && _refreshingRecentTemplates)
        {
            return;
        }

        if (TryLoadTemplate(item.Path, out _, out var frame))
        {
            _recentTemplate = (item.Path, frame);
            var message = string.Create(CultureInfo.InvariantCulture, $"模板：{item.FileName}（{frame.Width}x{frame.Height}），点「在当前图片上查找」。");
            if (_refreshingRecentTemplates)
            {
                MatchStatusText.Text = message;
            }
            else
            {
                SetMatchStatus(message);
            }
        }
    }

    private async void RecentTemplateList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RecentTemplateList.SelectedItem is TemplateFileItemViewModel)
        {
            await FindTemplateAsync();
        }
    }

    // ---- search ---------------------------------------------------------------------------

    private async void FindTemplateButton_Click(object sender, RoutedEventArgs e)
        => await FindTemplateAsync();

    private async Task FindTemplateAsync()
    {
        if (_isSearching)
        {
            return;
        }

        if (!TryGetSourceFrame(out var frame))
        {
            SetMatchStatus("还没有图片。");
            return;
        }

        if (!TryReadMatchOptions(out var threshold, out var maximum, out var scales, out var optionsError))
        {
            SetMatchStatus(optionsError);
            return;
        }

        AnnotationPixelRect? area = null;
        if (SearchInSelectionCheckBox.IsChecked == true)
        {
            if (!TryGetWorkingArea(out var workingArea, out _))
            {
                SetMatchStatus("「只在选区内查找」需要选区：先在图上框选，或选中一个区域标注。");
                return;
            }

            area = TemplateSearchArea.CropArea(workingArea, frame.Width, frame.Height);
        }

        Func<IReadOnlyList<TemplateSearchHit>> search;
        string templateLabel;
        string sizeHint;
        if (_templateSource == TemplateSource.Feature)
        {
            if (FeatureList.SelectedItem is not string featureName)
            {
                SetMatchStatus("先在特征列表里选一个特征（可以输入关键字过滤）。");
                return;
            }

            if (await EnsureFeatureLibraryAsync() is not { } library || _closed)
            {
                return;
            }

            var sizes = library.Catalog
                .GetTemplates(featureName)
                .Select(template => TemplateSearchArea.ScaledTemplateSize(
                    template.Image.Width,
                    template.Image.Height,
                    template.SourceImageWidth,
                    template.SourceImageHeight,
                    frame.Width,
                    frame.Height))
                .ToArray();
            if (area is { } searchArea
                && sizes.Length > 0
                && sizes.All(size => TemplateSearchArea.TemplateExceedsArea(size.Width, size.Height, searchArea)))
            {
                SetMatchStatus(string.Create(
                    CultureInfo.InvariantCulture,
                    $"特征 {featureName} 的模板 {sizes[0].Width}x{sizes[0].Height} 比选区 {searchArea.Width}x{searchArea.Height} 还大，找不到。框大一点或取消「只在选区内查找」。"));
                return;
            }

            var region = area is { } selected ? TemplateSearchArea.ToFeatureRegion(selected, frame.Width, frame.Height) : null;
            search = () => TemplateSearchResults.Arrange(
                library.Matcher
                    .Find(frame, featureName, region, threshold)
                    .Select(box => new TemplateSearchHit(box.X, box.Y, box.Width, box.Height, box.Confidence)),
                0,
                0,
                maximum);
            templateLabel = $"特征 {featureName}";
            sizeHint = sizes.Length == 0
                ? "（这个特征没有模板）"
                : string.Create(CultureInfo.InvariantCulture, $"（模板按当前图片为 {sizes[0].Width}x{sizes[0].Height}）");
        }
        else
        {
            var template = _templateSource == TemplateSource.File ? _fileTemplate : _recentTemplate;
            if (template is not { } chosen)
            {
                SetMatchStatus(_templateSource == TemplateSource.File
                    ? "先点「选择图片…」选一张模板图片。"
                    : "先在「最近截图」列表里点一张截图。");
                return;
            }

            var crop = area ?? new AnnotationPixelRect(0, 0, frame.Width, frame.Height);
            var smallest = Math.Min(scales.MinimumScale, scales.MaximumScale);
            if (TemplateSearchArea.TemplateExceedsArea(
                    (int)Math.Round(chosen.Frame.Width * smallest),
                    (int)Math.Round(chosen.Frame.Height * smallest),
                    crop))
            {
                SetMatchStatus(string.Create(
                    CultureInfo.InvariantCulture,
                    $"模板 {chosen.Frame.Width}x{chosen.Frame.Height} 比查找范围 {crop.Width}x{crop.Height} 还大，找不到。换小一点的模板或取消「只在选区内查找」。"));
                return;
            }

            var templateFrame = chosen.Frame;
            var options = new TemplateMatchOptions(
                threshold ?? FeatureTemplateLibrary.ProgramDefaultThreshold,
                scales.MinimumScale,
                scales.MaximumScale,
                scales.ScaleStep,
                maximum);
            search = () =>
            {
                var searchFrame = area is null ? frame : frame.Crop(crop.X, crop.Y, crop.Width, crop.Height);
                return TemplateSearchResults.Arrange(
                    BgraTemplateMatcher
                        .FindMany(searchFrame, templateFrame, options)
                        .Select(match => new TemplateSearchHit(match.X, match.Y, match.Width, match.Height, match.Score, match.Scale)),
                    area is null ? 0 : crop.X,
                    area is null ? 0 : crop.Y,
                    maximum);
            };
            templateLabel = Path.GetFileName(chosen.Path);
            sizeHint = string.Create(CultureInfo.InvariantCulture, $"（模板 {templateFrame.Width}x{templateFrame.Height}）");
        }

        var version = _sourceVersion;
        SetSearching(true);
        SetMatchStatus(area is null ? $"正在查找 {templateLabel}…" : $"正在选区内查找 {templateLabel}…");
        try
        {
            var hits = await Task.Run(search);
            if (_closed || version != _sourceVersion)
            {
                return;
            }

            ShowMatchResults(hits, templateLabel, area, sizeHint);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetMatchStatus($"找图失败：{exception.Message}");
        }
        finally
        {
            if (!_closed)
            {
                SetSearching(false);
            }
        }
    }

    private void SetSearching(bool searching)
    {
        _isSearching = searching;
        UpdateFindButton();
    }

    private bool TryReadMatchOptions(
        out double? threshold,
        out int maximum,
        out TemplateMatchOptions scales,
        out string error)
    {
        threshold = null;
        maximum = TemplateSearchResults.DefaultMaximum;
        scales = TemplateMatchOptions.MultiScale(FeatureTemplateLibrary.ProgramDefaultThreshold);
        error = string.Empty;
        if (!string.IsNullOrWhiteSpace(MatchThresholdBox.Text))
        {
            if (!TryParseDouble(MatchThresholdBox.Text.Trim(), out var value) || value is < -1 or > 1)
            {
                error = "阈值要在 -1 到 1 之间（留空 = 程序默认 0.80）。";
                return false;
            }

            threshold = value;
        }

        if (!int.TryParse(MatchMaximumResultsBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out maximum)
            || maximum is < 1 or > 100)
        {
            error = "结果数要在 1 到 100 之间。";
            return false;
        }

        if (_templateSource == TemplateSource.Feature)
        {
            return true;
        }

        if (!TryParseDouble(MatchMinimumScaleBox.Text.Trim(), out var minimumScale)
            || !TryParseDouble(MatchMaximumScaleBox.Text.Trim(), out var maximumScale)
            || !TryParseDouble(MatchScaleStepBox.Text.Trim(), out var scaleStep)
            || minimumScale <= 0
            || maximumScale <= 0
            || scaleStep <= 0.001)
        {
            error = "缩放范围或步长不正确（例如 0.80 到 1.20，步长 0.05）。";
            return false;
        }

        scales = new TemplateMatchOptions(
            threshold ?? FeatureTemplateLibrary.ProgramDefaultThreshold,
            minimumScale,
            maximumScale,
            scaleStep,
            maximum);
        return true;
    }

    private static bool TryParseDouble(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
           || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private void ShowMatchResults(IReadOnlyList<TemplateSearchHit> hits, string templateLabel, AnnotationPixelRect? area, string sizeHint)
    {
        _matchHits = hits;
        DrawMatchResults();
        MatchResultList.ItemsSource = hits.Select((hit, position) => TemplateSearchResults.Describe(hit, position + 1)).ToArray();
        MatchResultList.Visibility = hits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var where = area is { } searched
            ? string.Create(CultureInfo.InvariantCulture, $"（只在选区 {searched.Width}x{searched.Height} 内）")
            : string.Empty;
        if (hits.Count == 0)
        {
            SetMatchStatus($"{templateLabel}{where}：没找到达到阈值的结果{sizeHint}。可以调低阈值再试。");
            return;
        }

        var best = hits[0];
        SetMatchStatus(string.Create(
            CultureInfo.InvariantCulture,
            $"{templateLabel}{where}：找到 {hits.Count} 个，最佳 ({best.X}, {best.Y}) {best.Width}x{best.Height} · 置信度 {best.Score:0.0000}。点结果可定位。"));
    }

    /// <summary>Best result in orange, the others in faint blue.</summary>
    private void DrawMatchResults()
    {
        MatchCandidatesCanvas.Children.Clear();
        FocusedMatchRectangle.Visibility = Visibility.Collapsed;
        if (_matchHits.Count == 0)
        {
            MatchRectangle.Visibility = Visibility.Collapsed;
            return;
        }

        var stroke = new SolidColorBrush(Color.FromArgb(200, 64, 196, 255));
        var fill = new SolidColorBrush(Color.FromArgb(22, 64, 196, 255));
        stroke.Freeze();
        fill.Freeze();
        foreach (var hit in _matchHits.Skip(1))
        {
            var rectangle = new Rectangle
            {
                Width = Math.Max(1, hit.Width),
                Height = Math.Max(1, hit.Height),
                Stroke = stroke,
                StrokeThickness = 1.5 / _zoom,
                Fill = fill,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rectangle, hit.X);
            Canvas.SetTop(rectangle, hit.Y);
            MatchCandidatesCanvas.Children.Add(rectangle);
        }

        var best = _matchHits[0];
        Canvas.SetLeft(MatchRectangle, best.X);
        Canvas.SetTop(MatchRectangle, best.Y);
        MatchRectangle.Width = Math.Max(1, best.Width);
        MatchRectangle.Height = Math.Max(1, best.Height);
        MatchRectangle.Visibility = Visibility.Visible;
    }

    private void MatchResultList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var position = MatchResultList.SelectedIndex;
        if (position < 0 || position >= _matchHits.Count)
        {
            FocusedMatchRectangle.Visibility = Visibility.Collapsed;
            return;
        }

        var hit = _matchHits[position];
        var pad = 4 / _zoom;
        Canvas.SetLeft(FocusedMatchRectangle, hit.X - pad);
        Canvas.SetTop(FocusedMatchRectangle, hit.Y - pad);
        FocusedMatchRectangle.Width = hit.Width + (2 * pad);
        FocusedMatchRectangle.Height = hit.Height + (2 * pad);
        FocusedMatchRectangle.Visibility = Visibility.Visible;
        var margin = 60 / _zoom;
        LargePreviewSurface.BringIntoView(new Rect(hit.X - margin, hit.Y - margin, hit.Width + (2 * margin), hit.Height + (2 * margin)));
        SetStatusBar(TemplateSearchResults.Describe(hit, position + 1));
    }

    private void ClearMatchResultsButton_Click(object sender, RoutedEventArgs e)
    {
        ClearMatchResults();
        SetMatchStatus("已清除找图结果。");
    }

    private void ClearMatchResults()
    {
        _matchHits = [];
        MatchCandidatesCanvas.Children.Clear();
        MatchRectangle.Visibility = Visibility.Collapsed;
        FocusedMatchRectangle.Visibility = Visibility.Collapsed;
        MatchResultList.ItemsSource = null;
        MatchResultList.Visibility = Visibility.Collapsed;
    }

    private void SetMatchStatus(string message)
    {
        MatchStatusText.Text = message;
        SetStatusBar(message);
    }
}
