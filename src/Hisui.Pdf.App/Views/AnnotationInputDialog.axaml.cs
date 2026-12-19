using System.IO;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

public partial class AnnotationInputDialog : Window
{
    private readonly AnnotationTool _tool;
    private byte[]? _imageBytes;

    // The options last applied per markup tool, so the next drawing starts from them (for the running session).
    private static readonly Dictionary<AnnotationTool, AnnotationInputModel> s_lastMarkup = [];
    private static bool s_stampDate, s_stampUser;

    /// <summary>The stamps on offer: PDF stamp name and its default colour (green = positive, red = negative, blue = neutral).</summary>
    private static readonly (string Name, string Color)[] Stamps =
    [
        ("Approved", "#1E7B34"), ("Draft", "#1F4E9E"), ("Confidential", "#C00000"), ("Final", "#1E7B34"),
        ("NotApproved", "#C00000"), ("Void", "#C00000"), ("SignHere", "#1F4E9E"), ("Custom", "#C00000"),
    ];

    public AnnotationInputModel? Result { get; private set; }

    /// <summary>The user chose to remove the existing watermark (the dialog closes with true and no Result).</summary>
    public bool RemoveRequested { get; private set; }

    /// <summary>Edits the document's watermark: its text and settings fill the form, and it can be removed.</summary>
    public void LoadWatermark(WatermarkInfo existing)
    {
        SetText("ToolLabel", Localizer.Instance["DialogTool.WatermarkEdit"]);
        SetText("AnnotTextBox", existing.Text);
        SetText("ColorInput", existing.Options.ColorHex);
        SetNumber("OpacityInput", existing.Options.Opacity);
        SetNumber("WmFontSizeInput", existing.Options.FontSizePoints);
        SetNumber("WmRotationInput", existing.Options.RotationDegrees);
        if (this.FindControl<Button>("RemoveButton") is { } remove)
        {
            remove.IsVisible = true;
            remove.Click += (_, _) => { RemoveRequested = true; Close(true); };
        }
    }

    /// <summary>The current text in the editor — used by the TextEdit replacement flow.</summary>
    public string InputText => GetText("AnnotTextBox") ?? string.Empty;

    public AnnotationInputDialog(AnnotationTool tool, string? initialText = null)
    {
        InitializeComponent();
        _tool = tool;

        ConfigureForTool(tool, initialText);
        WireButtons();
        WireBrowseImage();

        // Focus the most relevant field once the dialog is shown.
        Opened += (_, _) =>
        {
            if (RequiresText(tool)) this.FindControl<TextBox>("AnnotTextBox")?.Focus();
            else this.FindControl<TextBox>("ColorInput")?.Focus();
        };
    }

    // ── Configuration ─────────────────────────────────────────────────────────

    private void ConfigureForTool(AnnotationTool tool, string? initialText)
    {
        SetText("ToolLabel", ToolDisplayName(tool));
        SetText("HintLabel", ToolHint(tool));

        switch (tool)
        {
            case AnnotationTool.Highlight:
                Show("ColorSection");
                Show("OpacitySection");
                SetText("ColorInput", "#FFFF00");
                break;

            case AnnotationTool.Rectangle:
                Show("ColorSection");
                Show("FillSection");
                Show("LineWidthSection");
                SetText("ColorInput", "#FF0000");
                break;

            case AnnotationTool.FreeText:
                Show("TextSection");
                Show("ColorSection");
                SetText("ColorInput", "#000000");
                SetText("TextLabel", Localizer.Instance["Label.Text"]);
                if (initialText is not null) SetText("AnnotTextBox", initialText);
                break;

            case AnnotationTool.StickyNote:
                Show("TextSection");
                SetText("TextLabel", Localizer.Instance["Label.Note"]);
                if (initialText is not null) SetText("AnnotTextBox", initialText);
                break;

            case AnnotationTool.TextEdit:
                Show("TextSection");
                SetText("TextLabel", Localizer.Instance["Label.NewText"]);
                if (initialText is not null) SetText("AnnotTextBox", initialText);
                break;

            case AnnotationTool.FormText:
            case AnnotationTool.FormCheckBox:
                Show("FieldNameSection");
                break;

            case AnnotationTool.FormSignature:
                Show("FieldNameSection");
                break;

            case AnnotationTool.FormRadio:
                Show("FieldNameSection");
                Show("TextSection");
                SetText("TextLabel", Localizer.Instance["Label.RadioChoice"]);
                break;

            case AnnotationTool.FormComboBox:
            case AnnotationTool.FormListBox:
                Show("FieldNameSection");
                Show("TextSection");
                SetText("TextLabel", Localizer.Instance["Label.ComboOptions"]);
                break;

            case AnnotationTool.ImageOverlay:
                Show("ImageSection");
                break;

            case AnnotationTool.Underline or AnnotationTool.StrikeOut or AnnotationTool.Squiggly:
                Show("ColorSection");
                Show("OpacitySection");
                SetText("ColorInput", tool == AnnotationTool.Underline ? "#0000FF" : tool == AnnotationTool.StrikeOut ? "#FF0000" : "#00A000");
                SetNumber("OpacityInput", 1.0);
                RestoreMarkup(tool);
                break;

            case AnnotationTool.Line or AnnotationTool.Arrow or AnnotationTool.Polyline or AnnotationTool.Ink
                or AnnotationTool.Ellipse or AnnotationTool.Polygon:
                Show("ColorSection");
                Show("LineWidthSection");
                Show("OpacitySection");
                if (tool is AnnotationTool.Ellipse or AnnotationTool.Polygon) Show("FillSection");
                SetText("ColorInput", "#FF0000");
                SetNumber("OpacityInput", 1.0);
                RestoreMarkup(tool);
                break;

            case AnnotationTool.Stamp:
                ConfigureStamp();
                break;

            case AnnotationTool.Watermark:
                Show("TextSection");
                Show("ColorSection");
                Show("OpacitySection");
                Show("WatermarkSection");
                SetText("ColorInput", "#808080");
                SetText("TextLabel", Localizer.Instance["Label.WatermarkText"]);
                SetNumber("OpacityInput", 0.25);
                break;
        }

        // The look-only tools start from what the command bar shows for them.
        if (ToolStyles.Has(tool)) Restore(ToolStyles.For(tool));
    }

    /// <summary>Starts a markup tool's form from the options applied to it last.</summary>
    private void RestoreMarkup(AnnotationTool tool)
    {
        if (s_lastMarkup.TryGetValue(tool, out var last)) Restore(last);
    }

    private void Restore(AnnotationInputModel last)
    {
        SetText("ColorInput", last.ColorHex);
        SetNumber("OpacityInput", last.Opacity);
        SetNumber("LineWidthInput", last.LineWidth);
        if (last.FillHex is not null && this.FindControl<CheckBox>("FillCheck") is { } fill)
        {
            fill.IsChecked = true;
            SetText("FillInput", last.FillHex);
        }
    }

    private void ConfigureStamp()
    {
        Show("StampSection");
        Show("ColorSection");
        Show("OpacitySection");
        SetNumber("OpacityInput", 1.0);
        if (this.FindControl<ComboBox>("StampCombo") is not { } combo) return;
        foreach (var (name, _) in Stamps) combo.Items.Add(Localizer.Instance["MarkupStamp.Name." + name]);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0) return;
            SetText("ColorInput", Stamps[combo.SelectedIndex].Color);
            if (this.FindControl<Control>("StampCustomSection") is { } custom) custom.IsVisible = Stamps[combo.SelectedIndex].Name == "Custom";
        };
        var last = s_lastMarkup.GetValueOrDefault(AnnotationTool.Stamp);
        combo.SelectedIndex = Math.Max(0, Array.FindIndex(Stamps, st => st.Name == last?.StampName));
        if (last is not null)
        {
            SetText("ColorInput", last.ColorHex);
            SetNumber("OpacityInput", last.Opacity);
            if (last.StampName == "Custom") SetText("StampTextBox", last.Text);
        }
        if (this.FindControl<CheckBox>("StampDateCheck") is { } date) date.IsChecked = s_stampDate;
        if (this.FindControl<CheckBox>("StampUserCheck") is { } user) user.IsChecked = s_stampUser;
    }

    private void WireButtons()
    {
        if (this.FindControl<Button>("ApplyButton") is { } applyBtn)
            applyBtn.Click += (_, _) => ApplyAndClose();
        if (this.FindControl<Button>("CancelButton") is { } cancelBtn)
            cancelBtn.Click += (_, _) => Close(false);
    }

    private void WireBrowseImage()
    {
        if (this.FindControl<Button>("BrowseImageButton") is { } browseBtn)
            browseBtn.Click += async (_, _) => await PickImageAsync();
    }

    // ── Apply + validation ────────────────────────────────────────────────────

    private void ApplyAndClose()
    {
        var text = GetText("AnnotTextBox") ?? string.Empty;

        if (RequiresText(_tool) && string.IsNullOrWhiteSpace(text))
        {
            ShowError(Localizer.Instance["Error.TextRequired"]);
            return;
        }
        if (_tool == AnnotationTool.ImageOverlay && _imageBytes is null)
        {
            ShowError(Localizer.Instance["Error.ImageRequired"]);
            return;
        }

        var colorHex = NormalizeHex(GetText("ColorInput"), "#000000");
        var opacity = Math.Clamp(GetNumber("OpacityInput", 0.4), 0.1, 1.0);
        var lineWidth = Math.Max(GetNumber("LineWidthInput", 2.0), 0.1);
        var wmFontSize = Math.Max(GetNumber("WmFontSizeInput", 48), 6);
        var wmRotation = GetNumber("WmRotationInput", 45);

        string? fillHex = null;
        if (this.FindControl<CheckBox>("FillCheck")?.IsChecked == true)
            fillHex = NormalizeHex(GetText("FillInput"), "#FFFFFF");

        WatermarkOptions? watermarkOpts = null;
        if (_tool == AnnotationTool.Watermark)
            watermarkOpts = new WatermarkOptions
            {
                ColorHex = colorHex,
                Opacity = opacity,
                FontSizePoints = wmFontSize,
                RotationDegrees = wmRotation,
            };

        string? stampName = null, subtitle = null;
        if (_tool == AnnotationTool.Stamp)
        {
            var index = this.FindControl<ComboBox>("StampCombo")?.SelectedIndex ?? 0;
            stampName = Stamps[Math.Clamp(index, 0, Stamps.Length - 1)].Name;
            text = stampName == "Custom" ? (GetText("StampTextBox") ?? string.Empty).Trim() : Localizer.Instance["MarkupStamp.Label." + stampName];
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowError(Localizer.Instance["Error.TextRequired"]);
                return;
            }
            s_stampDate = this.FindControl<CheckBox>("StampDateCheck")?.IsChecked == true;
            s_stampUser = this.FindControl<CheckBox>("StampUserCheck")?.IsChecked == true;
            // Fixed now: moving the stamp later keeps the date it was made on.
            var parts = new List<string>();
            if (s_stampUser) parts.Add(Environment.UserName);
            if (s_stampDate) parts.Add(DateTime.Now.ToString("g", System.Globalization.CultureInfo.CurrentCulture));
            subtitle = parts.Count > 0 ? string.Join(" · ", parts) : null;
        }

        Result = new AnnotationInputModel
        {
            Tool = _tool,
            Text = text,
            FieldName = GetText("FieldNameBox"),
            ColorHex = colorHex,
            FillHex = fillHex,
            Opacity = opacity,
            LineWidth = lineWidth,
            ImageBytes = _imageBytes,
            WatermarkOptions = watermarkOpts,
            StampName = stampName,
            Subtitle = subtitle,
        };
        if (_tool.IsMarkupAnnotation()) s_lastMarkup[_tool] = Result;
        ToolStyles.Set(Result);

        Close(true);
    }

    private static bool RequiresText(AnnotationTool tool) => tool is
        AnnotationTool.FreeText or AnnotationTool.StickyNote or
        AnnotationTool.TextEdit or AnnotationTool.Watermark or
        AnnotationTool.FormComboBox or AnnotationTool.FormListBox;

    private void ShowError(string message)
    {
        if (this.FindControl<TextBlock>("ErrorLabel") is { } label) label.Text = message;
        if (this.FindControl<Border>("ErrorBanner") is { } banner) banner.IsVisible = true;
    }

    // ── Image picker ──────────────────────────────────────────────────────────

    private async Task PickImageAsync()
    {
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;

        var imageType = new FilePickerFileType(Localizer.Instance["Picker.Images"])
        {
            Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif"],
        };

        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localizer.Instance["Picker.ChooseImage"],
            AllowMultiple = false,
            FileTypeFilter = [imageType],
        });

        if (files.Count == 0) return;
        var path = files[0].TryGetLocalPath();
        if (path is null) return;

        _imageBytes = await File.ReadAllBytesAsync(path);
        SetText("ImagePathBox", Path.GetFileName(path));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void Show(string controlName)
    {
        if (this.FindControl<Control>(controlName) is { } ctrl)
            ctrl.IsVisible = true;
    }

    // Looks up by base Control type to avoid Avalonia's FindControl<T> throwing on a type mismatch.
    private void SetText(string controlName, string value)
    {
        switch (this.FindControl<Control>(controlName))
        {
            case TextBox tb: tb.Text = value; break;
            case TextBlock tbl: tbl.Text = value; break;
        }
    }

    private string? GetText(string controlName) =>
        this.FindControl<Control>(controlName) is TextBox tb ? tb.Text : null;

    private double GetNumber(string controlName, double fallback) =>
        this.FindControl<Control>(controlName) is NumericUpDown { Value: { } d } ? (double)d : fallback;

    private void SetNumber(string controlName, double value)
    {
        if (this.FindControl<Control>(controlName) is NumericUpDown nud)
            nud.Value = (decimal)value;
    }

    private static string NormalizeHex(string? value, string fallback)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return fallback;
        if (!s.StartsWith('#')) s = "#" + s;
        return (s.Length == 4 || s.Length == 7) ? s : fallback;
    }

    private static string ToolDisplayName(AnnotationTool tool) => Localizer.Instance[tool switch
    {
        AnnotationTool.Highlight    => "DialogTool.Highlight",
        AnnotationTool.Rectangle    => "DialogTool.Rectangle",
        AnnotationTool.FreeText     => "DialogTool.FreeText",
        AnnotationTool.StickyNote   => "DialogTool.StickyNote",
        AnnotationTool.TextEdit     => "DialogTool.TextEdit",
        AnnotationTool.ImageOverlay => "DialogTool.ImageOverlay",
        AnnotationTool.Watermark    => "DialogTool.Watermark",
        AnnotationTool.FormText     => "DialogTool.FormText",
        AnnotationTool.FormCheckBox => "DialogTool.FormCheckBox",
        AnnotationTool.FormComboBox => "DialogTool.FormComboBox",
        AnnotationTool.FormRadio    => "DialogTool.FormRadio",
        AnnotationTool.FormListBox  => "DialogTool.FormListBox",
        AnnotationTool.FormSignature => "DialogTool.FormSignature",
        _ when tool.IsMarkupAnnotation() => "Tool." + tool,
        _                           => "DialogTool.Default",
    }];

    private static string ToolHint(AnnotationTool tool) => tool switch
    {
        AnnotationTool.Highlight    => Localizer.Instance["Hint.Highlight"],
        AnnotationTool.Rectangle    => Localizer.Instance["Hint.Rectangle"],
        AnnotationTool.FreeText     => Localizer.Instance["Hint.FreeText"],
        AnnotationTool.StickyNote   => Localizer.Instance["Hint.StickyNote"],
        AnnotationTool.TextEdit     => Localizer.Instance["Hint.TextEdit"],
        AnnotationTool.ImageOverlay => Localizer.Instance["Hint.ImageOverlay"],
        AnnotationTool.Watermark    => Localizer.Instance["Hint.Watermark"],
        AnnotationTool.FormText or AnnotationTool.FormCheckBox or AnnotationTool.FormComboBox or
        AnnotationTool.FormRadio or AnnotationTool.FormListBox or AnnotationTool.FormSignature
                                    => Localizer.Instance["Hint.FormField"],
        _ when tool.IsTextMarkup()  => Localizer.Instance["Hint.TextMarkup"],
        AnnotationTool.Stamp        => Localizer.Instance["Hint.Stamp"],
        _ when tool.IsMarkupAnnotation() => Localizer.Instance["Hint.Shape"],
        _                           => string.Empty,
    };
}
