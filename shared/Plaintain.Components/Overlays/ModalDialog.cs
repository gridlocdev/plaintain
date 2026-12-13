using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Plaintain.Components.Overlays;

/// <summary>Non-generic handle the host keeps to the active modal so a backdrop click can cancel it.</summary>
public interface IModalDialog
{
    /// <summary>Cancel the dialog from the host (e.g. a backdrop click).</summary>
    void CancelFromHost();
}

/// <summary>
/// Base for an <em>internal</em> modal dialog rendered inside an app's overlay host rather than a
/// separate OS <see cref="Window"/> — the same model as the command palette. A dialog builds its
/// content panel, assigns <see cref="DialogContent"/>, and finishes by calling <see cref="Close"/>
/// with its result; a host shows it (typically over a blurred/dimmed backdrop) and awaits
/// <see cref="Result"/>.
///
/// Mirrors the small slice of the <see cref="Window"/> API the dialogs used (<c>Title</c>,
/// <c>Close(result)</c>) so a dialog body reads the same whether shown as a window or an overlay.
/// Esc cancels (returns the type's default), Enter is handled by each dialog's default button.
/// </summary>
public abstract class ModalDialog<TResult> : ContentControl, IModalDialog
{
    private readonly TaskCompletionSource<TResult?> _completion = new();
    private bool _closed;

    protected ModalDialog()
    {
        // Keyboard-operable: the dialog is focusable so Esc reaches OnKeyDown even before a field
        // inside it takes focus, and it exposes an accessible name for VoiceOver. It is not a Tab stop:
        // as one it was a stop with no ring between the last control and the first, where Tab seemed to
        // do nothing.
        Focusable = true;
        IsTabStop = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Return on a closed drop-down presses the default button, as it does in a macOS dialog; Space still
    /// opens the list. Without this, a dialog that opens on a drop-down (Preferences, on Theme) answered
    /// Return by opening the list instead of accepting.
    /// </summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return) || e.KeyModifiers != KeyModifiers.None
            || e.Source is not ComboBox { IsDropDownOpen: false })
        {
            return;
        }

        var accept = this.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.IsDefault && b.IsEffectivelyEnabled && b.IsEffectivelyVisible);
        if (accept is not null)
        {
            accept.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        }
    }

    /// <summary>The dialog's window title — shown as a heading on the internal modal's chrome.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>The result returned to the awaiter once the dialog closes.</summary>
    public Task<TResult?> Result => _completion.Task;

    /// <summary>The dialog body. Derived dialogs assign this in their constructor.</summary>
    protected Control? DialogContent
    {
        get => Content as Control;
        set
        {
            Content = value;
            if (value is not null && !string.IsNullOrEmpty(Title))
            {
                AutomationProperties.SetName(value, Title);
            }
        }
    }

    /// <summary>Close the modal, returning <paramref name="result"/> to the awaiter (idempotent).</summary>
    public void Close(TResult? result = default)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _completion.TrySetResult(result);
        Closed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised once when the dialog closes, so the host can tear down the overlay.</summary>
    public event EventHandler? Closed;

    /// <summary>Whether Esc cancels this dialog. Overridable for dialogs that own Esc themselves.</summary>
    protected virtual bool CancelOnEscape => true;

    /// <summary>The value returned when the user cancels (Esc / clicking the backdrop). Default is the type default.</summary>
    protected virtual TResult? CancelResult => default;

    /// <summary>
    /// The control a dialog wants focused when it opens. Null means <see cref="FirstFocus"/>: its first
    /// field, or for a dialog of buttons alone, its default button.
    /// </summary>
    protected Control? InitialFocus { get; set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Defer so the template is realized before we grab focus (mirrors the old Window.Opened hook).
        // Focused as Tab would focus it, so the ring shows from the start: a dialog that opens with its
        // focus invisible leaves the keyboard user guessing where the first key will go.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if ((InitialFocus ?? FirstFocus()) is not { } target || !target.Focus(NavigationMethod.Tab))
            {
                Focus(); // the dialog itself, so Esc still reaches it
            }
        });
    }

    /// <summary>
    /// Where a dialog that names no <see cref="InitialFocus"/> opens: the first control Tab would reach,
    /// unless that is a button, in which case the default one, so Space and Enter agree on what they
    /// answer, or failing that the cancel one. The walk is ours because Avalonia's <c>FindNextElement</c>
    /// found nothing for Tab order here.
    /// </summary>
    private InputElement? FirstFocus()
    {
        var stops = this.GetVisualDescendants().OfType<InputElement>()
            .Where(e => e.Focusable && e.IsTabStop && e.IsEffectivelyEnabled && e.IsEffectivelyVisible);
        var first = stops.FirstOrDefault();
        if (first is not Button || first is ToggleButton) // a checkbox is a field, though Avalonia derives it from Button
        {
            return first;
        }

        // No default (a destructive confirm leaves it off on purpose): the cancel button, never the
        // destructive one just because it comes first.
        var buttons = stops.OfType<Button>().Where(b => b is not ToggleButton).ToList();
        return buttons.Find(b => b.IsDefault) ?? buttons.Find(b => b.IsCancel) ?? first;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (CancelOnEscape && e.Key == Key.Escape)
        {
            Close(CancelResult);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    /// <summary>Cancel the dialog from the host (e.g. a backdrop click), returning <see cref="CancelResult"/>.</summary>
    public void CancelFromHost() => Close(CancelResult);
}
