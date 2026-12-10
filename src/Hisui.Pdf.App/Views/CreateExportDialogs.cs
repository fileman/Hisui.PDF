using Avalonia.Controls;
using Avalonia.Layout;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>Options of the images-to-PDF and page-image export, built on <see cref="FormDialog"/>.</summary>
internal static class CreateExportDialogs
{
    private static NumericUpDown Number(decimal value, decimal min, decimal max) =>
        new() { Value = Math.Clamp(value, min, max), Minimum = min, Maximum = max, FormatString = "0", Increment = 1, MinWidth = 120 };

    private static int Int(NumericUpDown box) => (int)(box.Value ?? box.Minimum);

    // ── Images to PDF ────────────────────────────────────────────────────────

    private const double PointsPerMm = 72 / 25.4;

    public static async Task<ImageImportOptions?> ImageImportAsync(Window owner, string title)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(title, 440);
        dialog.AddText(loc["Images.Intro"], hint: true);
        dialog.Add(null, new RadioButton { Content = loc["Images.Size.Image"], GroupName = "imagePageSize", IsChecked = true });
        var fitA4 = dialog.Add(null, new RadioButton { Content = loc["Images.Size.A4"], GroupName = "imagePageSize" });
        var margin = Number(10, 0, 50);
        dialog.Add(loc["Images.Margin"], margin);
        margin.IsEnabled = false;
        fitA4.IsCheckedChanged += (_, _) => margin.IsEnabled = fitA4.IsChecked == true;

        if (!await dialog.ShowAsync(owner, loc["Images.Ok"])) return null;
        return fitA4.IsChecked == true
            ? new ImageImportOptions(ImagePageSize.FitA4, Int(margin) * PointsPerMm)
            : new ImageImportOptions(ImagePageSize.ImageSize);
    }

    // ── Pages to images ──────────────────────────────────────────────────────

    public static async Task<PageImageExportChoice?> PageImageExportAsync(Window owner, PageImageExportPrompt prompt)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["Export.Images.Title"], 460);

        var format = dialog.Add(loc["Export.Images.Format"], new ComboBox
        {
            ItemsSource = new[] { loc["Export.Images.Png"], loc["Export.Images.Jpeg"], loc["Export.Images.Tiff"] },
            SelectedIndex = 0,
            MinWidth = 220,
        });
        var dpi = Number(150, IPdfPageImageExporter.MinDpi, IPdfPageImageExporter.MaxDpi);
        var quality = Number(90, 10, 100);
        dialog.Add(null, new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,12,*"),
            Children =
            {
                Captioned(loc["Export.Images.Dpi"], dpi),
                Captioned(loc["Export.Images.Quality"], quality, column: 2),
            },
        });
        quality.IsEnabled = false;
        format.SelectionChanged += (_, _) => quality.IsEnabled = format.SelectedIndex == 1;

        var caption = dialog.AddText(loc["Export.Images.Pages"]);
        caption.Classes.Add("caption");
        var all = dialog.Add(null, new RadioButton { Content = loc.Format("Export.Images.All", prompt.PageCount), GroupName = "exportPages", IsChecked = true });
        var current = dialog.Add(null, new RadioButton { Content = loc.Format("Export.Images.Current", prompt.CurrentPage), GroupName = "exportPages" });
        var range = new RadioButton { Content = loc["Export.Images.Range"], GroupName = "exportPages", IsChecked = prompt.Selection.Length > 0 };
        var rangeText = new TextBox { Text = prompt.Selection, PlaceholderText = "1-3, 5", MinWidth = 180, VerticalAlignment = VerticalAlignment.Center };
        dialog.Add(null, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { range, rangeText } });
        rangeText.GotFocus += (_, _) => range.IsChecked = true;
        var error = dialog.AddText("", hint: true);
        error.IsVisible = false;

        IReadOnlyList<int>? pages = null;
        var ok = await dialog.ShowAsync(owner, loc["Export.Images.Ok"], validate: () =>
        {
            pages = range.IsChecked == true ? PageRanges.Parse(rangeText.Text, prompt.PageCount)
                : current.IsChecked == true ? [prompt.CurrentPage - 1]
                : Enumerable.Range(0, prompt.PageCount).ToList();
            error.Text = loc.Format("Export.Images.BadRange", prompt.PageCount);
            error.IsVisible = pages is null;
            return pages is not null;
        });
        if (!ok || pages is null) return null;
        var chosen = format.SelectedIndex switch { 1 => PageImageFormat.Jpeg, 2 => PageImageFormat.Tiff, _ => PageImageFormat.Png };
        return new PageImageExportChoice(chosen, Int(dpi), pages, Int(quality));

        static StackPanel Captioned(string text, Control control, int column = 0)
        {
            var panel = new StackPanel { Spacing = 3, Children = { new TextBlock { Classes = { "caption" }, Text = text }, control } };
            Grid.SetColumn(panel, column);
            return panel;
        }
    }
}
