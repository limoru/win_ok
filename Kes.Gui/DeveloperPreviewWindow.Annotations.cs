using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;
using Kes.Gui.DeveloperTools;
using Microsoft.Win32;

namespace Kes.Gui;

/// <summary>
/// Screenshot annotation (「截图标注」): image sources, region/point annotations, the annotation list,
/// saving (original.png + annotated.png + annotations.json) and 「复制给 AI」. The file format, geometry and
/// clipboard text live in Automation.Core.DeveloperTools so they are unit-tested.
/// </summary>
public partial class DeveloperPreviewWindow
{
    private enum AnnotationTool
    {
        Region,
        Point
    }

    private static readonly string AnnotationsRoot =
        ScreenshotAnnotationPaths.DefaultAnnotationsRoot(AppContext.BaseDirectory);

    private readonly ObservableCollection<ScreenshotAnnotationItemViewModel> _annotations = [];
    private AnnotationTool _tool = AnnotationTool.Region;
    private bool _isPlacingPoint;
    private (int X, int Y)? _pendingPoint;
    private ScreenshotAnnotationSource _source = new(ScreenshotAnnotationSourceKinds.Capture);
    private DecisionSnapshotView? _snapshot;
    private ScreenshotAnnotationDocument? _lastSaved;
    private string? _saveDirectory;
    private DateTimeOffset _createdAt = DateTimeOffset.Now;
    private bool _isDirty;
    private bool _suppressDirty;
    private bool _closeConfirmed;
    private bool _captureOutdated;
    private int _sourceVersion;

    private bool IsCaptureSource => _source.Kind == ScreenshotAnnotationSourceKinds.Capture;

    private bool HasSelection => !_selection.IsEmpty && _selection.Width >= 1 && _selection.Height >= 1;

    /// <summary>
    /// Asks before unsaved annotations are discarded. Returns false when the user cancels (or the
    /// requested save failed). The main window calls this from its Closing handler.
    /// </summary>
    public bool ConfirmCloseWithUnsavedAnnotations()
    {
        if (_closeConfirmed)
        {
            return true;
        }

        var confirmed = ConfirmDiscardUnsaved("关闭窗口");
        _closeConfirmed = confirmed;
        return confirmed;
    }

    private void InitializeAnnotations()
    {
        AnnotationList.ItemsSource = _annotations;
        RegionToolRadio.IsChecked = true;
        UpdateSourceUi();
        UpdateAnnotationDraftInfo();
        RedrawAnnotations();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!ConfirmCloseWithUnsavedAnnotations())
        {
            e.Cancel = true;
        }
    }

    // ---- image sources -------------------------------------------------------------------

    private void LoadInitialCapture()
    {
        if (_image is null
            && _viewModel.DeveloperPreviewImage is BitmapSource image
            && _viewModel.DeveloperFrameData is BgraFrame frame)
        {
            ApplySource(image, frame, new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.Capture), null, null, null);
        }
    }

    private void OnCaptureChanged()
    {
        if (_viewModel.DeveloperPreviewImage is not BitmapSource image
            || _viewModel.DeveloperFrameData is not BgraFrame frame
            || ReferenceEquals(frame, _frame))
        {
            return;
        }

        // Without annotations the window follows every new capture, as before. With annotations (or
        // another source) the picture stays put so the coordinates keep matching it.
        if (_image is null || (IsCaptureSource && _annotations.Count == 0 && !_isDirty))
        {
            ApplySource(image, frame, new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.Capture), null, null, null);
            ResizeWindowToContent();
            return;
        }

        _captureOutdated = true;
        UpdateSourceUi();
        SetAnnotationStatus("主界面有新截图。当前图片和标注保持不变；要换图请点「当前截图」。");
    }

    private void UseCaptureSourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.DeveloperPreviewImage is not BitmapSource image
            || _viewModel.DeveloperFrameData is not BgraFrame frame)
        {
            SetAnnotationStatus("主界面还没有截图：先在「开发测试」页点「截取当前目标」。");
            return;
        }

        if (IsCaptureSource && ReferenceEquals(frame, _frame))
        {
            SetAnnotationStatus("已经是主界面的当前截图。");
            return;
        }

        if (!ConfirmDiscardUnsaved("切换图片"))
        {
            return;
        }

        ApplySource(image, frame, new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.Capture), null, null, null);
        ResizeWindowToContent();
        SetAnnotationStatus("已切换到主界面的当前截图。");
    }

    private void OpenImageButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开图片",
            Filter = "PNG 图片|*.png|图片文件|*.png;*.jpg;*.jpeg;*.bmp|所有文件|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true || !ConfirmDiscardUnsaved("打开图片"))
        {
            return;
        }

        var path = Path.GetFullPath(dialog.FileName);
        if (!TryLoadImage(path, out var image, out var frame))
        {
            return;
        }

        ApplySource(image, frame, new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.File, path), null, null, null);
        ResizeWindowToContent();
        SetAnnotationStatus($"已打开图片 {Path.GetFileName(path)}（{frame.Width}x{frame.Height}）。");
    }

    private void OpenDecisionSnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择决策快照文件夹（含 metadata.json 和 original.png）"
        };
        SetInitialDirectory(
            dialog,
            ScreenshotAnnotationPaths.DefaultDecisionSnapshotsRoot(AppContext.BaseDirectory),
            ScreenshotAnnotationPaths.DiagnosticsDirectory(AppContext.BaseDirectory));
        if (dialog.ShowDialog(this) == true)
        {
            OpenFolder(dialog.FolderName, expectSnapshot: true);
        }
    }

    private void OpenAnnotationButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择标注文件夹（含 annotations.json 和 original.png）"
        };
        SetInitialDirectory(dialog, AnnotationsRoot, ScreenshotAnnotationPaths.DiagnosticsDirectory(AppContext.BaseDirectory));
        if (dialog.ShowDialog(this) == true)
        {
            OpenFolder(dialog.FolderName, expectSnapshot: false);
        }
    }

    private void OpenFolder(string directory, bool expectSnapshot)
    {
        var kind = ScreenshotAnnotationPaths.DetectFolder(directory);
        if (kind == ScreenshotAnnotationFolderKind.Unknown)
        {
            SetAnnotationStatus(expectSnapshot
                ? "这个文件夹不是决策快照：需要 metadata.json 和 original.png。"
                : "这个文件夹不是标注文件夹：需要 annotations.json 和 original.png（也可以选决策快照文件夹）。");
            return;
        }

        if (!ConfirmDiscardUnsaved("打开文件夹")
            || !TryLoadImage(Path.Combine(directory, ScreenshotAnnotationPaths.OriginalFileName), out var image, out var frame))
        {
            return;
        }

        if (kind == ScreenshotAnnotationFolderKind.DecisionSnapshot)
        {
            if (!DecisionSnapshotReader.TryLoad(directory, frame.Width, frame.Height, out var view, out var error))
            {
                SetAnnotationStatus(error);
                return;
            }

            var sizeWarning = view!.FrameWidth == frame.Width && view.FrameHeight == frame.Height
                ? string.Empty
                : $" 注意：metadata.json 记录的尺寸 {view.FrameWidth}x{view.FrameHeight} 与 original.png {frame.Width}x{frame.Height} 不同，程序区域已按相对坐标换算。";
            view = FitSnapshot(view, frame.Width, frame.Height);

            ScreenshotAnnotationDocument? existing = null;
            var userJson = Path.Combine(directory, ScreenshotAnnotationPaths.SnapshotJsonFileName);
            if (File.Exists(userJson))
            {
                if (!ScreenshotAnnotationJson.TryLoad(userJson, out existing, out error))
                {
                    SetAnnotationStatus(error);
                    return;
                }

                existing = existing!.FitTo(frame.Width, frame.Height);
            }

            var source = new ScreenshotAnnotationSource(
                ScreenshotAnnotationSourceKinds.DecisionSnapshot,
                directory,
                string.IsNullOrWhiteSpace(view.ReasonId) ? null : view.ReasonId,
                string.IsNullOrWhiteSpace(view.PageLabel) ? null : view.PageLabel);
            ApplySource(image, frame, source, view, existing is null ? null : existing with { Source = source }, directory);
            ResizeWindowToContent();
            SetAnnotationStatus(
                $"已打开决策快照：程序区域 {view.Regions.Count} 个、OCR 行 {view.OcrLines.Count} 行"
                + (existing is null ? "。" : $"，已载入之前的 {existing.Annotations.Count} 条标注。")
                + sizeWarning);
            return;
        }

        var jsonPath = Path.Combine(directory, ScreenshotAnnotationPaths.JsonFileName);
        if (!ScreenshotAnnotationJson.TryLoad(jsonPath, out var document, out var loadError))
        {
            SetAnnotationStatus(loadError);
            return;
        }

        document = document!.FitTo(frame.Width, frame.Height);
        // A reopened folder is its own source: kind "annotation" with the folder as path, so it is never
        // mistaken for the live capture (header, pointer sync, auto-follow). reasonId/pageLabel are kept.
        var reopenedSource = new ScreenshotAnnotationSource(
            ScreenshotAnnotationSourceKinds.Annotation,
            directory,
            document.Source.ReasonId,
            document.Source.PageLabel);
        ApplySource(image, frame, reopenedSource, null, document with { Source = reopenedSource }, directory);
        ResizeWindowToContent();
        SetAnnotationStatus($"已打开标注：{document.Annotations.Count} 条。保存会覆盖这个文件夹里的三个文件。");
    }

    private void ApplySource(
        BitmapSource image,
        BgraFrame frame,
        ScreenshotAnnotationSource source,
        DecisionSnapshotView? snapshot,
        ScreenshotAnnotationDocument? document,
        string? saveDirectory)
    {
        _sourceVersion++;
        _image = image;
        _frame = frame;
        LargePreviewImage.Source = image;
        _source = source;
        _snapshot = snapshot;
        _saveDirectory = saveDirectory;
        _captureOutdated = false;

        foreach (var item in _annotations)
        {
            item.PropertyChanged -= OnAnnotationItemChanged;
        }

        _annotations.Clear();
        foreach (var item in document?.Annotations ?? [])
        {
            AddItemViewModel(item);
        }

        _suppressDirty = true;
        try
        {
            AnnotationDocumentNoteBox.Text = document?.Note ?? string.Empty;
        }
        finally
        {
            _suppressDirty = false;
        }

        _createdAt = document is not null && document.CreatedAt != default ? document.CreatedAt : DateTimeOffset.Now;
        _lastSaved = document;
        _isDirty = false;
        _closeConfirmed = false;

        UpdateImageLayout();
        ClearSelection();
        ClearPendingPoint();
        PointerPixelText.Text = "--";
        PointerRelativeText.Text = "--";
        RedrawSnapshotOverlay();
        RedrawAnnotations();
        UpdateSourceUi();
    }

    private bool TryLoadImage(string path, out BitmapSource image, out BgraFrame frame)
    {
        try
        {
            (image, frame) = ScreenshotAnnotationRenderer.LoadImage(path);
            if (frame.Width > 0 && frame.Height > 0)
            {
                return true;
            }

            SetAnnotationStatus($"图片尺寸无效：{path}");
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or NotSupportedException
                                              or ArgumentException
                                              or InvalidOperationException
                                              or COMException
                                              or FileFormatException)
        {
            SetAnnotationStatus($"无法打开图片 {Path.GetFileName(path)}：{exception.Message}");
        }

        image = null!;
        frame = null!;
        return false;
    }

    private static DecisionSnapshotView FitSnapshot(DecisionSnapshotView view, int width, int height)
    {
        if (view.FrameWidth == width && view.FrameHeight == height)
        {
            return view;
        }

        return view with
        {
            FrameWidth = width,
            FrameHeight = height,
            Regions = view.Regions
                .Select(region =>
                {
                    var pixels = ScreenshotAnnotationGeometry.ToPixels(
                        view.RelativeOf(region),
                        ScreenshotAnnotationKind.Region,
                        width,
                        height);
                    return region with { Pixels = new DecisionSnapshotPixelRect(pixels.X, pixels.Y, pixels.Width, pixels.Height) };
                })
                .ToArray()
        };
    }

    private static void SetInitialDirectory(OpenFolderDialog dialog, params string[] candidates)
    {
        var existing = candidates.FirstOrDefault(Directory.Exists);
        if (existing is not null)
        {
            dialog.InitialDirectory = existing;
        }
    }

    private void SnapshotOverlayOption_Click(object sender, RoutedEventArgs e)
        => RedrawSnapshotOverlay();

    // ---- drawing a region or a point ----------------------------------------------------

    private void AnnotationTool_Checked(object sender, RoutedEventArgs e)
    {
        _tool = ReferenceEquals(sender, PointToolRadio) ? AnnotationTool.Point : AnnotationTool.Region;
        if (_tool == AnnotationTool.Region)
        {
            ClearPendingPoint();
        }

        UpdateAnnotationDraftInfo();
    }

    private void BeginPointPlacement(Point position)
    {
        _isPlacingPoint = true;
        SetPendingPoint(position);
        LargePreviewSurface.CaptureMouse();
    }

    private void EndPointPlacement(Point position)
    {
        SetPendingPoint(position);
        _isPlacingPoint = false;
        LargePreviewSurface.ReleaseMouseCapture();
        FocusAnnotationDraft();
    }

    private void SetPendingPoint(Point position)
    {
        if (!TryGetPixel(position, out var x, out var y))
        {
            return;
        }

        _pendingPoint = (x, y);
        Canvas.SetLeft(PendingPointMarker, x + 0.5);
        Canvas.SetTop(PendingPointMarker, y + 0.5);
        PendingPointMarker.Visibility = Visibility.Visible;
        UpdateAnnotationDraftInfo();
    }

    private void ClearPendingPoint()
    {
        _isPlacingPoint = false;
        _pendingPoint = null;
        PendingPointMarker.Visibility = Visibility.Collapsed;
        UpdateAnnotationDraftInfo();
    }

    /// <summary>Esc: cancels a point being placed or a finished-but-not-added selection/point.</summary>
    private bool CancelAnnotationDraft()
    {
        if (_isPlacingPoint)
        {
            LargePreviewSurface.ReleaseMouseCapture();
            ClearPendingPoint();
            return true;
        }

        if (!HasSelection && _pendingPoint is null)
        {
            return false;
        }

        ClearSelection();
        ClearPendingPoint();
        return true;
    }

    /// <summary>Pixel under the pointer (floor), clamped to the picture.</summary>
    private bool TryGetPixel(Point position, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            return false;
        }

        x = Math.Clamp((int)Math.Floor(position.X), 0, frame.Width - 1);
        y = Math.Clamp((int)Math.Floor(position.Y), 0, frame.Height - 1);
        return true;
    }

    private void UpdatePointerReadout(Point position)
    {
        if (!TryGetPixel(position, out var x, out var y))
        {
            PointerPixelText.Text = "--";
            PointerRelativeText.Text = "--";
            return;
        }

        var relative = ScreenshotAnnotationGeometry.ToRelative(new AnnotationPixelRect(x, y, 0, 0), _frame!.Width, _frame.Height);
        PointerPixelText.Text = string.Create(CultureInfo.InvariantCulture, $"{x}, {y}");
        PointerRelativeText.Text = string.Create(CultureInfo.InvariantCulture, $"{relative.X:0.0000}, {relative.Y:0.0000}");
    }

    /// <summary>Moves keyboard focus to the name box after drawing, unless it is scrolled out of view.</summary>
    private void FocusAnnotationDraft()
    {
        if (!AnnotationLabelBox.IsVisible)
        {
            return;
        }

        try
        {
            var bounds = AnnotationLabelBox
                .TransformToAncestor(SidebarScrollViewer)
                .TransformBounds(new Rect(AnnotationLabelBox.RenderSize));
            if (bounds.Top < 0 || bounds.Bottom > SidebarScrollViewer.ViewportHeight)
            {
                return;
            }
        }
        catch (InvalidOperationException)
        {
            return;
        }

        AnnotationLabelBox.Focus();
    }

    private void UpdateAnnotationDraftInfo()
    {
        if (AnnotationDraftInfoText is null)
        {
            return;
        }

        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            AnnotationDraftInfoText.Text = "还没有图片。";
            return;
        }

        if (_tool == AnnotationTool.Region)
        {
            AnnotationDraftInfoText.Text = TryGetSelection(out var rect)
                ? "将添加区域 " + DescribeDraft(ScreenshotAnnotationGeometry.CreateRegion(
                    0,
                    string.Empty,
                    string.Empty,
                    new AnnotationPixelRect(rect.X, rect.Y, rect.Width, rect.Height),
                    frame.Width,
                    frame.Height))
                : "先在图上拖出区域。";
            return;
        }

        AnnotationDraftInfoText.Text = _pendingPoint is { } point
            ? "将添加点 " + DescribeDraft(ScreenshotAnnotationGeometry.CreatePoint(0, string.Empty, string.Empty, point.X, point.Y, frame.Width, frame.Height))
            : "先在图上单击要标的位置。";
    }

    private static string DescribeDraft(ScreenshotAnnotationItem item)
        => $"{ScreenshotAnnotationText.FormatRelative(item)}  像素 {ScreenshotAnnotationText.FormatPixels(item)}";

    // ---- the annotation list ------------------------------------------------------------

    private void AnnotationDraftBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddAnnotation();
            e.Handled = true;
        }
    }

    private void AddAnnotationButton_Click(object sender, RoutedEventArgs e)
        => AddAnnotation();

    private void AddAnnotation()
    {
        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            SetAnnotationStatus("还没有图片。");
            return;
        }

        var label = AnnotationLabelBox.Text.Trim();
        if (label.Length == 0)
        {
            SetAnnotationStatus("请先填写名称（必填），例如“商店删卡按钮”。");
            AnnotationLabelBox.Focus();
            return;
        }

        var index = _annotations.Count + 1;
        ScreenshotAnnotationItem item;
        if (_tool == AnnotationTool.Region)
        {
            if (!TryGetSelection(out var rect))
            {
                SetAnnotationStatus("请先在图上拖出要标注的区域。");
                return;
            }

            item = ScreenshotAnnotationGeometry.CreateRegion(
                index,
                label,
                AnnotationNoteBox.Text,
                new AnnotationPixelRect(rect.X, rect.Y, rect.Width, rect.Height),
                frame.Width,
                frame.Height);
        }
        else
        {
            if (_pendingPoint is not { } point)
            {
                SetAnnotationStatus("请先在图上单击要标注的位置。");
                return;
            }

            item = ScreenshotAnnotationGeometry.CreatePoint(
                index,
                label,
                AnnotationNoteBox.Text,
                point.X,
                point.Y,
                frame.Width,
                frame.Height);
        }

        var viewModel = AddItemViewModel(item);
        AnnotationLabelBox.Clear();
        AnnotationNoteBox.Clear();
        if (_tool == AnnotationTool.Region)
        {
            ClearSelection();
        }
        else
        {
            ClearPendingPoint();
        }

        MarkDirty();
        AnnotationList.SelectedItem = viewModel;
        AnnotationList.ScrollIntoView(viewModel);
        RedrawAnnotations();
        SetAnnotationStatus($"已添加 #{item.Index} {item.Label}（{ScreenshotAnnotationText.KindLabel(item.Kind)} {ScreenshotAnnotationText.FormatRelative(item)}）。");
    }

    private ScreenshotAnnotationItemViewModel AddItemViewModel(ScreenshotAnnotationItem item)
    {
        var viewModel = new ScreenshotAnnotationItemViewModel(item);
        viewModel.PropertyChanged += OnAnnotationItemChanged;
        _annotations.Add(viewModel);
        return viewModel;
    }

    private void OnAnnotationItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        MarkDirty();
        RedrawAnnotations();
    }

    private void AnnotationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = AnnotationList.SelectedItem as ScreenshotAnnotationItemViewModel;
        SelectedAnnotationPanel.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        DeleteAnnotationButton.IsEnabled = selected is not null;
        RedrawAnnotations();
        if (selected is not null)
        {
            var pixels = selected.Item.Pixels;
            const int margin = 40;
            LargePreviewSurface.BringIntoView(new Rect(
                pixels.X - margin,
                pixels.Y - margin,
                pixels.Width + (2 * margin),
                pixels.Height + (2 * margin)));
        }
    }

    private void DeleteAnnotationButton_Click(object sender, RoutedEventArgs e)
        => DeleteSelectedAnnotation();

    private void DeleteSelectedAnnotation()
    {
        if (AnnotationList.SelectedItem is not ScreenshotAnnotationItemViewModel selected)
        {
            return;
        }

        var position = _annotations.IndexOf(selected);
        selected.PropertyChanged -= OnAnnotationItemChanged;
        _annotations.Remove(selected);
        RenumberAnnotations();
        MarkDirty();
        if (_annotations.Count > 0)
        {
            AnnotationList.SelectedIndex = Math.Clamp(position, 0, _annotations.Count - 1);
        }

        RedrawAnnotations();
        SetAnnotationStatus($"已删除「{selected.Label}」，其余标注已重新编号。");
    }

    private void ClearAnnotationsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_annotations.Count == 0)
        {
            SetAnnotationStatus("列表已经是空的。");
            return;
        }

        var answer = MessageBox.Show(
            this,
            $"确定清空全部 {_annotations.Count} 条标注吗？（保存前可以重新打开文件夹恢复）",
            "截图标注",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        foreach (var item in _annotations)
        {
            item.PropertyChanged -= OnAnnotationItemChanged;
        }

        _annotations.Clear();
        MarkDirty();
        RedrawAnnotations();
        SetAnnotationStatus("已清空全部标注。");
    }

    private void RenumberAnnotations()
    {
        for (var position = 0; position < _annotations.Count; position++)
        {
            _annotations[position].SetIndex(position + 1);
        }
    }

    private void AnnotationDocumentNoteBox_TextChanged(object sender, TextChangedEventArgs e)
        => MarkDirty();

    private async void RecognizeAnnotationsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_frame is not { Width: > 0, Height: > 0 } frame || _annotations.Count == 0)
        {
            SetAnnotationStatus("还没有标注可识别。");
            return;
        }

        if (_snapshot is { OcrLines.Count: > 0 } snapshot && UseSnapshotOcrCheckBox.IsChecked == true)
        {
            var filled = 0;
            foreach (var item in _annotations)
            {
                item.OcrText = ScreenshotAnnotationOcr.TextFor(item.Item, snapshot.OcrLines, frame.Width, frame.Height);
                filled += item.HasOcrText ? 1 : 0;
            }

            SetAnnotationStatus($"已用快照里的 OCR 行填入文字：{filled}/{_annotations.Count} 条有文字。");
            return;
        }

        var ocrEngine = _ocrEngine;
        if (ocrEngine is null)
        {
            SetAnnotationStatus("PP-OCRv5 模型尚未加载。");
            return;
        }

        var version = _sourceVersion;
        var targets = _annotations.ToArray();
        var scale = Math.Max(1, frame.Width / 1600d);
        RecognizeAnnotationsButton.IsEnabled = false;
        try
        {
            var filled = 0;
            for (var position = 0; position < targets.Length; position++)
            {
                SetAnnotationStatus($"正在识别标注文字 {position + 1}/{targets.Length}…");
                var item = targets[position].Item;
                var crop = item.IsPoint
                    ? ScreenshotAnnotationGeometry.ClampRegionPixels(
                        item.Pixels.X - (int)(200 * scale),
                        item.Pixels.Y - (int)(60 * scale),
                        (int)(400 * scale),
                        (int)(120 * scale),
                        frame.Width,
                        frame.Height)
                    : item.Pixels;
                var result = await Task.Run(() => ocrEngine.Recognize(frame.Crop(crop.X, crop.Y, crop.Width, crop.Height)));
                if (_closed || version != _sourceVersion)
                {
                    return;
                }

                var lines = result.Lines
                    .Select(line => line with
                    {
                        Region = line.Region with { X = line.Region.X + crop.X, Y = line.Region.Y + crop.Y }
                    })
                    .ToArray();
                targets[position].OcrText = ScreenshotAnnotationOcr.TextFor(item, lines, frame.Width, frame.Height);
                filled += targets[position].HasOcrText ? 1 : 0;
            }

            SetAnnotationStatus($"识别完成：{filled}/{targets.Length} 条标注有文字（点标注取包含该点的文本行）。");
        }
        catch (Exception exception)
        {
            SetAnnotationStatus($"识别标注文字失败：{exception.Message}");
        }
        finally
        {
            if (!_closed)
            {
                RecognizeAnnotationsButton.IsEnabled = true;
            }
        }
    }

    // ---- saving and copying -------------------------------------------------------------

    private void SaveAnnotationsButton_Click(object sender, RoutedEventArgs e)
        => SaveAnnotations();

    private bool SaveAnnotations()
    {
        if (_image is null || _frame is not { Width: > 0, Height: > 0 } frame)
        {
            SetAnnotationStatus("还没有图片，无法保存。");
            return false;
        }

        var note = AnnotationDocumentNoteBox.Text.Trim();
        if (_annotations.Count == 0 && note.Length == 0 && _lastSaved is null)
        {
            // Nothing to write. A previously saved/loaded document may be saved empty (all annotations deleted).
            SetAnnotationStatus("还没有标注：先添加至少一个标注（或写整体说明）再保存。");
            return false;
        }

        try
        {
            var target = ScreenshotAnnotationPaths.ResolveSaveTarget(
                _source,
                _saveDirectory,
                AnnotationsRoot,
                DateTime.Now,
                _annotations.FirstOrDefault()?.Label);
            Directory.CreateDirectory(target.Directory);
            var document = new ScreenshotAnnotationDocument(
                ScreenshotAnnotationDocument.CurrentSchemaVersion,
                _createdAt,
                DateTimeOffset.Now,
                _source,
                frame.Width,
                frame.Height,
                target.Images,
                note,
                ScreenshotAnnotationDocument.Renumber(_annotations.Select(item => item.Item with
                {
                    Label = item.Item.Label.Trim(),
                    Note = item.Item.Note.Trim()
                })));

            if (target.OriginalFileName is { } originalFileName)
            {
                ScreenshotAnnotationRenderer.SavePng(_image, Path.Combine(target.Directory, originalFileName));
            }

            ScreenshotAnnotationRenderer.SavePng(
                ScreenshotAnnotationRenderer.RenderAnnotated(_image, document),
                Path.Combine(target.Directory, target.AnnotatedFileName));
            ScreenshotAnnotationJson.Save(Path.Combine(target.Directory, target.JsonFileName), document);

            _saveDirectory = target.Directory;
            _lastSaved = document;
            _isDirty = false;
            UpdateSourceUi();
            RedrawAnnotations();
            SetAnnotationStatus($"已保存 {document.Annotations.Count} 条标注：{Path.Combine(target.Directory, target.JsonFileName)}");
            return true;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or ArgumentException
                                              or NotSupportedException
                                              or InvalidOperationException)
        {
            SetAnnotationStatus($"保存失败：{exception.Message}");
            return false;
        }
    }

    private void CopyAnnotationsForAiButton_Click(object sender, RoutedEventArgs e)
    {
        if ((_isDirty || _lastSaved is null || _saveDirectory is null) && !SaveAnnotations())
        {
            return;
        }

        var text = ScreenshotAnnotationText.BuildClipboardText(_lastSaved!, _saveDirectory!);
        try
        {
            Clipboard.SetText(text);
            SetAnnotationStatus($"已复制给 AI（{_lastSaved!.Annotations.Count} 条标注），直接粘贴到对话里即可。");
        }
        catch (ExternalException exception)
        {
            SetAnnotationStatus($"复制失败（剪贴板被占用），请重试：{exception.Message}");
        }
    }

    private void OpenAnnotationFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saveDirectory is null || !Directory.Exists(_saveDirectory))
        {
            SetAnnotationStatus("还没有保存位置。");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_saveDirectory) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            SetAnnotationStatus($"无法打开文件夹：{exception.Message}");
        }
    }

    // ---- keyboard, dirty state, redraw --------------------------------------------------

    /// <summary>Ctrl+S saves anywhere; Delete removes the selected annotation unless a text box has focus.</summary>
    private bool HandleAnnotationShortcut(KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SaveAnnotations();
            return true;
        }

        if (e.Key == Key.Delete
            && Keyboard.FocusedElement is not TextBox
            && AnnotationList.SelectedItem is ScreenshotAnnotationItemViewModel)
        {
            DeleteSelectedAnnotation();
            return true;
        }

        return false;
    }

    private bool ConfirmDiscardUnsaved(string action)
    {
        // A fresh picture with nothing added has nothing to lose.
        var nothingToLose = _annotations.Count == 0
                            && string.IsNullOrWhiteSpace(AnnotationDocumentNoteBox.Text)
                            && _lastSaved is null;
        if (!_isDirty || nothingToLose)
        {
            return true;
        }

        var answer = MessageBox.Show(
            this,
            $"当前标注还没有保存。{action}前要先保存吗？\n\n是：保存后继续\n否：放弃这些修改\n取消：留在这里",
            "截图标注",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);
        return answer switch
        {
            MessageBoxResult.Yes => SaveAnnotations(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private void MarkDirty()
    {
        if (_suppressDirty)
        {
            return;
        }

        _isDirty = true;
        _closeConfirmed = false;
        UpdateListTitle();
    }

    private void RedrawAnnotations()
    {
        UpdateListTitle();
        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            AnnotationOverlayImage.Source = null;
            return;
        }

        var highlight = (AnnotationList.SelectedItem as ScreenshotAnnotationItemViewModel)?.Index;
        AnnotationOverlayImage.Source = ScreenshotAnnotationRenderer.CreateAnnotationOverlay(
            _annotations.Select(item => item.Item).ToArray(),
            frame.Width,
            frame.Height,
            highlight,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    private void RedrawSnapshotOverlay()
    {
        if (_snapshot is null || _frame is not { Width: > 0, Height: > 0 } frame)
        {
            SnapshotOverlayImage.Source = null;
            return;
        }

        SnapshotOverlayImage.Source = ScreenshotAnnotationRenderer.CreateSnapshotOverlay(
            _snapshot,
            ShowSnapshotRegionsCheckBox.IsChecked == true,
            ShowSnapshotOcrCheckBox.IsChecked == true,
            frame.Width,
            frame.Height,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    private void UpdateListTitle()
        => AnnotationListTitleText.Text = $"标注列表（{_annotations.Count}）" + (_isDirty ? " · 未保存" : string.Empty);

    private void UpdateSourceUi()
    {
        var sourceLabel = ScreenshotAnnotationText.SourceLabel(_source);
        var lines = new List<string> { $"来源：{sourceLabel}" };
        if (_frame is { } frame)
        {
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"尺寸：{frame.Width}x{frame.Height}"));
        }

        if (_saveDirectory is not null)
        {
            lines.Add($"保存到：{_saveDirectory}");
        }

        if (_captureOutdated)
        {
            lines.Add("主界面有新截图，点「当前截图」切换。");
        }

        AnnotationSourceText.Text = string.Join(Environment.NewLine, lines);

        var capture = IsCaptureSource;
        HeaderTargetText.Visibility = capture ? Visibility.Visible : Visibility.Collapsed;
        HeaderSourceText.Visibility = capture ? Visibility.Collapsed : Visibility.Visible;
        HeaderSourceText.Text = sourceLabel;
        HeaderFrameInfoText.Visibility = capture ? Visibility.Visible : Visibility.Collapsed;
        HeaderImageInfoText.Visibility = capture ? Visibility.Collapsed : Visibility.Visible;
        HeaderImageInfoText.Text = _frame is { } current
            ? string.Create(CultureInfo.InvariantCulture, $"{current.Width} x {current.Height}")
            : "--";

        SnapshotOptionsPanel.Visibility = _snapshot is null ? Visibility.Collapsed : Visibility.Visible;
        UseSnapshotOcrCheckBox.Visibility = _snapshot is { OcrLines.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        OpenAnnotationFolderButton.IsEnabled = _saveDirectory is not null;
    }

    private void SetAnnotationStatus(string message)
        => AnnotationStatusText.Text = message;
}
