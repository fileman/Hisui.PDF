using Avalonia.Controls;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>Form field properties (name, tooltip, flags, font, alignment, format, options, calculation), built on
/// <see cref="FormDialog"/>.</summary>
internal static class FieldPropertiesDialog
{
    /// <param name="count">Selected fields: above 1 name, description and calculation are hidden and changes go to all.</param>
    /// <param name="operands">Text fields a calculation of this field can use (page order).</param>
    public static async Task<FormFieldProperties?> ShowAsync(Window owner, FormFieldProperties p, int count = 1, IReadOnlyList<string>? operands = null)
    {
        var loc = Localizer.Instance;
        var multi = count > 1;
        var dialog = new FormDialog(multi ? loc.Format("FieldProps.TitleMulti", count) : loc.Format("FieldProps.Title", p.Name), 440);
        var isText = p.Type == PdfFormFieldType.Text;
        var isChoice = p.Type is PdfFormFieldType.ComboBox or PdfFormFieldType.ListBox;

        var name = new TextBox { Text = p.Name };
        if (!multi) dialog.Add(loc["FieldProps.Name"], name);
        // Name and description belong to one field: hidden when editing several (each keeps its own).
        var tooltip = new TextBox { Text = p.Tooltip ?? "" };
        if (!multi) dialog.Add(loc["FieldProps.Tooltip"], tooltip);
        var required = dialog.Add(null, new CheckBox { Content = loc["FieldProps.Required"], IsChecked = p.Required });
        var readOnly = dialog.Add(null, new CheckBox { Content = loc["FieldProps.ReadOnly"], IsChecked = p.ReadOnly });

        CheckBox? multiline = null;
        NumericUpDown? maxLen = null, fontSize = null, decimals = null;
        ComboBox? font = null, align = null, format = null;
        TextBox? datePattern = null, options = null;
        if (isText || isChoice)
        {
            font = dialog.Add(loc["FieldProps.Font"], new ComboBox
            {
                ItemsSource = new[] { "Helvetica", "Times", "Courier" },
                SelectedIndex = p.FontName switch { "TiRo" => 1, "Cour" => 2, _ => 0 },
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            });
            fontSize = dialog.Add(loc["FieldProps.FontSize"], new NumericUpDown { Value = (decimal)p.FontSize, Minimum = 0, Maximum = 72, Increment = 1, FormatString = "0.#" });
            align = dialog.Add(loc["FieldProps.Alignment"], new ComboBox
            {
                ItemsSource = new[] { loc["FieldProps.Left"], loc["FieldProps.Center"], loc["FieldProps.Right"] },
                SelectedIndex = (int)p.Alignment,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            });
        }
        if (isText)
        {
            multiline = dialog.Add(null, new CheckBox { Content = loc["FieldProps.Multiline"], IsChecked = p.Multiline });
            maxLen = dialog.Add(loc["FieldProps.MaxLength"], new NumericUpDown { Value = p.MaxLength ?? 0, Minimum = 0, Maximum = 10000, Increment = 1, FormatString = "0" });
            format = dialog.Add(loc["FieldProps.Format"], new ComboBox
            {
                ItemsSource = new[] { loc["FieldProps.FormatNone"], loc["FieldProps.FormatNumber"], loc["FieldProps.FormatCurrency"], loc["FieldProps.FormatPercent"], loc["FieldProps.FormatDate"] },
                SelectedIndex = (int)p.Format,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            });
            decimals = dialog.Add(loc["FieldProps.Decimals"], new NumericUpDown { Value = p.Decimals, Minimum = 0, Maximum = 10, Increment = 1, FormatString = "0" });
            datePattern = dialog.Add(loc["FieldProps.DatePattern"], new TextBox { Text = p.DatePattern });
        }
        if (isChoice)
            options = dialog.Add(loc["FieldProps.Options"], new TextBox { Text = string.Join('\n', p.Options), AcceptsReturn = true, Height = 110, TextWrapping = Avalonia.Media.TextWrapping.NoWrap });

        // Calculation (one text field): none, or an operation over other text fields. A script the app does not run is
        // only reported, never edited. Where the document's own scripts redefine the calculation function, none can be
        // defined and an existing one can only be removed.
        ComboBox? calculation = null;
        ListBox? calcFields = null;
        var calcNames = new List<string>();
        string[] operations = [loc["FieldProps.CalcNone"], loc["FieldProps.CalcSum"], loc["FieldProps.CalcProduct"], loc["FieldProps.CalcAverage"], loc["FieldProps.CalcMin"], loc["FieldProps.CalcMax"]];
        var redefined = isText && !multi && !p.HasScriptCalculation && p.CalculationRedefined;
        if (isText && !multi && p.HasScriptCalculation)
            dialog.Add(loc["FieldProps.Calculation"], new TextBlock { Text = loc["FieldProps.CalcScript"], TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "dialog-hint" } });
        else if (redefined)
        {
            if (p.Calculation is { } existing)
            {
                calculation = dialog.Add(loc["FieldProps.Calculation"], new ComboBox
                {
                    ItemsSource = new[] { operations[0], operations[(int)existing.Operation + 1] }, // remove it, or keep it as it is
                    SelectedIndex = 1,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                });
                calcNames = existing.Operands.ToList();
                dialog.Add(loc["FieldProps.CalcFields"], new ListBox { ItemsSource = calcNames, MaxHeight = 150, IsEnabled = false });
            }
            dialog.AddText(loc["FieldProps.CalcRedefined"], hint: true);
        }
        else if (isText && !multi)
        {
            calculation = dialog.Add(loc["FieldProps.Calculation"], new ComboBox
            {
                ItemsSource = operations,
                SelectedIndex = p.Calculation is { } c ? (int)c.Operation + 1 : 0,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            });
            // Operands the field already uses stay listed even when they are not text fields of this document.
            calcNames = (operands ?? []).Concat(p.Calculation?.Operands ?? []).Distinct(StringComparer.Ordinal).ToList();
            var list = calcFields = dialog.Add(loc["FieldProps.CalcFields"], new ListBox
            {
                ItemsSource = calcNames,
                SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle,
                MaxHeight = 150,
                IsEnabled = calculation.SelectedIndex > 0,
            });
            foreach (var operand in p.Calculation?.Operands ?? []) list.SelectedItems?.Add(operand);
            var op = calculation;
            op.SelectionChanged += (_, _) => list.IsEnabled = op.SelectedIndex > 0;
            dialog.AddText(loc["FieldProps.CalcHint"], hint: true);
        }

        // An operation needs at least one field to work on.
        bool CalcOk() => redefined || calculation is not { SelectedIndex: > 0 } || calcFields?.SelectedItems?.Count > 0;
        var error = dialog.AddText("", hint: true);
        error.Classes.Add("error-text");
        error.IsVisible = false;
        if (!await dialog.ShowAsync(owner, validate: () =>
            {
                var calcOk = CalcOk();
                error.Text = calcOk ? "" : loc["FieldProps.CalcNeedField"];
                error.IsVisible = !calcOk;
                // The row sits below the scroll fold: show it once it has been laid out.
                if (!calcOk) Avalonia.Threading.Dispatcher.UIThread.Post(error.BringIntoView, Avalonia.Threading.DispatcherPriority.Background);
                return !string.IsNullOrWhiteSpace(name.Text) && calcOk;
            })) return null;

        return p with
        {
            Name = name.Text!.Trim(),
            Tooltip = string.IsNullOrWhiteSpace(tooltip.Text) ? null : tooltip.Text.Trim(),
            Required = required.IsChecked == true,
            ReadOnly = readOnly.IsChecked == true,
            Multiline = multiline?.IsChecked == true,
            MaxLength = maxLen?.Value is { } m && m > 0 ? (int)m : null,
            FontName = font?.SelectedIndex switch { 1 => "TiRo", 2 => "Cour", _ => "Helv" },
            FontSize = (double)(fontSize?.Value ?? 0),
            Alignment = (FieldAlignment)Math.Max(0, align?.SelectedIndex ?? 0),
            Format = (FieldFormat)Math.Max(0, format?.SelectedIndex ?? 0),
            Decimals = (int)(decimals?.Value ?? p.Decimals),
            DatePattern = string.IsNullOrWhiteSpace(datePattern?.Text) ? p.DatePattern : datePattern.Text.Trim(),
            Options = options is null ? p.Options : options.Text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [],
            Calculation = calculation is null ? p.Calculation
                : redefined ? (calculation.SelectedIndex > 0 ? p.Calculation : null)
                : Chosen(p.Calculation, calculation.SelectedIndex, calcNames, calcFields!),
        };
    }

    /// <summary>The chosen calculation; the original one (its operand order included) when neither the operation nor the
    /// set of fields changed, so an unchanged calculation is not rewritten.</summary>
    private static FormCalculation? Chosen(FormCalculation? original, int index, List<string> names, ListBox list)
    {
        if (index <= 0) return null;
        var selected = list.SelectedItems?.OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
        var operation = (CalculationOperation)(index - 1);
        if (original is not null && original.Operation == operation && original.Operands.ToHashSet(StringComparer.Ordinal).SetEquals(selected))
            return original;
        return new FormCalculation(operation, names.Where(selected.Contains).ToList());
    }
}
