using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Plaintain.Components.Input;

/// <summary>
/// Keeps a drop-down's focus ring through opening and closing its list. Opening the list moves focus into
/// it, and closing it hands focus back to the box as a programmatic focus, which Fluent draws without a
/// ring: a box you had tabbed to still had the keyboard but no longer looked like it. The ring comes back
/// if, and only if, the box showed one when its list opened, so a box opened with the pointer stays as it
/// was.
/// </summary>
public static class DropDownFocus
{
    private static readonly ConditionalWeakTable<ComboBox, object> RingWhenOpened = [];
    private static bool _installed;

    /// <summary>Watch every drop-down in the app. Call once, from <c>Application.Initialize</c>.</summary>
    public static void Install()
    {
        if (_installed)
        {
            return;
        }

        _installed = true;
        ComboBox.IsDropDownOpenProperty.Changed.AddClassHandler<ComboBox>((box, e) =>
        {
            if (e.GetNewValue<bool>())
            {
                if (box.Classes.Contains(":focus-visible"))
                {
                    RingWhenOpened.AddOrUpdate(box, box);
                }
                else
                {
                    RingWhenOpened.Remove(box);
                }

                return;
            }

            if (RingWhenOpened.Remove(box))
            {
                // After the box has taken focus back; and only if it did (Tab or a click elsewhere also
                // closes the list, and then the ring belongs to wherever focus went). Focusing the box
                // again as Tab would doesn't help: it already has focus, so nothing changes. The pseudo-class
                // is set directly instead, and the next focus change clears it as usual.
                Dispatcher.UIThread.Post(() =>
                {
                    if (box.IsFocused)
                    {
                        ((IPseudoClasses)box.Classes).Set(":focus-visible", true);
                    }
                }, DispatcherPriority.Input);
            }
        });
    }
}
