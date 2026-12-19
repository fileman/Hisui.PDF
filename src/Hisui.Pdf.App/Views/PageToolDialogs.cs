using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>Crop, page label, page position and replace prompts for the page tools, built on <see cref="FormDialog"/>.</summary>
internal static class PageToolDialogs
{
    private const double MmPerPoint = 25.4 / 72;

    private static NumericUpDown Number(decimal value, decimal min, decimal max, string format = "0") =>
        new() { Value = Math.Clamp(value, min, max), Minimum = min, Maximum = max, FormatString = format, Increment = 1, MinWidth = 120 };

    private static int Int(NumericUpDown box) => (int)(box.Value ?? box.Minimum);

    /// <summary>Two captioned controls side by side.</summary>
    private static Grid Pair(string leftCaption, Control left, string rightCaption, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };
        grid.Children.Add(Captioned(leftCaption, left));
        var second = Captioned(rightCaption, right);
        Grid.SetColumn(second, 2);
        grid.Children.Add(second);
        return grid;

        static StackPanel Captioned(string caption, Control control) =>
            new() { Spacing = 3, Children = { new TextBlock { Classes = { "caption" }, Text = caption }, control } };
    }

    // ── Crop ─────────────────────────────────────────────────────────────────

    public static async Task<CropChoice?> CropAsync(Window owner, CropPrompt prompt)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["Crop.Title"], 500);
        dialog.AddText(loc["Crop.Intro"], hint: true);

        var unit = dialog.Add(loc["Crop.Unit"], new ComboBox { ItemsSource = new[] { loc["Crop.UnitMm"], loc["Crop.UnitPt"] }, SelectedIndex = 0, MinWidth = 160 });
        var inMm = true;
        decimal Shown(double points) => (decimal)Math.Round(inMm ? points * MmPerPoint : points, 2);
        double Points(NumericUpDown box) => (double)(box.Value ?? 0) / (inMm ? MmPerPoint : 1);

        var top = Number(Shown(prompt.Initial.Top), 0, 100000, "0.##");
        var bottom = Number(Shown(prompt.Initial.Bottom), 0, 100000, "0.##");
        var left = Number(Shown(prompt.Initial.Left), 0, 100000, "0.##");
        var right = Number(Shown(prompt.Initial.Right), 0, 100000, "0.##");
        dialog.Add(null, Pair(loc["Crop.Top"], top, loc["Crop.Bottom"], bottom));
        dialog.Add(null, Pair(loc["Crop.Left"], left, loc["Crop.Right"], right));
        var size = dialog.AddText("", hint: true);
        void ShowSize() => size.Text = loc.Format("Crop.PageSize", Shown(prompt.PageWidth), Shown(prompt.PageHeight), inMm ? "mm" : "pt");
        ShowSize();
        unit.SelectionChanged += (_, _) =>
        {
            var points = new[] { top, bottom, left, right }.Select(Points).ToArray();
            inMm = unit.SelectedIndex == 0;
            top.Value = Shown(points[0]);
            bottom.Value = Shown(points[1]);
            left.Value = Shown(points[2]);
            right.Value = Shown(points[3]);
            ShowSize();
        };

        var scopeCaption = dialog.AddText(loc["Crop.ApplyTo"]);
        scopeCaption.Classes.Add("caption");
        RadioButton Scope(string text, bool isChecked = false) => dialog.Add(null, new RadioButton { Content = text, GroupName = "cropScope", IsChecked = isChecked });
        var selected = Scope(loc.Format("Crop.Selected", prompt.SelectedCount), isChecked: true);
        var all = Scope(loc.Format("Crop.All", prompt.PageCount));
        var odd = Scope(loc["Crop.Odd"]);
        var even = Scope(loc["Crop.Even"]);
        var range = Scope(loc["Crop.Range"]);
        var from = Number(1, 1, Math.Max(1, prompt.PageCount));
        var to = Number(prompt.PageCount, 1, Math.Max(1, prompt.PageCount));
        var rangeRow = dialog.Add(null, Pair(loc["Crop.From"], from, loc["Crop.To"], to));
        rangeRow.Margin = new Thickness(24, 0, 0, 0);
        from.GotFocus += (_, _) => range.IsChecked = true;
        to.GotFocus += (_, _) => range.IsChecked = true;

        var remove = dialog.Add(null, new CheckBox { Content = loc["Crop.Remove"], IsChecked = false });
        remove.IsCheckedChanged += (_, _) =>
        {
            foreach (var box in new[] { top, bottom, left, right }) box.IsEnabled = remove.IsChecked != true;
        };
        var error = dialog.AddText("", hint: true);
        error.IsVisible = false;

        var ok = await dialog.ShowAsync(owner, loc["Crop.Apply"], () =>
        {
            error.IsVisible = false;
            if (range.IsChecked == true && Int(from) > Int(to)) return Fail(loc["Crop.BadRange"]);
            if (remove.IsChecked == true) return true;
            // Checked on the current page; another page too small for these margins is skipped (and reported).
            if (Points(left) + Points(right) > prompt.PageWidth - PageCrop.MinSide || Points(top) + Points(bottom) > prompt.PageHeight - PageCrop.MinSide)
                return Fail(loc["Crop.TooLarge"]);
            return true;
        });
        if (!ok) return null;

        var scope = all.IsChecked == true ? CropScope.All : odd.IsChecked == true ? CropScope.Odd : even.IsChecked == true ? CropScope.Even
            : range.IsChecked == true ? CropScope.Range : CropScope.Selected;
        return new CropChoice(new PageMargins(Points(left), Points(top), Points(right), Points(bottom)), scope, Int(from), Int(to), remove.IsChecked == true);

        bool Fail(string message)
        {
            error.Text = message;
            error.IsVisible = true;
            return false;
        }
    }

    // ── Page labels ──────────────────────────────────────────────────────────

    private static readonly PageLabelStyle[] Styles =
    [
        PageLabelStyle.Decimal, PageLabelStyle.RomanLower, PageLabelStyle.RomanUpper,
        PageLabelStyle.LettersLower, PageLabelStyle.LettersUpper, PageLabelStyle.None,
    ];

    public static async Task<PageLabelChoice?> PageLabelsAsync(Window owner, PageLabelPrompt prompt)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["PageLabels.Title"], 480);
        dialog.AddText(prompt.Summary.Length == 0 ? loc["PageLabels.None"] : loc["PageLabels.Current"] + Environment.NewLine + prompt.Summary, hint: true);

        var from = Number(prompt.From, 1, prompt.PageCount);
        var to = Number(prompt.To, 1, prompt.PageCount);
        dialog.Add(null, Pair(loc["PageLabels.From"], from, loc["PageLabels.To"], to));
        var style = dialog.Add(loc["PageLabels.Style"], new ComboBox
        {
            ItemsSource = Styles.Select(s => loc["PageLabels.Style." + s]).ToList(),
            SelectedIndex = Math.Max(0, Array.IndexOf(Styles, prompt.Current?.Style ?? PageLabelStyle.Decimal)),
            MinWidth = 220,
        });
        var prefix = dialog.Add(loc["PageLabels.Prefix"], new TextBox { Text = prompt.Current?.Prefix ?? "" });
        // Starts from the number page From carries now: re-editing a range keeps its numbering.
        var first = dialog.Add(loc["PageLabels.First"], Number((int)Math.Clamp(prompt.FromNumber, 1, 99999), 1, 99999));
        var preview = dialog.AddText("", hint: true);
        var clear = dialog.Add(null, new CheckBox { Content = loc["PageLabels.Clear"] });

        PageLabelStyle Style() => Styles[Math.Max(0, style.SelectedIndex)];
        void Preview() => preview.Text = loc.Format("PageLabels.Preview", string.Join(", ",
            Enumerable.Range(0, 3).Select(k => (prefix.Text ?? "") + PageLabelRanges.FormatNumber(Style(), Int(first) + k))));
        Preview();
        style.SelectionChanged += (_, _) => Preview();
        prefix.TextChanged += (_, _) => Preview();
        first.ValueChanged += (_, _) => Preview();
        clear.IsCheckedChanged += (_, _) =>
        {
            foreach (var control in new Control[] { from, to, style, prefix, first }) control.IsEnabled = clear.IsChecked != true;
        };

        var ok = await dialog.ShowAsync(owner, validate: () => clear.IsChecked == true || Int(from) <= Int(to));
        if (!ok) return null;
        return new PageLabelChoice(clear.IsChecked == true, Int(from), Int(to), Style(), prefix.Text ?? "", Int(first));
    }

    // ── Page position (insert from a file, move pages) ───────────────────────

    public static async Task<PagePositionChoice?> PagePositionAsync(Window owner, PagePositionPrompt prompt)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(prompt.Title, 460);

        NumericUpDown? fileFrom = null, fileTo = null;
        if (prompt.FileName is { } name && prompt.FilePageCount > 0)
        {
            dialog.AddText(loc.Format("PageTools.File", name, prompt.FilePageCount));
            fileFrom = Number(1, 1, prompt.FilePageCount);
            fileTo = Number(prompt.FilePageCount, 1, prompt.FilePageCount);
            dialog.Add(null, Pair(loc["PageTools.FileFrom"], fileFrom, loc["PageTools.FileTo"], fileTo));
        }

        RadioButton? before = null, after = null;
        NumericUpDown? page = null;
        if (prompt.PageCount > 0)
        {
            var caption = dialog.AddText(loc["PageTools.Position"]);
            caption.Classes.Add("caption");
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            before = new RadioButton { Content = loc["PageTools.Before"], GroupName = "pagePosition", IsChecked = prompt.DefaultAfterPage == 0 };
            after = new RadioButton { Content = loc["PageTools.After"], GroupName = "pagePosition", IsChecked = prompt.DefaultAfterPage > 0 };
            page = Number(Math.Max(1, prompt.DefaultAfterPage), 1, prompt.PageCount);
            row.Children.Add(before);
            row.Children.Add(after);
            row.Children.Add(page);
            dialog.Add(null, row);
            dialog.AddText(loc.Format("PageTools.PageCount", prompt.PageCount), hint: true);
        }

        var ok = await dialog.ShowAsync(owner, validate: () => fileFrom is null || Int(fileFrom) <= Int(fileTo!));
        if (!ok) return null;
        var insertBefore = page is null ? 0 : after!.IsChecked == true ? Int(page) : Int(page) - 1;
        return new PagePositionChoice(insertBefore,
            fileFrom is null ? 0 : Int(fileFrom) - 1, fileTo is null ? Math.Max(0, prompt.FilePageCount - 1) : Int(fileTo) - 1);
    }

    // ── Split ────────────────────────────────────────────────────────────────

    public static async Task<SplitChoice?> SplitAsync(Window owner, SplitPrompt prompt)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["Split.Title"], 500);
        dialog.AddText(loc.Format("Split.Intro", prompt.PageCount), hint: true);

        RadioButton Mode(string text, bool isChecked = false) => dialog.Add(null, new RadioButton { Content = text, GroupName = "splitMode", IsChecked = isChecked });
        T Indented<T>(T control) where T : Control
        {
            control.Margin = new Thickness(24, 0, 0, 0);
            return control;
        }

        var single = Mode(loc["Split.SinglePages"], isChecked: true);

        var byRanges = Mode(loc["Split.Ranges"]);
        var ranges = dialog.Add(null, Indented(new TextBox { Name = "SplitRanges", PlaceholderText = "1-3, 4-10" }));
        Indented(dialog.AddText(loc["Split.RangesHint"], hint: true));
        ranges.GotFocus += (_, _) => byRanges.IsChecked = true;

        var everyN = Mode(loc["Split.EveryN"]);
        var perFile = Number(Math.Min(2, Math.Max(1, prompt.PageCount)), 1, Math.Max(1, prompt.PageCount));
        dialog.Add(null, Indented(new StackPanel { Spacing = 3, Children = { new TextBlock { Classes = { "caption" }, Text = loc["Split.PagesPerFile"] }, perFile } }));
        perFile.HorizontalAlignment = HorizontalAlignment.Left;
        perFile.GotFocus += (_, _) => everyN.IsChecked = true;

        var byBookmarks = Mode(prompt.BookmarkCount > 0 ? loc.Format("Split.Bookmarks", prompt.BookmarkCount) : loc["Split.BookmarksNone"]);
        byBookmarks.IsEnabled = prompt.BookmarkCount > 0;

        var bySize = Mode(loc["Split.MaxSize"]);
        var megabytes = Number(10, (decimal)SplitChoice.MinMegabytes, 100000, "0.##");
        megabytes.HorizontalAlignment = HorizontalAlignment.Left;
        dialog.Add(null, Indented(new StackPanel { Spacing = 3, Children = { new TextBlock { Classes = { "caption" }, Text = loc["Split.MaxSizeMb"] }, megabytes } }));
        Indented(dialog.AddText(loc["Split.MaxSizeHint"], hint: true));
        megabytes.GotFocus += (_, _) => bySize.IsChecked = true;

        dialog.AddText(loc["Split.Names"], hint: true);
        var error = dialog.AddText("", hint: true);
        error.IsVisible = false;

        SplitChoice? choice = null;
        var ok = await dialog.ShowAsync(owner, loc["Cmd.Split"], () =>
        {
            var mode = byRanges.IsChecked == true ? SplitMode.Ranges : everyN.IsChecked == true ? SplitMode.EveryN
                : byBookmarks.IsChecked == true ? SplitMode.Bookmarks : bySize.IsChecked == true ? SplitMode.MaxSize : SplitMode.SinglePages;
            choice = SplitChoice.Create(mode, prompt, ranges.Text, Int(perFile), (double)(megabytes.Value ?? 0), out var errorKey);
            error.IsVisible = choice is null;
            if (choice is null) error.Text = loc.Format(errorKey!, prompt.PageCount);
            return choice is not null;
        });
        return ok ? choice : null;
    }

    // ── Replace ──────────────────────────────────────────────────────────────

    public static async Task<ReplaceChoice?> ReplaceAsync(Window owner, ReplacePrompt prompt)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["PageTools.Replace.Title"], 480);
        dialog.AddText(loc["PageTools.Replace.Intro"], hint: true);
        var from = Number(prompt.From, 1, prompt.PageCount);
        var to = Number(prompt.To, 1, prompt.PageCount);
        dialog.Add(null, Pair(loc["PageTools.Replace.From"], from, loc["PageTools.Replace.To"], to));
        dialog.AddText(loc.Format("PageTools.File", prompt.FileName, prompt.FilePageCount));
        var fileFrom = Number(1, 1, prompt.FilePageCount);
        var fileTo = Number(Math.Min(prompt.FilePageCount, prompt.To - prompt.From + 1), 1, prompt.FilePageCount);
        dialog.Add(null, Pair(loc["PageTools.FileFrom"], fileFrom, loc["PageTools.FileTo"], fileTo));

        var ok = await dialog.ShowAsync(owner, loc["PageTools.Replace.Apply"], () => Int(from) <= Int(to) && Int(fileFrom) <= Int(fileTo));
        if (!ok) return null;
        return new ReplaceChoice(Int(from) - 1, Int(to) - 1, Int(fileFrom) - 1, Int(fileTo) - 1);
    }
}
