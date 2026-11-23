using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Plaintain.Components.Commands;
using Plaintain.Components.Core.Documents;
using Plaintain.Components.Overlays;
using Plaintain.Text.Document;

namespace Plaintain.Desktop.Views;

public sealed partial class MainWindow
{
    /// <summary>The file types the open dialog offers. Plaintain opens anything, so "anything" is first.</summary>
    private static readonly FilePickerFileType TextType = new("Text files")
    {
        Patterns = ["*.txt", "*.text", "*.log", "*.md", "*.conf", "*.cfg", "*.ini", "*.env", "*.json", "*.yaml", "*.yml", "*.csv"],
    };

    /// <summary>
    /// Open <paramref name="path"/> in a tab and bring it to the front. A file that is already open just
    /// comes to the front; otherwise it lands in the tab in front when that is an untouched untitled
    /// buffer, and in a new tab when it isn't — so opening never replaces anyone's document.
    /// </summary>
    public void OpenPath(string path) => OpenPath(path, pushRecent: true);

    private void OpenPath(string path, bool pushRecent)
    {
        string full = Path.GetFullPath(path);
        if (_tabs.FirstOrDefault(t => t.Path is { } open && string.Equals(Path.GetFullPath(open), full, StringComparison.Ordinal)) is { } existing)
        {
            SelectTab(existing);
            return;
        }

        bool fresh = !_active.IsPristine;
        var tab = fresh ? CreateTab() : _active;
        if (LoadFile(tab, path, reloading: false, pushRecent))
        {
            SelectTab(tab);
        }
        else if (fresh)
        {
            _tabs.Remove(tab); // nothing was read into it: don't leave an empty tab behind the error
            tab.Dispose();
        }
    }

    /// <summary>
    /// Open a file the desktop handed us: Finder's "Open With", a double-click on a claimed <c>.txt</c>,
    /// a second <c>plaintain &lt;file&gt;</c> against a process that is already running. It opens in its
    /// own tab when the one in front holds a document, and it brings the window forward, because the click
    /// that sent the file was a request to look at it.
    /// </summary>
    public void OpenFromDesktop(string path) => _ = OpenFromDesktopAsync(path);

    private async Task OpenFromDesktopAsync(string path)
    {
        // Whatever modal is up owns the screen, and at launch that is the crash-recovery prompt — whose
        // answer decides what is even in the buffer this open would replace.
        await _overlay.WaitUntilClosedAsync();

        OpenPath(path);
        Activate();
    }

    /// <summary>Test seam: the "Open With" arrival, awaitable rather than fire-and-forget.</summary>
    internal Task OpenFromDesktopForTest(string path) => OpenFromDesktopAsync(path);

    /// <summary>
    /// Read <paramref name="path"/> into <paramref name="tab"/>; false when it couldn't be read.
    /// <paramref name="reloading"/> says this is the <em>same</em> file being taken again after something
    /// else wrote to it, which differs in the one way that matters to the reader: the disk version lands
    /// as an undoable step rather than as a fresh document, so ⌘Z gives back what was in the editor if it
    /// turns out not to be what they wanted.
    /// </summary>
    private bool LoadFile(DocumentTab tab, string path, bool reloading, bool pushRecent = true)
    {
        try
        {
            var read = TextFileCodec.Read(File.ReadAllBytes(path));
            tab.Format = read.Format;
            tab.EncodingUnconfirmed = read.IsReadOnly;
            tab.View.Editor.IsReadOnlyEncoding = read.IsReadOnly;
            if (reloading)
            {
                tab.View.ReloadText(read.Text);
            }
            else
            {
                tab.View.LoadText(read.Text);
            }

            tab.Path = path;
            TrackOnDisk(tab, path); // this read is the new baseline, and this file is the one to watch
            tab.AutoSave.Cancel(); // any countdown was aimed at the document this one just replaced
            if (pushRecent && !reloading)
            {
                _settings.Settings.PushRecent(path);
                _settings.Save();
                RefreshRecentMenu();
            }

            UpdateChrome();

            if (read.IsReadOnly)
            {
                _ = _overlay.ShowModalAsync(new MessageDialog(
                    heading: $"“{Path.GetFileName(path)}” isn't valid UTF-8.",
                    message: $"It has been opened as {read.Format.DisplayName} so you can read it, and every byte is intact.\n\n" +
                             "Saving is held back until the encoding is confirmed — writing this guess back is the step " +
                             "that would actually damage the file."));
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = _overlay.ShowModalAsync(new MessageDialog(
                heading: $"Couldn't open “{Path.GetFileName(path)}”.",
                message: $"{ex.Message}\n\nCheck that the file still exists and that you have permission to read it."));
            return false;
        }
    }

    private async Task OpenAsync()
    {
        if (_overlay.IsOpen)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open",
            AllowMultiple = true, // each one gets its own tab
            FileTypeFilter = [TextType, FilePickerFileTypes.All],
        });

        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is { } path)
            {
                // A storage-picker await can resume off the UI thread, and OpenPath touches the editor.
                await Dispatcher.UIThread.InvokeAsync(() => OpenPath(path));
            }
        }
    }

    private Task<bool> SaveAsync() => SaveAsync(_active);

    private async Task<bool> SaveAsync(DocumentTab tab)
    {
        if (tab.Path is not { } path)
        {
            return await SaveAsAsync(tab);
        }

        // Two questions, in the order that matters: has somebody else's version of this file appeared
        // under the edits (whose bytes win?), and is the encoding we would write it back in a guess?
        return await ResolveConflictAsync(tab) && await ConfirmEncodingAsync(tab) && WriteToPath(tab, path);
    }

    private Task<bool> SaveAsAsync() => SaveAsAsync(_active);

    private async Task<bool> SaveAsAsync(DocumentTab tab)
    {
        if (!await ConfirmEncodingAsync(tab))
        {
            return false;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save",
            SuggestedFileName = Path.GetFileName(tab.Path) ?? "Untitled.txt",
            FileTypeChoices = [TextType],
        });

        if (file?.TryGetLocalPath() is not { } path || !WriteToPath(tab, path))
        {
            return false;
        }

        tab.Path = path;
        TrackOnDisk(tab, path); // the document lives somewhere else now — watch there, not where it came from
        RememberOpenTabs();
        _settings.Settings.PushRecent(path);
        _settings.Save();
        RefreshRecentMenu();
        UpdateChrome();
        return true;
    }

    /// <summary>
    /// Ask before writing back a guessed encoding. This is the one moment in the flow where "are those
    /// bytes really Latin-1?" is a question a person can actually answer, so it is where it is asked.
    /// </summary>
    private async Task<bool> ConfirmEncodingAsync(DocumentTab tab)
    {
        if (!tab.EncodingUnconfirmed)
        {
            return true;
        }

        bool confirmed = await _overlay.ShowModalAsync(new ConfirmDialog(
            heading: "Confirm the encoding",
            message: $"This file wasn't valid UTF-8 and was read as {tab.Format.DisplayName}. Saving now writes it back that " +
                     "way — if the guess is wrong, the characters it got wrong become wrong on disk.",
            confirmLabel: $"Save as {tab.Format.DisplayName}",
            denyLabel: "Cancel",
            confirmIsDefault: false));

        tab.EncodingUnconfirmed = !confirmed; // confirmed once, confirmed for the session
        tab.View.Editor.IsReadOnlyEncoding = tab.EncodingUnconfirmed;
        UpdateChrome();
        return confirmed;
    }

    /// <summary>
    /// Write the open file back once editing has paused, if it can be written without asking anyone
    /// anything. Every early return is a case where a save would have to open a dialog, and an auto-save
    /// that opens dialogs is a worse feature than no auto-save: an untitled buffer has nowhere to go (Save
    /// As is a question), a file read through the Latin-1 fallback must not have that guess written back
    /// until someone confirms it, and a modal already up owns the screen.
    /// </summary>
    private void AutoSaveTick(DocumentTab tab)
    {
        // The last of these is the newest: somebody else wrote this file while it was being edited, and
        // choosing whose bytes survive is not a decision to make on a timer with nobody watching. The tab
        // stays dirty and waits for a ⌘S, where the question gets asked.
        if (tab.Path is not { } path || !tab.View.IsDirty || tab.EncodingUnconfirmed || _overlay.IsOpen
            || tab.DiskChangedUnderEdits || !_tabs.Contains(tab))
        {
            return;
        }

        try
        {
            AtomicWrite(path, TextFileCodec.Encode(tab.View.Text, tab.Format));
            tab.View.MarkSaved();
            tab.DiskStamp = FileStamp.For(path);
            tab.Recovery.Clear(); // the text is durable in its own file now; the snapshot has nothing to rescue
            UpdateChrome();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Stand auto-save down and say so once: the disk that refused this write will refuse the next
            // one too, and the same modal every thirty seconds is a siege, not a report. ⌘S still works,
            // and a manual save that succeeds switches auto-save back on.
            tab.AutoSave.Suspended = true;
            _ = _overlay.ShowModalAsync(new MessageDialog(
                heading: $"Auto-save couldn't write “{tab.DisplayName}”.",
                message: $"{ex.Message}\n\nAuto-save is paused until you save successfully yourself (⌘S)."));
        }
    }

    /// <summary>Run one auto-save cycle now; for tests (a DispatcherTimer can't tick headlessly).</summary>
    internal Task AutoSaveNowForTest() => _active.AutoSave.RunAsync();

    /// <summary>Whether an auto-save is armed and waiting out the pause (test seam).</summary>
    internal bool AutoSavePendingForTest => _active.AutoSave.IsPending;

    private bool WriteToPath(DocumentTab tab, string path)
    {
        try
        {
            AtomicWrite(path, TextFileCodec.Encode(tab.View.Text, tab.Format));
            tab.View.MarkSaved();

            // Our own write moved the file's stamp; adopting it here is what stops the watcher reporting
            // this save back to us as somebody else's change and reloading the document under the caret.
            tab.DiskStamp = FileStamp.For(path);
            tab.DiskChangedUnderEdits = false;
            tab.Recovery.Clear(); // the text is durable in its own file now; the snapshot has nothing to rescue

            // The document is on disk, so a countdown aimed at it has nothing left to write — and a manual
            // save that succeeded is the answer to whatever made auto-save stand itself down.
            tab.AutoSave.Cancel();
            tab.AutoSave.Suspended = false;
            UpdateChrome();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = _overlay.ShowModalAsync(new MessageDialog(
                heading: "Couldn't save the document.",
                message: $"{ex.Message}\n\nTry File ▸ Save As to write to a different location."));
            return false;
        }
    }

    /// <summary>
    /// Write via a temp file <b>in the target's own directory</b>, then rename — Plaintain's golden
    /// rule. Same directory because a rename across filesystems is a copy, and a copy is not atomic:
    /// a crash halfway through would leave the original truncated rather than untouched.
    /// </summary>
    private static void AtomicWrite(string path, byte[] bytes)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        string temp = Path.Combine(directory, $".{Path.GetFileName(path)}.plaintain-tmp");
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    private async Task<bool> EnsureCanDiscardAsync(DocumentTab tab)
    {
        if (!tab.View.IsDirty)
        {
            return true;
        }

        return await _overlay.ShowModalAsync(new ConfirmDialog(
            heading: string.Empty,
            message: $"Discard unsaved changes to {(tab.Path is null ? "this document" : Path.GetFileName(tab.Path))}?",
            confirmLabel: "Discard",
            denyLabel: "Cancel",
            confirmIsDefault: false));
    }

    private void RefreshRecentMenu()
    {
        var recent = _settings.Settings.RecentFiles;

        // macOS: refill the mounted submenu's items in place. Re-setting the whole NativeMenu while it is
        // already installed throws there, so the submenu is built once and only its contents change.
        if (_nativeRecentMenu?.Menu is { } native)
        {
            native.Items.Clear();
            if (recent.Count == 0)
            {
                native.Items.Add(new NativeMenuItem("(no recent files)") { IsEnabled = false });
                return;
            }

            foreach (string entry in recent)
            {
                string path = entry;
                native.Items.Add(new NativeMenuItem(path) { Command = new RelayCommand(() => _ = OpenRecentAsync(path)) });
            }

            return;
        }

        _recentMenu.Items.Clear();
        if (recent.Count == 0)
        {
            _recentMenu.Items.Add(new MenuItem { Header = "(no recent files)", IsEnabled = false });
            return;
        }

        foreach (string entry in recent)
        {
            string path = entry;
            _recentMenu.Items.Add(new MenuItem { Header = path, Command = new RelayCommand(() => _ = OpenRecentAsync(path)) });
        }
    }

    private async Task OpenRecentAsync(string path)
    {
        if (!_overlay.IsOpen)
        {
            await Dispatcher.UIThread.InvokeAsync(() => OpenPath(path));
        }
    }

    private bool _closingConfirmed;

    /// <summary>
    /// Closing the window closes every tab, so each one with unsaved changes is brought to the front and
    /// asked about in turn. Cancelling any of them keeps the window open.
    /// </summary>
    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closingConfirmed || !_tabs.Any(t => t.View.IsDirty))
        {
            return;
        }

        e.Cancel = true; // hold the close while the prompts are up; a modal can't answer synchronously
        if (_overlay.IsOpen)
        {
            return;
        }

        foreach (var tab in _tabs.Where(t => t.View.IsDirty).ToList())
        {
            SelectTab(tab);
            if (!await EnsureCanDiscardAsync(tab))
            {
                return;
            }
        }

        _closingConfirmed = true;
        Close();
    }

    // ---- Test seams ------------------------------------------------------

    internal string? CurrentPathForTest => _active.Path;

    internal bool EncodingUnconfirmedForTest => _active.EncodingUnconfirmed;

    internal string EncodingNameForTest => _active.Format.DisplayName;

    internal void SaveForTest(string path) => WriteToPath(_active, path);
}
