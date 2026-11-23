using Plaintain.Components.Core.Documents;
using Plaintain.Components.Overlays;

namespace Plaintain.Desktop.Views;

/// <summary>
/// External-change detection: what happens when something outside Plaintain writes to the open file — a
/// <c>git pull</c>, another editor, a log rotating under a tail. A plaintext editor is the one most likely
/// to have a file open that something else is actively writing, so it has to
/// notice.
/// </summary>
public sealed partial class MainWindow
{
    // Each tab keeps the file as Plaintain last left it (DocumentTab.DiskStamp): a stamp rather than the
    // text, because the whole reason this editor exists is files big enough that re-reading one to find
    // out whether it changed is the expensive part (a 50 MB log, PRD §3). DiskChangedUnderEdits means
    // somebody else wrote the file under unsaved edits and whose version wins is still open: saving asks
    // before it writes, and auto-save stands down entirely.

    /// <summary>Adopt <paramref name="path"/> as the file <paramref name="tab"/> watches, and take its stamp as the baseline.</summary>
    private static void TrackOnDisk(DocumentTab tab, string? path)
    {
        tab.DiskStamp = FileStamp.For(path);
        tab.DiskChangedUnderEdits = false;
        tab.Watcher.Watch(path);
    }

    /// <summary>
    /// Take in a filesystem event: nothing, a silent reload, or record the conflict. Returns true when a
    /// conflict was recorded.
    /// <para>
    /// Notice that recording it is <em>all</em> that happens — no modal appears the instant a file moves.
    /// Plaintain is the app most likely to have something else writing to its open file (a log being
    /// appended to, a config a tool regenerates), and a dialog that interrupts typing because a background
    /// process touched a file on disk is worse than the problem it reports. The status bar says so, and
    /// the question is asked at the one moment it has to be answered: the save that would overwrite.
    /// </para>
    /// </summary>
    private bool NoteExternalChange(DocumentTab tab)
    {
        // Already asked, or already asking. A writer that touches the file repeatedly — a log being
        // appended to, a formatter that writes twice — must not stack a prompt per event: the conflict is
        // recorded, and the answer to it covers everything that has landed since.
        if (tab.Path is not { } path || tab.ConflictPromptOpen || tab.DiskChangedUnderEdits || !_tabs.Contains(tab))
        {
            return false;
        }

        // Our own atomic save moved the stamp when it wrote; anything that still matches it is a touch,
        // a permissions change, or the second half of a write we already picked up.
        if (FileStamp.For(path) is not { } stamp || stamp == tab.DiskStamp)
        {
            return false;
        }

        if (!tab.View.IsDirty)
        {
            LoadFile(tab, path, reloading: true); // nothing of the user's to lose — show what is actually in the file
            UpdateChrome();
            return false;
        }

        tab.DiskChangedUnderEdits = true;
        UpdateChrome();
        return true;
    }

    private void HandleExternalChange(DocumentTab tab) => NoteExternalChange(tab);

    private enum ConflictChoice
    {
        Reload,
        KeepMine,
        SaveAs,
    }

    /// <summary>
    /// The three-way choice, in the words of what each one costs: reload and lose the edits here, keep them
    /// and overwrite the file, or fork the two versions apart with Save As. Esc and the backdrop resolve to
    /// Keep Mine, because a stray keystroke must never be the thing that discards someone's typing.
    /// Returns true when the caller may go on to write.
    /// </summary>
    private async Task<bool> ResolveConflictAsync(DocumentTab tab)
    {
        if (!tab.DiskChangedUnderEdits)
        {
            return true;
        }

        tab.ConflictPromptOpen = true;
        try
        {
            string name = tab.Path is null ? "This file" : Path.GetFileName(tab.Path);
            var choice = await _overlay.ShowModalAsync(new ChoiceDialog<ConflictChoice>(
                heading: "Changed on disk",
                message: $"{name} was changed by something else while you were editing it here.\n\n" +
                         "Reload to take the version on disk, keep your changes (they overwrite the file when you " +
                         "save), or save a separate copy.",
                dismiss: ConflictChoice.KeepMine,
                new Choice<ConflictChoice>("Reload", ConflictChoice.Reload),
                new Choice<ConflictChoice>("Save As…", ConflictChoice.SaveAs),
                new Choice<ConflictChoice>("Keep Mine", ConflictChoice.KeepMine, IsDefault: true)));

            switch (choice)
            {
                case ConflictChoice.Reload when tab.Path is { } path:
                    tab.ConflictPromptOpen = false; // LoadFile may raise a dialog of its own
                    LoadFile(tab, path, reloading: true);
                    UpdateChrome();
                    return false; // there is nothing left to save: the buffer is the file
                case ConflictChoice.SaveAs:
                    tab.DiskChangedUnderEdits = false;
                    tab.ConflictPromptOpen = false;
                    await SaveAsAsync(tab);
                    return false; // written elsewhere; the original is left as the other tool wrote it
                default:
                    // Keep Mine: the version on disk becomes the baseline we are knowingly overwriting.
                    tab.DiskStamp = FileStamp.For(tab.Path);
                    tab.DiskChangedUnderEdits = false;
                    UpdateChrome();
                    return true;
            }
        }
        finally
        {
            tab.ConflictPromptOpen = false;
        }
    }

    // ---- Test seams ------------------------------------------------------

    /// <summary>
    /// Test seam: deliver a filesystem change, as the watcher would, and answer whether it wants the
    /// conflict prompt — which a headless suite stops short of, having nobody to answer it.
    /// </summary>
    internal bool NoteExternalChangeForTest() => NoteExternalChange(_active);

    /// <summary>Take the version on disk of the open file, as "Reload" does; for tests (a headless run has
    /// no watcher ticking and no prompt to answer).</summary>
    internal void ReloadForTest()
    {
        if (_active.Path is { } path)
        {
            LoadFile(_active, path, reloading: true);
            UpdateChrome();
        }
    }

    /// <summary>Test seam: whether an unresolved external write is standing between the buffer and the file.</summary>
    internal bool DiskChangedUnderEditsForTest => _active.DiskChangedUnderEdits;

    /// <summary>Test seam: the path the watcher is following (null for an untitled buffer).</summary>
    internal string? WatchedPathForTest => _active.Watcher.Path;
}
