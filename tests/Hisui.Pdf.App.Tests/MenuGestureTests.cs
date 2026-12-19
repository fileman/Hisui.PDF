using System.Text.Json;
using Avalonia.Input;
using Hisui.Pdf.App.Views;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The shortcut text of menu items (<see cref="MenuGestures"/>): modifiers and key names come from the
/// app's language files rather than from the platform's English names.</summary>
public class MenuGestureTests
{
    private static string Key(string key) => $"<{key}>";

    [Fact]
    public void Modifiers_come_in_the_usual_order_and_are_translated()
    {
        var text = MenuGestures.Format(new KeyGesture(Avalonia.Input.Key.R, KeyModifiers.Shift | KeyModifiers.Control), Key);
        Assert.Equal("<Key.Ctrl>+<Key.Shift>+R", text);
    }

    [Fact]
    public void Named_keys_are_translated_and_digits_read_as_digits()
    {
        Assert.Equal("<Key.Alt>+<Key.Up>", MenuGestures.Format(new KeyGesture(Avalonia.Input.Key.Up, KeyModifiers.Alt), Key));
        Assert.Equal("<Key.Delete>", MenuGestures.Format(new KeyGesture(Avalonia.Input.Key.Delete), Key));
        Assert.Equal("<Key.Ctrl>+0", MenuGestures.Format(new KeyGesture(Avalonia.Input.Key.D0, KeyModifiers.Control), Key));
        Assert.Equal("F11", MenuGestures.Format(new KeyGesture(Avalonia.Input.Key.F11), Key));
        Assert.Null(MenuGestures.Format(null, Key));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("it")]
    public void Every_key_name_is_in_the_language_file(string language)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Hisui.Pdf.App", "Assets", "i18n", language + ".json");
        var dictionary = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        string[] keys = ["Ctrl", "Alt", "Shift", "Meta", "Up", "Down", "Left", "Right", "Delete", "Enter", "Escape", "Space", "Tab",
            "PageUp", "PageDown", "Home", "End", "Back", "Insert"];
        Assert.All(keys, key => Assert.True(dictionary.ContainsKey("Key." + key), $"Key.{key} missing from {language}.json"));
    }
}
