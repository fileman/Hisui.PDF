using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>A colour on offer in the command bar's tool options.</summary>
public sealed partial class ToolSwatch(string hex) : ObservableObject
{
    public string Hex { get; } = hex;
    public IBrush Brush { get; } = new SolidColorBrush(Color.Parse(hex));

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// The active drawing tool's options in the command bar (<see cref="ToolStyles"/>): colour, opacity, line width and
/// fill are set there and each drawing takes them as they are, with no dialog in between.
/// </summary>
public partial class MainViewModel
{
    private static readonly string[] ToolPalette = ["#FFFF00", "#FF9800", "#FF0000", "#E91E63", "#00A000", "#0000FF", "#000000"];
    private static readonly int[] OpacitySteps = [25, 40, 60, 80, 100];
    private static readonly double[] LineWidthSteps = [0.5, 1, 2, 3, 5, 8];

    private bool _refreshingToolOptions;

    public ObservableCollection<ToolSwatch> ToolSwatches { get; } = [];
    public ObservableCollection<int> ToolOpacityChoices { get; } = [];
    public ObservableCollection<double> ToolLineWidthChoices { get; } = [];

    public bool HasToolOptions => ToolStyles.Has(ActiveTool);
    public bool ShowToolOpacity => ToolStyles.HasOpacity(ActiveTool);
    public bool ShowToolLineWidth => ToolStyles.HasLineWidth(ActiveTool);
    public bool ShowToolFill => ToolStyles.HasFill(ActiveTool);

    /// <summary>The active tool's name in front of its options, e.g. "Evidenzia".</summary>
    public string ToolOptionsName => HasToolOptions ? _loc["Tool." + ActiveTool] : string.Empty;

    /// <summary>Opacity in percent; null only while the list is rebuilt.</summary>
    public int? ToolOpacity
    {
        get => HasToolOptions ? (int)Math.Round(ToolStyles.For(ActiveTool).Opacity * 100) : null;
        set
        {
            if (value is not { } percent || _refreshingToolOptions || !HasToolOptions) return;
            ToolStyles.Set(ToolStyles.For(ActiveTool) with { Opacity = Math.Clamp(percent / 100.0, 0.1, 1.0) });
        }
    }

    /// <summary>Line width in points; null only while the list is rebuilt.</summary>
    public double? ToolLineWidth
    {
        get => HasToolOptions ? ToolStyles.For(ActiveTool).LineWidth : null;
        set
        {
            if (value is not { } width || _refreshingToolOptions || !HasToolOptions) return;
            ToolStyles.Set(ToolStyles.For(ActiveTool) with { LineWidth = Math.Clamp(width, 0.1, 20) });
        }
    }

    /// <summary>Filled shape. Switched on here it takes the line's colour; the dialog sets a colour of its own.</summary>
    public bool ToolFill
    {
        get => HasToolOptions && ToolStyles.For(ActiveTool).FillHex is not null;
        set
        {
            if (_refreshingToolOptions || !HasToolOptions) return;
            var style = ToolStyles.For(ActiveTool);
            ToolStyles.Set(style with { FillHex = value ? style.FillHex ?? style.ColorHex : null });
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void SetToolColor(string? hex)
    {
        if (hex is null || !HasToolOptions) return;
        ToolStyles.Set(ToolStyles.For(ActiveTool) with { ColorHex = hex });
        foreach (var swatch in ToolSwatches) swatch.IsSelected = SameColor(swatch.Hex, hex);
    }

    /// <summary>The style a drawing made with <paramref name="tool"/> takes without asking; null when the tool needs
    /// its dialog (text, an image, a stamp).</summary>
    public AnnotationInputModel? ToolStyleFor(AnnotationTool tool) => ToolStyles.Has(tool) ? ToolStyles.For(tool) : null;

    /// <summary>Shows the active tool's options as they stand: on a tool change, and after the dialog changed them.</summary>
    public void RefreshToolOptions()
    {
        _refreshingToolOptions = true;
        try
        {
            ToolSwatches.Clear();
            ToolOpacityChoices.Clear();
            ToolLineWidthChoices.Clear();
            if (HasToolOptions)
            {
                var style = ToolStyles.For(ActiveTool);
                // A colour, opacity or width set in the dialog that isn't one of the steps is offered along with them.
                if (!ToolPalette.Any(c => SameColor(c, style.ColorHex)) && Color.TryParse(style.ColorHex, out _))
                    ToolSwatches.Add(new ToolSwatch(style.ColorHex));
                foreach (var hex in ToolPalette) ToolSwatches.Add(new ToolSwatch(hex));
                foreach (var swatch in ToolSwatches) swatch.IsSelected = SameColor(swatch.Hex, style.ColorHex);
                foreach (var percent in OpacitySteps.Append((int)Math.Round(style.Opacity * 100)).Distinct().Order()) ToolOpacityChoices.Add(percent);
                foreach (var width in LineWidthSteps.Append(style.LineWidth).Distinct().Order()) ToolLineWidthChoices.Add(width);
            }
        }
        finally { _refreshingToolOptions = false; }
        OnPropertyChanged(nameof(HasToolOptions));
        OnPropertyChanged(nameof(ShowToolOpacity));
        OnPropertyChanged(nameof(ShowToolLineWidth));
        OnPropertyChanged(nameof(ShowToolFill));
        OnPropertyChanged(nameof(ToolOptionsName));
        OnPropertyChanged(nameof(ToolOpacity));
        OnPropertyChanged(nameof(ToolLineWidth));
        OnPropertyChanged(nameof(ToolFill));
    }

    private static bool SameColor(string a, string b) =>
        Color.TryParse(a, out var x) && Color.TryParse(b, out var y) && x == y;
}
