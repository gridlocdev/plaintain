using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Plaintain.Components.Overlays;
using Plaintain.Desktop.Services;
using Plaintain.Desktop.Views;
using Xunit;

namespace Plaintain.UiTests;

/// <summary>
/// The keyboard in and out of dialogs. A dialog opens with focus on its first control, ring showing; Tab
/// visits its fields, then its buttons, then wraps, with no invisible stop on the dialog itself; and closing
/// it gives the keyboard back to whatever had it, so the next key isn't lost.
/// </summary>
public sealed class DialogFocusTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"plaintain-dialog-focus-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private MainWindow Open()
    {
        var window = TestShell.NewWindow(new SettingsService(Path.Combine(_dir, "settings.json")));
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static object? Focused(TopLevel top)
    {
        Dispatcher.UIThread.RunJobs();
        return top.FocusManager!.GetFocusedElement();
    }

    private static void Press(TopLevel top, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        top.KeyPressQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static RawInputModifiers Command => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [AvaloniaFact]
    public void Preferences_opens_on_its_first_field_with_the_ring_showing()
    {
        var window = Open();
        Press(window, PhysicalKey.Comma, Command);

        var focused = Assert.IsType<ComboBox>(Focused(window)); // Theme, the first row
        Assert.True(focused.Classes.Contains(":focus-visible"), "the focus ring shows from the start");
    }

    /// <summary>
    /// Opening on the Theme drop-down mustn't cost Return its meaning: it accepts, as before and as in a
    /// macOS dialog. Space is what opens the list.
    /// </summary>
    [AvaloniaFact]
    public void Return_on_the_first_drop_down_still_accepts_Preferences_and_Space_opens_it()
    {
        var window = Open();
        Press(window, PhysicalKey.Comma, Command);
        var theme = Assert.IsType<ComboBox>(Focused(window));

        Press(window, PhysicalKey.Space);
        Assert.True(theme.IsDropDownOpen);
        Press(window, PhysicalKey.Escape); // closes the list, not the dialog
        Assert.False(theme.IsDropDownOpen);
        Assert.Same(theme, Focused(window));

        string settingsFile = Path.Combine(_dir, "settings.json");
        Assert.False(File.Exists(settingsFile));
        Press(window, PhysicalKey.Enter);
        Assert.False(theme.IsDropDownOpen);
        Assert.True(File.Exists(settingsFile), "OK saves the settings; Cancel would not");
        Assert.Same(window.EditorView.Editor, Focused(window));
        Assert.Equal(string.Empty, window.EditorView.Text); // the Return didn't fall through to the document
    }

    [AvaloniaFact]
    public void Tab_visits_the_fields_then_Cancel_and_OK_and_wraps_without_stopping_on_the_dialog()
    {
        var window = Open();
        Press(window, PhysicalKey.Comma, Command);
        var first = Focused(window);

        var stops = new List<object?>();
        for (int i = 0; i < 40 && (stops.Count == 0 || !ReferenceEquals(stops[^1], first)); i++)
        {
            Press(window, PhysicalKey.Tab);
            stops.Add(Focused(window));
        }

        Assert.Same(first, stops[^1]); // it wrapped back round
        Assert.DoesNotContain(stops, s => s is ModalDialog<bool>);
        Assert.Equal("Cancel", Assert.IsType<Button>(stops[^3]).Content);
        Assert.Equal("OK", Assert.IsType<Button>(stops[^2]).Content);
        Assert.DoesNotContain(stops.Take(stops.Count - 3), s => s?.GetType() == typeof(Button)); // fields first
    }

    [AvaloniaFact]
    public void Closing_a_dialog_gives_the_keyboard_back_to_the_editor()
    {
        var window = Open();
        Press(window, PhysicalKey.Comma, Command);
        Press(window, PhysicalKey.Escape);

        Assert.Same(window.EditorView.Editor, Focused(window));
        window.KeyTextInput("x");
        Assert.Equal("x", window.EditorView.Text);
    }

    [AvaloniaFact]
    public void Closing_a_dialog_gives_the_keyboard_back_to_the_find_box_it_was_opened_from()
    {
        var window = Open();
        window.EditorView.ShowFind();
        Assert.Same(window.EditorView.Find.QueryBox, Focused(window));

        Press(window, PhysicalKey.Comma, Command);
        Press(window, PhysicalKey.Escape);

        Assert.Same(window.EditorView.Find.QueryBox, Focused(window));
    }

    [AvaloniaFact]
    public void Go_to_Line_opens_ready_to_type_a_number()
    {
        var window = Open();
        Press(window, PhysicalKey.G, Command);

        var box = Assert.IsType<TextBox>(Focused(window));
        window.KeyTextInput("12");
        Assert.Equal("12", box.Text);

        Press(window, PhysicalKey.Enter);
        Assert.Same(window.EditorView.Editor, Focused(window));
    }

    [AvaloniaTheory]
    [InlineData(true, "Replace")]
    [InlineData(false, "Keep")] // a destructive confirm has no default: it opens on the safe answer
    public void A_dialog_of_buttons_opens_on_its_default_button_or_else_its_cancel_button(bool confirmIsDefault, string expected)
    {
        var dialog = new ConfirmDialog("Replace?", "Replace the file?", confirmLabel: "Replace", denyLabel: "Keep", confirmIsDefault);
        var window = new Window { Content = dialog };
        window.Show();

        Assert.Equal(expected, Assert.IsType<Button>(Focused(window)).Content);
    }
}
