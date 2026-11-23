using Plaintain.Components.Commands;
using Plaintain.Components.Core.Documents;
using Plaintain.Components.Shell;
using Plaintain.Control.Views;
using Plaintain.Text.Document;

namespace Plaintain.Desktop.Views;

/// <summary>
/// One open document in the window: its editor, where it lives on disk and how it is encoded, and the
/// per-document machinery that has to keep running while another tab is in front — auto-save, the
/// external-change watcher and the crash-recovery snapshot. The window holds a list of these and shows one.
/// </summary>
internal sealed class DocumentTab : IDisposable
{
    public DocumentTab(PlainTextEditorView view, int recoverySlot, RecoveryService recovery, Action<DocumentTab> autoSave, Action<DocumentTab> diskChanged)
    {
        View = view;
        RecoverySlot = recoverySlot;
        Recovery = recovery;
        Commands = view.EditingCommands.ToDictionary(c => c.Id, StringComparer.Ordinal);
        AutoSave = new AutoSave(() =>
        {
            autoSave(this);
            return Task.CompletedTask;
        });
        Watcher = new OpenFileWatcher(() => diskChanged(this));

        // Push the auto-save countdown back on every edit, so a save lands in the pause after a burst of
        // typing rather than in the middle of one. The buffer's own TextChanged, not the selection's:
        // moving the caret is not an edit, and an edit that leaves the caret alone still is one.
        view.Editor.Buffer.TextChanged += (_, _) => AutoSave.Notify();
    }

    /// <summary>The editor for this document.</summary>
    public PlainTextEditorView View { get; }

    /// <summary>This editor's command catalog, by id; the menu and key bindings run the active tab's.</summary>
    public IReadOnlyDictionary<string, AppCommand> Commands { get; }

    /// <summary>The file being edited, or null for an untitled buffer.</summary>
    public string? Path { get; set; }

    public TextFileFormat Format { get; set; } = TextFileFormat.Utf8NoBom;

    /// <summary>
    /// True while the document's encoding was <i>guessed</i> — its bytes were not valid UTF-8, so they were
    /// read through Latin-1 to keep them intact. A save would write the guess back, so it is held until
    /// someone confirms.
    /// </summary>
    public bool EncodingUnconfirmed { get; set; }

    /// <summary>The file as Plaintain last left it (see MainWindow.External.cs).</summary>
    public FileStamp? DiskStamp { get; set; }

    /// <summary>Somebody else wrote the file under unsaved edits, and whose version wins is still open.</summary>
    public bool DiskChangedUnderEdits { get; set; }

    public bool ConflictPromptOpen { get; set; }

    public AutoSave AutoSave { get; }

    public OpenFileWatcher Watcher { get; }

    /// <summary>Which recovery file this tab snapshots into; the lowest one free when it opened.</summary>
    public int RecoverySlot { get; }

    public RecoveryService Recovery { get; }

    /// <summary>The name shown on the tab and in the title bar.</summary>
    public string DisplayName => Path is null ? "Untitled" : System.IO.Path.GetFileName(Path);

    /// <summary>
    /// An untitled buffer nobody has typed in: the one a file opened from the dialog lands in, rather than
    /// beside, so opening a file at launch doesn't leave an empty "Untitled" tab behind it.
    /// </summary>
    public bool IsPristine => Path is null && !View.IsDirty && View.Editor.Buffer.Document.Length == 0;

    public void Dispose()
    {
        AutoSave.Dispose();
        Watcher.Dispose();
    }
}
