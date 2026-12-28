using System.Windows.Media;
using Automation.Core.DeveloperTools;
using Kes.Gui.ViewModels;

namespace Kes.Gui.DeveloperTools;

/// <summary>One row of the annotation list. Name, note and OCR text are editable; geometry changes by dragging on the image.</summary>
public sealed class ScreenshotAnnotationItemViewModel : ObservableObject
{
    private ScreenshotAnnotationItem _item;

    public ScreenshotAnnotationItemViewModel(ScreenshotAnnotationItem item)
    {
        _item = item ?? throw new ArgumentNullException(nameof(item));
        ColorBrush = ScreenshotAnnotationRenderer.BrushFor(item.Index);
    }

    public ScreenshotAnnotationItem Item => _item;

    public int Index => _item.Index;

    public string Label
    {
        get => _item.Label;
        set
        {
            value ??= string.Empty;
            if (value == _item.Label)
            {
                return;
            }

            _item = _item with { Label = value };
            OnPropertyChanged();
            OnPropertyChanged(nameof(Title));
        }
    }

    public string Note
    {
        get => _item.Note;
        set
        {
            value ??= string.Empty;
            if (value == _item.Note)
            {
                return;
            }

            _item = _item with { Note = value };
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasNote));
        }
    }

    public string? OcrText
    {
        get => _item.OcrText;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (normalized == _item.OcrText)
            {
                return;
            }

            _item = _item with { OcrText = normalized };
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasOcrText));
            OnPropertyChanged(nameof(OcrDisplay));
        }
    }

    public bool HasNote => !string.IsNullOrWhiteSpace(_item.Note);

    public bool HasOcrText => !string.IsNullOrWhiteSpace(_item.OcrText);

    public string OcrDisplay => HasOcrText ? $"识别：{_item.OcrText}" : string.Empty;

    public string Title => $"{_item.Index}. {(string.IsNullOrWhiteSpace(_item.Label) ? "（未命名）" : _item.Label.Trim())}";

    public string KindText => ScreenshotAnnotationText.KindLabel(_item.Kind);

    public string RelativeText => ScreenshotAnnotationText.FormatRelative(_item);

    public string PixelText => ScreenshotAnnotationText.FormatPixels(_item);

    public Brush ColorBrush { get; private set; }

    /// <summary>New position or size after dragging on the image. Raises one change notification for all properties.</summary>
    public void SetGeometry(ScreenshotAnnotationItem moved)
    {
        ArgumentNullException.ThrowIfNull(moved);
        if (moved.Kind != _item.Kind)
        {
            throw new ArgumentException("An annotation cannot change between region and point.", nameof(moved));
        }

        if (moved.Pixels == _item.Pixels && moved.Relative == _item.Relative && moved.OcrText == _item.OcrText)
        {
            return;
        }

        _item = _item with { Relative = moved.Relative, Pixels = moved.Pixels, OcrText = moved.OcrText };
        OnPropertyChanged(string.Empty);
    }

    public void SetIndex(int index)
    {
        if (index == _item.Index)
        {
            return;
        }

        _item = _item with { Index = index };
        ColorBrush = ScreenshotAnnotationRenderer.BrushFor(index);
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(ColorBrush));
    }
}
