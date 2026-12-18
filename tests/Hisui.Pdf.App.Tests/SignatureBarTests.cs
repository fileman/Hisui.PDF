using Avalonia.VisualTree;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Platform;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// The signature bar's text and glyph (MainViewModel.Signing.cs) and the verification panel, for files with document
/// time-stamps (7b3e90d). The signature service is a fake returning the given checks; the summary is Core's own
/// <see cref="SignatureSummary.From"/> over them, so each row runs the real path from checks to text. Texts are
/// asserted as resource keys (<see cref="KeyLocalizer"/>: "Key(arg|arg)"), and every key is checked against en.json.
/// </summary>
public class SignatureBarTests(UiSession ui)
{
    private const string Field = "Sig1";

    private static string Bar(string who, string what) => $"Sign.Bar.Text({who}|{what})";

    // ── Checks as the Core verification reports them ──

    private static SignatureInfo Stamp(string tsa, long signedUpTo, int id, bool readable = true, bool intact = true,
        bool covers = true, bool trusted = true, bool chainNotBuilt = false, DateTime? time = null, bool hasToken = true) => new()
    {
        FieldName = Field + id,
        DictionaryId = id,
        SignerName = tsa,
        IsDocumentTimeStamp = true,
        SubFilter = "ETSI.RFC3161",
        IntegrityChecked = readable,
        IntegrityOk = readable && intact,
        SignedUpTo = signedUpTo,
        CoversWholeDocument = covers,
        CertificateTrusted = readable && trusted && !chainNotBuilt,
        CertificateNotChecked = readable && chainNotBuilt,
        SigningTime = time,
        HasTimestamp = readable && hasToken,
    };

    /// <summary>An approval signature in <paramref name="state"/>; Unknown = its certificate chain was not built.</summary>
    private static SignatureInfo Signature(string signer, SignatureState state, int id = 100, CertificationLevel? certifies = null) => new()
    {
        FieldName = "Signature" + id,
        DictionaryId = id,
        SignerName = signer,
        SubFilter = "ETSI.CAdES.detached",
        IntegrityChecked = true,
        IntegrityOk = state != SignatureState.Invalid,
        SignedUpTo = 300,
        CoversWholeDocument = state != SignatureState.Modified,
        CertificateTrusted = state == SignatureState.Valid,
        CertificateNotChecked = state == SignatureState.Unknown,
        Certification = certifies,
        ChangesAfterCertification = certifies is null ? null : CertificationChanges.None,
        CertificationDeclared = certifies is not null,
    };

    /// <summary>How the document reaches the bar: as opened, edited here after opening (a page rotated), or opened from
    /// an encrypted file (the bar then shows the verdict on the file as read, its certification left out).</summary>
    private enum Doc { AsOpened, EditedHere, DecryptedCopy }

    private sealed record Row(SignatureInfo[] Checks, string Text, string Glyph, Doc Doc = Doc.AsOpened);

    private const string Certified = " Sign.Bar.Certified(Ada|Sign.Cert.Level2|Sign.Cert.StateTrusted|Sign.Cert.NoChanges)";

    private static readonly Dictionary<string, Row> Rows = new()
    {
        // A. Time-stamps only: never "signed by", never green; a failed one names no authority.
        ["stamp: intact, trusted"] = new([Stamp("TSA A", 1000, 1)],
            Bar("Sign.Bar.StampOne(TSA A)", "Sign.Bar.StampValid"), "ℹ"),
        ["stamp: intact, authority not trusted"] = new([Stamp("TSA A", 1000, 1, trusted: false)],
            Bar("Sign.Bar.StampOne(TSA A)", "Sign.Bar.StampNotTrusted"), "⚠"),
        ["stamp: intact, chain not checked"] = new([Stamp("TSA A", 1000, 1, chainNotBuilt: true)],
            Bar("Sign.Bar.StampOne(TSA A)", "Sign.Bar.StampNotChecked"), "⚠"),
        ["stamp: altered"] = new([Stamp("TSA A", 1000, 1, intact: false)],
            Bar("Sign.Bar.StampOneNoName", "Sign.Bar.StampInvalid"), "✖"),
        ["stamp: unreadable"] = new([Stamp("TSA A", 1000, 1, readable: false)],
            Bar("Sign.Bar.StampOneNoName", "Sign.Bar.StampUnknown"), "⚠"),
        ["stamp: modified after, trusted"] = new([Stamp("TSA A", 1000, 1, covers: false)],
            Bar("Sign.Bar.StampOne(TSA A)", "Sign.Bar.StampModified"), "⚠"),
        ["stamp: modified after, authority not trusted"] = new([Stamp("TSA A", 1000, 1, covers: false, trusted: false)],
            Bar("Sign.Bar.StampOne(TSA A)", "Sign.Bar.StampModifiedNotTrusted"), "⚠"),
        ["stamp: modified after, chain not checked"] = new([Stamp("TSA A", 1000, 1, covers: false, chainNotBuilt: true)],
            Bar("Sign.Bar.StampOne(TSA A)", "Sign.Bar.StampModifiedNotChecked"), "⚠"),

        // B. Two time-stamps: a failure of either names no authority (the later one's name would pin it on it); else the
        // latest one speaks, "latest" wording, with its own authority (an earlier one never lends its name or trust).
        ["two stamps: earlier altered, later intact"] = new(
            [Stamp("TSA Old", 500, 1, intact: false, covers: false), Stamp("TSA New", 1000, 2)],
            Bar("Sign.Bar.StampManyNoName(2)", "Sign.Bar.StampInvalid"), "✖"),
        ["two stamps: earlier unreadable, later intact"] = new(
            [Stamp("TSA Old", 500, 1, readable: false, covers: false), Stamp("TSA New", 1000, 2)],
            Bar("Sign.Bar.StampManyNoName(2)", "Sign.Bar.StampUnknown"), "⚠"),
        ["two stamps: both intact, latest trusted"] = new(
            [Stamp("TSA Old", 500, 1, covers: false), Stamp("TSA New", 1000, 2)],
            Bar("Sign.Bar.StampMany(2|TSA New)", "Sign.Bar.StampValidLatest"), "ℹ"),
        ["two stamps: earlier trusted, latest not trusted"] = new(
            [Stamp("TSA Old", 500, 1, covers: false), Stamp("TSA New", 1000, 2, trusted: false)],
            Bar("Sign.Bar.StampMany(2|TSA New)", "Sign.Bar.StampNotTrustedLatest"), "⚠"),
        ["two stamps: earlier not trusted, latest trusted"] = new(
            [Stamp("TSA Old", 500, 1, covers: false, trusted: false), Stamp("TSA New", 1000, 2)],
            Bar("Sign.Bar.StampMany(2|TSA New)", "Sign.Bar.StampValidLatest"), "ℹ"),
        ["two stamps: latest chain not checked"] = new(
            [Stamp("TSA Old", 500, 1, covers: false), Stamp("TSA New", 1000, 2, chainNotBuilt: true)],
            Bar("Sign.Bar.StampMany(2|TSA New)", "Sign.Bar.StampNotCheckedLatest"), "⚠"),
        ["two stamps: modified after the latest"] = new(
            [Stamp("TSA Old", 500, 1, covers: false), Stamp("TSA New", 1000, 2, covers: false)],
            Bar("Sign.Bar.StampMany(2|TSA New)", "Sign.Bar.StampModifiedLatest"), "⚠"),

        // C. A signature and a time-stamp: the signer is named; a failed stamp is said in its own words, alone only when
        // the signatures are valid, else after the signatures' own state; an intact stamp's trust never downgrades them.
        ["signature valid + stamp altered"] = new(
            [Signature("Ada", SignatureState.Valid), Stamp("TSA A", 1000, 1, intact: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.StampInvalid"), "✖"),
        ["signature valid + stamp unreadable"] = new(
            [Signature("Ada", SignatureState.Valid), Stamp("TSA A", 1000, 1, readable: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.StampUnknown"), "⚠"),
        ["signature not trusted + stamp altered"] = new(
            [Signature("Ada", SignatureState.CertificateNotTrusted), Stamp("TSA A", 1000, 1, intact: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.NotTrusted Sign.Bar.StampInvalidToo"), "✖"),
        ["signature modified + stamp unreadable"] = new(
            [Signature("Ada", SignatureState.Modified), Stamp("TSA A", 1000, 1, readable: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Modified Sign.Bar.StampUnknownToo"), "⚠"),
        ["signature invalid + stamp altered"] = new(
            [Signature("Ada", SignatureState.Invalid), Stamp("TSA A", 1000, 1, intact: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Invalid Sign.Bar.StampInvalidToo"), "✖"),
        ["signature valid + stamp intact, authority not trusted"] = new(
            [Signature("Ada", SignatureState.Valid), Stamp("TSA A", 1000, 1, trusted: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Valid"), "✔"),
        ["signature invalid + stamp unreadable"] = new(
            [Signature("Ada", SignatureState.Invalid), Stamp("TSA A", 1000, 1, readable: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Invalid Sign.Bar.StampUnknownToo"), "✖"),
        ["signature chain not checked"] = new(
            [Signature("Ada", SignatureState.Unknown)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Unknown"), "⚠"),
        ["signature chain not checked + stamp altered"] = new(
            [Signature("Ada", SignatureState.Unknown), Stamp("TSA A", 1000, 1, intact: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Unknown Sign.Bar.StampInvalidToo"), "✖"),
        ["signature chain not checked + stamp unreadable"] = new(
            [Signature("Ada", SignatureState.Unknown), Stamp("TSA A", 1000, 1, readable: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Unknown Sign.Bar.StampUnknownToo"), "⚠"),
        ["signature modified + stamp altered"] = new(
            [Signature("Ada", SignatureState.Modified), Stamp("TSA A", 1000, 1, intact: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Modified Sign.Bar.StampInvalidToo"), "✖"),
        ["signature not trusted + stamp unreadable"] = new(
            [Signature("Ada", SignatureState.CertificateNotTrusted), Stamp("TSA A", 1000, 1, readable: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.NotTrusted Sign.Bar.StampUnknownToo"), "⚠"),
        ["certified, valid"] = new(
            [Signature("Ada", SignatureState.Valid, certifies: CertificationLevel.FormFillingAndSigning)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Valid") + Certified, "✔"),

        // D. Edited here: the document is no longer the bytes checked. Said when the checked state claimed "unchanged"
        // (valid or not trusted signatures; intact stamps only); a failure stays in its own words.
        ["edited: stamp intact, trusted"] = new([Stamp("TSA A", 1000, 1)],
            Bar("Sign.Bar.StampOne(TSA A)", "Sign.Bar.StampEditedHere"), "⚠", Doc.EditedHere),
        ["edited: stamp altered"] = new([Stamp("TSA A", 1000, 1, intact: false)],
            Bar("Sign.Bar.StampOneNoName", "Sign.Bar.StampInvalid"), "✖", Doc.EditedHere),
        ["edited: signature valid"] = new([Signature("Ada", SignatureState.Valid)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.EditedHere"), "⚠", Doc.EditedHere),
        ["edited: signature valid + stamp altered"] = new(
            [Signature("Ada", SignatureState.Valid), Stamp("TSA A", 1000, 1, intact: false)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.EditedHere Sign.Bar.StampInvalidToo"), "✖", Doc.EditedHere),
        ["edited: signature invalid"] = new([Signature("Ada", SignatureState.Invalid)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Invalid"), "✖", Doc.EditedHere),
        ["edited: certified, valid"] = new(
            [Signature("Ada", SignatureState.Valid, certifies: CertificationLevel.FormFillingAndSigning)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.EditedHere") + " Sign.Bar.CertifiedShort(Ada|Sign.Cert.Level2|Sign.Cert.StateTrusted)", "⚠", Doc.EditedHere),

        // E. A decrypted copy (open password): checked against the encrypted file as read, whose verdict the bar shows;
        // no certification is reported from a copy.
        ["decrypted: certified, valid"] = new(
            [Signature("Ada", SignatureState.Valid, certifies: CertificationLevel.FormFillingAndSigning)],
            Bar("Sign.Bar.One(Ada)", "Sign.Bar.Valid"), "✔", Doc.DecryptedCopy),
        ["decrypted: stamp intact, trusted"] = new([Stamp("TSA A", 1000, 1)],
            Bar("Sign.Bar.StampOne(TSA A)", "Sign.Bar.StampValid"), "ℹ", Doc.DecryptedCopy),
    };

    private const string OpenPassword = "open-pw";

    public static IEnumerable<TheoryDataRow<string>> RowNames => Rows.Keys.Select(k => new TheoryDataRow<string>(k));

    /// <summary>A view model on a real (unsigned) PDF whose signature checks are <paramref name="signatures"/>'s.</summary>
    private static async Task<MainViewModel> OpenAsync(ServiceProvider services, TempFolder temp, Doc doc = Doc.AsOpened)
    {
        var vm = services.GetRequiredService<MainViewModel>();
        var pdf = doc == Doc.DecryptedCopy ? TestPdf.Create(1, openPassword: OpenPassword) : TestPdf.Create(1);
        vm.RequestPasswordAsync = () => Task.FromResult<string?>(OpenPassword);
        await vm.OpenPathAsync(temp.Write("signed.pdf", pdf));
        Assert.True(vm.IsDocumentLoaded);
        Assert.False(vm.HasUnsavedChanges);
        if (doc == Doc.EditedHere)
        {
            Assert.True(vm.RotateRightCommand.CanExecute(null));
            vm.RotateRightCommand.Execute(null);
            Assert.True(vm.HasUnsavedChanges);
        }
        return vm;
    }

    private static ServiceProvider Services(FakeSignatures signatures) => TestHost.Build(s =>
    {
        s.AddSingleton<IPdfSignatureService>(signatures);
        s.AddSingleton<ILocalizer>(new KeyLocalizer());
    });

    [Theory]
    [MemberData(nameof(RowNames))]
    public Task SignatureBar_SaysWhatTheChecksSay(string row) => ui.RunAsync(async () =>
    {
        var (checks, text, glyph, doc) = Rows[row];
        var signatures = new FakeSignatures(checks);
        using var services = Services(signatures);
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp, doc);
        try
        {
            // A decrypted copy's signatures are checked against the encrypted file as read, never the copy alone.
            Assert.Equal(doc == Doc.DecryptedCopy, signatures.SummarizedAgainstFile);
            Assert.True(vm.ShowSignatureBar);
            Assert.Equal(text, vm.SignatureBarText);
            Assert.Equal(glyph, vm.SignatureBarGlyph);
            Assert.Equal(glyph == "✔", vm.SignatureBarIsValid);
            Assert.Equal(glyph == "✖", vm.SignatureBarIsInvalid);
            // A failed time-stamp's authority is unverified: no authority name in the bar at all.
            if (checks.Any(c => c.IsDocumentTimeStamp && !(c.IntegrityChecked && c.IntegrityOk)))
                Assert.DoesNotContain("TSA", vm.SignatureBarText, StringComparison.Ordinal);
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>
    /// #79: at the default window size the bar was one trimmed line, and a long time-stamp text lost its warning half
    /// (the authority not trusted). The text wraps now: shown whole, with the real English texts.
    /// </summary>
    [Fact]
    public Task SignatureBar_LongTextIsShownWhole_AtTheDefaultWindowSize() => ui.RunAsync(async () =>
    {
        var signatures = new FakeSignatures([Stamp("Agenzia per l'Italia Digitale - Qualified Time-Stamping Authority 2", 1000, 1,
            covers: false, trusted: false)]);
        using var services = TestHost.Build(s => s.AddSingleton<IPdfSignatureService>(signatures));
        using var temp = new TempFolder();
        var previous = Localizer.Instance.Language;
        Localizer.Instance.SetLanguage("en");
        var window = new Views.MainWindow(services) { Width = 1196, Height = 768 };
        window.Show();
        try
        {
            var view = window.CurrentView!;
            var vm = (MainViewModel)view.DataContext!;
            await vm.OpenPathAsync(temp.Write("signed.pdf", TestPdf.Create(1)));
            await Ui.WaitUntilAsync(() => vm.ShowSignatureBar, window);
            Ui.Settle(window);

            var text = view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Single(t => t.Classes.Contains("sigbar-text"));
            Assert.Contains("not trusted", text.Text, StringComparison.Ordinal);
            Assert.True(text.Bounds.Width > 0);
            var lines = text.TextLayout.TextLines;
            Assert.True(lines.Count > 1, "expected the long text to wrap at this width");
            Assert.DoesNotContain(lines, l => l.HasCollapsed);
        }
        finally
        {
            window.Close();
            Ui.Settle(window);
            Localizer.Instance.SetLanguage(previous);
        }
    });

    private static readonly DateTime ForgedTime = new(1999, 12, 31, 13, 45, 0);

    /// <summary>
    /// The verification panel gives a time-stamp's time only from its token: the time a stamp's dictionary merely
    /// declares (/M) can be forged, and an unreadable stamp is not named (its name would also be the dictionary's).
    /// </summary>
    [Theory]
    [InlineData("unreadable", false)]
    [InlineData("intact, no token time", false)]
    [InlineData("intact, token time", true)]
    public Task VerificationPanel_ShowsAStampsTimeOnlyFromItsToken(string kind, bool timeShown) => ui.RunAsync(async () =>
    {
        var stamp = kind switch
        {
            "unreadable" => Stamp("Forged TSA", 1000, 1, readable: false, time: ForgedTime),
            "intact, no token time" => Stamp("TSA A", 1000, 1, time: ForgedTime, hasToken: false),
            _ => Stamp("TSA A", 1000, 1, time: ForgedTime),
        };
        using var services = Services(new FakeSignatures([stamp]));
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp);
        try
        {
            string? report = null;
            vm.ShowReportAsync = (_, text) =>
            {
                report = text;
                return Task.CompletedTask;
            };
            await vm.VerifySignaturesCommand.ExecuteAsync(null);

            Assert.NotNull(report);
            var time = ForgedTime.ToString("g");
            Assert.Equal(timeShown, report.Contains("Sign.StampTime(", StringComparison.Ordinal));
            Assert.Equal(timeShown, report.Contains(time, StringComparison.Ordinal));
            Assert.DoesNotContain("Sign.TimeDeclared", report, StringComparison.Ordinal); // a stamp never shows a declared time
            if (kind == "unreadable")
            {
                Assert.Contains($"Sign.StampLine(Sign.Bar.StampUnknownAuthority|{Field}1)", report, StringComparison.Ordinal);
                Assert.Contains("Sign.StampNotCheckable", report, StringComparison.Ordinal);
                Assert.DoesNotContain("Forged TSA", report, StringComparison.Ordinal);
            }
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>
    /// Issue #78: "Verify signatures" never downloads; when a chain stops at a certificate naming where its issuer can be
    /// downloaded, the panel says so on that signature, explains who learns of a download, and offers one command that
    /// checks the same bytes again downloading the issuer certificates; only choosing it downloads, once.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task VerificationPanel_DownloadsIssuers_OnlyWhenTheCommandIsChosen(bool offered, bool chosen) => ui.RunAsync(async () =>
    {
        var check = Signature("Ada", SignatureState.CertificateNotTrusted) with { IssuerCertificatesNotDownloaded = offered };
        var signatures = new FakeSignatures([check]);
        using var services = Services(signatures);
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp);
        try
        {
            var reports = new List<string>();
            (string Notice, string Action)? offer = null;
            vm.ShowReportAsync = (_, text) =>
            {
                reports.Add(text);
                return Task.CompletedTask;
            };
            vm.ShowReportWithActionAsync = (_, text, notice, action) =>
            {
                reports.Add(text);
                offer = (notice, action);
                return Task.FromResult(chosen);
            };
            await vm.VerifySignaturesCommand.ExecuteAsync(null);

            Assert.Equal(offered, offer is not null);
            Assert.Equal(offered, reports[0].Contains("Sign.IssuersNotDownloaded", StringComparison.Ordinal));
            if (offered) Assert.Equal(("Sign.IssuersNotice", "Sign.DownloadIssuers"), offer);
            CertificateRetrieval[] expected = chosen ? [CertificateRetrieval.RootUpdate, CertificateRetrieval.DownloadIssuers] : [CertificateRetrieval.RootUpdate];
            Assert.Equal(expected, signatures.Retrievals);
            Assert.Equal(chosen ? 2 : 1, reports.Count);
            if (chosen)
            {
                // The same bytes, checked again with the download; that report offers nothing more.
                Assert.Same(signatures.CheckedBytes[0], signatures.CheckedBytes[1]);
                Assert.DoesNotContain("Sign.IssuersNotDownloaded", reports[1], StringComparison.Ordinal);
            }
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>Every key the rows above expect is in the shipped English dictionary (and the Italian base one), so
    /// asserting on keys asserts on real texts.</summary>
    [Fact]
    public Task ExpectedKeys_AreInTheShippedDictionaries() => ui.RunAsync(() =>
    {
        var keys = Rows.Values.SelectMany(r => Regex.Matches(r.Text, @"Sign\.[A-Za-z0-9.]+").Select(m => m.Value))
            .Concat(["Sign.StampTime", "Sign.StampLine", "Sign.StampNotCheckable", "Sign.Bar.StampUnknownAuthority",
                "Sign.IssuersNotDownloaded", "Sign.IssuersNotice", "Sign.DownloadIssuers", "Sign.DownloadingIssuers", "Dialog.Close"])
            .ToHashSet();
        foreach (var language in new[] { "en", "it" })
        {
            using var stream = AssetLoader.Open(new Uri($"avares://Hisui.Pdf.App/Assets/i18n/{language}.json"));
            var dictionary = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
            Assert.All(keys, key => Assert.True(dictionary.ContainsKey(key), $"{key} missing from {language}.json"));
        }
        return Task.CompletedTask;
    });

    /// <summary>Signature service answering with fixed checks (no file is parsed).</summary>
    private sealed class FakeSignatures(IReadOnlyList<SignatureInfo> checks) : IPdfSignatureService
    {
        /// <summary>The last summary was asked for a decrypted copy together with the file it came from.</summary>
        public bool SummarizedAgainstFile { get; private set; }

        public Task<SignatureSummary?> SummarizeAsync(byte[] pdf, CancellationToken ct = default, byte[]? signedFile = null)
        {
            SummarizedAgainstFile = signedFile is not null;
            return Task.FromResult(SignatureSummary.From(checks));
        }

        /// <summary>What each verification was allowed to fetch, in order.</summary>
        public List<CertificateRetrieval> Retrievals { get; } = [];

        /// <summary>The bytes each verification checked, in order.</summary>
        public List<byte[]> CheckedBytes { get; } = [];

        public Task<IReadOnlyList<SignatureInfo>> VerifyAsync(byte[] pdf, CancellationToken ct = default, byte[]? signedFile = null,
            bool longTermValidation = true) => VerifyWithRetrievalAsync(pdf, CertificateRetrieval.RootUpdate, ct, signedFile, longTermValidation);

        public Task<IReadOnlyList<SignatureInfo>> VerifyWithRetrievalAsync(byte[] pdf, CertificateRetrieval retrieval, CancellationToken ct = default,
            byte[]? signedFile = null, bool longTermValidation = true)
        {
            Retrievals.Add(retrieval);
            CheckedBytes.Add(pdf);
            // A download check reports no address left uncontacted.
            return Task.FromResult<IReadOnlyList<SignatureInfo>>(retrieval == CertificateRetrieval.DownloadIssuers
                ? checks.Select(c => c with { IssuerCertificatesNotDownloaded = false }).ToList()
                : checks);
        }

        public Task<byte[]> SignAsync(byte[] pdf, SignRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SigningRefusal?> CheckSigningAsync(byte[] pdf, bool certify, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListEmptySignatureFieldsAsync(byte[] pdf, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
