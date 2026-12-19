using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Hisui.Pdf.App.Localization;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// The shortcut a menu item shows next to its header, in the app's language. The theme's own text comes from the
/// platform's English key names ("Alt+Up Arrow", "Ctrl+Shift+R") whatever the language, so every menu item gets this
/// text instead once its template is applied.
/// </summary>
public static class MenuGestures
{
    private static bool s_installed;

    /// <summary>Call once at startup: from then on every <see cref="MenuItem"/> shows <see cref="Format(KeyGesture?)"/>.</summary>
    public static void Install()
    {
        if (s_installed) return;
        s_installed = true;
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<MenuItem>((item, e) =>
        {
            if (e.NameScope.Find<TextBlock>("PART_InputGestureText") is not { } text) return;
            // A local value: it takes the place of the template's own binding.
            text.Text = Format(item.InputGesture);
            item.PropertyChanged += (_, change) =>
            {
                if (change.Property == MenuItem.InputGestureProperty) text.Text = Format(item.InputGesture);
            };
        });
    }

    public static string? Format(KeyGesture? gesture) => Format(gesture, key => Localizer.Instance[key]);

    /// <summary>"Ctrl+Maiusc+R", "Alt+Freccia su", "Canc": the modifiers in the usual order, then the key.
    /// <paramref name="translate"/> turns a resource key ("Key.Shift", "Key.Up") into its text.</summary>
    public static string? Format(KeyGesture? gesture, Func<string, string> translate)
    {
        if (gesture is null) return null;
        var parts = new List<string>(4);
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add(translate("Key.Ctrl"));
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add(translate("Key.Alt"));
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add(translate("Key.Shift"));
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Meta)) parts.Add(translate("Key.Meta"));
        parts.Add(KeyName(gesture.Key, translate));
        return string.Join("+", parts);
    }

    private static string KeyName(Key key, Func<string, string> translate) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => ((char)('0' + (key - Key.NumPad0))).ToString(),
        Key.OemPlus or Key.Add => "+",
        Key.OemMinus or Key.Subtract => "-",
        Key.Up or Key.Down or Key.Left or Key.Right or Key.Delete or Key.Enter or Key.Escape or Key.Space or Key.Tab
            or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Back or Key.Insert => translate("Key." + key),
        _ => key.ToString(), // letters and F-keys read the same in every language
    };
}
