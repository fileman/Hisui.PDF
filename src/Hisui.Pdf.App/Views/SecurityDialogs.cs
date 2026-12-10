using Avalonia.Controls;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// Dialogs of document security: protect (open and permissions passwords, permissions), the read-only Security view,
/// and remove hidden information (the findings, then what the saved file still has). Password boxes are masked; their
/// text goes only into the options returned to the caller.
/// </summary>
internal static class SecurityDialogs
{
    private const char Mask = '●';

    // ── Protect ───────────────────────────────────────────────────────────────

    public static async Task<PdfEncryptionOptions?> PromptProtectAsync(Window owner)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["Protect.Title"], 500);
        dialog.AddText(loc["Protect.Intro"], hint: true);

        var requireOpen = dialog.Add(null, new CheckBox { Content = loc["Protect.RequireOpen"], IsChecked = true });
        var open = dialog.Add(loc["Protect.OpenPassword"], new TextBox { PasswordChar = Mask });
        var openAgain = dialog.Add(loc["Protect.OpenConfirm"], new TextBox { PasswordChar = Mask });

        var restrict = dialog.Add(null, new CheckBox { Content = loc["Protect.Restrict"], IsChecked = false });
        var owner_ = dialog.Add(loc["Protect.OwnerPassword"], new TextBox { PasswordChar = Mask });
        var ownerAgain = dialog.Add(loc["Protect.OwnerConfirm"], new TextBox { PasswordChar = Mask });
        dialog.AddText(loc["Protect.Allow"]);
        var print = dialog.Add(null, new CheckBox { Content = loc["Protect.Perm.Print"], IsChecked = true });
        var highQuality = dialog.Add(null, new CheckBox { Content = loc["Protect.Perm.HighQualityPrint"], IsChecked = true });
        var modify = dialog.Add(null, new CheckBox { Content = loc["Protect.Perm.Modify"], IsChecked = false });
        var assemble = dialog.Add(null, new CheckBox { Content = loc["Protect.Perm.Assemble"], IsChecked = false });
        var annotate = dialog.Add(null, new CheckBox { Content = loc["Protect.Perm.Annotate"], IsChecked = false });
        var fill = dialog.Add(null, new CheckBox { Content = loc["Protect.Perm.FillForms"], IsChecked = true });
        var copy = dialog.Add(null, new CheckBox { Content = loc["Protect.Perm.Copy"], IsChecked = false });
        // PDFsharp sets this bit on every file it encrypts (and PDF 2.0 deprecates clearing it): shown, not offered.
        dialog.Add(null, new CheckBox { Content = loc["Protect.Perm.Accessibility"], IsChecked = true, IsEnabled = false });
        dialog.AddText(loc["Protect.Advisory"], hint: true);
        var error = dialog.AddText("", hint: true);
        error.Classes.Add("error-text");
        error.IsVisible = false;

        CheckBox[] permissions = [print, highQuality, modify, assemble, annotate, fill, copy];
        void Sync()
        {
            open.IsEnabled = openAgain.IsEnabled = requireOpen.IsChecked == true;
            owner_.IsEnabled = ownerAgain.IsEnabled = restrict.IsChecked == true;
            foreach (var box in permissions) box.IsEnabled = restrict.IsChecked == true;
            highQuality.IsEnabled = restrict.IsChecked == true && print.IsChecked == true;
        }
        requireOpen.IsCheckedChanged += (_, _) => Sync();
        restrict.IsCheckedChanged += (_, _) => Sync();
        print.IsCheckedChanged += (_, _) => Sync();
        Sync();
        dialog.Opened += (_, _) => open.Focus();

        PdfEncryptionOptions? result = null;
        var ok = await dialog.ShowAsync(owner, loc["Protect.Apply"], () =>
        {
            error.IsVisible = false;
            var wantsOpen = requireOpen.IsChecked == true;
            var wantsRestrict = restrict.IsChecked == true;
            var user = wantsOpen ? open.Text ?? "" : "";
            var ownerPassword = wantsRestrict ? owner_.Text ?? "" : "";
            if (wantsOpen && user.Length == 0) return Fail(loc["Password.Required"]);
            if (wantsOpen && user != (openAgain.Text ?? "")) return Fail(loc["Protect.Error.Mismatch"]);
            if (wantsRestrict && ownerPassword != (ownerAgain.Text ?? "")) return Fail(loc["Protect.Error.Mismatch"]);
            var options = new PdfEncryptionOptions
            {
                UserPassword = user,
                OwnerPassword = ownerPassword,
                PermitPrint = !wantsRestrict || print.IsChecked == true,
                PermitFullQualityPrint = !wantsRestrict || (print.IsChecked == true && highQuality.IsChecked == true),
                PermitModifyDocument = !wantsRestrict || modify.IsChecked == true,
                PermitAssembleDocument = !wantsRestrict || assemble.IsChecked == true,
                PermitAnnotations = !wantsRestrict || annotate.IsChecked == true,
                PermitFormsFill = !wantsRestrict || fill.IsChecked == true,
                PermitExtractContent = !wantsRestrict || copy.IsChecked == true,
            };
            if (wantsRestrict && !options.RestrictsAnything) return Fail(loc["Protect.Error.NothingRestricted"]);
            var problem = options.Validate();
            if (problem != PdfEncryptionProblem.None)
                return Fail(loc[problem switch
                {
                    PdfEncryptionProblem.OwnerPasswordRequired => "Protect.Error.OwnerRequired",
                    PdfEncryptionProblem.OwnerPasswordSameAsUser => "Protect.Error.SameAsOpen",
                    _ => "Protect.Error.NoPassword",
                }]);
            result = options;
            return true;
        });
        return ok ? result : null;

        bool Fail(string message)
        {
            error.Text = message;
            error.IsVisible = true;
            return false;
        }
    }

    // ── Security view ─────────────────────────────────────────────────────────

    public static async Task ShowSecurityAsync(Window owner, SecuritySummary summary)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["Security.Title"], 520);
        if (summary.Info is not { } info)
        {
            dialog.AddText(summary.FileChanged ? loc.Format("Security.FileChanged", summary.FileName ?? "") : loc["Security.NotFromFile"]);
            await dialog.ShowAsync(owner, "OK", showCancel: false);
            return;
        }
        dialog.AddText(loc.Format("Security.File", summary.FileName ?? ""));
        if (!info.Known && !info.IsEncrypted)
        {
            dialog.AddText(loc["Security.Unknown"]);
            // PDFium found encryption PDFsharp can't read (object streams): the working copy is still a decrypted one.
            if (summary.RestrictionsRemoved) dialog.AddText(loc["Security.RestrictionsRemoved"], hint: true);
        }
        else if (!info.IsEncrypted)
        {
            dialog.AddText(loc["Security.NotEncrypted"]);
            if (summary.RestrictionsRemoved) dialog.AddText(loc["Security.RestrictionsRemoved"], hint: true);
        }
        else
        {
            var method = info.Method switch
            {
                PdfEncryptionMethod.Rc4With40Bits => loc["Security.Method.Rc4With40Bits"],
                PdfEncryptionMethod.Rc4 => loc.Format("Security.Method.Rc4", info.KeyLengthBits ?? 0),
                PdfEncryptionMethod.Aes128 => loc["Security.Method.Aes128"],
                PdfEncryptionMethod.Aes256 => loc["Security.Method.Aes256"],
                _ => loc.Format("Security.Method.Other", info.Handler ?? "?"),
            };
            dialog.AddText(loc.Format("Security.Encryption", method));
            if (info.Known)
                dialog.AddText(loc.Format("Security.Handler", info.Handler ?? "?", info.Version?.ToString() ?? "?", info.Revision?.ToString() ?? "?"), hint: true);
            dialog.AddText(loc[info.RequiresOpenPassword ? "Security.OpenPassword.Required" : "Security.OpenPassword.None"]);
            if (!info.EncryptMetadata) dialog.AddText(loc["Security.MetadataPlain"]);
            if (info.Known)
            {
                dialog.AddText(loc["Security.Permissions"]);
                foreach (var (flag, key) in PermissionLabels)
                    dialog.AddText(loc.Format("Security.PermissionLine", loc[key],
                        loc[info.Permissions.HasFlag(flag) ? "Security.Allowed" : "Security.NotAllowed"]));
                if (info.RawPermissions is { } p) dialog.AddText($"/P {unchecked((int)p)}", hint: true);
            }
            dialog.AddText(loc["Security.Advisory"], hint: true);
            dialog.AddText(loc[summary.WorkingCopyDecrypted ? "Security.Decrypted"
                : summary.RestrictionsRemoved ? "Security.RestrictionsRemoved" : "Security.RestrictedKept"], hint: true);
        }
        await dialog.ShowAsync(owner, "OK", showCancel: false);
    }

    private static readonly (PdfPermissions Flag, string Key)[] PermissionLabels =
    [
        (PdfPermissions.Print, "Protect.Perm.Print"),
        (PdfPermissions.HighQualityPrint, "Protect.Perm.HighQualityPrint"),
        (PdfPermissions.Modify, "Protect.Perm.Modify"),
        (PdfPermissions.Assemble, "Protect.Perm.Assemble"),
        (PdfPermissions.Annotate, "Protect.Perm.Annotate"),
        (PdfPermissions.FillForms, "Protect.Perm.FillForms"),
        (PdfPermissions.Copy, "Protect.Perm.Copy"),
        (PdfPermissions.AccessibilityExtract, "Security.Perm.Accessibility"),
    ];

    // ── Remove hidden information ─────────────────────────────────────────────

    private static string CategoryName(HiddenInfoCategory category) => Localizer.Instance["Sanitize.Category." + category];

    private static string CountText(HiddenInfoFinding f) =>
        f.Incomplete ? Localizer.Instance.Format("Sanitize.AtLeast", f.Count) : f.Count.ToString();

    public static async Task<SanitizeOptions?> PromptSanitizeAsync(Window owner, HiddenInfoReport report, bool openedEncrypted)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["Sanitize.Title"], 560);
        dialog.AddText(loc["Sanitize.Intro"], hint: true);

        var boxes = new List<(HiddenInfoCategory Category, CheckBox Box)>();
        RadioButton? flatten = null;
        foreach (var finding in report.Findings)
        {
            var name = CategoryName(finding.Category);
            if (finding.Category == HiddenInfoCategory.HiddenLayers)
            {
                if (finding.Count > 0) dialog.AddText(loc.Format("Sanitize.LayersNotSupported", CountText(finding)));
                else dialog.AddText(loc.Format("Sanitize.None", name), hint: true);
                AddDetails(finding);
                continue;
            }
            if (finding.Category == HiddenInfoCategory.UnreferencedData)
            {
                dialog.AddText(loc.Format("Sanitize.AlwaysUnreferenced", CountText(finding)));
                AddDetails(finding);
                continue;
            }
            var found = finding.Count > 0 || finding.Incomplete;
            var box = dialog.Add(null, new CheckBox
            {
                Content = found ? loc.Format("Sanitize.Found", name, CountText(finding)) : loc.Format("Sanitize.None", name),
                IsChecked = found,
                IsEnabled = found,
            });
            boxes.Add((finding.Category, box));
            AddDetails(finding);
            if (finding.Category == HiddenInfoCategory.OutsideVisibleArea && found) AddNote(loc["Sanitize.OutsideHint"]);
            if (finding.Category == HiddenInfoCategory.JavaScriptAndActions && report.XfaScript) AddNote(loc["Sanitize.XfaScriptHint"]);
            if (finding.Category == HiddenInfoCategory.FormFields && found)
            {
                flatten = dialog.Add(null, new RadioButton { Content = loc["Sanitize.FormsFlatten"], GroupName = "forms", IsChecked = true, Margin = new Avalonia.Thickness(24, 0, 0, 0) });
                var remove = dialog.Add(null, new RadioButton { Content = loc["Sanitize.FormsRemove"], GroupName = "forms", Margin = new Avalonia.Thickness(24, 0, 0, 0) });
                box.IsCheckedChanged += (_, _) => flatten.IsEnabled = remove.IsEnabled = box.IsChecked == true;
            }
        }
        dialog.AddText(loc["Sanitize.NotCovered"], hint: true);
        if (openedEncrypted) dialog.AddText(loc["Sanitize.OutputUnencrypted"], hint: true);

        var ok = await dialog.ShowAsync(owner, loc["Sanitize.Apply"]);
        if (!ok) return null;
        return new SanitizeOptions
        {
            Remove = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Category).ToHashSet(),
            Forms = flatten?.IsChecked == false ? FormFieldRemoval.Remove : FormFieldRemoval.Flatten,
        };

        void AddDetails(HiddenInfoFinding finding) => SecurityDialogs.AddDetails(dialog, finding);

        void AddNote(string text) => dialog.AddText(text, hint: true).Margin = new Avalonia.Thickness(24, 0, 0, 0);
    }

    private static void AddDetails(FormDialog dialog, HiddenInfoFinding finding)
    {
        if (finding.Details.Count == 0) return;
        var text = string.Join(", ", finding.Details.Take(6)) + (finding.Details.Count > 6 || finding.Count > finding.Details.Count ? ", …" : "");
        var line = dialog.AddText(text, hint: true);
        line.Margin = new Avalonia.Thickness(24, 0, 0, 0);
    }

    public static async Task ShowSanitizeResultAsync(Window owner, SanitizeResult result)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["Sanitize.Result.Title"], 560);
        dialog.AddText(loc["Sanitize.Result.Recheck"], hint: true);
        foreach (var finding in result.After.Findings)
        {
            var name = CategoryName(finding.Category);
            var outcome = result.Outcomes[finding.Category];
            var line = outcome switch
            {
                // Pages cut to their visible area: what was outside shows nowhere, its drawing commands stay.
                SanitizeOutcome.PartlyRemoved when finding.Category == HiddenInfoCategory.OutsideVisibleArea && finding.Count == 0
                    => loc.Format("Sanitize.Outcome.Clipped", name, CountText(result.Before[finding.Category])),
                SanitizeOutcome.Removed => loc.Format("Sanitize.Outcome.Removed", name),
                SanitizeOutcome.NothingFound => loc.Format("Sanitize.Outcome.NothingFound", name),
                SanitizeOutcome.PartlyRemoved => loc.Format("Sanitize.Outcome.PartlyRemoved", name, CountText(finding)),
                SanitizeOutcome.NotSupported => loc.Format("Sanitize.Outcome.NotSupported", name, CountText(finding)),
                _ => finding.Count > 0 ? loc.Format("Sanitize.Outcome.Kept", name, CountText(finding)) : loc.Format("Sanitize.Outcome.NothingFound", name),
            };
            var text = dialog.AddText(line);
            if (outcome is SanitizeOutcome.PartlyRemoved or SanitizeOutcome.NotSupported)
            {
                text.Classes.Add("error-text");
                AddDetails(dialog, finding); // what is left
            }
        }
        dialog.AddText(loc["Sanitize.NotCovered"], hint: true);
        await dialog.ShowAsync(owner, "OK", showCancel: false);
    }
}
