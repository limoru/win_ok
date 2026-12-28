using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rectangle = System.Windows.Shapes.Rectangle;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Kes.Gui.DeveloperTools;
using Kes.Gui.ViewModels;

namespace Kes.Gui;

/// <summary>
/// 1:1 target preview and screenshot annotation. This part: window lifetime, mouse handling on the image
/// (drawing a region or point, selecting / moving / resizing annotations), keyboard shortcuts and OCR.
/// Annotations, the name box, saving and captures are in the Annotations partial, zoom in Zoom, template
/// search in Search.
/// </summary>
public partial class DeveloperPreviewWindow : Window
{
    private enum DragMode
    {
        None,
        Selecting,
        PlacingPoint,
        Moving,
        Resizing
    }

    /// <summary>Screen distance (view units) the mouse must travel before a press becomes a drag.</summary>
    private const double DragThreshold = 3;

    /// <summary>Screen radius of the corner handles and of point annotations for hit testing.</summary>
    private const double HandleScreenRadius = 7;

    private const double PointScreenRadius = 13;

    private readonly MainWindowViewModel _viewModel;
    private PpOcrEngine? _ocrEngine;
    private Point _selectionStart;
    private Rect _selection;
    private DragMode _drag;
    private bool _dragStarted;
    private Point _dragOrigin;
    private ScreenshotAnnotationItemViewModel? _dragItem;
    private ScreenshotAnnotationItem? _dragOriginal;
    private AnnotationDragHandle _dragHandle;
    private bool _closed;
    private bool _uiReady;

    // The picture shown in the window. It starts as the main window's capture but can be replaced
    // by an image file, a decision snapshot or a saved annotation folder (see the Annotations partial).
    private BitmapSource? _image;
    private BgraFrame? _frame;

    public DeveloperPreviewWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        Loaded += OnLoaded;
        Closing += OnWindowClosing;
        Closed += OnClosed;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        InitializeAnnotations();
        InitializeSearch();
        _uiReady = true;
        UpdateZoomUi();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadInitialCapture();
        UpdateImageLayout();
        ResizeWindowToContent();
        RequestFitZoom();
        await InitializeOcrAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _ocrEngine?.Dispose();
        Loaded -= OnLoaded;
        Closing -= OnWindowClosing;
        Closed -= OnClosed;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.DeveloperPreviewImage)
            or nameof(MainWindowViewModel.DeveloperFrameData))
        {
            OnCaptureChanged();
        }
    }

    private void UpdateImageLayout()
    {
        if (_image is not BitmapSource image
            || image.PixelWidth <= 0
            || image.PixelHeight <= 0)
        {
            LargePreviewSurface.Width = 0;
            LargePreviewSurface.Height = 0;
            LargePreviewSurface.Visibility = Visibility.Collapsed;
            EmptyImageHintText.Visibility = Visibility.Visible;
            return;
        }

        EmptyImageHintText.Visibility = Visibility.Collapsed;
        LargePreviewSurface.Visibility = Visibility.Visible;
        var layoutWidth = image.PixelWidth;
        var layoutHeight = image.PixelHeight;

        LargePreviewImage.Width = layoutWidth;
        LargePreviewImage.Height = layoutHeight;
        LargeGridOverlay.Width = layoutWidth;
        LargeGridOverlay.Height = layoutHeight;
        LargeOverlayCanvas.Width = layoutWidth;
        MatchCandidatesCanvas.Width = layoutWidth;
        OcrBoxCanvas.Width = layoutWidth;
        SnapshotOverlayImage.Width = layoutWidth;
        AnnotationOverlayImage.Width = layoutWidth;
        LargeOverlayCanvas.Height = layoutHeight;
        MatchCandidatesCanvas.Height = layoutHeight;
        OcrBoxCanvas.Height = layoutHeight;
        SnapshotOverlayImage.Height = layoutHeight;
        AnnotationOverlayImage.Height = layoutHeight;
        LargePreviewSurface.Width = layoutWidth;
        LargePreviewSurface.Height = layoutHeight;
    }

    private void ResizeWindowToContent()
    {
        if (_image is not BitmapSource image
            || image.PixelWidth <= 0
            || image.PixelHeight <= 0)
        {
            return;
        }

        var workArea = SystemParameters.WorkArea;
        // Sidebar is 360 px wide; the rest covers the image margin and the scroll bar. The image is then
        // zoomed to fit whatever size the window ends up with.
        Width = Math.Min(image.PixelWidth + 430, workArea.Width * 0.97);
        Height = Math.Min(image.PixelHeight + 170, workArea.Height * 0.94);
        Left = Math.Max(workArea.Left, workArea.Left + ((workArea.Width - Width) / 2));
        Top = Math.Max(workArea.Top, workArea.Top + ((workArea.Height - Height) / 2));
    }

    private async Task InitializeOcrAsync()
    {
        ModelStatusText.Text = "正在加载 PP-OCRv5 模型...";
        var result = await Task.Run(() =>
        {
            var created = PpOcrEngine.TryCreateDefault(out var engine, out var status);
            return (Created: created, Engine: engine, Status: status);
        });

        if (_closed)
        {
            result.Engine?.Dispose();
            return;
        }

        _ocrEngine = result.Engine;
        ModelStatusText.Text = result.Status;
    }

    // ---- mouse on the image --------------------------------------------------------------
    // Positions are read relative to LargePreviewSurface, which is zoomed with a layout transform,
    // so they are original image pixels at every zoom.

    private void PreviewSurface_MouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(LargePreviewSurface);
        if (IsCaptureSource)
        {
            // Keeps the main window's coordinate card in sync, as before.
            _viewModel.UpdateDeveloperPointer(
                position.X,
                position.Y,
                LargePreviewSurface.ActualWidth,
                LargePreviewSurface.ActualHeight);
        }

        UpdatePointerReadout(position);

        CursorVerticalLine.X1 = position.X;
        CursorVerticalLine.X2 = position.X;
        CursorVerticalLine.Y1 = 0;
        CursorVerticalLine.Y2 = LargePreviewSurface.ActualHeight;
        CursorHorizontalLine.X1 = 0;
        CursorHorizontalLine.X2 = LargePreviewSurface.ActualWidth;
        CursorHorizontalLine.Y1 = position.Y;
        CursorHorizontalLine.Y2 = position.Y;

        CursorVerticalLine.Visibility = Visibility.Visible;
        CursorHorizontalLine.Visibility = Visibility.Visible;

        switch (_drag)
        {
            case DragMode.Selecting:
                if (PassedDragThreshold(position))
                {
                    SetSelection(NormalizeSelection(_selectionStart, ClampPoint(position)));
                }

                e.Handled = true;
                break;
            case DragMode.PlacingPoint:
                SetPendingPoint(position);
                e.Handled = true;
                break;
            case DragMode.Moving:
            case DragMode.Resizing:
                if (PassedDragThreshold(position))
                {
                    DragAnnotation(position);
                }

                e.Handled = true;
                break;
            default:
                UpdateHoverCursor(position);
                break;
        }
    }

    private void PreviewSurface_MouseLeave(object sender, MouseEventArgs e)
    {
        HideCursorLines();
        PointerPixelText.Text = "--";
        PointerRelativeText.Text = "--";
        if (IsCaptureSource)
        {
            _viewModel.ClearDeveloperPointer();
        }
    }

    private void PreviewSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!HasImage())
        {
            return;
        }

        // Takes focus away from any text box so the letter shortcuts work after clicking the image.
        PreviewScrollViewer.Focus();
        var position = e.GetPosition(LargePreviewSurface);
        e.Handled = true;

        if (e.ClickCount >= 2)
        {
            // Double-click: edit the annotation under the mouse in the name box.
            CancelEditor();
            if (FindAnnotationAt(position) is { } hit)
            {
                AnnotationList.SelectedItem = hit;
                OpenEditorForAnnotation(hit);
            }

            return;
        }

        // A click on the image ends whatever the name box was showing (an unsaved draft is dropped).
        CancelEditor();

        if (SelectedAnnotation is { } selected && TryBeginAnnotationDrag(selected, position))
        {
            LargePreviewSurface.CaptureMouse();
            return;
        }

        if (_tool == AnnotationTool.Point)
        {
            if (FindAnnotationAt(position) is { Item.IsPoint: true } point)
            {
                // Clicking an existing point selects it (and dragging it moves it).
                AnnotationList.SelectedItem = point;
                TryBeginAnnotationDrag(point, position);
                LargePreviewSurface.CaptureMouse();
                return;
            }

            BeginPointPlacement(position);
            return;
        }

        _drag = DragMode.Selecting;
        _dragStarted = false;
        _dragOrigin = position;
        _selectionStart = ClampPoint(position);
        ClearSelection();
        LargePreviewSurface.CaptureMouse();
    }

    private void PreviewSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var mode = _drag;
        if (mode == DragMode.None)
        {
            return;
        }

        var position = e.GetPosition(LargePreviewSurface);
        var started = _dragStarted;
        _drag = DragMode.None;
        LargePreviewSurface.ReleaseMouseCapture();
        e.Handled = true;

        switch (mode)
        {
            case DragMode.PlacingPoint:
                EndPointPlacement(position);
                break;
            case DragMode.Selecting:
                if (!started)
                {
                    // A click without dragging selects the annotation under the mouse (or clears the selection).
                    ClearSelection();
                    AnnotationList.SelectedItem = FindAnnotationAt(position);
                    break;
                }

                var selection = NormalizeSelection(_selectionStart, ClampPoint(position));
                if (selection.Width < 3 || selection.Height < 3)
                {
                    ClearSelection();
                    break;
                }

                SetSelection(selection);
                OpenEditorForDraft();
                break;
            case DragMode.Moving:
            case DragMode.Resizing:
                if (started && _dragItem is { } item)
                {
                    SetAnnotationStatus(
                        $"已{(mode == DragMode.Moving ? "移动" : "调整")} #{item.Index} {item.Label}：{ScreenshotAnnotationText.FormatPixels(item.Item)}");
                }

                _dragItem = null;
                _dragOriginal = null;
                break;
        }

        UpdateHoverCursor(position);
    }

    private void PreviewSurface_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // Capture lost in the middle of a drag (another window took it): keep what was drawn so far.
        if (_drag == DragMode.None)
        {
            return;
        }

        var mode = _drag;
        _drag = DragMode.None;
        _dragItem = null;
        _dragOriginal = null;
        if (mode == DragMode.Selecting)
        {
            ClearSelection();
        }
        else if (mode == DragMode.PlacingPoint)
        {
            ClearPendingPoint();
        }
    }

    private void PreviewSurface_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelDrag();
        CancelEditor();
        ClearSelection();
        ClearPendingPoint();
        e.Handled = true;
    }

    private bool PassedDragThreshold(Point position)
    {
        if (_dragStarted)
        {
            return true;
        }

        var distance = Math.Max(Math.Abs(position.X - _dragOrigin.X), Math.Abs(position.Y - _dragOrigin.Y)) * _zoom;
        _dragStarted = distance >= DragThreshold;
        return _dragStarted;
    }

    /// <summary>Starts moving (body) or resizing (corner) the selected annotation when the press is on it.</summary>
    private bool TryBeginAnnotationDrag(ScreenshotAnnotationItemViewModel item, Point position)
    {
        AnnotationDragHandle handle;
        if (item.Item.IsPoint)
        {
            handle = ScreenshotAnnotationEditGeometry.HitTestPoint(item.Item.Pixels, position.X, position.Y, PointScreenRadius / _zoom)
                ? AnnotationDragHandle.Body
                : AnnotationDragHandle.None;
        }
        else
        {
            handle = ScreenshotAnnotationEditGeometry.HitTestRegion(item.Item.Pixels, position.X, position.Y, HandleScreenRadius / _zoom);
        }

        if (handle == AnnotationDragHandle.None)
        {
            return false;
        }

        _drag = handle == AnnotationDragHandle.Body ? DragMode.Moving : DragMode.Resizing;
        _dragStarted = false;
        _dragOrigin = position;
        _dragItem = item;
        _dragOriginal = item.Item;
        _dragHandle = handle;
        return true;
    }

    private void DragAnnotation(Point position)
    {
        if (_dragItem is not { } item || _dragOriginal is not { } original || _frame is not { Width: > 0, Height: > 0 } frame)
        {
            return;
        }

        var moved = _drag == DragMode.Moving
            ? ScreenshotAnnotationEditGeometry.MoveItem(
                original,
                (int)Math.Round(position.X - _dragOrigin.X),
                (int)Math.Round(position.Y - _dragOrigin.Y),
                frame.Width,
                frame.Height)
            : ScreenshotAnnotationEditGeometry.ResizeItem(
                original,
                _dragHandle,
                (int)Math.Round(position.X),
                (int)Math.Round(position.Y),
                frame.Width,
                frame.Height);
        item.SetGeometry(moved);
        UpdateWorkingAreaUi();
    }

    /// <summary>Esc during a drag: a moved/resized annotation goes back to where it was.</summary>
    private bool CancelDrag()
    {
        if (_drag == DragMode.None)
        {
            return false;
        }

        var mode = _drag;
        _drag = DragMode.None;
        if (mode is DragMode.Moving or DragMode.Resizing && _dragItem is { } item && _dragOriginal is { } original)
        {
            item.SetGeometry(original);
        }

        _dragItem = null;
        _dragOriginal = null;
        LargePreviewSurface.ReleaseMouseCapture();
        if (mode == DragMode.Selecting)
        {
            ClearSelection();
        }
        else if (mode == DragMode.PlacingPoint)
        {
            ClearPendingPoint();
        }

        return true;
    }

    private void UpdateHoverCursor(Point position)
    {
        var cursor = Cursors.Cross;
        if (SelectedAnnotation is { } selected)
        {
            if (selected.Item.IsPoint)
            {
                if (ScreenshotAnnotationEditGeometry.HitTestPoint(selected.Item.Pixels, position.X, position.Y, PointScreenRadius / _zoom))
                {
                    cursor = Cursors.SizeAll;
                }
            }
            else
            {
                cursor = ScreenshotAnnotationEditGeometry.HitTestRegion(selected.Item.Pixels, position.X, position.Y, HandleScreenRadius / _zoom) switch
                {
                    AnnotationDragHandle.TopLeft or AnnotationDragHandle.BottomRight => Cursors.SizeNWSE,
                    AnnotationDragHandle.TopRight or AnnotationDragHandle.BottomLeft => Cursors.SizeNESW,
                    AnnotationDragHandle.Body => Cursors.SizeAll,
                    _ => Cursors.Cross
                };
            }
        }

        if (!ReferenceEquals(LargePreviewSurface.Cursor, cursor))
        {
            LargePreviewSurface.Cursor = cursor;
        }
    }

    private ScreenshotAnnotationItemViewModel? FindAnnotationAt(Point position)
    {
        var items = _annotations.Select(item => item.Item).ToArray();
        var hit = ScreenshotAnnotationEditGeometry.FindAt(items, position.X, position.Y, PointScreenRadius / _zoom);
        return hit is { } index ? _annotations[index] : null;
    }

    // ---- OCR ------------------------------------------------------------------------------

    private async void OcrSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetWorkingArea(out var area, out var description) || !TryGetSourceFrame(out var sourceFrame))
        {
            SetOcrStatus("请先在图上框选文字区域，或在标注列表选中一个区域标注。");
            return;
        }

        var ocrEngine = _ocrEngine;
        if (ocrEngine is null)
        {
            SetOcrStatus("PP-OCRv5 模型尚未加载。");
            return;
        }

        SetOcrStatus($"正在识别{description}...");
        OcrResultText.Text = string.Empty;
        var version = _sourceVersion;
        try
        {
            var crop = sourceFrame.Crop(area.X, area.Y, area.Width, area.Height);
            var result = await Task.Run(() => ocrEngine.Recognize(crop));
            if (_closed || version != _sourceVersion)
            {
                return;
            }

            DrawOcrBoxes(result.Lines, area.X, area.Y);
            OcrResultText.Text = result.Text;
            SetOcrStatus(result.Lines.Count > 0
                ? $"识别完成 · {result.Lines.Count} 行 · 平均置信度 {result.Score:0.0000}"
                : "识别完成，但未检测到可识别文字。");
        }
        catch (Exception exception)
        {
            SetOcrStatus($"OCR 失败：{exception.Message}");
        }
    }

    private void DrawOcrBoxes(IReadOnlyList<OcrTextLine> lines, int offsetX, int offsetY)
    {
        OcrBoxCanvas.Children.Clear();
        var stroke = new SolidColorBrush(Color.FromRgb(74, 222, 128));
        var fill = new SolidColorBrush(Color.FromArgb(28, 74, 222, 128));
        foreach (var line in lines)
        {
            var rectangle = new Rectangle
            {
                Width = Math.Max(1, line.Region.Width),
                Height = Math.Max(1, line.Region.Height),
                Stroke = stroke,
                StrokeThickness = 2 / _zoom,
                Fill = fill,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rectangle, offsetX + line.Region.X);
            Canvas.SetTop(rectangle, offsetY + line.Region.Y);
            OcrBoxCanvas.Children.Add(rectangle);
        }
    }

    private void SetOcrStatus(string message)
    {
        OcrStatusText.Text = message;
        SetStatusBar(message);
    }

    // ---- keyboard -------------------------------------------------------------------------

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SaveAnnotations();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HandleEscape();
            return;
        }

        // Letter and Delete shortcuts never fire while typing in a text box.
        if (IsTextInputFocused() || Keyboard.Modifiers != ModifierKeys.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.R:
                RegionToolRadio.IsChecked = true;
                break;
            case Key.P:
                PointToolRadio.IsChecked = true;
                break;
            case Key.F:
                FitZoomToWindow();
                break;
            case Key.D1:
            case Key.NumPad1:
                SetManualZoom(1, null);
                break;
            case Key.Delete when SelectedAnnotation is not null:
                DeleteSelectedAnnotation();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Esc, one step at a time: a drag in progress → the name box → a drawn but not added selection/point →
    /// the selected annotation → only then the window closes (closing asks before discarding unsaved annotations).
    /// </summary>
    private void HandleEscape()
    {
        if (CancelDrag())
        {
            return;
        }

        if (IsEditorOpen)
        {
            CancelEditor();
            return;
        }

        if (CancelAnnotationDraft())
        {
            return;
        }

        if (AnnotationList.SelectedItem is not null)
        {
            AnnotationList.SelectedItem = null;
            return;
        }

        // Typing in a sidebar box (filter, threshold, 整体说明): Esc leaves the box instead of closing the window.
        if (IsTextInputFocused())
        {
            PreviewScrollViewer.Focus();
            return;
        }

        Close();
    }

    private static bool IsTextInputFocused()
        => Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox { IsEditable: true };

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    // ---- selection helpers ----------------------------------------------------------------

    private bool HasImage()
        => _image is BitmapSource image
            && image.PixelWidth > 0
            && image.PixelHeight > 0;

    private bool TryGetSourceFrame(out BgraFrame frame)
    {
        frame = _frame!;
        return frame is not null;
    }

    private bool TryGetSelection(out Int32Rect pixelRect)
    {
        pixelRect = default;
        if (_selection.IsEmpty || _selection.Width < 1 || _selection.Height < 1)
        {
            return false;
        }

        var x = Math.Clamp((int)Math.Round(_selection.Left), 0, Math.Max(0, LargePreviewSurface.Width > 0 ? (int)LargePreviewSurface.Width - 1 : 0));
        var y = Math.Clamp((int)Math.Round(_selection.Top), 0, Math.Max(0, LargePreviewSurface.Height > 0 ? (int)LargePreviewSurface.Height - 1 : 0));
        var width = Math.Clamp((int)Math.Round(_selection.Width), 1, Math.Max(1, (int)LargePreviewSurface.Width - x));
        var height = Math.Clamp((int)Math.Round(_selection.Height), 1, Math.Max(1, (int)LargePreviewSurface.Height - y));
        pixelRect = new Int32Rect(x, y, width, height);
        return true;
    }

    /// <summary>
    /// The area OCR and 「只在选区内查找」 work on: the drawn selection (while its name box is open), otherwise
    /// the selected region annotation.
    /// </summary>
    private bool TryGetWorkingArea(out AnnotationPixelRect area, out string description)
    {
        if (TryGetSelection(out var rect))
        {
            area = new AnnotationPixelRect(rect.X, rect.Y, rect.Width, rect.Height);
            description = "选区";
            return true;
        }

        if (SelectedAnnotation is { Item.IsPoint: false } selected)
        {
            area = selected.Item.Pixels;
            description = $"标注 #{selected.Index} {selected.Label}";
            return true;
        }

        area = default;
        description = string.Empty;
        return false;
    }

    private void SetSelection(Rect selection)
    {
        _selection = selection;
        if (selection.IsEmpty || selection.Width <= 0 || selection.Height <= 0)
        {
            SelectionRectangle.Visibility = Visibility.Collapsed;
            UpdateWorkingAreaUi();
            return;
        }

        Canvas.SetLeft(SelectionRectangle, selection.Left);
        Canvas.SetTop(SelectionRectangle, selection.Top);
        SelectionRectangle.Width = selection.Width;
        SelectionRectangle.Height = selection.Height;
        SelectionRectangle.Visibility = Visibility.Visible;
        UpdateWorkingAreaUi();
    }

    private void ClearSelection()
    {
        _selection = Rect.Empty;
        SelectionRectangle.Visibility = Visibility.Collapsed;
        UpdateWorkingAreaUi();
    }

    /// <summary>Selection text in the 标注 tab and the 「只在选区内查找」 option follow the current working area.</summary>
    private void UpdateWorkingAreaUi()
    {
        if (!_uiReady)
        {
            return;
        }

        var hasArea = TryGetWorkingArea(out var area, out var description);
        var areaText = string.Create(CultureInfo.InvariantCulture, $"x={area.X} y={area.Y} w={area.Width} h={area.Height}");
        SelectionInfoText.Text = TryGetSelection(out _) ? areaText : string.Empty;
        SearchInSelectionCheckBox.IsEnabled = hasArea;
        if (!hasArea)
        {
            SearchInSelectionCheckBox.IsChecked = false;
        }

        SearchAreaText.Text = hasArea
            ? $"{description}：{areaText}"
            : "先在图上框选，或在标注列表选中一个区域标注。";
    }

    private Point ClampPoint(Point point)
    {
        var width = Math.Max(0, LargePreviewSurface.ActualWidth);
        var height = Math.Max(0, LargePreviewSurface.ActualHeight);
        return new Point(
            Math.Clamp(point.X, 0, width),
            Math.Clamp(point.Y, 0, height));
    }

    private static Rect NormalizeSelection(Point start, Point end)
    {
        var left = Math.Min(start.X, end.X);
        var top = Math.Min(start.Y, end.Y);
        return new Rect(left, top, Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
    }

    private void HideCursorLines()
    {
        CursorVerticalLine.Visibility = Visibility.Collapsed;
        CursorHorizontalLine.Visibility = Visibility.Collapsed;
    }

    private void SetStatusBar(string message)
    {
        StatusBarText.Text = message;
        StatusBarText.ToolTip = string.IsNullOrEmpty(message) ? null : message;
    }

    /// <summary>Runs <paramref name="action"/> after the pending layout pass (sizes and scroll offsets are up to date).</summary>
    private void AfterLayout(Action action)
        => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, action);
}
