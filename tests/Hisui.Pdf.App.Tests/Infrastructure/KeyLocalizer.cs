using System.ComponentModel;
using System.Globalization;
using Hisui.Pdf.App.Localization;

namespace Hisui.Pdf.App.Tests.Infrastructure;

/// <summary>
/// A localizer that answers with the resource key itself: <c>this["K"]</c> is "K", <c>Format("K", a, b)</c> is
/// "K(a|b)". A view model built with it shows which keys it picked and how it nested them, whatever the wording of the
/// dictionaries; the keys themselves are checked against the real en.json separately.
/// </summary>
public sealed class KeyLocalizer : ILocalizer
{
    public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }

    public string this[string key] => key;

    public string Format(string key, params object[] args) =>
        key + "(" + string.Join("|", args.Select(a => Convert.ToString(a, CultureInfo.InvariantCulture))) + ")";

    public string Language => "en";

    public CultureInfo Culture => CultureInfo.InvariantCulture;

    public IReadOnlyList<LanguageOption> AvailableLanguages { get; } = [new("en", "English")];

    public void SetLanguage(string language) { }
}
