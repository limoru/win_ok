using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Automation.Core.DeveloperTools;

namespace Kes.Gui;

/// <summary>
/// Image zoom (25%–400%): 「适应窗口」/F, 「100%」/1, Ctrl+wheel around the mouse. The image layer
/// (LargePreviewSurface) is scaled with a LayoutTransform, so every position read relative to it, and
/// everything drawn on it, stays in original image pixels; only line widths and marker sizes are divided by
/// the zoom so they keep their on-screen size.
/// </summary>
public partial class DeveloperPreviewWindow
{
    private double _zoom = 1;

    /// <summary>True while the zoom follows the window size (opening, 「适应窗口」); manual zoom turns it off.</summary>
    private bool _fitZoom = true;

    private PreviewPoint ContentOrigin
        => new(LargePreviewSurface.Margin.Left, LargePreviewSurface.Margin.Top);

    private PreviewPoint ScrollOffset
        => new(PreviewScrollViewer.HorizontalOffset, PreviewScrollViewer.VerticalOffset);

    /// <summary>1 / zoom, clamped: overlay labels and lines keep roughly their 100% on-screen size.</summary>
    private double OverlayDisplayScale
        => Math.Clamp(1 / _zoom, 0.5, 3);

    private void RequestFitZoom()
    {
        _fitZoom = true;
        AfterLayout(() =>
        {
            if (_fitZoom)
            {
                FitZoomToWindow();
            }
        });
    }

    /// <summary>Shows the whole picture (100% when it already fits) and keeps fitting when the window is resized.</summary>
    private void FitZoomToWindow()
    {
        _fitZoom = true;
        if (_frame is not { Width: > 0, Height: > 0 } frame)
        {
            ApplyZoom(1, null);
            return;
        }

        var margin = LargePreviewSurface.Margin;
        // 2 px slack so rounding never brings up a scroll bar.
        var available = new Size(
            PreviewScrollViewer.ActualWidth - margin.Left - margin.Right - 2,
            PreviewScrollViewer.ActualHeight - margin.Top - margin.Bottom - 2);
        ApplyZoom(PreviewZoom.Fit(frame.Width, frame.Height, available.Width, available.Height), null);
    }

    private void SetManualZoom(double zoom, Point? viewAnchor)
    {
        _fitZoom = false;
        ApplyZoom(zoom, viewAnchor);
    }

    /// <summary>Applies the zoom keeping the image point under <paramref name="viewAnchor"/> (default: viewport centre) in place.</summary>
    private void ApplyZoom(double zoom, Point? viewAnchor)
    {
        zoom = PreviewZoom.Clamp(zoom);
        var anchorView = viewAnchor is { } anchor
            ? new PreviewPoint(anchor.X, anchor.Y)
            : new PreviewPoint(PreviewScrollViewer.ViewportWidth / 2, PreviewScrollViewer.ViewportHeight / 2);
        var anchorImage = PreviewZoom.ViewToImage(anchorView, _zoom, ContentOrigin, ScrollOffset);
        var changed = Math.Abs(zoom - _zoom) > 1e-9;
        _zoom = zoom;
        PreviewZoomTransform.ScaleX = zoom;
        PreviewZoomTransform.ScaleY = zoom;
        UpdateZoomUi();
        if (changed)
        {
            UpdateZoomDependentVisuals();
        }

        PreviewScrollViewer.UpdateLayout();
        var scroll = PreviewZoom.ScrollToKeep(anchorImage, anchorView, zoom, ContentOrigin);
        PreviewScrollViewer.ScrollToHorizontalOffset(scroll.X);
        PreviewScrollViewer.ScrollToVerticalOffset(scroll.Y);
        PositionEditor();
    }

    private void UpdateZoomUi()
    {
        ZoomText.Text = PreviewZoom.Format(_zoom);
        // Smooth when shrinking; hard pixels at 100% and above for pixel-exact reading.
        RenderOptions.SetBitmapScalingMode(
            LargePreviewImage,
            _zoom < 1 ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
    }

    /// <summary>Line widths and markers drawn in image pixels are divided by the zoom to stay readable.</summary>
    private void UpdateZoomDependentVisuals()
    {
        var inverse = 1 / _zoom;
        SelectionRectangle.StrokeThickness = 2 * inverse;
        MatchRectangle.StrokeThickness = 2.5 * inverse;
        FocusedMatchRectangle.StrokeThickness = 2 * inverse;
        CursorVerticalLine.StrokeThickness = inverse;
        CursorHorizontalLine.StrokeThickness = inverse;
        CenterVerticalLine.Width = inverse;
        CenterHorizontalLine.Height = inverse;
        PendingPointMarkerScale.ScaleX = inverse;
        PendingPointMarkerScale.ScaleY = inverse;
        foreach (var shape in MatchCandidatesCanvas.Children.OfType<Shape>())
        {
            shape.StrokeThickness = 1.5 * inverse;
        }

        foreach (var shape in OcrBoxCanvas.Children.OfType<Shape>())
        {
            shape.StrokeThickness = 2 * inverse;
        }

        RedrawAnnotations();
        RedrawSnapshotOverlay();
    }

    private void PreviewScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || !HasImage())
        {
            return;
        }

        SetManualZoom(PreviewZoom.Step(_zoom, Math.Sign(e.Delta)), e.GetPosition(PreviewScrollViewer));
        e.Handled = true;
    }

    private void PreviewScrollViewer_ScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
        => PositionEditor();

    private void PreviewScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fitZoom && HasImage())
        {
            // Not inside the layout pass that raised SizeChanged.
            RequestFitZoom();
        }
        else
        {
            PositionEditor();
        }
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e)
        => SetManualZoom(PreviewZoom.Step(_zoom, 1), null);

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
        => SetManualZoom(PreviewZoom.Step(_zoom, -1), null);

    private void FitZoomButton_Click(object sender, RoutedEventArgs e)
        => FitZoomToWindow();

    private void ActualSizeButton_Click(object sender, RoutedEventArgs e)
        => SetManualZoom(1, null);
}
