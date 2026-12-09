using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class FormCalculationTests
{
    private readonly PdfFormService _sut = new(new PdfiumRenderer());

    // ── fixtures ─────────────────────────────────────────────────────────────

    /// <summary>One page with a text field per name, stacked top to bottom.</summary>
    private async Task<byte[]> TextFieldsAsync(params string[] names)
    {
        var specs = names.Select((n, i) => new FormFieldSpec
        {
            PageIndex = 0, Type = PdfFormFieldType.Text, Name = n, Rect = new PdfRect(0.1, 0.05 + i * 0.06, 0.5, 0.09 + i * 0.06),
        }).ToList();
        return await _sut.AddFieldsAsync(PdfFixtureBuilder.Create(1), specs);
    }

    private async Task<byte[]> CalculateAsync(byte[] pdf, string field, CalculationOperation op, params string[] operands)
    {
        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == field);
        var props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);
        return await _sut.SetPropertiesAsync(pdf, 0, widget.AnnotIndex, props with { Calculation = new FormCalculation(op, operands) });
    }

    private async Task<Dictionary<string, string?>> ValuesAsync(byte[] pdf) =>
        (await _sut.ReadAllWidgetsAsync(pdf)).SelectMany(p => p).GroupBy(w => w.Name).ToDictionary(g => g.Key, g => g.First().Value);

    private Task<FormCalculationResult> FillAsync(byte[] pdf, params (string Name, string Value)[] values) =>
        _sut.FillAndCalculateAsync(pdf, values.ToDictionary(v => v.Name, v => v.Value));

    /// <summary>Opens <paramref name="pdf"/> for a raw edit of its objects and returns the saved result.</summary>
    private static byte[] Edit(byte[] pdf, Action<PdfDocument, PdfDictionary> edit)
    {
        using var input = new MemoryStream(pdf, writable: false);
        using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        edit(doc, (PdfDictionary)Resolve(doc.Internals.Catalog.Elements["/AcroForm"])!);
        using var output = new MemoryStream();
        doc.Save(output);
        return output.ToArray();
    }

    private static T Read<T>(byte[] pdf, Func<PdfDocument, PdfDictionary, T> read)
    {
        using var input = new MemoryStream(pdf, writable: false);
        using var doc = PdfReader.Open(input, PdfDocumentOpenMode.Import);
        return read(doc, (PdfDictionary)Resolve(doc.Internals.Catalog.Elements["/AcroForm"])!);
    }

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

    private static PdfDictionary Field(PdfDictionary acro, string name) =>
        ((PdfArray)Resolve(acro.Elements["/Fields"])!).Elements.Select(Resolve).OfType<PdfDictionary>()
            .Single(f => (Resolve(f.Elements["/T"]) as PdfString)?.Value == name);

    private static string? CalculateScript(PdfDictionary field) =>
        Resolve(field.Elements["/AA"]) is PdfDictionary aa && Resolve(aa.Elements["/C"]) is PdfDictionary c
            ? (Resolve(c.Elements["/JS"]) as PdfString)?.Value
            : null;

    private static List<string> Order(PdfDictionary acro) =>
        Resolve(acro.Elements["/CO"]) is PdfArray co
            ? co.Elements.Select(Resolve).OfType<PdfDictionary>().Select(f => (Resolve(f.Elements["/T"]) as PdfString)?.Value ?? "?").ToList()
            : [];

    // ── operations and operands ──────────────────────────────────────────────

    [Theory]
    [InlineData(CalculationOperation.Sum, "4.5")]
    [InlineData(CalculationOperation.Product, "-7")]
    [InlineData(CalculationOperation.Average, "1.5")]
    [InlineData(CalculationOperation.Minimum, "-1")]
    [InlineData(CalculationOperation.Maximum, "3.5")]
    public async Task EachOperation_ComputesOnFill(CalculationOperation op, string expected)
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "b", "c", "total"), "total", op, "a", "b", "c");

        var result = await FillAsync(pdf, ("a", "2"), ("b", "3.5"), ("c", "-1"));

        Assert.Equal(expected, (await ValuesAsync(result.Pdf))["total"]);
        Assert.Equal(1, result.Updated);
    }

    [Theory]
    [InlineData(CalculationOperation.Sum, "4")]
    [InlineData(CalculationOperation.Product, "0")]
    [InlineData(CalculationOperation.Average, "1.33333333333333")] // 4 / 3 to 15 significant digits: every operand counts
    [InlineData(CalculationOperation.Minimum, "0")]
    [InlineData(CalculationOperation.Maximum, "4")]
    public async Task EmptyAndNonNumericOperands_CountAsZero(CalculationOperation op, string expected)
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "b", "c", "total"), "total", op, "a", "b", "c");

        var result = await FillAsync(pdf, ("b", "abc"), ("c", "4"));

        Assert.Equal(expected, (await ValuesAsync(result.Pdf))["total"]);
    }

    [Fact]
    public async Task CommaDecimals_AreRead()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "b", "c", "total"), "total", CalculationOperation.Sum, "a", "b", "c");

        var result = await FillAsync(pdf, ("a", "1,5"), ("b", "2.25"), ("c", "1.000,5"));

        Assert.Equal("1004.25", (await ValuesAsync(result.Pdf))["total"]);
    }

    [Theory]
    [InlineData("1234.5", false, "1234.5")]
    [InlineData("1,5", false, "1.5")]
    [InlineData("1,234", true, "1234")]      // number format "1,234.56": the comma groups
    [InlineData("1,234.5", false, "1234.5")]
    [InlineData("1.234,5", false, "1234.5")]
    [InlineData("1.234.567", false, "1234567")]
    [InlineData(" -12 ", false, "-12")]
    [InlineData("1E-05", false, "0.00001")]
    [InlineData("", false, "0")]
    [InlineData("abc", false, "0")]
    [InlineData("12abc", false, "0")]
    [InlineData("1,2,3.4,5", false, "0")]
    [InlineData("NaN", false, "0")]
    [InlineData("Infinity", false, "0")]
    public void ParseNumber_FollowsSeparatorRules(string text, bool commaGroups, string expected)
    {
        var value = FormCalculationScript.ParseNumber(text, commaGroups, out var overflow);
        Assert.False(overflow);
        Assert.Equal(expected, FormCalculationScript.FormatNumber(value));
    }

    [Fact]
    public async Task OperandFormat_SeparatorStyleZero_ReadsCommaAsGrouping()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total"), "total", CalculationOperation.Sum, "a");
        pdf = Edit(pdf, (doc, acro) =>
        {
            var aa = new PdfDictionary(doc);
            var f = new PdfDictionary(doc);
            f.Elements.SetName("/S", "/JavaScript");
            f.Elements.SetString("/JS", "AFNumber_Format(2, 0, 0, 0, \"\", true);");
            aa.Elements["/F"] = f;
            Field(acro, "a").Elements["/AA"] = aa;
        });

        var result = await FillAsync(pdf, ("a", "1,234"));

        Assert.Equal("1234", (await ValuesAsync(result.Pdf))["total"]);
    }

    [Fact]
    public async Task ParentNameOperand_ExpandsToItsChildren()
    {
        var pdf = await TextFieldsAsync("a", "b", "c", "total");
        // Put a and b under a parent field "row" (row.a, row.b).
        pdf = Edit(pdf, (doc, acro) =>
        {
            var fields = (PdfArray)Resolve(acro.Elements["/Fields"])!;
            var row = new PdfDictionary(doc);
            doc.Internals.AddObject(row);
            row.Elements.SetString("/T", "row");
            var kids = new PdfArray(doc);
            row.Elements["/Kids"] = kids;
            foreach (var name in new[] { "a", "b" })
            {
                var f = Field(acro, name);
                for (var i = fields.Elements.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(Resolve(fields.Elements[i]), f)) fields.Elements.RemoveAt(i);
                f.Elements["/Parent"] = row.Reference;
                kids.Elements.Add(f.Reference!);
            }
            fields.Elements.Add(row.Reference!);
        });
        pdf = await CalculateAsync(pdf, "total", CalculationOperation.Sum, "row", "c");

        var result = await FillAsync(pdf, ("row.a", "1"), ("row.b", "2"), ("c", "10"));

        Assert.Equal("13", (await ValuesAsync(result.Pdf))["total"]);
    }

    // ── order, chains and cycles ─────────────────────────────────────────────

    [Fact]
    public async Task ChainedCalculations_FollowTheCalculationOrder()
    {
        var pdf = await TextFieldsAsync("a", "b", "c", "sub", "total");
        // total is defined first; sub, which total uses, goes before it in /CO.
        pdf = await CalculateAsync(pdf, "total", CalculationOperation.Sum, "sub", "c");
        pdf = await CalculateAsync(pdf, "sub", CalculationOperation.Product, "a", "b");
        Assert.Equal(["sub", "total"], Read(pdf, (_, acro) => Order(acro)));

        var result = await FillAsync(pdf, ("a", "2"), ("b", "3"), ("c", "1"));

        var values = await ValuesAsync(result.Pdf);
        Assert.Equal(("6", "7"), (values["sub"], values["total"]));

        // The order is the file's: reversed, total sees sub's previous value (one pass, as Acrobat).
        var reversed = Edit(result.Pdf, (_, acro) =>
        {
            var co = (PdfArray)Resolve(acro.Elements["/CO"])!;
            (co.Elements[0], co.Elements[1]) = (co.Elements[1], co.Elements[0]);
        });
        var again = await FillAsync(reversed, ("a", "10"));
        values = await ValuesAsync(again.Pdf);
        Assert.Equal(("30", "7"), (values["sub"], values["total"]));
    }

    [Fact]
    public async Task DependencyCycle_TerminatesWithOnePassPerChange()
    {
        var pdf = await TextFieldsAsync("x", "A", "B");
        pdf = await CalculateAsync(pdf, "A", CalculationOperation.Sum, "x", "B");
        pdf = await CalculateAsync(pdf, "B", CalculationOperation.Sum, "A");
        // B is used by A, so it goes first: /CO [B, A]. Each change runs that order once.
        Assert.Equal(["B", "A"], Read(pdf, (_, acro) => Order(acro)));

        var first = await FillAsync(pdf, ("x", "5"));
        var values = await ValuesAsync(first.Pdf);
        Assert.Equal(("5", "0"), (values["A"], values["B"])); // B = A before; A = x + B

        var second = await FillAsync(first.Pdf, ("x", "5"));
        values = await ValuesAsync(second.Pdf);
        Assert.Equal(("10", "5"), (values["A"], values["B"]));
    }

    // ── unsupported scripts ──────────────────────────────────────────────────

    [Fact]
    public async Task UnsupportedScript_IsLeftByteIdenticalAndNotEvaluated()
    {
        const string Script = "event.value = this.getField(\"a\").value * 2;";
        var pdf = await TextFieldsAsync("a", "total");
        pdf = Edit(pdf, (doc, acro) =>
        {
            var total = Field(acro, "total");
            total.Elements.SetString("/V", "untouched");
            var c = new PdfDictionary(doc);
            c.Elements.SetName("/S", "/JavaScript");
            c.Elements.SetString("/JS", Script);
            var aa = new PdfDictionary(doc);
            aa.Elements["/C"] = c;
            total.Elements["/AA"] = aa;
            var co = new PdfArray(doc);
            co.Elements.Add(total.Reference!);
            acro.Elements["/CO"] = co;
        });

        var result = await FillAsync(pdf, ("a", "3"));

        Assert.Equal("untouched", (await ValuesAsync(result.Pdf))["total"]);
        Assert.Equal(0, result.Updated);
        Assert.Equal(Script, Read(result.Pdf, (_, acro) => CalculateScript(Field(acro, "total"))));

        var widget = (await _sut.ReadWidgetsAsync(result.Pdf, 0)).Single(w => w.Name == "total");
        Assert.Equal(FieldCalculationKind.Script, widget.Calculation);
        var props = await _sut.ReadPropertiesAsync(result.Pdf, 0, widget.AnnotIndex);
        Assert.True(props.HasScriptCalculation);
        Assert.Null(props.Calculation);

        // Defining a calculation over it leaves the script alone.
        var kept = await _sut.SetPropertiesAsync(result.Pdf, 0, widget.AnnotIndex,
            props with { Calculation = new FormCalculation(CalculationOperation.Sum, ["a"]) });
        Assert.Equal(Script, Read(kept, (_, acro) => CalculateScript(Field(acro, "total"))));
    }

    [Theory]
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"a\", \"b\"));", CalculationOperation.Sum, "a|b")]
    [InlineData("AFSimple_Calculate(\"PRD\", new Array (\"a\", \"b\"));", CalculationOperation.Product, "a|b")]
    [InlineData("  AFSimple_Calculate ( 'AVG' , [ 'a' , \"b.c\" ] )  ", CalculationOperation.Average, "a|b.c")]
    [InlineData("AFSimple_Calculate(\"MIN\",new Array(\"x\"))", CalculationOperation.Minimum, "x")]
    [InlineData("\r\nAFSimple_Calculate(\"MAX\",\n\tnew\nArray(\"x y\",'it\\'s'));\r\n", CalculationOperation.Maximum, "x y|it's")]
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"q\\\"t\", \"b\\\\s\"));", CalculationOperation.Sum, "q\"t|b\\s")]
    [InlineData("AFSimple_Calculate(\"SUM\", []);", CalculationOperation.Sum, "")]
    public void Parser_AcceptsTolerantVariants(string script, CalculationOperation op, string operands)
    {
        var parsed = FormCalculationScript.Parse(script);
        Assert.NotNull(parsed);
        Assert.Equal(op, parsed.Operation);
        string[] expected = operands.Length == 0 ? [] : operands.Split('|');
        Assert.Equal(expected, parsed.Operands);
    }

    [Theory]
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"a\")); app.alert(1);")]           // extra statement
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"a\"));;")]                         // empty extra statement
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"a\" + \"b\"));")]                  // concatenation
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"a\")) + 1;")]                      // expression
    [InlineData("AFSimple_Calculate(\"SUM\" + \"\", new Array(\"a\"));")]
    [InlineData("AFSimple_Calculate(\"sum\", new Array(\"a\"));")]                          // case matters
    [InlineData("AFSimple_Calculate(\"DIV\", new Array(\"a\"));")]
    [InlineData("AFSimple_CalculateX(\"SUM\", new Array(\"a\"));")]                         // other function
    [InlineData("AFMakeNumber(\"SUM\", new Array(\"a\"));")]
    [InlineData("AFSimple_Calculate(\"SUM\", newArray(\"a\"));")]
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(a));")]                              // identifier, not a string
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"a\",));")]                         // trailing comma
    [InlineData("AFSimple_Calculate(\"SUM\", [\"a\"]); // note")]                            // comment
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"a\\nb\"));")]                      // other escape
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"\"));")]                           // empty name
    [InlineData("AFSimple_Calculate(\"SUM\", new Array(\"a\")")]                            // unterminated
    [InlineData("AFSimple_Calculate(\"SUM\", \"a, b\");")]                                   // list string form
    [InlineData("")]
    public void Parser_RejectsNearMisses(string script) => Assert.Null(FormCalculationScript.Parse(script));

    [Fact]
    public void Parser_CapsLengthAndOperandCount()
    {
        var many = string.Join(", ", Enumerable.Range(0, FormCalculationScript.MaxOperands + 1).Select(i => $"\"f{i}\""));
        Assert.Null(FormCalculationScript.Parse($"AFSimple_Calculate(\"SUM\", new Array({many}));"));
        Assert.Null(FormCalculationScript.Parse($"AFSimple_Calculate(\"SUM\", new Array(\"{new string('a', FormCalculationScript.MaxNameLength + 1)}\"));"));
        Assert.Null(FormCalculationScript.Parse("AFSimple_Calculate(\"SUM\", new Array(\"a\"));" + new string(' ', FormCalculationScript.MaxScriptLength)));
    }

    // ── storage ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Define_Save_Reopen_IsRecognised_WithTheExactStandardScript()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "b \"q\"", "total"), "total", CalculationOperation.Sum, "a", "b \"q\"");

        Assert.Equal("AFSimple_Calculate(\"SUM\", new Array(\"a\", \"b \\\"q\\\"\"));",
            Read(pdf, (_, acro) => CalculateScript(Field(acro, "total"))));
        Assert.Equal(["total"], Read(pdf, (_, acro) => Order(acro)));
        Assert.Equal("/JavaScript", Read(pdf, (_, acro) =>
            ((PdfName)Resolve(((PdfDictionary)Resolve(((PdfDictionary)Resolve(Field(acro, "total").Elements["/AA"])!).Elements["/C"])!).Elements["/S"])!).Value));

        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total");
        Assert.Equal(FieldCalculationKind.Standard, widget.Calculation);
        var props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);
        Assert.Equal(new FormCalculation(CalculationOperation.Sum, ["a", "b \"q\""]), props.Calculation);
        Assert.False(props.HasScriptCalculation);
    }

    [Fact]
    public async Task Define_ComputesRightAway()
    {
        var pdf = await TextFieldsAsync("a", "b", "total");
        pdf = (await FillAsync(pdf, ("a", "1"), ("b", "2"))).Pdf;

        pdf = await CalculateAsync(pdf, "total", CalculationOperation.Sum, "a", "b");

        Assert.Equal("3", (await ValuesAsync(pdf))["total"]);
    }

    [Fact]
    public async Task RemoveCalculation_CleansTheActionAndTheOrder()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total"), "total", CalculationOperation.Sum, "a");
        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total");
        var props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);

        pdf = await _sut.SetPropertiesAsync(pdf, 0, widget.AnnotIndex, props with { Calculation = null });

        Assert.True(Read(pdf, (_, acro) => !Field(acro, "total").Elements.ContainsKey("/AA") && !acro.Elements.ContainsKey("/CO")));
        Assert.Equal(FieldCalculationKind.None, (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total").Calculation);
    }

    [Fact]
    public async Task RemoveCalculation_KeepsTheFormatActions()
    {
        var pdf = await TextFieldsAsync("a", "total");
        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total");
        var props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);
        pdf = await _sut.SetPropertiesAsync(pdf, 0, widget.AnnotIndex,
            props with { Format = FieldFormat.Number, Calculation = new FormCalculation(CalculationOperation.Sum, ["a"]) });
        props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);

        pdf = await _sut.SetPropertiesAsync(pdf, 0, widget.AnnotIndex, props with { Calculation = null });

        var back = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);
        Assert.Equal((FieldFormat.Number, null), (back.Format, back.Calculation));
    }

    [Fact]
    public async Task SaveByPageImport_KeepsTheCalculationOrder()
    {
        var pdf = await TextFieldsAsync("a", "b", "sub", "total");
        pdf = await CalculateAsync(pdf, "total", CalculationOperation.Sum, "sub");
        pdf = await CalculateAsync(pdf, "sub", CalculationOperation.Sum, "a", "b");
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);
        session.AddSource(PdfFixtureBuilder.Create(1), 1); // a merge: the output is built by page import

        var built = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        Assert.Equal(["sub", "total"], Read(built, (_, acro) => Order(acro)));
        var result = await FillAsync(built, ("a", "2"), ("b", "3"));
        Assert.Equal("5", (await ValuesAsync(result.Pdf))["total"]);
    }

    [Fact]
    public async Task DeletingACalculatedField_RemovesItFromTheOrder()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total"), "total", CalculationOperation.Sum, "a");
        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total");

        pdf = await _sut.DeleteWidgetAsync(pdf, 0, widget.AnnotIndex);

        Assert.False(Read(pdf, (_, acro) => acro.Elements.ContainsKey("/CO")));
    }

    [Fact]
    public async Task InvalidDefinitions_Throw()
    {
        var pdf = await TextFieldsAsync("a", "total");
        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total");
        var props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);

        await Assert.ThrowsAsync<ArgumentException>(() => _sut.SetPropertiesAsync(pdf, 0, widget.AnnotIndex,
            props with { Calculation = new FormCalculation(CalculationOperation.Sum, []) }));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.SetPropertiesAsync(pdf, 0, widget.AnnotIndex,
            props with { Calculation = new FormCalculation(CalculationOperation.Sum, ["a", "total"]) }));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.SetPropertiesAsync(pdf, 0, widget.AnnotIndex,
            props with { Calculation = new FormCalculation(CalculationOperation.Sum, ["a\nb"]) }));
    }

    // ── signatures ───────────────────────────────────────────────────────────

    [Fact]
    public async Task FieldsLockedByASignature_AreNotRecalculated()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total", "other"), "total", CalculationOperation.Sum, "a");
        pdf = await CalculateAsync(pdf, "other", CalculationOperation.Sum, "a");
        pdf = Edit(pdf, (doc, acro) =>
        {
            Field(acro, "total").Elements.SetString("/V", "signed value");
            var sig = new PdfDictionary(doc);
            doc.Internals.AddObject(sig);
            sig.Elements.SetName("/FT", "/Sig");
            sig.Elements.SetString("/T", "Signature1");
            var value = new PdfDictionary(doc);
            value.Elements.SetName("/Type", "/Sig");
            sig.Elements["/V"] = value;
            var lockDict = new PdfDictionary(doc);
            lockDict.Elements.SetName("/Action", "/Include");
            lockDict.Elements["/Fields"] = new PdfArray(doc, new PdfString("total"));
            sig.Elements["/Lock"] = lockDict;
            ((PdfArray)Resolve(acro.Elements["/Fields"])!).Elements.Add(sig.Reference!);
        });

        var result = await FillAsync(pdf, ("a", "7"));

        var values = await ValuesAsync(result.Pdf);
        Assert.Equal(("signed value", "7"), (values["total"], values["other"]));
        Assert.Equal(["total"], result.Locked);
    }

    [Fact]
    public async Task Certification_DoesNotLockTheTotals()
    {
        // A document-wide certification locks no field: the edit itself changes the file (the app asks before
        // signatures are lost), so the totals follow the operands it writes.
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total"), "total", CalculationOperation.Sum, "a");
        pdf = Edit(pdf, (doc, acro) =>
        {
            var reference = new PdfDictionary(doc);
            reference.Elements.SetName("/TransformMethod", "/DocMDP");
            var parameters = new PdfDictionary(doc);
            parameters.Elements.SetInteger("/P", 1);
            reference.Elements["/TransformParams"] = parameters;
            var signature = new PdfDictionary(doc);
            signature.Elements["/Reference"] = new PdfArray(doc, reference);
            var perms = new PdfDictionary(doc);
            perms.Elements["/DocMDP"] = signature;
            doc.Internals.Catalog.Elements["/Perms"] = perms;
        });

        var result = await FillAsync(pdf, ("a", "7"));

        Assert.Empty(result.Locked);
        Assert.Equal("7", (await ValuesAsync(result.Pdf))["total"]);
    }

    // ── limits and hostile input ─────────────────────────────────────────────

    [Fact]
    public async Task DecimalOverflow_IsAnErrorStateForTheField()
    {
        var pdf = await TextFieldsAsync("a", "b", "sum", "product", "big");
        pdf = await CalculateAsync(pdf, "sum", CalculationOperation.Sum, "a", "b");
        pdf = await CalculateAsync(pdf, "product", CalculationOperation.Product, "a", "b");
        pdf = await CalculateAsync(pdf, "big", CalculationOperation.Maximum, "a", "b");
        pdf = (await FillAsync(pdf, ("a", "1"))).Pdf;
        var before = await ValuesAsync(pdf);

        var result = await FillAsync(pdf, ("a", "79228162514264337593543950335"), ("b", "1E+40"));

        Assert.Equal(["sum", "product", "big"], result.Overflowed);
        var after = await ValuesAsync(result.Pdf);
        Assert.Equal((before["sum"], before["product"], before["big"]), (after["sum"], after["product"], after["big"]));

        var product = await FillAsync(pdf, ("a", "1E+20"), ("b", "1E+20"));
        Assert.Equal(["product"], product.Overflowed);
        after = await ValuesAsync(product.Pdf);
        Assert.Equal(("200000000000000000000", "100000000000000000000"), (after["sum"], after["big"]));
    }

    [Fact(Timeout = 60_000)]
    public async Task HostileCalculationOrder_IsBounded()
    {
        // /CO: the real calculated field, then a repeat, a self-containing array, a missing object, wrong types, a field
        // in a /Kids + /Parent loop, a field outside the tree, and a million more references.
        var co = new StringBuilder("[7 0 R 7 0 R 11 0 R 99 0 R 42 /Name (str) 8 0 R 10 0 R 12 0 R 6 0 R");
        for (var i = 0; i < 1_000_000; i++) co.Append(" 7 0 R");
        co.Append(']');
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, $"<< /Fields [6 0 R 7 0 R 8 0 R] /CO {co} >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (2) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /Rect [0 20 50 30] /P 3 0 R /AA << /C 9 0 R >> >>")
            .Obj(8, "<< /FT /Tx /T (loop) /Kids [8 0 R 10 0 R] /Parent 10 0 R /AA << /C 9 0 R >> >>")
            .Obj(9, "<< /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\", \"loop\"\\)\\);) >>")
            .Obj(10, "<< /FT /Tx /T (inner) /Kids [8 0 R] /Parent 8 0 R /AA << /C 9 0 R >> >>")
            .Obj(11, "[11 0 R 7 0 R]")
            .Obj(12, "<< /FT /Tx /T (orphan) /AA << /C 9 0 R >> >>")
            .Build(1);

        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["a"] = "5" }, TestContext.Current.CancellationToken);

        Assert.True(result.LimitReached);
        Assert.Equal("5", (await ValuesAsync(result.Pdf))["total"]);
    }

    [Fact]
    public async Task IndirectNameAndScriptStrings_AreRead()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, "<< /Fields [6 0 R 7 0 R] /CO [7 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T 8 0 R /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS 9 0 R >> >> >>")
            .Obj(8, "(a)")
            .Obj(9, "(AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);)")
            .Build(1);

        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

        Assert.Equal("4", (await ValuesAsync(result.Pdf))["total"]);
    }

    [Fact(Timeout = 60_000)]
    public async Task HostileTree_WrongTypedEntries_DoNotThrow()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, "<< /Fields [6 0 R 7 0 R 8 0 R 4] /CO [7 0 R] /SigFlags 0 >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V 12 /Rect [0 0 50 10] /P 3 0 R /AA << /F 4 >> /Kids 3 >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS 9 0 R >> >> >>")
            .Obj(8, "<< /FT /Sig /T 5 /Lock (x) >>") // no usable name: not a field; unsigned, so its lock does not apply
            .Stream(9, "", "AFSimple_Calculate(\"SUM\", new Array(\"a\"));")
            .Build(1);

        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["total"] = "x" }, TestContext.Current.CancellationToken);

        Assert.Equal("0", (await ValuesAsync(result.Pdf))["total"]); // /V 12 is not text: an empty operand
    }

    // ── round 2: open, edits, copies ─────────────────────────────────────────

    [Fact]
    public async Task OpenAndSaveAs_WithoutEdits_ReturnsTheOriginalBytes()
    {
        // A blank calculated form whose total is stale: opening and saving must not recalculate (nor rewrite) it.
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total"), "total", CalculationOperation.Sum, "a");
        pdf = Edit(pdf, (_, acro) =>
        {
            Field(acro, "a").Elements.SetString("/V", "41");
            Field(acro, "total").Elements.Remove("/V");
        });
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        Assert.Equal(pdf, saved);
        Assert.False(Read(saved, (_, acro) => Field(acro, "total").Elements.ContainsKey("/V")));
    }

    [Fact]
    public async Task UnchangedResult_IsNotRewritten()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total"), "total", CalculationOperation.Sum, "a");
        pdf = Edit(pdf, (_, acro) =>
        {
            Field(acro, "a").Elements.SetString("/V", "5");
            Field(acro, "total").Elements.SetString("/V", "5.00"); // the same number, written otherwise
        });

        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

        Assert.Same(pdf, result.Pdf);
        Assert.Equal(0, result.Updated);
    }

    [Theory]
    [InlineData("123456789012345678", "123456789012346000")]
    [InlineData("0.1234567890123456789", "0.123456789012346")]
    [InlineData("-2.5", "-2.5")]
    [InlineData("0.000000000000000000000000001", "0.000000000000000000000000001")]
    [InlineData("79228162514264337593543950335", "79228162514264300000000000000")]
    public void Results_AreRoundedToFifteenSignificantDigits(string value, string expected) =>
        Assert.Equal(expected, FormCalculationScript.FormatNumber(
            FormCalculationScript.RoundSignificant(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture))));

    [Fact]
    public async Task Reset_RecomputesTheTotals()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "b", "total"), "total", CalculationOperation.Sum, "a", "b");
        pdf = (await FillAsync(pdf, ("a", "2"), ("b", "3"))).Pdf;
        Assert.Equal("5", (await ValuesAsync(pdf))["total"]);

        pdf = await _sut.ResetFieldsAsync(pdf, ["a"]);

        var values = await ValuesAsync(pdf);
        Assert.Equal((null, "3"), (values["a"], values["total"]));
    }

    [Fact]
    public async Task RenamingAnOperand_RewritesTheCalculations()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "b", "total"), "total", CalculationOperation.Sum, "a", "b");
        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "a");
        var props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);

        pdf = await _sut.SetPropertiesAsync(pdf, 0, widget.AnnotIndex, props with { Name = "price" });

        Assert.Equal("AFSimple_Calculate(\"SUM\", new Array(\"price\", \"b\"));", Read(pdf, (_, acro) => CalculateScript(Field(acro, "total"))));
        var result = await FillAsync(pdf, ("price", "4"), ("b", "1"));
        Assert.Equal("5", (await ValuesAsync(result.Pdf))["total"]);
        Assert.Empty(result.Unresolved);
    }

    [Fact]
    public async Task RenamingAParentField_RewritesTheNamesUnderIt()
    {
        // "grp" holds a widget and a named field "grp.k"; total uses grp.k.
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R 11 0 R] >>")
            .Obj(5, "<< /Fields [10 0 R 7 0 R] /CO [7 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /Parent 10 0 R /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"grp.k\"\\)\\);) >> >> >>")
            .Obj(10, "<< /FT /Tx /T (grp) /Kids [6 0 R 11 0 R] >>")
            .Obj(11, "<< /Type /Annot /Subtype /Widget /T (k) /Parent 10 0 R /V (3) /Rect [0 40 50 50] /P 3 0 R >>")
            .Build(1);
        var props = await _sut.ReadPropertiesAsync(pdf, 0, 0);
        Assert.Equal("grp", props.Name);

        pdf = await _sut.SetPropertiesAsync(pdf, 0, 0, props with { Name = "g2" });

        Assert.Equal("AFSimple_Calculate(\"SUM\", new Array(\"g2.k\"));", Read(pdf, (_, acro) => CalculateScript(Field(acro, "total"))));
        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string>(), TestContext.Current.CancellationToken);
        Assert.Equal("3", (await ValuesAsync(result.Pdf))["total"]);
    }

    [Fact]
    public async Task UnresolvedOperand_KeepsTheValueAndIsReported()
    {
        var pdf = await TextFieldsAsync("a", "total");
        pdf = (await FillAsync(pdf, ("total", "7"))).Pdf;
        pdf = await CalculateAsync(pdf, "total", CalculationOperation.Sum, "a", "ghost");

        var result = await FillAsync(pdf, ("a", "5"));

        Assert.Equal(["total"], result.Unresolved);
        Assert.Equal("7", (await ValuesAsync(result.Pdf))["total"]); // never computed as if "ghost" were 0
    }

    [Fact]
    public async Task NonLatin1Names_RoundTrip()
    {
        string[] names = ["prezzo €", "数量", "Σ total"];
        var pdf = await CalculateAsync(await TextFieldsAsync(names), names[2], CalculationOperation.Sum, names[0], names[1]);

        Assert.Equal("AFSimple_Calculate(\"SUM\", new Array(\"prezzo €\", \"数量\"));", Read(pdf, (_, acro) => CalculateScript(Field(acro, names[2]))));
        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == names[2]);
        Assert.Equal(FieldCalculationKind.Standard, widget.Calculation);
        Assert.Equal(new FormCalculation(CalculationOperation.Sum, [names[0], names[1]]),
            (await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex)).Calculation);
        var result = await FillAsync(pdf, (names[0], "1.5"), (names[1], "2"));
        Assert.Equal("3.5", (await ValuesAsync(result.Pdf))[names[2]]);
    }

    [Fact]
    public async Task DuplicatedPage_SelfContainedTotal_FollowsTheCopiedFields()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "b", "total"), "total", CalculationOperation.Sum, "a", "b");
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);

        var copy = await pages.BuildPagesAsync(session, [0], TestContext.Current.CancellationToken);

        Assert.Equal("AFSimple_Calculate(\"SUM\", new Array(\"a_2\", \"b_2\"));", Read(copy, (_, acro) => CalculateScript(Field(acro, "total_2"))));
        Assert.Equal(["total_2"], Read(copy, (_, acro) => Order(acro)));
        var filled = await FillAsync(copy, ("a_2", "1"), ("b_2", "2"));
        Assert.Equal("3", (await ValuesAsync(filled.Pdf))["total_2"]);

        // Saved together with the original: both totals stay in the calculation order, each on its own fields.
        session.Duplicate([0], filled.Pdf, 1);
        var built = await pages.BuildFromSessionAsync(session, TestContext.Current.CancellationToken);
        Assert.Equal(["total", "total_2"], Read(built, (_, acro) => Order(acro)));
        var values = await ValuesAsync((await FillAsync(built, ("a", "10"), ("b_2", "5"))).Pdf);
        Assert.Equal(("10", "6"), (values["total"], values["total_2"]));
    }

    [Fact]
    public async Task DuplicatedPage_TotalUsingFieldsOutsideTheCopy_BecomesAPlainField()
    {
        var specs = new[]
        {
            new FormFieldSpec { PageIndex = 0, Type = PdfFormFieldType.Text, Name = "a", Rect = new PdfRect(0.1, 0.1, 0.5, 0.15) },
            new FormFieldSpec { PageIndex = 0, Type = PdfFormFieldType.Text, Name = "total", Rect = new PdfRect(0.1, 0.2, 0.5, 0.25) },
            new FormFieldSpec { PageIndex = 1, Type = PdfFormFieldType.Text, Name = "b", Rect = new PdfRect(0.1, 0.1, 0.5, 0.15) },
        };
        var pdf = await _sut.AddFieldsAsync(PdfFixtureBuilder.Create(2), specs);
        pdf = await CalculateAsync(pdf, "total", CalculationOperation.Sum, "a", "b");
        pdf = (await FillAsync(pdf, ("a", "1"), ("b", "2"))).Pdf;
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);

        var copy = await new PdfPageService().BuildPagesAsync(session, [0], TestContext.Current.CancellationToken);

        Assert.Null(Read(copy, (_, acro) => CalculateScript(Field(acro, "total_2"))));
        Assert.Empty(Read(copy, (_, acro) => Order(acro)));
        var widget = (await _sut.ReadWidgetsAsync(copy, 0)).Single(w => w.Name == "total_2");
        Assert.Equal((FieldCalculationKind.None, "3"), (widget.Calculation, widget.Value)); // keeps the value it was copied with
    }

    [Fact]
    public async Task MergedSources_WithTheSameFieldNames_KeepBothCalculations()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total"), "total", CalculationOperation.Sum, "a");
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);
        session.AddSource(pdf, 1);

        var built = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        // Found by identity: two fields named "total", both in /CO (a name lookup would find one twice).
        Assert.Equal(2, Read(built, (_, acro) =>
            ((PdfArray)Resolve(acro.Elements["/CO"])!).Elements.Select(Resolve).OfType<PdfDictionary>().Distinct(ReferenceEqualityComparer.Instance).Count()));
        Assert.DoesNotContain("/HisuiCalcOrder", Encoding.Latin1.GetString(built));
    }

    // ── round 2: document scripts and signatures (fail-closed) ───────────────

    /// <summary>a (4) and total = SUM(a) in /CO, with extra catalog and AcroForm entries and extra objects.</summary>
    private static byte[] SimpleForm(string catalogExtra = "", string acroExtra = "", string totalExtra = "", (int Id, string Body)[]? packed = null,
        params (int Id, string Body)[] extra)
    {
        var raw = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R {catalogExtra} >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, $"<< /Fields [6 0 R 7 0 R {acroExtra}")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (1) /Rect [0 20 50 30] /P 3 0 R {totalExtra} /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >> >> >>");
        foreach (var (id, body) in extra) raw.Obj(id, body);
        foreach (var (id, body) in packed ?? []) raw.Packed(id, body); // in an object stream: not in the plain bytes
        return raw.Build(1);
    }

    private async Task<(string? Total, FormCalculationResult Result)> RecomputeAsync(byte[] pdf, CancellationToken ct = default)
    {
        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string>(), ct == default ? TestContext.Current.CancellationToken : ct);
        return ((await ValuesAsync(result.Pdf))["total"], result);
    }

    [Fact]
    public async Task PlainForm_Recomputes()
    {
        var (total, result) = await RecomputeAsync(SimpleForm(acroExtra: "] /CO [7 0 R] >>"));
        Assert.Equal(("4", 1), (total, result.Updated));
    }

    [Theory]
    [InlineData("/Names << /JavaScript << /Names [(x) 9 0 R] >> >>")]
    [InlineData("/OpenAction << /S /JavaScript /JS (app.alert\\(1\\);) >>")]
    [InlineData("/OpenAction << /S /GoTo /D [3 0 R /Fit] /Next << /S /JavaScript /JS (1;) >> >>")]
    [InlineData("/Names << /JavaScript << /Kids [<< /Names [(x) 9 0 R (y) 9 0 R] >>] >> >>")]
    public async Task DocumentLevelScripts_NotMentioningTheFunction_LeaveCalculationsRunning(string catalogExtra)
    {
        // Helper scripts are common in ordinary forms: they cannot change what AFSimple_Calculate computes.
        var pdf = SimpleForm(catalogExtra, "] /CO [7 0 R] >>", extra: [(9, "<< /S /JavaScript /JS (function helper\\(\\) { return 1; }) >>")]);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal(("4", 1, false), (total, result.Updated, result.LimitReached));
        Assert.Equal(FieldCalculationKind.Standard, (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total").Calculation);
        Assert.False((await _sut.ReadPropertiesAsync(pdf, 0, 1)).CalculationRedefined);
    }

    [Theory]
    [InlineData("/Names << /JavaScript << /Names [(x) 9 0 R] >> >>", "<< /S /JavaScript /JS (this.AFSimple_Calculate = null;) >>")]
    [InlineData("/OpenAction << /S /JavaScript /JS (var AFSimple_Calculate = 0;) >>", "")]
    [InlineData("/OpenAction << /S /GoTo /D [3 0 R /Fit] /Next [<< /S /Named /N /NextPage >> 9 0 R] >>", "<< /S /JavaScript /JS (AFSimple_Calculate;) >>")]
    [InlineData("/Names << /JavaScript << /Kids [<< /Kids [9 0 R] >>] >> >>", "<< /Names [(a) << /S /JavaScript /JS (AFSimple_Calculate;) >>] >>")]
    [InlineData("/Names << /JavaScript << /Names [(x) 9 0 R] >> >>", "<< /S /JavaScript /JS <FEFF0041004600530069006D0070006C0065005F00430061006C00630075006C006100740065> >>")] // UTF-16
    [InlineData("/Names << /JavaScript 7 >>", "")]                                                                  // malformed tree
    [InlineData("/Names << /JavaScript << /Names [(x) << /S /JavaScript /JS 42 >>] >> >>", "")]                      // unreadable script
    [InlineData("/OpenAction << /S /GoTo /D [3 0 R /Fit] /Next /Bad >>", "")]                                        // malformed chain
    public async Task DocumentLevelScripts_MentioningTheFunction_OrUnreadable_StopCalculations(string catalogExtra, string script)
    {
        var pdf = SimpleForm(catalogExtra, "] /CO [7 0 R] >>", extra: script.Length > 0 ? [(9, script)] : []);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal(("1", 0), (total, result.Updated));
        Assert.Equal(FieldCalculationKind.Script, (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total").Calculation);
        var props = await _sut.ReadPropertiesAsync(pdf, 0, 1);
        Assert.True(props.CalculationRedefined);
        Assert.False(props.HasScriptCalculation);
        Assert.Equal(new FormCalculation(CalculationOperation.Sum, ["a"]), props.Calculation);
    }

    [Fact]
    public async Task DocumentLevelScriptInAFlateStream_IsReadForTheFunctionName()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /Names << /JavaScript << /Names [(x) << /S /JavaScript /JS 9 0 R >>] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, "<< /Fields [6 0 R 7 0 R] /CO [7 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (1) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >> >> >>")
            .Stream(9, "", new string(' ', 100_000) + "function AFSimple_Calculate() {}")
            .Build(1);

        var (total, _) = await RecomputeAsync(pdf);

        Assert.Equal("1", total);
    }

    [Fact(Timeout = 60_000)]
    public async Task DocumentLevelScriptsPastTheBudget_StopCalculations()
    {
        // One small Flate stream inflating past the whole budget: it cannot be read in full, so it may redefine the function.
        var bomb = new byte[PdfFormService.MaxScriptBytesPerPass + 1];
        bomb.AsSpan().Fill((byte)' ');
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /Names << /JavaScript << /Names [(x) << /S /JavaScript /JS 9 0 R >>] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, "<< /Fields [6 0 R 7 0 R] /CO [7 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (1) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >> >> >>")
            .Stream(9, "", bomb)
            .Build(1);
        Assert.True(pdf.Length < 100_000);

        var (total, result) = await RecomputeAsync(pdf, TestContext.Current.CancellationToken);

        Assert.Equal(("1", true), (total, result.LimitReached));
    }

    [Fact]
    public async Task RedefinedFunction_RefusesANewCalculation_ButRemovesAnExistingOne()
    {
        // The document's own script mentions the function: "a" (not calculated) cannot get a calculation, which would
        // never run; "total" keeps a standard calculation the user can still remove.
        var pdf = SimpleForm("/OpenAction << /S /JavaScript /JS (AFSimple_Calculate = null;) >>", "] /CO [7 0 R] >>");
        var a = await _sut.ReadPropertiesAsync(pdf, 0, 0);
        Assert.Equal((true, false, null), (a.CalculationRedefined, a.HasScriptCalculation, a.Calculation));

        await Assert.ThrowsAsync<ArgumentException>(() => _sut.SetPropertiesAndCalculateAsync(pdf, 0, 0,
            a with { Calculation = new FormCalculation(CalculationOperation.Sum, ["total"]) }, TestContext.Current.CancellationToken));

        var total = await _sut.ReadPropertiesAsync(pdf, 0, 1);
        var removed = await _sut.SetPropertiesAndCalculateAsync(pdf, 0, 1, total with { Calculation = null }, TestContext.Current.CancellationToken);

        Assert.True(Read(removed.Pdf, (_, acro) => !Field(acro, "total").Elements.ContainsKey("/AA") && !acro.Elements.ContainsKey("/CO")));
        var widget = (await _sut.ReadWidgetsAsync(removed.Pdf, 0)).Single(w => w.Name == "total");
        Assert.Equal((FieldCalculationKind.None, "1"), (widget.Calculation, widget.Value));
        // Other property changes go through with the calculation kept as it is.
        var edited = await _sut.SetPropertiesAndCalculateAsync(pdf, 0, 1, total with { Tooltip = "Total" }, TestContext.Current.CancellationToken);
        Assert.Equal("AFSimple_Calculate(\"SUM\", new Array(\"a\"));", Read(edited.Pdf, (_, acro) => CalculateScript(Field(acro, "total"))));
    }

    [Fact]
    public async Task CalculateActionOutsideTheOrder_IsNotACalculation()
    {
        var pdf = SimpleForm(acroExtra: "] >>");

        var (total, _) = await RecomputeAsync(pdf);

        Assert.Equal("1", total);
        Assert.Equal(FieldCalculationKind.None, (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total").Calculation);
    }

    [Theory]
    [InlineData("/Perms << /UR3 << /Type /Sig >> >>", "", "")]                                   // usage rights
    [InlineData("/Perms 3", "", "")]                                                            // malformed /Perms
    [InlineData("", "/SigFlags 3", "")]
    [InlineData("", "", "<< /Type /Sig /ByteRange [0 1 2 3] /Contents <00> >>")]               // a signature no field holds
    public async Task DocumentWideMarks_LockNoField(string catalogExtra, string acroExtra, string orphan)
    {
        // Only a signature's own field locks stop a total: the edit already changes the file, and the app asks before
        // signatures are lost.
        var pdf = SimpleForm(catalogExtra, $"] /CO [7 0 R] {acroExtra} >>", extra: orphan.Length > 0 ? [(20, orphan)] : []);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal(("4", 0), (total, result.Locked.Count));
    }

    [Theory]
    [InlineData("<< /FT /Sig /T (sig) /Rect [0 0 1 1] >>")]                                       // an empty signature box
    [InlineData("<< /FT /Sig /T (sig) /Kids [<< /Type /Annot /Subtype /Widget /Rect [0 0 1 1] >>] >>")]
    [InlineData("<< /T (grp) /Kids [<< /FT /Tx /T (x) /V (filled) >>] >>")]                    // a value, not a signature
    [InlineData("<< /FT /Sig /T (sig) /V null /Lock << /Action /All >> >>")]                     // /V null: not signed
    public async Task UnsignedSignatureFields_LeaveCalculationsFree(string field)
    {
        var (total, result) = await RecomputeAsync(SimpleForm(acroExtra: "8 0 R] /CO [7 0 R] /SigFlags 3 >>", extra: [(8, field)]));

        Assert.Equal(("4", 0), (total, result.Locked.Count));
    }

    [Theory]
    [InlineData("<< /FT /Sig /T (sig) /V 20 0 R /Lock << /Action /Include /Fields [(total)] >> >>")]  // a named signed field
    [InlineData("<< /FT /Sig /V 20 0 R >>")]                                                          // unnamed: only the walk sees it
    [InlineData("<< /Kids [<< /FT /Sig /Kids [<< /V 20 0 R >>] >>] >>")]                             // value under an inherited /Sig
    public async Task SignaturesInObjectStreams_AreFound(string field)
    {
        var pdf = SimpleForm(acroExtra: "8 0 R] /CO [7 0 R] >>",
            packed: [(8, field), (20, "<< /Type /Sig /ByteRange [0 1 2 3] /Contents <00> >>")]);
        Assert.DoesNotContain("/ByteRange", Encoding.Latin1.GetString(pdf));

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal("1", total);
        Assert.Equal(["total"], result.Locked);
    }

    [Theory]
    [InlineData("<< /FT /Sig /V 20 0 R >>")]                                    // unnamed signed field
    [InlineData("<< /FT /Sig /T (s2) /Kids [<< /Subtype /Widget /V 20 0 R >>] >>")] // /V on an unnamed widget kid
    public async Task ANamedSignature_DoesNotHideOneTheIndexCannotSee(string hidden)
    {
        // A named signature without locks is found first; the other one could lock any field, so everything is locked.
        var pdf = SimpleForm(acroExtra: "8 0 R 9 0 R] /CO [7 0 R] >>",
            extra: [(8, "<< /FT /Sig /T (sig) /V 20 0 R >>"), (9, hidden), (20, "<< /Type /Sig /ByteRange [0 1 2 3] /Contents <00> >>")]);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal("1", total);
        Assert.Equal(["total"], result.Locked);
    }

    [Theory]
    [InlineData("<< /FT 5 /T (sig) >>")]                                                  // /FT not a name
    [InlineData("<< /FT /Sig /T (sig) /Kids 7 >>")]                                       // /Kids not an array
    public async Task MalformedSignatureNode_LocksEveryField(string field)
    {
        var (total, result) = await RecomputeAsync(SimpleForm(acroExtra: "8 0 R] /CO [7 0 R] >>", extra: [(8, field)]));

        Assert.Equal("1", total);
        Assert.Equal(["total"], result.Locked);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(true)]   // deeper than the walk follows
    [InlineData(false)]  // more entries than the walk scans
    public async Task SignatureWalkOverItsBounds_LocksEveryField(bool deep)
    {
        // Unnamed nodes: the calculation's own field index skips them, so only the signature walk meets its cap.
        var extra = new List<(int, string)>();
        if (deep)
            for (var i = 0; i < 300; i++) extra.Add((200 + i, i < 299 ? $"<< /Kids [{201 + i} 0 R] >>" : "<< >>"));
        else
        {
            var kids = new StringBuilder("[");
            for (var i = 0; i < 1_000_001; i++) kids.Append(" 201 0 R");
            extra.Add((200, $"<< /Kids {kids}] >>"));
            extra.Add((201, "<< >>"));
        }
        var pdf = SimpleForm(acroExtra: "200 0 R] /CO [7 0 R] >>", extra: extra.ToArray());

        var (total, result) = await RecomputeAsync(pdf, TestContext.Current.CancellationToken);

        Assert.Equal("1", total);
        Assert.Equal(["total"], result.Locked);
    }

    [Fact]
    public async Task ApprovalSignatureWithoutLocks_LeavesCalculationsFree()
    {
        var pdf = SimpleForm(acroExtra: "8 0 R] /CO [7 0 R] /SigFlags 3 >>",
            extra: [(8, "<< /FT /Sig /T (sig) /V << /Type /Sig /ByteRange [0 1 2 3] /Contents <00> >> >>")]);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal(("4", 0), (total, result.Locked.Count));
    }

    [Fact]
    public async Task FieldMdp_WithIndirectNames_LocksTheListedFields()
    {
        var pdf = SimpleForm(acroExtra: "8 0 R] /CO [7 0 R] /SigFlags 3 >>",
            extra: [(8, "<< /FT /Sig /T (sig) /V 20 0 R >>"),
                (20, "<< /Type /Sig /Reference [<< /TransformMethod /FieldMDP /TransformParams << /Action /Include /Fields [21 0 R] >> >>] >>"),
                (21, "(total)")]);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal("1", total);
        Assert.Equal(["total"], result.Locked);
    }

    [Theory]
    [InlineData("<< /TransformMethod /DocMDP /TransformParams << /P 1 >> >>", false)]          // a certification: document-wide
    [InlineData("<< /TransformMethod /UR /TransformParams << /Form [/Add] >> >>", false)]     // usage rights
    [InlineData("<< /TransformMethod /Identity >>", true)]                                    // unknown transform
    [InlineData("<< /TransformMethod /FieldMDP >>", true)]                                    // FieldMDP without its lock
    public async Task SignatureTransforms_OnlyFieldLocksStopTotals(string reference, bool locked)
    {
        var pdf = SimpleForm(acroExtra: "8 0 R] /CO [7 0 R] >>",
            extra: [(8, "<< /FT /Sig /T (sig) /V 20 0 R >>"), (20, $"<< /Type /Sig /Reference [{reference}] >>")]);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal(locked ? ("1", 1) : ("4", 0), (total, result.Locked.Count));
    }

    [Theory]
    [InlineData("<< /Action /Include /Fields [42] >>")]               // a name that is not a string
    [InlineData("<< /Action /Exclude /Fields 7 >>")]                   // not a list
    [InlineData("<< /Action /All >>")]
    [InlineData("(x)")]                                                // not a dictionary
    public async Task MalformedOrTotalLock_LocksEveryField(string lockDict)
    {
        var pdf = SimpleForm(acroExtra: "8 0 R] /CO [7 0 R] >>",
            extra: [(8, $"<< /FT /Sig /T (sig) /V << /Type /Sig >> /Lock {lockDict} >>")]);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal("1", total);
        Assert.Equal(["total"], result.Locked);
    }

    // ── round 2: bounded hostile input ───────────────────────────────────────

    [Fact(Timeout = 60_000)]
    public async Task SharedSignatureReferences_AreReadOnce()
    {
        // 2000 signed fields share one signature with 16 references to one FieldMDP lock of 10 000 names.
        var sigs = string.Join(" ", Enumerable.Range(0, 2000).Select(i => $"{100 + i} 0 R"));
        var names = string.Join(" ", Enumerable.Range(0, 10_000).Select(i => $"(n{i})"));
        var refs = string.Join(" ", Enumerable.Repeat("21 0 R", 16));
        var extra = new List<(int, string)>
        {
            (20, $"<< /Type /Sig /Reference [{refs}] >>"),
            (21, "<< /TransformMethod /FieldMDP /TransformParams 22 0 R >>"),
            (22, $"<< /Action /Include /Fields [{names}] >>"),
        };
        extra.AddRange(Enumerable.Range(0, 2000).Select(i => (100 + i, $"<< /FT /Sig /T (s{i}) /V 20 0 R /Lock 22 0 R >>")));
        var pdf = SimpleForm(acroExtra: $"{sigs}] /CO [7 0 R] >>", extra: extra.ToArray());

        var (total, result) = await RecomputeAsync(pdf, TestContext.Current.CancellationToken);

        Assert.Equal(("4", 0), (total, result.Locked.Count)); // total is not among the locked names
    }

    [Fact(Timeout = 60_000)]
    public async Task MillionUnnamedKids_AndRepeatedOperands_AreBounded()
    {
        // X has a million unnamed kids; 300 calculated fields share one script naming X a thousand times.
        var kids = new StringBuilder("[");
        for (var i = 0; i < 1_000_000; i++) kids.Append(" 10 0 R");
        kids.Append(']');
        var script = "AFSimple_Calculate\\(\"SUM\", new Array\\(" + string.Join(", ", Enumerable.Repeat("\"X\"", 1000)) + "\\)\\);";
        var calculated = Enumerable.Range(0, 300).Select(i => 100 + i).ToList();
        var extra = new List<(int, string)>
        {
            (8, $"<< /FT /Tx /T (X) /Kids {kids} >>"),
            (10, "<< /Type /Annot /Subtype /Widget /Parent 8 0 R /Rect [0 0 1 1] >>"), // unnamed
            (9, $"<< /S /JavaScript /JS ({script}) >>"),
        };
        extra.AddRange(calculated.Select(id => (id, $"<< /FT /Tx /T (c{id}) /AA << /C 9 0 R >> >>")));
        var refs = string.Join(" ", calculated.Select(id => $"{id} 0 R"));
        var pdf = SimpleForm(acroExtra: $"8 0 R {refs}] /CO [{refs}] >>", extra: extra.ToArray());

        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

        Assert.True(result.LimitReached);
    }

    [Fact(Timeout = 60_000)]
    public async Task DeepChainOfLongNames_IsBounded()
    {
        // 255 nested fields named with 4 KB each: their full names pass the cap and are skipped, the rest still computes.
        var longName = new string('n', 4096);
        var extra = new List<(int, string)>();
        for (var i = 0; i < 255; i++)
        {
            var kids = i < 254 ? $"/Kids [{201 + i} 0 R]" : "";
            var parent = i > 0 ? $"/Parent {199 + i} 0 R" : "";
            extra.Add((200 + i, $"<< /FT /Tx /T ({longName}{i}) {kids} {parent} >>"));
        }
        var pdf = SimpleForm(acroExtra: "200 0 R] /CO [7 0 R] >>", extra: extra.ToArray());

        var (total, _) = await RecomputeAsync(pdf, TestContext.Current.CancellationToken);

        Assert.Equal("4", total);
    }

    // ── round 3: script budget, renames, reports ─────────────────────────────

    /// <summary>A Flate stream of a few hundred bytes that inflates to <paramref name="size"/> bytes: <paramref name="text"/>
    /// followed by spaces.</summary>
    private static byte[] Bomb(string text, int size)
    {
        var data = new byte[size];
        data.AsSpan().Fill((byte)' ');
        Encoding.Latin1.GetBytes(text).CopyTo(data, 0);
        return data;
    }

    [Fact(Timeout = 60_000)]
    public async Task CalculateScriptBombs_AreCappedInTotal()
    {
        // total (first in /CO) computes; then 200 fields whose calculate scripts are distinct Flate streams of ~300 bytes,
        // each inflating to 256 KB: without a total cap a pass would inflate 50 MB, and more with every field. The budget
        // runs out, the remaining scripts count as not run, and "late" (a plain string script after them) is not computed.
        const int Bombs = 200;
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (1) /Rect [0 20 50 30] /P 3 0 R /AA << /C 9 0 R >> >>")
            .Obj(8, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (late) /V (1) /Rect [0 40 50 50] /P 3 0 R /AA << /C 4 0 R >> >>")
            .Obj(9, "<< /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >>")
            .Obj(4, "<< /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >>"); // its own script object
        var ids = Enumerable.Range(0, Bombs).Select(i => 1000 + 2 * i).ToList();
        foreach (var id in ids)
        {
            raw.Obj(id, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (c{id}) /Rect [0 60 1 61] /P 3 0 R /AA << /C << /S /JavaScript /JS {id + 1} 0 R >> >> >>");
            raw.Stream(id + 1, "", Bomb($"AFSimple_Calculate(\"SUM\", new Array(\"a\")); // {id}", 256 * 1024));
        }
        var refs = string.Join(" ", ids.Select(id => $"{id} 0 R"));
        var pdf = raw
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R {refs} 8 0 R] >>")
            .Obj(5, $"<< /Fields [6 0 R 7 0 R 8 0 R {refs}] /CO [7 0 R {refs} 8 0 R] >>").Build(1);
        Assert.True(pdf.Length < 200_000);

        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

        Assert.True(result.LimitReached);
        var values = await ValuesAsync(result.Pdf);
        Assert.Equal(("4", "1"), (values["total"], values["late"]));
        // Reading the widgets (every open and edit) is bounded the same way.
        var widgets = (await _sut.ReadAllWidgetsAsync(pdf, TestContext.Current.CancellationToken)).SelectMany(p => p).ToList();
        Assert.Equal(FieldCalculationKind.Script, widgets.Single(w => w.Name == "late").Calculation);
    }

    [Fact(Timeout = 60_000)]
    public async Task NumberFormatBombs_AreCappedPerScriptAndInTotal()
    {
        // 2000 operands (two totals of 1000), each with its own number-format stream inflating to 32 KB: each read stops
        // past the format cap, and all of them together past the pass budget.
        const int Operands = 2000;
        var raw = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>");
        var ids = Enumerable.Range(0, Operands).Select(i => 1000 + 2 * i).ToList();
        foreach (var id in ids)
        {
            raw.Obj(id, $"<< /FT /Tx /T (o{id}) /V (1,000) /AA << /F << /S /JavaScript /JS {id + 1} 0 R >> >> >>");
            raw.Stream(id + 1, "", Bomb("AFNumber_Format(2, 0, 0, 0, \"\", true);", 32 * 1024));
        }
        string Total(string name, IEnumerable<int> operands) =>
            $"<< /Type /Annot /Subtype /Widget /FT /Tx /T ({name}) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS " +
            $"(AFSimple_Calculate\\(\"SUM\", new Array\\({string.Join(", ", operands.Select(id => $"\"o{id}\""))}\\)\\);) >> >> >>";
        raw.Obj(6, Total("first", ids.Take(1000)));
        raw.Obj(7, Total("second", ids.Skip(1000)));
        var refs = string.Join(" ", ids.Select(id => $"{id} 0 R"));
        var pdf = raw.Obj(5, $"<< /Fields [6 0 R 7 0 R {refs}] /CO [6 0 R 7 0 R] >>").Build(1);

        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

        // Formats too long to read group nothing: "1,000" is one (a decimal comma) for every operand.
        var values = await ValuesAsync(result.Pdf);
        Assert.Equal(("1000", "1000", true), (values["first"], values["second"], result.LimitReached));
    }

    [Fact]
    public async Task LongNumberFormat_IsNotRead()
    {
        var pdf = await CalculateAsync(await TextFieldsAsync("a", "total"), "total", CalculationOperation.Sum, "a");
        pdf = Edit(pdf, (doc, acro) =>
        {
            var f = new PdfDictionary(doc);
            f.Elements.SetName("/S", "/JavaScript");
            f.Elements.SetString("/JS", "AFNumber_Format(2, 0, 0, 0, \"\", true);" + new string(' ', PdfFormService.MaxFormatScriptLength));
            var aa = new PdfDictionary(doc);
            aa.Elements["/F"] = f;
            Field(acro, "a").Elements["/AA"] = aa;
        });

        var result = await FillAsync(pdf, ("a", "1,234"));

        Assert.Equal("1.234", (await ValuesAsync(result.Pdf))["total"]);
    }

    [Fact]
    public async Task Rename_LeavesScriptsItCannotRewrite()
    {
        // t1 names "a<TAB>b" (read, but not writable), t3 names a child of "p" that is too long once "p" is renamed;
        // t2 is an ordinary calculation and follows the rename.
        var longChild = "p." + new string('c', FormCalculationScript.MaxNameLength - 3);
        string Calc(string names) => $"<< /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\({names}\\)\\);) >>";
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 10 0 R 7 0 R 8 0 R 9 0 R] >>")
            .Obj(5, "<< /Fields [6 0 R 10 0 R 7 0 R 8 0 R 9 0 R] /CO [7 0 R 8 0 R 9 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (x) /V (2) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(10, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (p) /Rect [0 60 50 70] /P 3 0 R >>")
            .Obj(7, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (t1) /Rect [0 20 50 30] /P 3 0 R /AA << /C {Calc("\"a\tb\", \"x\"")} >> >>")
            .Obj(8, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (t2) /Rect [0 40 50 50] /P 3 0 R /AA << /C {Calc("\"x\"")} >> >>")
            .Obj(9, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (t3) /Rect [0 80 50 90] /P 3 0 R /AA << /C {Calc($"\"{longChild}\"")} >> >>")
            .Build(1);
        var x = await _sut.ReadPropertiesAsync(pdf, 0, 0);
        var p = await _sut.ReadPropertiesAsync(pdf, 0, 1);

        var renamed = await _sut.SetPropertiesAsync(pdf, 0, 0, x with { Name = "y" });
        renamed = await _sut.SetPropertiesAsync(renamed, 0, 1, p with { Name = "pppp" });

        Assert.Equal("AFSimple_Calculate(\"SUM\", new Array(\"y\"));", Read(renamed, (_, acro) => CalculateScript(Field(acro, "t2"))));
        Assert.Equal("AFSimple_Calculate(\"SUM\", new Array(\"a\tb\", \"x\"));", Read(renamed, (_, acro) => CalculateScript(Field(acro, "t1"))));
        Assert.Equal($"AFSimple_Calculate(\"SUM\", new Array(\"{longChild}\"));", Read(renamed, (_, acro) => CalculateScript(Field(acro, "t3"))));
    }

    [Fact]
    public async Task EveryEditPath_ReportsWhatItCouldNotCompute()
    {
        // total is locked by a signature; ghost names a field that does not exist.
        var pdf = SimpleForm(acroExtra: "8 0 R 9 0 R] /CO [7 0 R 9 0 R] >>",
            extra: [(8, "<< /FT /Sig /T (sig) /V << /Type /Sig >> /Lock << /Action /Include /Fields [(total)] >> >>"),
                (9, "<< /FT /Tx /T (ghost) /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"nobody\"\\)\\);) >> >> >>")]);
        var ct = TestContext.Current.CancellationToken;
        var a = await _sut.ReadPropertiesAsync(pdf, 0, 0);

        FormCalculationResult[] results =
        [
            await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string> { ["a"] = "5" }, ct),
            await _sut.SetPropertiesAndCalculateAsync(pdf, 0, 0, a with { Tooltip = "A" }, ct),        // a property change
            await _sut.SetPropertiesAndCalculateAsync(pdf, 0, 0, a with { Name = "b" }, ct),            // a rename
            await _sut.ResetAndCalculateAsync(pdf, null, ct),
            await _sut.ImportDataAndCalculateAsync(pdf, Encoding.UTF8.GetBytes("a\r\n6\r\n"), FormDataFormat.Csv, ct),
        ];

        foreach (var result in results)
        {
            Assert.Equal(["total"], result.Locked);
            Assert.Equal(["ghost"], result.Unresolved);
        }
    }

    [Fact]
    public async Task DefineAndRemove_ReportWhatTheyCouldNotCompute()
    {
        var pdf = await TextFieldsAsync("a", "total", "other");
        var widget = (await _sut.ReadWidgetsAsync(pdf, 0)).Single(w => w.Name == "total");
        var props = await _sut.ReadPropertiesAsync(pdf, 0, widget.AnnotIndex);
        pdf = await CalculateAsync(pdf, "other", CalculationOperation.Sum, "missing");
        var ct = TestContext.Current.CancellationToken;

        var defined = await _sut.SetPropertiesAndCalculateAsync(pdf, 0, widget.AnnotIndex,
            props with { Calculation = new FormCalculation(CalculationOperation.Sum, ["a", "nowhere"]) }, ct);
        Assert.Equal(["other", "total"], defined.Unresolved.Order());

        var removed = await _sut.SetPropertiesAndCalculateAsync(defined.Pdf, 0, widget.AnnotIndex, props with { Calculation = null }, ct);
        Assert.Equal(["other"], removed.Unresolved);
    }

    // ── round 4: compressed input, ambiguous names, appearances ──────────────

    /// <summary>A zlib stream of <paramref name="blocks"/> empty stored blocks and a final one: about 5 bytes per block,
    /// inflating to nothing.</summary>
    private static byte[] EmptyDeflateBlocks(int blocks)
    {
        var data = new byte[2 + 5 * (blocks + 1) + 4];
        (data[0], data[1]) = (0x78, 0x01);
        for (var i = 0; i <= blocks; i++)
        {
            var at = 2 + 5 * i;
            data[at] = (byte)(i == blocks ? 1 : 0); // BFINAL on the last block, BTYPE 00 (stored)
            (data[at + 3], data[at + 4]) = (0xFF, 0xFF); // LEN 0, NLEN 0xFFFF
        }
        data[^1] = 1; // Adler-32 of nothing
        return data;
    }

    [Fact(Timeout = 60_000)]
    public async Task OneScriptStreamSharedByManyActions_IsReadOnce()
    {
        // 40 000 document-level actions share one 1 MB stream of empty deflate blocks. Read per action, that is 40 GB of
        // zlib input (minutes, on every open and edit); charged per read, the budget would run out after 16 and stop the
        // calculation. Read once, it is a script that does not mention the function.
        const int Actions = 40_000;
        var names = new StringBuilder();
        for (var i = 0; i < Actions; i++) names.Append($"(k{i}) << /S /JavaScript /JS 9 0 R >> ");
        var pdf = new RawPdf()
            .Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /Names << /JavaScript << /Names [{names}] >> >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, "<< /Fields [6 0 R 7 0 R] /CO [7 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (1) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >> >> >>")
            .Stream(9, "/Filter /FlateDecode", EmptyDeflateBlocks(200_000), flate: false)
            .Build(1);
        Assert.True(pdf.Length < 4_000_000);

        var (total, result) = await RecomputeAsync(pdf, TestContext.Current.CancellationToken);

        Assert.Equal(("4", false), (total, result.LimitReached));
    }

    [Fact(Timeout = 60_000)]
    public async Task CompressedInput_IsChargedToTheBudget()
    {
        // A document-level script of 17 MB of empty deflate blocks inflates to nothing, but cannot be read within the
        // budget: it may redefine the function.
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /OpenAction << /S /JavaScript /JS 9 0 R >> >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R] >>")
            .Obj(5, "<< /Fields [6 0 R 7 0 R] /CO [7 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (1) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >> >> >>")
            .Stream(9, "/Filter /FlateDecode", EmptyDeflateBlocks(PdfFormService.MaxScriptBytesPerPass / 5 + 1000), flate: false)
            .Build(1);

        var (total, result) = await RecomputeAsync(pdf, TestContext.Current.CancellationToken);

        Assert.Equal(("1", true), (total, result.LimitReached));
    }

    [Theory]
    [InlineData("", "8 0 R 9 0 R", "<< /T (p) /Kids [7 0 R] >>", "(p.total)", true)]         // a second route names it p.total
    [InlineData("/Parent 8 0 R", "9 0 R", "<< /T (p) >>", "(p.total)", true)]                 // its /Parent names it p.total
    [InlineData("", "8 0 R 9 0 R", "<< /T (p) /Kids [7 0 R] >>", "(other)", true)]           // ambiguous, with a lock elsewhere
    [InlineData("", "8 0 R", "<< /T (p) /Kids [7 0 R] >>", "", false)]                       // ambiguous, no signature: computed
    public async Task FieldWithMoreThanOneName_IsNotWrittenUnderALock(string totalExtra, string fields, string parent, string locked, bool expectLocked)
    {
        (int, string)[] extra = locked.Length == 0
            ? [(8, parent)]
            : [(8, parent), (9, $"<< /FT /Sig /T (sig) /V << /Type /Sig >> /Lock << /Action /Include /Fields [{locked}] >> >>")];
        var pdf = SimpleForm(acroExtra: $"{fields}] /CO [7 0 R] >>", totalExtra: totalExtra, extra: extra);

        var result = await _sut.FillAndCalculateAsync(pdf, new Dictionary<string, string>(), TestContext.Current.CancellationToken);
        var values = await ValuesAsync(result.Pdf);
        var total = values.GetValueOrDefault("total") ?? values["p.total"]; // the widget shows its /Parent name

        Assert.Equal(expectLocked ? "1" : "4", total);
        Assert.Equal(expectLocked ? ["total"] : [], result.Locked);
    }

    [Fact]
    public async Task SignatureTypeOnlyOnItsParent_StillLocks()
    {
        // The signed widget is listed in /Fields itself; /FT /Sig sits on its /Parent, which /Fields does not list.
        var pdf = SimpleForm(acroExtra: "9 0 R] /CO [7 0 R] >>",
            extra: [(9, "<< /T (sig) /Parent 10 0 R /V << /Type /Sig >> /Lock << /Action /Include /Fields [(total)] >> >>"), (10, "<< /FT /Sig >>")]);

        var (total, result) = await RecomputeAsync(pdf);

        Assert.Equal("1", total);
        Assert.Equal(["total"], result.Locked);
    }

    [Fact]
    public async Task NonTextPropertyEdit_ThatRefreshesATotal_SetsNeedAppearances()
    {
        var pdf = new RawPdf()
            .Obj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 7 0 R 8 0 R] >>")
            .Obj(5, "<< /Fields [6 0 R 7 0 R 8 0 R] /CO [7 0 R] >>")
            .Obj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /V (4) /Rect [0 0 50 10] /P 3 0 R >>")
            .Obj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (total) /V (1) /Rect [0 20 50 30] /P 3 0 R /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\"\\)\\);) >> >> >>")
            .Obj(8, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (cb) /Rect [0 40 10 50] /P 3 0 R >>")
            .Build(1);
        var cb = await _sut.ReadPropertiesAsync(pdf, 0, 2);
        Assert.Equal(PdfFormFieldType.CheckBox, cb.Type);

        var result = await _sut.SetPropertiesAndCalculateAsync(pdf, 0, 2, cb with { Required = true }, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Updated);
        Assert.Equal("4", (await ValuesAsync(result.Pdf))["total"]);
        Assert.True(Read(result.Pdf, (_, acro) => acro.Elements.GetBoolean("/NeedAppearances")));
    }
}
