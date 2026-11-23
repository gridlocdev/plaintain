using Avalonia.Input;
using Avalonia.Threading;
using Plaintain.Components.Commands;
using Plaintain.Control.Controls;
using Plaintain.Control.Views;
using Plaintain.Desktop.Services;

namespace Plaintain.Desktop.Views;

/// <summary>
/// Tabs: several documents in the one window. ⌘T opens an untitled tab, ⌘W closes the one in front (and the
/// window with the last), ⇧⌘T reopens the last one closed, ⌘⇧] and ⌘⇧[ step through them, and ⌘1–⌘9 jump
/// to one. The files open in tabs are remembered, and the next launch opens them again. The strip itself
/// (MainWindow.TabStrip.cs) only appears once there are two tabs.
/// <para>
/// Each tab is a <see cref="DocumentTab"/>: its own editor, file, encoding, auto-save, watcher and recovery
/// snapshot. The view settings (wrap, line numbers, invisibles, zoom) are app-wide preferences, so changing
/// one in any tab changes it in all of them.
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    private readonly List<DocumentTab> _tabs = [];
    private DocumentTab _active;

    // Files of tabs closed this session, most recent last, for ⇧⌘T.
    private readonly List<string> _closedPaths = [];

    // Set while the last session's tabs are being reopened, so each one doesn't rewrite the saved list.
    private bool _restoringTabs;

    // Set while one tab's view setting is being copied to the others, so their change handlers don't
    // copy it back and save the settings once per tab.
    private bool _syncingViews;

    private static KeyGesture NewTabGesture => Shortcut.Cmd(Key.T).ToGesture();

    private static KeyGesture CloseTabGesture => Shortcut.Cmd(Key.W).ToGesture();

    private static KeyGesture NextTabGesture => Shortcut.Cmd(Key.OemCloseBrackets, KeyModifiers.Shift).ToGesture();

    private static KeyGesture PreviousTabGesture => Shortcut.Cmd(Key.OemOpenBrackets, KeyModifiers.Shift).ToGesture();

    private static KeyGesture ReopenClosedTabGesture => Shortcut.Cmd(Key.T, KeyModifiers.Shift).ToGesture();

    /// <summary>Make a tab with the current preferences, add it after the others, and return it. Doesn't select it.</summary>
    private DocumentTab CreateTab()
    {
        int slot = 0;
        while (_tabs.Any(t => t.RecoverySlot == slot))
        {
            slot++;
        }

        var view = new PlainTextEditorView();
        var tab = new DocumentTab(view, slot, _recovery.ForSlot(slot), AutoSaveTick, HandleExternalChange);
        tab.AutoSave.IntervalSeconds = _settings.Settings.AutoSaveSeconds;
        ApplyViewSettings(view, _settings.Settings);
        if (_tabs.Count > 0)
        {
            ApplyColors(view, _settings.Settings);
        }

        // Every keystroke and every caret move comes through here, so it takes the debounced path — the
        // counts scan the whole document (UpdateDocumentStatus).
        view.SelectionChanged += (_, _) =>
        {
            if (tab == _active)
            {
                UpdateChromeWhileEditing();
            }
        };

        // Zoom is remembered for the same reason wrap is: someone who needs bigger text needs it every
        // session, not once.
        view.ZoomChanged += (_, _) =>
        {
            if (_syncingViews)
            {
                return;
            }

            _settings.Settings.Zoom = view.Zoom;
            _settings.Save();
            SyncViews(view, other => other.Zoom = view.Zoom);
            UpdateChrome();
        };

        // Wrap and the gutter are remembered, because they are settings people hold an opinion about
        // once: whoever wants wrap wants it for every file, and whoever doesn't never wants it again.
        view.Editor.PropertyChanged += (_, change) =>
        {
            if (_syncingViews
                || (change.Property != PlainTextEditor.WordWrapProperty
                    && change.Property != PlainTextEditor.ShowLineNumbersProperty
                    && change.Property != PlainTextEditor.ShowInvisiblesProperty))
            {
                return;
            }

            _settings.Settings.WordWrap = view.Editor.WordWrap;
            _settings.Settings.ShowLineNumbers = view.Editor.ShowLineNumbers;
            _settings.Settings.ShowInvisibles = view.Editor.ShowInvisibles;
            _settings.Save();
            SyncViews(view, other => ApplyViewSettings(other, _settings.Settings));
        };

        _tabs.Add(tab);
        return tab;
    }

    /// <summary>Copy a view setting from <paramref name="source"/> to every other tab's editor.</summary>
    private void SyncViews(PlainTextEditorView source, Action<PlainTextEditorView> apply)
    {
        _syncingViews = true;
        try
        {
            foreach (var tab in _tabs.Where(t => t.View != source))
            {
                apply(tab.View);
            }
        }
        finally
        {
            _syncingViews = false;
        }
    }

    /// <summary>The app-wide view preferences, onto one editor.</summary>
    private static void ApplyViewSettings(PlainTextEditorView view, AppSettings s)
    {
        view.Editor.WordWrap = s.WordWrap;
        view.Editor.ShowLineNumbers = s.ShowLineNumbers;
        view.Editor.ShowInvisibles = s.ShowInvisibles;
        view.Editor.HighlightCurrentLine = s.HighlightCurrentLine;
        view.Editor.HighlightSelectionOccurrences = s.HighlightSelectionOccurrences;
        view.Editor.FontSize = s.FontSize;
        view.Zoom = s.Zoom;
    }

    /// <summary>Run catalog command <paramref name="id"/> against the tab in front.</summary>
    private void RunCommand(string id) => _active.Commands[id].Execute();

    /// <summary>⌘N / ⌘T: a new untitled tab, in front.</summary>
    private void NewDocument()
    {
        if (_overlay.IsOpen)
        {
            return;
        }

        SelectTab(CreateTab());
    }

    /// <summary>Bring <paramref name="tab"/> to the front: its editor in the window, its name and status in the chrome.</summary>
    private void SelectTab(DocumentTab tab)
    {
        _statsTimer?.Stop(); // a pending count was for the tab going to the back
        _active = tab;
        _editorHost.Child = tab.View;
        UpdateChrome();
        RememberOpenTabs();

        // A new tab's editor has only just joined the window and isn't laid out yet, so focusing it now is
        // ignored. Focus it again once layout has run, unless another tab has come to the front by then.
        tab.View.FocusEditor();
        Dispatcher.UIThread.Post(() =>
        {
            if (tab == _active && !_overlay.IsOpen)
            {
                tab.View.FocusEditor();
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Step <paramref name="delta"/> tabs along, wrapping at either end.</summary>
    private void SelectAdjacentTab(int delta)
    {
        if (_tabs.Count < 2 || _overlay.IsOpen)
        {
            return;
        }

        int index = (_tabs.IndexOf(_active) + delta + _tabs.Count) % _tabs.Count;
        SelectTab(_tabs[index]);
    }

    /// <summary>⌘1–⌘8 pick that tab; ⌘9 is always the last, as in a browser.</summary>
    private void SelectTabByNumber(int number)
    {
        if (_overlay.IsOpen || _tabs.Count == 0)
        {
            return;
        }

        int index = number == 9 ? _tabs.Count - 1 : number - 1;
        if (index < _tabs.Count)
        {
            SelectTab(_tabs[index]);
        }
    }

    /// <summary>
    /// Close <paramref name="tab"/>, asking first if it has unsaved changes (it comes to the front so you
    /// can see what you are being asked about). Closing the last tab closes the window. Returns false when
    /// the close was cancelled.
    /// </summary>
    private async Task<bool> CloseTabAsync(DocumentTab tab)
    {
        if (_overlay.IsOpen || !_tabs.Contains(tab))
        {
            return false;
        }

        if (_tabs.Count == 1)
        {
            Close(); // OnWindowClosing asks about unsaved changes
            return true;
        }

        if (tab.View.IsDirty)
        {
            SelectTab(tab);
            if (!await EnsureCanDiscardAsync(tab))
            {
                return false;
            }
        }

        int index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        tab.Dispose();
        tab.Recovery.Clear(); // closed without saving on purpose: nothing to offer back next launch
        if (tab.Path is { } path)
        {
            _closedPaths.Remove(path);
            _closedPaths.Add(path);
        }

        if (tab == _active)
        {
            SelectTab(_tabs[Math.Min(index, _tabs.Count - 1)]);
        }
        else
        {
            RefreshTabStrip();
            RememberOpenTabs();
        }

        return true;
    }

    /// <summary>Close every tab but <paramref name="keep"/>, stopping at the first one whose prompt is cancelled.</summary>
    private async Task CloseOtherTabsAsync(DocumentTab keep)
    {
        foreach (var tab in _tabs.Where(t => t != keep).ToList())
        {
            if (!await CloseTabAsync(tab))
            {
                return;
            }
        }

        SelectTab(keep);
    }

    /// <summary>
    /// ⇧⌘T: open the most recently closed tab's file again. Untitled tabs have nothing to reopen, and a file
    /// that has since been deleted or opened again is skipped.
    /// </summary>
    private void ReopenClosedTab()
    {
        if (_overlay.IsOpen)
        {
            return;
        }

        while (_closedPaths.Count > 0)
        {
            string path = _closedPaths[^1];
            _closedPaths.RemoveAt(_closedPaths.Count - 1);
            if (File.Exists(path) && !_tabs.Any(t => t.Path == path))
            {
                OpenPath(path);
                return;
            }
        }
    }

    /// <summary>Move the tab at <paramref name="from"/> to <paramref name="to"/>, keeping it in front if it was.</summary>
    private void MoveTab(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= _tabs.Count || to >= _tabs.Count)
        {
            return;
        }

        var tab = _tabs[from];
        _tabs.RemoveAt(from);
        _tabs.Insert(to, tab);
        RefreshTabStrip();
        RememberOpenTabs();
    }

    /// <summary>
    /// Save which files are open, in tab order, and which one is in front, so the next launch can open them
    /// again. Untitled buffers aren't listed: they have no file, and unsaved text is what crash recovery is
    /// for. Writes only when the list actually changed.
    /// </summary>
    private void RememberOpenTabs()
    {
        if (_restoringTabs)
        {
            return;
        }

        var paths = _tabs.Where(t => t.Path is not null).Select(t => t.Path!).ToList();
        int active = _active.Path is { } current ? paths.IndexOf(current) : -1;
        var s = _settings.Settings;
        if (active == s.ActiveOpenFile && paths.SequenceEqual(s.OpenFiles, StringComparer.Ordinal))
        {
            return;
        }

        s.OpenFiles.Clear();
        s.OpenFiles.AddRange(paths);
        s.ActiveOpenFile = active;
        _settings.Save();
    }

    /// <summary>
    /// Open the files that were in tabs when Plaintain last quit, in the same order, with the same one in
    /// front. Files that have gone missing since are dropped quietly. Called once at launch, before a file
    /// named on the command line opens beside them.
    /// </summary>
    public void RestoreOpenTabs()
    {
        var s = _settings.Settings;
        var paths = s.OpenFiles.Where(File.Exists).ToList();
        string? front = s.ActiveOpenFile >= 0 && s.ActiveOpenFile < s.OpenFiles.Count ? s.OpenFiles[s.ActiveOpenFile] : null;

        _restoringTabs = true;
        try
        {
            foreach (string path in paths)
            {
                OpenPath(path, pushRecent: false);
            }

            if (_tabs.FirstOrDefault(t => t.Path is not null && t.Path == front) is { } tab)
            {
                SelectTab(tab);
            }
        }
        finally
        {
            _restoringTabs = false;
        }

        RememberOpenTabs();
    }

    /// <summary>Tab chords on the window, beside the file ones.</summary>
    private void BindTabShortcuts()
    {
        KeyBindings.Add(new KeyBinding { Gesture = NewTabGesture, Command = new RelayCommand(NewDocument) });
        KeyBindings.Add(new KeyBinding { Gesture = CloseTabGesture, Command = new RelayCommand(() => _ = CloseTabAsync(_active)) });
        KeyBindings.Add(new KeyBinding { Gesture = NextTabGesture, Command = new RelayCommand(() => SelectAdjacentTab(+1)) });
        KeyBindings.Add(new KeyBinding { Gesture = PreviousTabGesture, Command = new RelayCommand(() => SelectAdjacentTab(-1)) });
        KeyBindings.Add(new KeyBinding { Gesture = ReopenClosedTabGesture, Command = new RelayCommand(ReopenClosedTab) });

        // Off macOS, Ctrl+PageDown / Ctrl+PageUp too: the chords Windows and Linux apps use for tabs.
        if (!OperatingSystem.IsMacOS())
        {
            KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.PageDown, KeyModifiers.Control), Command = new RelayCommand(() => SelectAdjacentTab(+1)) });
            KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.PageUp, KeyModifiers.Control), Command = new RelayCommand(() => SelectAdjacentTab(-1)) });
        }

        Key[] digits = [Key.D1, Key.D2, Key.D3, Key.D4, Key.D5, Key.D6, Key.D7, Key.D8, Key.D9];
        for (int i = 0; i < digits.Length; i++)
        {
            int number = i + 1;
            KeyBindings.Add(new KeyBinding { Gesture = Shortcut.Cmd(digits[i]).ToGesture(), Command = new RelayCommand(() => SelectTabByNumber(number)) });
        }
    }

    // ---- Test seams ------------------------------------------------------

    internal int TabCountForTest => _tabs.Count;

    internal int ActiveTabIndexForTest => _tabs.IndexOf(_active);

    internal bool TabStripVisibleForTest => _tabStrip.IsVisible;

    internal IReadOnlyList<string> TabLabelsForTest =>
        [.. _tabs.Select(t => (t.View.IsDirty ? "● " : string.Empty) + t.DisplayName)];

    internal void NewTabForTest() => NewDocument();

    internal Task<bool> CloseTabForTest(int index) => CloseTabAsync(_tabs[index]);

    internal void SelectTabForTest(int index) => SelectTab(_tabs[index]);

    internal void SelectAdjacentTabForTest(int delta) => SelectAdjacentTab(delta);

    internal void SelectTabByNumberForTest(int number) => SelectTabByNumber(number);

    internal void ReopenClosedTabForTest() => ReopenClosedTab();

    internal Task CloseOtherTabsForTest(int keep) => CloseOtherTabsAsync(_tabs[keep]);

    internal void MoveTabForTest(int from, int to) => MoveTab(from, to);
}
