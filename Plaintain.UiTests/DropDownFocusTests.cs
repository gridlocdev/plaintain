using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Xunit;

namespace Plaintain.UiTests;

/// <summary>A drop-down reached with Tab still shows its focus ring after its list opens and closes.</summary>
public sealed class DropDownFocusTests
{
    private static (Window Window, ComboBox Box) Open()
    {
        var box = new ComboBox { ItemsSource = new[] { "One", "Two", "Three" }, SelectedIndex = 0 };
        var window = new Window { Content = new StackPanel { Children = { new TextBox(), box } } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, box);
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTheory]
    [InlineData(PhysicalKey.Escape)] // closed without choosing
    [InlineData(PhysicalKey.Enter)] // closed by choosing
    public void The_ring_comes_back_when_the_list_closes(PhysicalKey close)
    {
        var (window, box) = Open();
        box.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(":focus-visible", box.Classes);

        Press(window, PhysicalKey.Space);
        Assert.True(box.IsDropDownOpen);
        Press(window, close);

        Assert.False(box.IsDropDownOpen);
        Assert.True(box.IsFocused);
        Assert.Contains(":focus-visible", box.Classes);

        Press(window, PhysicalKey.Tab); // and the ring leaves with the focus, as any other would
        Assert.False(box.IsFocused);
        Assert.DoesNotContain(":focus-visible", box.Classes);
    }

    [AvaloniaFact]
    public void A_box_that_had_no_ring_does_not_gain_one()
    {
        var (window, box) = Open();
        box.Focus(NavigationMethod.Pointer);
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(":focus-visible", box.Classes);

        box.IsDropDownOpen = true;
        Dispatcher.UIThread.RunJobs();
        Press(window, PhysicalKey.Escape);

        Assert.DoesNotContain(":focus-visible", box.Classes);
    }
}
