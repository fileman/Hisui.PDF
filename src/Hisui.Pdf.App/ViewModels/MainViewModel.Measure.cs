using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// The measuring tools: distance (a line), perimeter (a polyline) and area (a polygon), drawn like the review-markup
/// shapes they are (see MainViewModel.Markup.cs) and read at <see cref="MeasureScale"/>. While one is drawn its value
/// shows beside it and in the status bar; finished, it is placed as the pending box and committed as a PDF measurement
/// annotation. The scale is typed ("1 cm = 2 m") or calibrated on a segment of known length, and kept in the settings.
/// </summary>
public partial class MainViewModel
{
    private const string MeasureColorHex = "#D32F2F";

    /// <summary>The scale new measurements are read at (kept in the settings, shared by every tab).</summary>
    public MeasureScale MeasureScale
    {
        get => MeasureScale.Parse(_settings.Settings.MeasureScale) ?? MeasureScale.Default;
        private set
        {
            _settings.Settings.MeasureScale = value.Serialize();
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MeasureScaleText));
        }
    }

    /// <summary>The scale as shown on its button: "1 cm = 2 m".</summary>
    public string MeasureScaleText => MeasureScale.Ratio(CultureInfo.CurrentCulture);

    /// <summary>Asks for the scale. With a length (PDF points on the page) the scale is calibrated on it: only the real
    /// length it stands for is asked. Null = cancelled. Set by the view.</summary>
    public Func<MeasureScale, double?, Task<MeasureScale?>>? PromptMeasureScaleAsync { get; set; }

    /// <summary>True while the next line drawn with the distance tool sets the scale instead of measuring.</summary>
    [ObservableProperty] private bool _isCalibratingMeasure;

    partial void OnIsCalibratingMeasureChanged(bool value) => OnPropertyChanged(nameof(CanvasTooltip));

    [RelayCommand]
    private async Task SetMeasureScaleAsync()
    {
        if (PromptMeasureScaleAsync is null || await PromptMeasureScaleAsync(MeasureScale, null) is not { } scale) return;
        MeasureScale = scale;
        StatusMessage = _loc.Format("Measure.ScaleSet", MeasureScaleText);
    }

    /// <summary>Arms the distance tool for one calibration line: drawn along something of known length.</summary>
    [RelayCommand]
    private void CalibrateMeasure()
    {
        if (_session is null || SelectedPage is null) return;
        Pending = null; // a measurement still waiting to be confirmed is dropped, like on a tool change
        ClearSketch();
        ActiveTool = AnnotationTool.MeasureDistance;
        IsCalibratingMeasure = true;
        StatusMessage = CanvasTooltip;
    }

    /// <summary>The first stroke in PDF points on the page (the canvas shows the page at <see cref="PixelsPerPoint"/>).</summary>
    private List<(double X, double Y)> SketchPagePoints(PdfStrokes strokes) =>
        strokes.Strokes.Count == 0 || PixelsPerPoint <= 0
            ? []
            : strokes.Strokes[0].Select(p => (p.X * _sketchCanvas.Width / PixelsPerPoint, p.Y * _sketchCanvas.Height / PixelsPerPoint)).ToList();

    /// <summary>The value of the measurement being drawn; while calibrating, its length on the page.</summary>
    private string LiveMeasure(AnnotationTool tool, PdfStrokes strokes)
    {
        var points = SketchPagePoints(strokes);
        return IsCalibratingMeasure
            ? _loc.Format("Measure.CalibrateLive", MeasureScale.Default.Describe(tool, points))
            : MeasureScale.Describe(tool, points);
    }

    /// <summary>A measuring shape was drawn: it sets the scale (calibration) or becomes the pending measurement.</summary>
    private async Task FinishMeasureAsync(AnnotationTool tool, PdfStrokes strokes)
    {
        var points = SketchPagePoints(strokes);
        if (IsCalibratingMeasure)
        {
            IsCalibratingMeasure = false; // one line; the tool stays armed to measure with the new scale
            var scale = PromptMeasureScaleAsync is null ? null : await PromptMeasureScaleAsync(MeasureScale, MeasureGeometry.Length(points));
            if (scale is null) { StatusMessage = CanvasTooltip; return; }
            MeasureScale = scale;
            StatusMessage = _loc.Format("Measure.ScaleSet", MeasureScaleText);
            return;
        }

        var measured = MeasureScale;
        var value = measured.Describe(tool, points);
        Pending = new AnnotationInputModel
        {
            Tool = tool, Rect = strokes.Bounds, Strokes = strokes, Measure = measured, Text = value,
            ColorHex = MeasureColorHex, LineWidth = 1, Opacity = 1,
        };
        StatusMessage = _loc.Format("Measure.Placed", value);
    }
}
