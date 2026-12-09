using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;

namespace Hisui.Pdf.App.Views;

/// <summary>The compare dialog: older file, newer version (the open document or another file) and how to show the result.</summary>
internal static class CompareDialogs
{
    public static async Task<CompareChoice?> SetupAsync(Window owner, ComparePrompt prompt)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["Compare.Setup.Title"], 560);
        dialog.AddText(loc["Compare.Setup.Intro"], hint: true);

        var olderPath = PathBox(loc["Compare.Setup.NoFile"]);
        var olderBrowse = new Button { Content = loc["Compare.Setup.Browse"] };
        dialog.Add(loc["Compare.Setup.Older"], Row(olderPath, olderBrowse));

        var caption = dialog.AddText(loc["Compare.Setup.Newer"]);
        caption.Classes.Add("caption");
        var useOpen = dialog.Add(null, new RadioButton
        {
            Content = loc.Format("Compare.Setup.OpenDocument", prompt.OpenDocumentName), GroupName = "compareNewer", IsChecked = true,
        });
        var useFile = dialog.Add(null, new RadioButton { Content = loc["Compare.Setup.OtherFile"], GroupName = "compareNewer" });
        var newerPath = PathBox(loc["Compare.Setup.NoFile"]);
        var newerBrowse = new Button { Content = loc["Compare.Setup.Browse"] };
        var newerRow = dialog.Add(null, Row(newerPath, newerBrowse));
        newerRow.Margin = new Avalonia.Thickness(24, 0, 0, 0);

        var show = dialog.AddText(loc["Compare.Setup.Show"]);
        show.Classes.Add("caption");
        var visual = dialog.Add(null, new RadioButton { Content = loc["Compare.Setup.Visual"], GroupName = "compareMode", IsChecked = true });
        var textMarks = dialog.Add(null, new RadioButton { Content = loc["Compare.Setup.TextMarks"], GroupName = "compareMode" });
        var error = dialog.AddText("", hint: true);
        error.Classes.Add("error-text");
        error.IsVisible = false;

        void Sync()
        {
            var other = useFile.IsChecked == true;
            newerRow.IsEnabled = other;
            // The text marks go on the open document: only when it is the newer version.
            textMarks.IsEnabled = !other;
            if (other && textMarks.IsChecked == true) visual.IsChecked = true; // the only mode left: one mode stays selected
        }
        useFile.IsCheckedChanged += (_, _) => Sync();
        Sync();

        olderBrowse.Click += async (_, _) => { if (await PickAsync(dialog) is { } path) olderPath.Text = path; };
        newerBrowse.Click += async (_, _) =>
        {
            if (await PickAsync(dialog) is not { } path) return;
            newerPath.Text = path;
            useFile.IsChecked = true;
        };
        dialog.Opened += async (_, _) => { if (await PickAsync(dialog) is { } path) olderPath.Text = path; };

        var ok = await dialog.ShowAsync(owner, loc["Compare.Setup.Ok"], validate: () =>
        {
            error.Text = string.IsNullOrEmpty(olderPath.Text) ? loc["Compare.Setup.NeedOlder"]
                : useFile.IsChecked == true && string.IsNullOrEmpty(newerPath.Text) ? loc["Compare.Setup.NeedNewer"]
                : "";
            error.IsVisible = error.Text.Length > 0;
            return !error.IsVisible;
        });
        if (!ok || string.IsNullOrEmpty(olderPath.Text)) return null;
        var newer = useFile.IsChecked == true ? newerPath.Text : null;
        return new CompareChoice(olderPath.Text, newer, newer is null && textMarks.IsChecked == true ? CompareMode.TextMarks : CompareMode.Visual);

        static TextBox PathBox(string placeholder) =>
            new() { IsReadOnly = true, PlaceholderText = placeholder, VerticalAlignment = VerticalAlignment.Center };

        static Grid Row(Control box, Control button)
        {
            Grid.SetColumn(button, 2);
            return new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto"), Children = { box, button } };
        }
    }

    /// <summary>A PDF picked with the dialog's own picker (so it opens over the dialog); null if cancelled.</summary>
    private static async Task<string?> PickAsync(Window dialog)
    {
        var loc = Localizer.Instance;
        var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = loc["Picker.OpenPdf"],
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(loc["Picker.PdfType"]) { Patterns = ["*.pdf"] }],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }
}
