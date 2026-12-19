using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>The scale of the measuring tools: typed as "this much on the page = this much in reality", or, after a
/// calibration line, the real length of the segment just drawn.</summary>
public static class MeasureDialogs
{
    /// <param name="calibratedPoints">The length on the page (PDF points) of the calibration line; null to type the scale.</param>
    public static async Task<MeasureScale?> PromptScaleAsync(Window owner, MeasureScale current, double? calibratedPoints)
    {
        var loc = Localizer.Instance;
        var culture = CultureInfo.CurrentCulture;
        var units = Enum.GetValues<MeasureUnit>();
        var names = units.Select(u => loc["Measure.Unit." + u]).ToArray();
        var dialog = new FormDialog(loc[calibratedPoints is null ? "Measure.Scale.Title" : "Measure.Calibrate.Title"], 420);

        (TextBox Length, ComboBox Unit) Row(string caption, double length, MeasureUnit unit)
        {
            var box = new TextBox { Text = length.ToString("0.###", culture), MinWidth = 110 };
            var combo = new ComboBox { ItemsSource = names, SelectedIndex = Array.IndexOf(units, unit), MinWidth = 190 };
            dialog.Add(caption, new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { box, combo } });
            return (box, combo);
        }

        (TextBox Length, ComboBox Unit)? page = null;
        if (calibratedPoints is { } points)
            dialog.AddText(loc.Format("Measure.Calibrate.Hint", MeasureScale.Default.Format(points / MeasureUnit.Centimeter.Points(), false, culture)));
        else
        {
            dialog.AddText(loc["Measure.Scale.Hint"], hint: true);
            page = Row(loc["Measure.Scale.OnPage"], current.PageLength, current.PageUnit);
        }
        var real = Row(loc[calibratedPoints is null ? "Measure.Scale.Real" : "Measure.Calibrate.Real"],
            calibratedPoints is null ? current.RealLength : 1, current.RealUnit);
        var error = dialog.Add(null, new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, IsVisible = false });
        var first = page?.Length ?? real.Length;
        dialog.Opened += (_, _) => { first.Focus(); first.SelectAll(); };

        MeasureScale? result = null;
        bool Validate()
        {
            var realUnit = units[Math.Max(0, real.Unit.SelectedIndex)];
            if (TryParseLength(real.Length.Text, out var realLength))
            {
                if (calibratedPoints is { } length) result = MeasureScale.Calibrated(length, realLength, realUnit);
                else if (page is { } p && TryParseLength(p.Length.Text, out var pageLength))
                    result = new MeasureScale(pageLength, units[Math.Max(0, p.Unit.SelectedIndex)], realLength, realUnit);
            }
            if (result is { IsValid: true }) return true;
            result = null;
            error.Text = loc["Measure.Scale.Invalid"];
            error.IsVisible = true;
            return false;
        }

        return await dialog.ShowAsync(owner, validate: Validate) ? result : null;
    }

    /// <summary>A positive length typed with a comma or a point as the decimal separator.</summary>
    public static bool TryParseLength(string? text, out double value) =>
        double.TryParse((text ?? "").Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
        && double.IsFinite(value) && value > 0;
}
