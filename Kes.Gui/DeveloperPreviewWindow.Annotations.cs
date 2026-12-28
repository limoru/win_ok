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
using Rectangle = System.Windows.Shapes.Rectangle;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;
using Kes.Gui.DeveloperTools;
using Microsoft.Win32;

namespace Kes.Gui;

/// <summary>
/// Screenshot annotation (「截图标注」): image sources, region/point annotations, the name box that opens on
/// the image after drawing, the annotation list, 「截图」 (crop to PNG on request), saving
/// (original.png + annotated.png + annotations.json) and 「复制给 AI」. The file format, geometry, default
/// names and clipboard text live in Automation.Core.DeveloperTools so they are unit-tested.
/// </summary>
public partial class DeveloperPreviewWindow
{
    private enum AnnotationTool
    {
        Region,
        Point
    }

    private enum EditorMode
    {
        Closed,
        NewRegion,
        NewPoint,
        Edit
    }

    private static readonly string AnnotationsRoot =
        ScreenshotAnnotationPaths.DefaultAnnotationsRoot(AppContext.BaseDirectory);

    private static readonly string TemplatesRoot =
        ScreenshotAnnotationPaths.DefaultTemplatesRoot(AppContext.BaseDirectory);

    private readonly ObservableCollection<ScreenshotAnnotationItemViewModel> _annotations = [];
    private AnnotationTool _tool = AnnotationTool.Region;
    private (int X, int Y)? _pendingPoint;
    private EditorMode _editorMode;
    private ScreenshotAnnotationItemViewModel? _editorItem;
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

    private bool IsEditorOpen => _editorMode != EditorMode.Closed;

    private ScreenshotAnnotationItemViewModel? SelectedAnnotation
        => AnnotationList.SelectedItem as ScreenshotAnnotationItemViewModel;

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
        if (_image is null || (IsCaptureSource && _annotations.Count == 0 && !_isDirty && !IsEditorOpen))
        {
            ApplySource(image, frame, new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.Capture), null, null, null);
            ResizeWindowToContent();
            return;
        }

        _captureOutdated = true;
        UpdateSourceUi();
        SetAnnotationStatus("主界面有新截图。当前图片和标注保持不变；要换图请在「图片来源」点「当前截图」。");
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
        CancelDrag();
        CloseEditor();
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
        ClearMatchResults();
        OcrBoxCanvas.Children.Clear();
        PointerPixelText.Text = "--";
        PointerRelativeText.Text = "--";
        RedrawSnapshotOverlay();
        RedrawAnnotations();
        UpdateSourceUi();
        RequestFitZoom();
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
        catch (Exception exception) when (IsImageFileException(exception))
        {
            SetAnnotationStatus($"无法打开图片 {Path.GetFileName(path)}：{exception.Message}");
        }

        image = null!;
        frame = null!;
        return false;
    }

    private static bool IsImageFileException(Exception exception)
        => exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException
            or InvalidOperationException
            or COMException
            or FileFormatException;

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
        var tool = ReferenceEquals(sender, PointToolRadio) ? AnnotationTool.Point : AnnotationTool.Region;
        if (tool == _tool && _uiReady)
        {
            return;
        }

        _tool = tool;
        if (_editorMode is EditorMode.NewRegion or EditorMode.NewPoint)
        {
            CancelEditor();
        }

        ClearPendingPoint();
        ClearSelection();
        AnnotationToolHintText.Text = _tool == AnnotationTool.Region
            ? "在图上拖出区域，松开后直接在旁边输入名称，回车添加。单击已有标注选中，双击修改，拖动移动，拖角改大小。"
            : "在图上单击要标的位置（按住可拖动微调），松开后在旁边输入名称，回车添加。单击已有的点选中，拖动移动。";
        if (_uiReady)
        {
            SetStatusBar(_tool == AnnotationTool.Region ? "工具：框选区域（R）" : "工具：标点（P）");
        }
    }

    private void BeginPointPlacement(Point position)
    {
        _drag = DragMode.PlacingPoint;
        _dragStarted = true;
        SetPendingPoint(position);
        LargePreviewSurface.CaptureMouse();
    }

    private void EndPointPlacement(Point position)
    {
        SetPendingPoint(position);
        if (_pendingPoint is not null)
        {
            OpenEditorForDraft();
        }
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
        if (IsEditorOpen)
        {
            EditorGeometryText.Text = DescribeEditorArea();
        }
    }

    private void ClearPendingPoint()
    {
        _pendingPoint = null;
        PendingPointMarker.Visibility = Visibility.Collapsed;
    }

    /// <summary>Esc: removes a drawn but not added selection or point.</summary>
    private bool CancelAnnotationDraft()
    {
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

    // ---- the name box on the image ------------------------------------------------------

    /// <summary>Opens the name box next to the region or point just drawn; Enter adds it, Esc drops it.</summary>
    private void OpenEditorForDraft()
    {
        if (_frame is not { Width: > 0, Height: > 0 })
        {
            return;
        }

        var kind = _tool == AnnotationTool.Point ? ScreenshotAnnotationKind.Point : ScreenshotAnnotationKind.Region;
        if (kind == ScreenshotAnnotationKind.Region ? !HasSelection : _pendingPoint is null)
        {
            return;
        }

        _editorMode = kind == ScreenshotAnnotationKind.Region ? EditorMode.NewRegion : EditorMode.NewPoint;
        _editorItem = null;
        var automatic = ScreenshotAnnotationNaming.NextAutoLabel(kind, _annotations.Select(item => item.Item));
        EditorTitleText.Text = kind == ScreenshotAnnotationKind.Region ? "新标注 · 区域" : "新标注 · 点";
        EditorLabelBox.Text = string.Empty;
        EditorLabelBox.Tag = $"名称，留空回车 = 「{automatic}」";
        EditorNoteBox.Text = string.Empty;
        EditorCommitButton.Content = "添加（Enter）";
        ShowEditor();
    }

    /// <summary>Opens the name box for an existing annotation (double-click or 「修改」).</summary>
    private void OpenEditorForAnnotation(ScreenshotAnnotationItemViewModel item)
    {
        CancelEditor();
        _editorMode = EditorMode.Edit;
        _editorItem = item;
        EditorTitleText.Text = $"修改 #{item.Index} · {ScreenshotAnnotationText.KindLabel(item.Item.Kind)}";
        EditorLabelBox.Text = item.Label;
        EditorLabelBox.Tag = $"名称，留空 = 「{AutomaticLabelFor(item)}」";
        EditorNoteBox.Text = item.Note;
        EditorCommitButton.Content = "保存（Enter）";
        BringAnnotationIntoView(item);
        ShowEditor();
    }

    private void ShowEditor()
    {
        EditorGeometryText.Text = DescribeEditorArea();
        EditorStatusText.Text = string.Empty;
        EditorStatusText.Visibility = Visibility.Collapsed;
        AnnotationEditorPopup.Visibility = Visibility.Visible;
        PositionEditor();
        // Again after layout: scrolling an edited annotation into view moves it.
        AfterLayout(PositionEditor);
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Input,
            () =>
            {
                if (!IsEditorOpen)
                {
                    return;
                }

                EditorLabelBox.Focus();
                Keyboard.Focus(EditorLabelBox);
                EditorLabelBox.SelectAll();
            });
    }

    /// <summary>Keeps the name box next to its selection/annotation and inside the visible image area.</summary>
    private void PositionEditor()
    {
        if (!IsEditorOpen || !TryGetEditorAnchor(out var anchorImage, out var isPoint))
        {
            return;
        }

        var anchor = PreviewZoom.ImageRectToView(anchorImage, _zoom, ContentOrigin, ScrollOffset);
        if (isPoint)
        {
            // Clear the point marker (radius ~20 screen pixels with its cross).
            anchor = new PreviewRect(anchor.X - 20, anchor.Y - 20, 40, 40);
        }

        AnnotationEditorPopup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = AnnotationEditorPopup.DesiredSize;
        var viewportWidth = PreviewScrollViewer.ViewportWidth > 0 ? PreviewScrollViewer.ViewportWidth : PreviewScrollViewer.ActualWidth;
        var viewportHeight = PreviewScrollViewer.ViewportHeight > 0 ? PreviewScrollViewer.ViewportHeight : PreviewScrollViewer.ActualHeight;
        var placement = PreviewPopupLayout.Place(anchor, size.Width, size.Height, viewportWidth, viewportHeight);
        Canvas.SetLeft(AnnotationEditorPopup, Math.Round(placement.X));
        Canvas.SetTop(AnnotationEditorPopup, Math.Round(placement.Y));
    }

    private bool TryGetEditorAnchor(out PreviewRect anchor, out bool isPoint)
    {
        anchor = default;
        isPoint = false;
        switch (_editorMode)
        {
            case EditorMode.NewRegion when HasSelection:
                anchor = new PreviewRect(_selection.X, _selection.Y, _selection.Width, _selection.Height);
                return true;
            case EditorMode.NewPoint when _pendingPoint is { } point:
                anchor = new PreviewRect(point.X + 0.5, point.Y + 0.5, 0, 0);
                isPoint = true;
                return true;
            case EditorMode.Edit when _editorItem is { } item:
                isPoint = item.Item.IsPoint;
                anchor = isPoint
                    ? new PreviewRect(item.Item.Pixels.X + 0.5, item.Item.Pixels.Y + 0.5, 0, 0)
                    : new PreviewRect(item.Item.Pixels.X, item.Item.Pixels.Y, item.Item.Pixels.Width, item.Item.Pixels.Height);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Pixel area the name box is about (what 「截图」 crops).</summary>
    private bool TryGetEditorArea(out AnnotationPixelRect area, out string defaultLabel)
    {
        area = default;
        defaultLabel = string.Empty;
        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            return false;
        }

        switch (_editorMode)
        {
            case EditorMode.NewRegion when TryGetSelection(out var rect):
                area = new AnnotationPixelRect(rect.X, rect.Y, rect.Width, rect.Height);
                defaultLabel = ScreenshotAnnotationNaming.NextAutoLabel(ScreenshotAnnotationKind.Region, _annotations.Select(item => item.Item));
                return true;
            case EditorMode.NewPoint when _pendingPoint is { } point:
                area = ScreenshotAnnotationGeometry.CaptureArea(
                    ScreenshotAnnotationGeometry.CreatePoint(0, string.Empty, string.Empty, point.X, point.Y, frame.Width, frame.Height),
                    frame.Width,
                    frame.Height);
                defaultLabel = ScreenshotAnnotationNaming.NextAutoLabel(ScreenshotAnnotationKind.Point, _annotations.Select(item => item.Item));
                return true;
            case EditorMode.Edit when _editorItem is { } item:
                area = ScreenshotAnnotationGeometry.CaptureArea(item.Item, frame.Width, frame.Height);
                defaultLabel = item.Label;
                return true;
            default:
                return false;
        }
    }

    private string DescribeEditorArea()
    {
        switch (_editorMode)
        {
            case EditorMode.NewRegion when TryGetSelection(out var rect):
                return string.Create(CultureInfo.InvariantCulture, $"x={rect.X} y={rect.Y} w={rect.Width} h={rect.Height}");
            case EditorMode.NewPoint when _pendingPoint is { } point:
                return string.Create(CultureInfo.InvariantCulture, $"({point.X}, {point.Y})");
            case EditorMode.Edit when _editorItem is { } item:
                return ScreenshotAnnotationText.FormatPixels(item.Item);
            default:
                return string.Empty;
        }
    }

    private string AutomaticLabelFor(ScreenshotAnnotationItemViewModel item)
        => ScreenshotAnnotationNaming.NextAutoLabel(
            item.Item.Kind,
            _annotations.Where(other => !ReferenceEquals(other, item)).Select(other => other.Item));

    private void AnnotationEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            CommitEditor();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelEditor();
            e.Handled = true;
        }
    }

    private void EditorCommitButton_Click(object sender, RoutedEventArgs e)
        => CommitEditor();

    private void EditorCancelButton_Click(object sender, RoutedEventArgs e)
        => CancelEditor();

    private void EditorCaptureButton_Click(object sender, RoutedEventArgs e)
        => CaptureEditorArea(saveAs: false);

    private void EditorCaptureAsButton_Click(object sender, RoutedEventArgs e)
        => CaptureEditorArea(saveAs: true);

    private void CaptureEditorArea(bool saveAs)
    {
        if (!TryGetEditorArea(out var area, out var defaultLabel))
        {
            return;
        }

        var typed = EditorLabelBox.Text.Trim();
        if (SaveCapture(area, typed.Length > 0 ? typed : defaultLabel, saveAs) is { } path)
        {
            EditorStatusText.Text = $"已截图：{path}";
            EditorStatusText.Visibility = Visibility.Visible;
            PositionEditor();
        }
    }

    private void CommitEditor()
    {
        switch (_editorMode)
        {
            case EditorMode.NewRegion:
            case EditorMode.NewPoint:
                if (AddAnnotation(EditorLabelBox.Text, EditorNoteBox.Text))
                {
                    CloseEditor();
                }

                break;
            case EditorMode.Edit when _editorItem is { } item:
                var label = string.IsNullOrWhiteSpace(EditorLabelBox.Text) ? AutomaticLabelFor(item) : EditorLabelBox.Text.Trim();
                item.Label = label;
                item.Note = EditorNoteBox.Text.Trim();
                SetAnnotationStatus($"已修改 #{item.Index} {item.Label}。");
                CloseEditor();
                break;
        }
    }

    /// <summary>Closes the name box; a new region/point that was not added is removed from the image.</summary>
    private void CancelEditor()
    {
        if (!IsEditorOpen)
        {
            return;
        }

        var mode = _editorMode;
        CloseEditor();
        if (mode is EditorMode.NewRegion or EditorMode.NewPoint)
        {
            ClearSelection();
            ClearPendingPoint();
        }
    }

    private void CloseEditor()
    {
        var hadFocus = AnnotationEditorPopup.IsKeyboardFocusWithin;
        _editorMode = EditorMode.Closed;
        _editorItem = null;
        AnnotationEditorPopup.Visibility = Visibility.Collapsed;
        if (hadFocus)
        {
            PreviewScrollViewer.Focus();
        }
    }

    // ---- the annotation list ------------------------------------------------------------

    /// <summary>Adds the drawn region/point; an empty name becomes 「区域 N」/「点 N」.</summary>
    private bool AddAnnotation(string typedLabel, string note)
    {
        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            SetAnnotationStatus("还没有图片。");
            return false;
        }

        var index = _annotations.Count + 1;
        var existing = _annotations.Select(item => item.Item).ToArray();
        ScreenshotAnnotationItem item;
        if (_editorMode == EditorMode.NewRegion)
        {
            if (!TryGetSelection(out var rect))
            {
                SetAnnotationStatus("请先在图上拖出要标注的区域。");
                return false;
            }

            item = ScreenshotAnnotationGeometry.CreateRegion(
                index,
                ScreenshotAnnotationNaming.ResolveLabel(typedLabel, ScreenshotAnnotationKind.Region, existing),
                note,
                new AnnotationPixelRect(rect.X, rect.Y, rect.Width, rect.Height),
                frame.Width,
                frame.Height);
        }
        else
        {
            if (_pendingPoint is not { } point)
            {
                SetAnnotationStatus("请先在图上单击要标注的位置。");
                return false;
            }

            item = ScreenshotAnnotationGeometry.CreatePoint(
                index,
                ScreenshotAnnotationNaming.ResolveLabel(typedLabel, ScreenshotAnnotationKind.Point, existing),
                note,
                point.X,
                point.Y,
                frame.Width,
                frame.Height);
        }

        var viewModel = AddItemViewModel(item);
        ClearSelection();
        ClearPendingPoint();
        MarkDirty();
        // Not selected on purpose: a selected annotation moves when dragged, so the next region could not
        // start inside the one just added. A click on it selects it.
        AnnotationList.SelectedItem = null;
        AnnotationList.ScrollIntoView(viewModel);
        RedrawAnnotations();
        SetAnnotationStatus($"已添加 #{item.Index} {item.Label}（{ScreenshotAnnotationText.KindLabel(item.Kind)} {ScreenshotAnnotationText.FormatRelative(item)}）。");
        return true;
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
        if (IsEditorOpen && ReferenceEquals(sender, _editorItem))
        {
            EditorGeometryText.Text = DescribeEditorArea();
            PositionEditor();
        }
    }

    private void AnnotationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = SelectedAnnotation;
        EditAnnotationButton.IsEnabled = selected is not null;
        CaptureAnnotationButton.IsEnabled = selected is not null;
        CaptureAnnotationAsButton.IsEnabled = selected is not null;
        DeleteAnnotationButton.IsEnabled = selected is not null;
        if (_editorMode == EditorMode.Edit && !ReferenceEquals(selected, _editorItem))
        {
            CloseEditor();
        }

        RedrawAnnotations();
        UpdateWorkingAreaUi();
        if (selected is not null && _drag == DragMode.None)
        {
            BringAnnotationIntoView(selected);
        }
    }

    private void BringAnnotationIntoView(ScreenshotAnnotationItemViewModel item)
    {
        var pixels = item.Item.Pixels;
        var margin = 40 / _zoom;
        LargePreviewSurface.BringIntoView(new Rect(
            pixels.X - margin,
            pixels.Y - margin,
            pixels.Width + (2 * margin),
            pixels.Height + (2 * margin)));
    }

    private void AnnotationList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedAnnotation is { } selected && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(AnnotationList, source) is ListBoxItem)
        {
            OpenEditorForAnnotation(selected);
            e.Handled = true;
        }
    }

    private void EditAnnotationButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedAnnotation is { } selected)
        {
            OpenEditorForAnnotation(selected);
        }
    }

    private void CaptureAnnotationButton_Click(object sender, RoutedEventArgs e)
        => CaptureSelectedAnnotation(saveAs: false);

    private void CaptureAnnotationAsButton_Click(object sender, RoutedEventArgs e)
        => CaptureSelectedAnnotation(saveAs: true);

    private void CaptureSelectedAnnotation(bool saveAs)
    {
        if (SelectedAnnotation is not { } selected || _frame is not { Width: > 0, Height: > 0 } frame)
        {
            SetAnnotationStatus("先在列表里选中一个标注。");
            return;
        }

        SaveCapture(ScreenshotAnnotationGeometry.CaptureArea(selected.Item, frame.Width, frame.Height), selected.Label, saveAs);
    }

    private void DeleteAnnotationButton_Click(object sender, RoutedEventArgs e)
        => DeleteSelectedAnnotation();

    private void DeleteSelectedAnnotation()
    {
        if (SelectedAnnotation is not { } selected)
        {
            return;
        }

        if (ReferenceEquals(_editorItem, selected))
        {
            CloseEditor();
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

        CloseEditor();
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
        RecognizeAnnotationsButton.IsEnabled = false;
        try
        {
            var filled = 0;
            for (var position = 0; position < targets.Length; position++)
            {
                SetAnnotationStatus($"正在识别标注文字 {position + 1}/{targets.Length}…");
                var item = targets[position].Item;
                // Regions: the region itself; points: a 400x120 box around the point (same box as 「截图」).
                var crop = ScreenshotAnnotationGeometry.CaptureArea(item, frame.Width, frame.Height);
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

    // ---- 「截图」: crop to PNG only when asked ------------------------------------------

    /// <summary>
    /// Crops <paramref name="area"/> of the original picture to PNG: into diagnostics\templates as
    /// <c>&lt;名称&gt;-yyyyMMdd-HHmmss.png</c>, or wherever the user picks with 「另存为…」. Returns the path.
    /// </summary>
    private string? SaveCapture(AnnotationPixelRect area, string? label, bool saveAs)
    {
        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            SetAnnotationStatus("还没有图片。");
            return null;
        }

        var crop = ScreenshotAnnotationGeometry.ClampRegionPixels(area.X, area.Y, area.Width, area.Height, frame.Width, frame.Height);
        var fileName = ScreenshotAnnotationPaths.CreateTemplateFileName(DateTime.Now, label);
        try
        {
            string path;
            if (saveAs)
            {
                var dialog = new SaveFileDialog
                {
                    Title = "截图另存为",
                    Filter = "PNG 图片|*.png",
                    DefaultExt = ".png",
                    AddExtension = true,
                    FileName = fileName
                };
                Directory.CreateDirectory(TemplatesRoot);
                dialog.InitialDirectory = TemplatesRoot;
                if (dialog.ShowDialog(this) != true)
                {
                    return null;
                }

                path = dialog.FileName;
            }
            else
            {
                Directory.CreateDirectory(TemplatesRoot);
                path = ScreenshotAnnotationPaths.UniqueFilePath(TemplatesRoot, fileName);
            }

            ScreenshotAnnotationRenderer.SavePng(
                ScreenshotAnnotationRenderer.CreateBitmap(frame.Crop(crop.X, crop.Y, crop.Width, crop.Height)),
                path);
            SetAnnotationStatus(string.Create(CultureInfo.InvariantCulture, $"已截图 {crop.Width}x{crop.Height}：{path}"));
            OnTemplateSaved(path);
            return path;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or ArgumentException
                                              or NotSupportedException
                                              or InvalidOperationException)
        {
            SetAnnotationStatus($"截图保存失败：{exception.Message}");
            return null;
        }
    }

    private void OpenTemplatesFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(TemplatesRoot);
            Process.Start(new ProcessStartInfo(TemplatesRoot) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or InvalidOperationException
                                              or Win32Exception)
        {
            SetAnnotationStatus($"无法打开截图文件夹：{exception.Message}");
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

    // ---- dirty state, redraw ------------------------------------------------------------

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
        UpdateSelectionHandles();
        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            AnnotationOverlayImage.Source = null;
            return;
        }

        var highlight = SelectedAnnotation?.Index;
        AnnotationOverlayImage.Source = ScreenshotAnnotationRenderer.CreateAnnotationOverlay(
            _annotations.Select(item => item.Item).ToArray(),
            frame.Width,
            frame.Height,
            highlight,
            VisualTreeHelper.GetDpi(this).PixelsPerDip,
            OverlayDisplayScale);
    }

    /// <summary>White corner squares on the selected region: drag one to resize, drag inside to move.</summary>
    private void UpdateSelectionHandles()
    {
        SelectionHandlesCanvas.Children.Clear();
        if (SelectedAnnotation is not { Item.IsPoint: false } selected)
        {
            return;
        }

        var size = 9 / _zoom;
        var pixels = selected.Item.Pixels;
        var fill = Brushes.White;
        var stroke = new SolidColorBrush(Color.FromRgb(11, 19, 28));
        stroke.Freeze();
        foreach (var (x, y) in new[] { (pixels.X, pixels.Y), (pixels.Right, pixels.Y), (pixels.X, pixels.Bottom), (pixels.Right, pixels.Bottom) })
        {
            var handle = new Rectangle
            {
                Width = size,
                Height = size,
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = 1.2 / _zoom,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(handle, x - (size / 2));
            Canvas.SetTop(handle, y - (size / 2));
            SelectionHandlesCanvas.Children.Add(handle);
        }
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
            VisualTreeHelper.GetDpi(this).PixelsPerDip,
            OverlayDisplayScale);
    }

    private void UpdateListTitle()
    {
        AnnotationListTitleText.Text = $"标注列表（{_annotations.Count}）" + (_isDirty ? " · 未保存" : string.Empty);
        AnnotationListEmptyText.Visibility = _annotations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AnnotationListEmptyText.Text = HasImage()
            ? "还没有标注：在图上拖出区域（或按 P 后单击标点）。"
            : "还没有图片。";
    }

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
    {
        AnnotationStatusText.Text = message;
        SetStatusBar(message);
    }
}
