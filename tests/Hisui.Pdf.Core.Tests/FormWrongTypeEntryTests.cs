using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// A sloppy or hostile file whose form entries have the wrong type (a number where a name belongs, a dictionary for a
/// string…): PDFsharp's typed getters throw on them. Every form operation must still return, read such an entry as
/// absent, and leave the other fields as they are.
/// </summary>
public class FormWrongTypeEntryTests
{
    private readonly PdfFormService _sut = new(new PdfiumRenderer());

    private static readonly Lazy<Task<byte[]>> Form = new(BuildFormAsync);

    /// <summary>Text "Nome" (tooltip, max length, multiline, value "Ada"), number-formatted "A" = 1 and "B" = 2, "Totale"
    /// = A + B (in /CO), check box "Ok" (on), radio group "Scelta" (two kids, "Si" on), combo "Citta" ("Roma").</summary>
    private static async Task<byte[]> BuildFormAsync()
    {
        var forms = new PdfFormService(new PdfiumRenderer());
        FormFieldSpec Spec(PdfFormFieldType type, string name, int row, params string[] options) => new()
        {
            PageIndex = 0, Type = type, Name = name, Rect = new PdfRect(0.1, 0.05 + row * 0.07, 0.5, 0.1 + row * 0.07), Options = options,
        };
        var pdf = await forms.AddFieldsAsync(PdfFixtureBuilder.Create(1),
        [
            Spec(PdfFormFieldType.Text, "Nome", 0), Spec(PdfFormFieldType.Text, "A", 1), Spec(PdfFormFieldType.Text, "B", 2),
            Spec(PdfFormFieldType.Text, "Totale", 3), Spec(PdfFormFieldType.CheckBox, "Ok", 4),
            Spec(PdfFormFieldType.RadioButton, "Scelta", 5, "Si"), Spec(PdfFormFieldType.RadioButton, "Scelta", 6, "No"),
            Spec(PdfFormFieldType.ComboBox, "Citta", 7, "Roma", "Milano"),
        ]);
        async Task<byte[]> Props(byte[] doc, string name, Func<FormFieldProperties, FormFieldProperties> change)
        {
            var widget = (await forms.ReadWidgetsAsync(doc, 0)).First(w => w.Name == name);
            return await forms.SetPropertiesAsync(doc, 0, widget.AnnotIndex, change(await forms.ReadPropertiesAsync(doc, 0, widget.AnnotIndex)));
        }
        pdf = await Props(pdf, "Nome", p => p with { Tooltip = "Il nome", MaxLength = 20, Multiline = true, FontSize = 9 });
        pdf = await Props(pdf, "A", p => p with { Format = FieldFormat.Number });
        pdf = await Props(pdf, "Totale", p => p with { Calculation = new FormCalculation(CalculationOperation.Sum, ["A", "B"]) });
        return await forms.FillFieldsAsync(pdf, new Dictionary<string, string>
        {
            ["Nome"] = "Ada", ["A"] = "1", ["B"] = "2", ["Ok"] = "true", ["Scelta"] = "Si", ["Citta"] = "Roma",
        });
    }

    public enum Wrong { Integer, IndirectInteger, String, Name, Dictionary, Array }

    private static PdfItem Make(PdfDocument doc, Wrong kind)
    {
        switch (kind)
        {
            case Wrong.Integer: return new PdfInteger(7);
            case Wrong.String: return new PdfString("x");
            case Wrong.Name: return new PdfName("/X");
            case Wrong.Dictionary: return new PdfDictionary(doc);
            case Wrong.Array: return new PdfArray(doc, new PdfString("x"), new PdfName("/Y"));
            default:
                var number = new PdfIntegerObject(doc, 7);
                doc.Internals.AddObject(number);
                return number.Reference!;
        }
    }

    /// <summary>Every dictionary of the field tree (fields and widgets), with its /T when it has one.</summary>
    private static IEnumerable<(string? Name, PdfDictionary Dict)> FieldTree(PdfArray fields)
    {
        foreach (var item in fields.Elements)
        {
            if (Resolve(item) is not PdfDictionary d) continue;
            yield return ((Resolve(d.Elements["/T"]) as PdfString)?.Value, d);
            if (Resolve(d.Elements["/Kids"]) is PdfArray kids)
                foreach (var kid in FieldTree(kids)) yield return kid;
        }
    }

    /// <summary>Sets <paramref name="key"/> to a wrong-typed value: on the field named <paramref name="target"/> (its
    /// kids for /Parent), on the /AcroForm for "acro", on the catalog for "catalog".</summary>
    private static async Task<byte[]> CorruptAsync(string key, string target, Wrong kind)
    {
        using var input = new MemoryStream(await Form.Value, writable: false);
        using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        var catalog = doc.Internals.Catalog;
        var acro = (PdfDictionary)Resolve(catalog.Elements["/AcroForm"])!;
        var fields = (PdfArray)Resolve(acro.Elements["/Fields"])!;
        IEnumerable<PdfDictionary> owners = target switch
        {
            "catalog" => [catalog],
            "acro" => [acro],
            _ when key == "/Parent" => FieldTree(fields).Where(f => f.Name is null && f.Dict.Elements.ContainsKey("/Parent")).Select(f => f.Dict),
            _ => FieldTree(fields).Where(f => f.Name == target).Select(f => f.Dict),
        };
        var list = owners.ToList();
        Assert.NotEmpty(list);
        foreach (var owner in list) owner.Elements[key] = Make(doc, kind);
        using var output = new MemoryStream();
        doc.Save(output);
        return output.ToArray();
    }

    public static TheoryData<string, string, Wrong> Cases()
    {
        var data = new TheoryData<string, string, Wrong>();
        (string Key, string Target)[] entries =
        [
            ("/FT", "Nome"), ("/FT", "Ok"), ("/FT", "Scelta"), ("/T", "A"), ("/T", "Scelta"), ("/V", "Nome"), ("/V", "Ok"),
            ("/V", "Scelta"), ("/V", "Citta"), ("/Ff", "Nome"), ("/Ff", "Scelta"), ("/Ff", "Citta"), ("/Kids", "Scelta"),
            ("/Parent", "Scelta"), ("/DA", "Nome"), ("/DA", "acro"), ("/Opt", "Citta"), ("/MaxLen", "Nome"), ("/AA", "A"),
            ("/AA", "Totale"), ("/TU", "Nome"), ("/Subtype", "Ok"), ("/AS", "Ok"), ("/Rect", "Nome"), ("/CO", "acro"),
            ("/Fields", "acro"), ("/AcroForm", "catalog"),
        ];
        foreach (var (key, target) in entries)
            foreach (var kind in Enum.GetValues<Wrong>())
                data.Add(key, target, kind);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EveryOperation_Returns_AndTheOtherFieldsStayReadable(string key, string target, Wrong kind)
    {
        var pdf = await CorruptAsync(key, target, kind);

        await ExerciseAsync(pdf);

        // "B" was not touched: still listed, with its value, by every reader that goes through the field tree or pages.
        var widgets = await _sut.ReadAllWidgetsAsync(pdf);
        Assert.Equal("2", Assert.Single(widgets[0], w => w.Name == "B").Value);
        if (key is not ("/Fields" or "/AcroForm"))
        {
            Assert.Equal("2", Assert.Single(await _sut.ReadFieldsAsync(pdf), f => f.Name == "B").Value);
            var filled = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["B"] = "5" });
            Assert.Equal("5", Assert.Single((await _sut.ReadAllWidgetsAsync(filled.Pdf))[0], w => w.Name == "B").Value);
        }

        await AssertOwnResultAsync(pdf, key, target, kind, widgets[0]);
    }

    /// <summary>What the corrupted entry itself reads as: absent when of the wrong type; what it holds when the "wrong"
    /// value happens to be of a type the entry allows (a string /T, a name /V…).</summary>
    private async Task AssertOwnResultAsync(byte[] pdf, string key, string target, Wrong kind, IReadOnlyList<PdfFormWidget> widgets)
    {
        PdfFormWidget Only(string name) => Assert.Single(widgets, w => w.Name == name);
        async Task<FormFieldProperties> PropsOf(string name) => await _sut.ReadPropertiesAsync(pdf, 0, Only(name).AnnotIndex);
        // A text or choice value as the widget reads it: a string, a name without its slash, an array's first string.
        var textValue = kind switch { Wrong.String or Wrong.Array => "x", Wrong.Name => "X", _ => null };
        switch (key, target)
        {
            case ("/FT", _) or ("/Subtype", _) or ("/Parent", _): // not a form widget the app lists
                Assert.DoesNotContain(widgets, w => w.Name == target);
                break;
            case ("/T", _):
                var renamed = widgets.Where(w => w.Name == (kind == Wrong.String ? "x" : "")).ToList();
                Assert.DoesNotContain(widgets, w => w.Name == target);
                Assert.Equal(target == "A" ? 1 : 2, renamed.Count);
                if (target == "A") Assert.Equal("1", renamed[0].Value);
                else Assert.All(renamed, w => Assert.Equal(PdfFormFieldType.RadioButton, w.Type));
                break;
            case ("/V", "Nome" or "Citta"):
                Assert.Equal(textValue, Only(target).Value);
                break;
            case ("/V", "Ok"): // a check box reads its appearance state
                Assert.Equal("true", Only("Ok").Value);
                break;
            case ("/V", "Scelta"):
                Assert.All(widgets.Where(w => w.Name == "Scelta"), w => Assert.Equal(kind == Wrong.Name ? "X" : null, w.Value));
                break;
            case ("/Ff", "Nome"): // 7 as a direct integer: read-only and required; never multiline any more
                var nome = Only("Nome");
                Assert.Equal(kind == Wrong.Integer, nome.IsReadOnly);
                Assert.Equal(kind == Wrong.Integer, nome.IsRequired);
                Assert.False(nome.IsMultiline);
                break;
            case ("/Ff", "Scelta"): // no radio flag: check boxes
                Assert.Equal(2, widgets.Count(w => w.Name == "Scelta" && w.Type == PdfFormFieldType.CheckBox));
                break;
            case ("/Ff", "Citta"): // no combo flag: a list
                Assert.Equal(PdfFormFieldType.ListBox, Only("Citta").Type);
                break;
            case ("/Kids", _): // the widgets still find their field through /Parent
                Assert.Equal(["Si", "Si"], widgets.Where(w => w.Name == "Scelta").Select(w => w.Value));
                break;
            case ("/DA", "Nome"):
                Assert.Equal(0, (await PropsOf("Nome")).FontSize);
                break;
            case ("/DA", "acro"): // the field's own /DA wins
                Assert.Equal(9, (await PropsOf("Nome")).FontSize);
                break;
            case ("/Opt", _):
                Assert.Equal(kind == Wrong.Array ? new[] { "x", "/Y" } : [], Only("Citta").Options);
                break;
            case ("/MaxLen", _):
                Assert.Equal(kind == Wrong.Integer ? 7 : (int?)null, Only("Nome").MaxLength);
                break;
            case ("/AA", "A"):
                Assert.Equal(FieldFormat.None, Only("A").Format);
                break;
            case ("/AA", "Totale") or ("/CO", _):
                Assert.Equal(FieldCalculationKind.None, Only("Totale").Calculation);
                break;
            case ("/TU", _):
                Assert.Equal(kind switch { Wrong.String => "x", Wrong.Name => "/X", _ => null }, Only("Nome").Tooltip);
                break;
            case ("/AS", _):
                Assert.Equal(kind == Wrong.Name ? "true" : "false", Only("Ok").Value);
                break;
            case ("/Rect", _):
                Assert.Equal(0, Only("Nome").Rect.Width);
                break;
            case ("/Fields", _) or ("/AcroForm", _):
                Assert.Empty(await _sut.ReadFieldsAsync(pdf));
                break;
            default:
                Assert.Fail($"no expectation for {key} on {target}");
                break;
        }
    }

    // ── radio groups the file already has ───────────────────────────────────

    /// <summary>A file with a radio field "R" merged with its only widget (no /Kids) or, without a widget, a radio
    /// group "R" whose /Kids is missing.</summary>
    private static async Task<byte[]> ExistingRadioAsync(bool merged)
    {
        var forms = new PdfFormService(new PdfiumRenderer());
        var pdf = await forms.AddFieldAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.1, 0.1, 0.2, 0.15), PdfFormFieldType.CheckBox, "R");
        using var input = new MemoryStream(pdf, writable: false);
        using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        var fields = (PdfArray)Resolve(((PdfDictionary)Resolve(doc.Internals.Catalog.Elements["/AcroForm"])!).Elements["/Fields"])!;
        var checkBox = (PdfDictionary)Resolve(fields.Elements[0])!;
        if (merged) checkBox.Elements.SetInteger("/Ff", 1 << 15);
        else
        {
            checkBox.Elements.SetString("/T", "Other");
            var group = new PdfDictionary(doc);
            group.Elements.SetName("/FT", "/Btn");
            group.Elements.SetString("/T", "R");
            group.Elements.SetInteger("/Ff", 1 << 15);
            doc.Internals.AddObject(group);
            fields.Elements.Add(group.Reference!);
        }
        using var output = new MemoryStream();
        doc.Save(output);
        return output.ToArray();
    }

    [Fact]
    public async Task AddingARadioButton_ToARadioFieldMergedWithItsWidget_IsRefused()
    {
        var pdf = await ExistingRadioAsync(merged: true);

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            _sut.AddFieldAsync(pdf, 0, new PdfRect(0.1, 0.3, 0.2, 0.35), PdfFormFieldType.RadioButton, "R", ["B"]));

        Assert.Contains("already exists", error.Message);
    }

    [Fact]
    public async Task AddingARadioButton_ToARadioGroupWithoutKids_MakesItTheFirstKid()
    {
        var pdf = await ExistingRadioAsync(merged: false);

        var added = await _sut.AddFieldAsync(pdf, 0, new PdfRect(0.1, 0.3, 0.2, 0.35), PdfFormFieldType.RadioButton, "R", ["B"]);

        var radio = Assert.Single((await _sut.ReadAllWidgetsAsync(added))[0], w => w.Name == "R");
        Assert.Equal(PdfFormFieldType.RadioButton, radio.Type);
        Assert.Equal("B", radio.OnState);
        Assert.Single((await _sut.ReadAllWidgetsAsync(added))[0], w => w.Name == "Other");
    }

    [Fact]
    public async Task SettingProperties_OnWidgetsWithoutAForm_ListsTheFieldInTheNewForm()
    {
        var pdf = await CorruptAsync("/AcroForm", "catalog", Wrong.Integer);
        var nome = Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Nome");
        var props = await _sut.ReadPropertiesAsync(pdf, 0, nome.AnnotIndex);

        var renamed = await _sut.SetPropertiesAsync(pdf, 0, nome.AnnotIndex, props with { Name = "Nuovo" });

        Assert.Equal(["Nuovo"], (await _sut.ReadFieldsAsync(renamed)).Select(f => f.Name));
    }

    /// <summary>Every form operation on every widget; none may throw.</summary>
    private async Task ExerciseAsync(byte[] pdf)
    {
        var fields = await _sut.ReadFieldsAsync(pdf);
        var widgets = (await _sut.ReadAllWidgetsAsync(pdf))[0];
        await _sut.ReadWidgetsAsync(pdf, 0);
        var names = widgets.Select(w => w.Name).Concat(fields.Select(f => f.Name))
            .Concat(["Nome", "A", "B", "Totale", "Ok", "Scelta", "Citta"]).Distinct().ToList();
        await _sut.FillAndCalculateAsync(pdf, names.ToDictionary(n => n, _ => "3"));
        await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["Ok"] = "false", ["Scelta"] = "No" });
        await _sut.ResetAndCalculateAsync(pdf);
        await _sut.ResetAndCalculateAsync(pdf, ["Nome", "Scelta"]);
        foreach (var format in Enum.GetValues<FormDataFormat>())
            await _sut.ImportDataAndCalculateAsync(pdf, await _sut.ExportDataAsync(pdf, format), format);
        foreach (var widget in widgets)
        {
            var props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);
            await _sut.SetPropertiesAndCalculateAsync(pdf, 0, widget.AnnotIndex, props with { Name = props.Name + "Bis", Tooltip = "t" });
            await _sut.SetPropertiesAndCalculateAsync(pdf, 0, widget.AnnotIndex, props with { Name = props.Name.Length > 0 ? props.Name : "Senza", Calculation = null, Format = FieldFormat.None });
        }
        await _sut.FlattenFieldsAsync(pdf);
        await _sut.FlattenFieldsAsync(pdf, ["Nome", "Ok"]);
        if (widgets.Count > 0)
        {
            await _sut.SetWidgetRectAsync(pdf, 0, widgets[0].AnnotIndex, new PdfRect(0.2, 0.2, 0.4, 0.25));
            await _sut.DeleteWidgetAsync(pdf, 0, widgets[^1].AnnotIndex);
        }
    }

    // ── what a wrong-typed entry reads as ────────────────────────────────────

    [Fact]
    public async Task WrongTypedEntries_ReadAsAbsent()
    {
        // /FT a string: not a field type, so the widget is not a form field the app lists.
        var pdf = await CorruptAsync("/FT", "Nome", Wrong.String);
        Assert.DoesNotContain((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Nome");
        Assert.Equal(PdfFormFieldType.Unknown, Assert.Single(await _sut.ReadFieldsAsync(pdf), f => f.Name == "Nome").Type);

        // /V a dictionary: no value.
        pdf = await CorruptAsync("/V", "Nome", Wrong.Dictionary);
        Assert.Null(Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Nome").Value);
        Assert.Equal("", Assert.Single(await _sut.ReadFieldsAsync(pdf), f => f.Name == "Nome").Value);

        // /Ff, /MaxLen, /DA, /TU: flags none, no limit, default font, no tooltip.
        pdf = await CorruptAsync("/Ff", "Nome", Wrong.String);
        var nome = Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Nome");
        Assert.False(nome.IsMultiline);
        pdf = await CorruptAsync("/MaxLen", "Nome", Wrong.String);
        Assert.Null(Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Nome").MaxLength);
        pdf = await CorruptAsync("/TU", "Nome", Wrong.Integer);
        Assert.Null(Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Nome").Tooltip);
        pdf = await CorruptAsync("/DA", "Nome", Wrong.Integer);
        var nomeWidget = Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Nome");
        var props = await _sut.ReadPropertiesAsync(pdf, 0, nomeWidget.AnnotIndex);
        Assert.Equal(("Helv", 0d), (props.FontName, props.FontSize)); // the form's default /DA, size auto

        // /Opt a number: no options.
        pdf = await CorruptAsync("/Opt", "Citta", Wrong.Integer);
        Assert.Empty(Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Citta").Options);
        Assert.Empty(Assert.Single(await _sut.ReadFieldsAsync(pdf), f => f.Name == "Citta").Options);

        // /AA a number: no format, no calculation.
        pdf = await CorruptAsync("/AA", "Totale", Wrong.Integer);
        Assert.Equal(FieldCalculationKind.None, Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Totale").Calculation);

        // /CO a dictionary: no calculation order, so nothing is recalculated.
        pdf = await CorruptAsync("/CO", "acro", Wrong.Dictionary);
        var filled = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["A"] = "10" });
        Assert.Equal(0, filled.Updated);
        Assert.Equal("3", Assert.Single((await _sut.ReadAllWidgetsAsync(filled.Pdf))[0], w => w.Name == "Totale").Value);

        // /Subtype a string: not a widget.
        pdf = await CorruptAsync("/Subtype", "Ok", Wrong.String);
        Assert.DoesNotContain((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Ok");

        // /Rect a name: an empty rectangle.
        pdf = await CorruptAsync("/Rect", "Nome", Wrong.Name);
        Assert.Equal(0, Assert.Single((await _sut.ReadAllWidgetsAsync(pdf))[0], w => w.Name == "Nome").Rect.Width);
    }

    [Fact]
    public async Task MalformedValuesInWellTypedEntries_DoNotThrow()
    {
        // A /DA size that is no number, an overlong decimals count, a format script held in a stream.
        using var input = new MemoryStream(await Form.Value, writable: false);
        using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        var fields = (PdfArray)Resolve(((PdfDictionary)Resolve(doc.Internals.Catalog.Elements["/AcroForm"])!).Elements["/Fields"])!;
        var tree = FieldTree(fields).Where(f => f.Name is not null).ToDictionary(f => f.Name!, f => f.Dict);
        tree["Nome"].Elements.SetString("/DA", "/Helv 1.2.3 Tf 0 g");
        var a = (PdfDictionary)Resolve(((PdfDictionary)Resolve(tree["A"].Elements["/AA"])!).Elements["/F"])!;
        a.Elements.SetString("/JS", "AFNumber_Format(99999999999999, 2, 0, 0, \"\", true);");
        var stream = new PdfDictionary(doc);
        stream.CreateStream("AFNumber_Format(0, 0, 0, 0, \"\", true);"u8.ToArray());
        doc.Internals.AddObject(stream);
        var f = new PdfDictionary(doc);
        f.Elements.SetName("/S", "/JavaScript");
        f.Elements["/JS"] = stream.Reference;
        var aa = new PdfDictionary(doc);
        aa.Elements["/F"] = f;
        tree["B"].Elements["/AA"] = aa;
        using var output = new MemoryStream();
        doc.Save(output);
        var pdf = output.ToArray();

        await ExerciseAsync(pdf);

        var widgets = (await _sut.ReadAllWidgetsAsync(pdf))[0];
        var nome = await _sut.ReadPropertiesAsync(pdf, 0, Assert.Single(widgets, w => w.Name == "Nome").AnnotIndex);
        Assert.Equal(0, nome.FontSize);
        Assert.Equal(FieldFormat.Number, Assert.Single(widgets, w => w.Name == "A").Format);
        var b = Assert.Single(widgets, w => w.Name == "B"); // its format script is a stream
        Assert.Equal((FieldFormat.Number, 0), (b.Format, b.Decimals));
    }

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;
}
