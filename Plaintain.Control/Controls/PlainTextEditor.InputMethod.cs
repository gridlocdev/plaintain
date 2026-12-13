using Avalonia;
using Avalonia.Input.TextInput;

namespace Plaintain.Control.Controls;

public sealed partial class PlainTextEditor
{
    /// <summary>
    /// The surface's input-method client. A custom-drawn editor is invisible to the platform's text-input
    /// machinery until it hands one over, which is what left macOS <b>dictation</b> mute: the OS had nowhere
    /// to put the words as it recognised them, so it held the whole utterance as marked text and only
    /// committed it when dictation was dismissed — "nothing enters, then all of it at once", with
    /// <c>IMKCFRunLoopWakeUpReliable</c> complaining in the console meanwhile.
    /// </summary>
    private readonly EditorInputMethodClient _inputMethod;

    /// <summary>Offer the client to the platform when it asks the focused element for one.</summary>
    private void WatchInputMethod() =>
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = _inputMethod);

    /// <summary>
    /// End the composition in flight, if any, before text arrives by the ordinary route. The committed text
    /// comes through <see cref="OnTextInput"/>, and the marked text it replaces is already in the document —
    /// so it has to come back out first, or a dictated phrase would land twice.
    /// </summary>
    private void EndComposition() => _inputMethod.EndComposition();

    /// <summary>The client the platform would be given; for tests.</summary>
    internal TextInputMethodClient InputMethodClientForTest => _inputMethod;

    /// <summary>
    /// Bridges the editor to the platform's input methods — dictation, and any IME that composes before it
    /// commits (PRD §9: the surface is custom-drawn, so none of this comes for free from a TextBox).
    ///
    /// <para><b>Marked text lives in the document.</b> Each <see cref="SetPreeditText(string?, int?)"/>
    /// replaces the range the last one wrote, so a phrase being dictated grows in place, word by word, exactly
    /// where it will end up — and every one of those states is a real document the caret, the wrap and the
    /// renderer already know how to handle. Drawing it as a separate floating run would mean a second text
    /// model beside the piece table, which is the sort of parallel truth this editor is built to avoid.</para>
    ///
    /// <para>The commit then arrives as an ordinary text-input event; the marked text is withdrawn first
    /// (<see cref="EndComposition"/>) so the phrase is written once, not twice.</para>
    /// </summary>
    internal sealed class EditorInputMethodClient : TextInputMethodClient
    {
        private readonly PlainTextEditor _editor;

        /// <summary>Where the marked text starts in the document, and how long it is; -1 = no composition.</summary>
        private int _start = -1;
        private int _length;

        /// <summary>The selected text the composition replaced, put back if the composition is withdrawn.</summary>
        private string _replaced = string.Empty;

        /// <summary>Set while this client is the one editing, so its own document changes don't re-enter it.</summary>
        private bool _applying;

        public EditorInputMethodClient(PlainTextEditor editor)
        {
            _editor = editor;
            editor.Buffer.Changed += (_, _) =>
            {
                if (_applying)
                {
                    return;
                }

                // Anything else touching the document — typing, a click, a reload — invalidates the range the
                // composition was written into, so it is no longer ours to replace.
                _start = -1;
                _length = 0;
                _replaced = string.Empty;
                RaiseSurroundingTextChanged();
                RaiseSelectionChanged();
                RaiseCursorRectangleChanged();
            };
        }

        public override Visual TextViewVisual => _editor;

        public override bool SupportsPreedit => true;

        public override bool SupportsSurroundingText => true;

        /// <summary>Characters of context on each side of the caret, at most, on a line longer than twice this.</summary>
        internal const int SurroundingReach = 1024;

        /// <summary>
        /// The caret's line, which is as much context as an input method needs to make a decision about the
        /// word being typed — and all a 50 MB log can afford to hand over on every keystroke. On a very long
        /// line (minified JSON, a one-line dump) it is the part of the line within
        /// <see cref="SurroundingReach"/> of the caret, so a keystroke never copies a megabyte.
        /// </summary>
        public override string SurroundingText
        {
            get
            {
                var (start, length) = SurroundingRange();
                return _editor.Buffer.Document.GetText(start, length).TrimEnd('\r', '\n');
            }
        }

        /// <summary>The document range <see cref="SurroundingText"/> is cut from.</summary>
        private (int Start, int Length) SurroundingRange()
        {
            var document = _editor.Buffer.Document;
            var line = document.GetPosition(Caret).Line;
            int start = document.GetLineStart(line);
            int end = document.GetLineEnd(line);
            if (end - start > 2 * SurroundingReach)
            {
                int caret = Math.Clamp(Caret, start, end);
                start = Math.Max(start, caret - SurroundingReach);
                end = Math.Min(end, caret + SurroundingReach);
            }

            return (start, end - start);
        }

        /// <summary>The selection in <see cref="SurroundingText"/>'s own coordinates: offsets from where that text starts.</summary>
        public override TextSelection Selection
        {
            get
            {
                var selection = _editor.Buffer.Selection;
                var lineStart = SurroundingRange().Start;
                var length = SurroundingText.Length;
                return new TextSelection(
                    Math.Clamp(selection.Start - lineStart, 0, length),
                    Math.Clamp(selection.End - lineStart, 0, length));
            }

            set
            {
                var document = _editor.Buffer.Document;
                var lineStart = SurroundingRange().Start;
                _editor.Buffer.Selection = new Plaintain.Text.Document.Selection(
                    Math.Clamp(lineStart + value.Start, 0, document.Length),
                    Math.Clamp(lineStart + value.End, 0, document.Length));
            }
        }

        /// <summary>Where the platform draws its candidate window: the caret, in the editor's own space.</summary>
        public override Rect CursorRectangle => _editor.CaretRectForTest();

        public override void SetPreeditText(string? preeditText) => SetPreeditText(preeditText, null);

        public override void SetPreeditText(string? preeditText, int? cursorPos)
        {
            var text = preeditText ?? string.Empty;
            var buffer = _editor.Buffer;

            // An empty update with nothing being composed has nothing to withdraw. It used to collapse the
            // selection to its start all the same, so the next key typed landed in front of the "selected"
            // text instead of replacing it.
            if (_start < 0 && text.Length == 0)
            {
                return;
            }

            int at = _start;
            int length = _length;
            if (_start < 0)
            {
                // A new composition replaces the selection, as typing does. It used to be written in front of
                // the selection, which then stayed: typing over a selection through an input method (an
                // accent, dictation, inline predictions) kept the old text after the new.
                var selection = buffer.Selection;
                at = selection.Start;
                length = selection.Length;
                _replaced = buffer.Document.GetText(at, length);
            }

            _applying = true;
            try
            {
                if (text.Length == 0)
                {
                    // Withdrawn: the composition comes out and the text it replaced goes back, selected, so a
                    // dictation that commits nothing leaves the document exactly as it found it.
                    buffer.ReplaceRange(at, length, _replaced);
                    buffer.Selection = new Plaintain.Text.Document.Selection(at, at + _replaced.Length);
                    _start = -1;
                    _length = 0;
                    _replaced = string.Empty;
                }
                else
                {
                    // Replace what the last update wrote with what has been recognised so far.
                    buffer.ReplaceRange(at, length, text);
                    _start = at;
                    _length = text.Length;
                    var caret = at + Math.Clamp(cursorPos ?? text.Length, 0, text.Length);
                    buffer.Selection = Plaintain.Text.Document.Selection.At(Math.Clamp(caret, 0, buffer.Document.Length));
                }
            }
            finally
            {
                _applying = false;
            }

            _editor.BringCaretIntoView();
            RaiseSurroundingTextChanged();
            RaiseSelectionChanged();
            RaiseCursorRectangleChanged();
        }

        /// <summary>Withdraw the marked text (the commit that follows carries the same words).</summary>
        public void EndComposition()
        {
            if (_start < 0)
            {
                return;
            }

            var at = _start;
            var length = _length;
            _start = -1;
            _length = 0;
            _replaced = string.Empty; // the commit that follows replaces it for good

            _applying = true;
            try
            {
                _editor.Buffer.ReplaceRange(at, length, string.Empty);
                _editor.Buffer.Selection = Plaintain.Text.Document.Selection.At(at);
            }
            finally
            {
                _applying = false;
            }
        }

        private int Caret => Math.Clamp(_editor.Buffer.Selection.Caret, 0, _editor.Buffer.Document.Length);
    }
}
