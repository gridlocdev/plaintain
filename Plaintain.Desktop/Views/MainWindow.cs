using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Plaintain.Components.Commands;
using Plaintain.Components.Core.Documents;
using Plaintain.Components.Overlays;
using Plaintain.Components.Shell;
using Plaintain.Components.Theming;
using Plaintain.Control.Commands;
using Plaintain.Control.Views;
using Plaintain.Desktop.Services;
using Plaintain.Text.Document;

namespace Plaintain.Desktop.Views;

/// <summary>
/// The standalone shell's single window: one window, one process, a document per tab. A thin host around
/// the embeddable <see cref="PlainTextEditorView"/> — it owns the menu, the tab strip, the file dialogs,
/// recent files, the dirty-state guard, the status bar, and settings. Every command that acts on a document
/// comes from the control's catalog and runs against the tab in front, so the window adds no editing
/// behaviour of its own.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly SettingsService _settings;
    private readonly TextBlock _statusPosition = new();
    private readonly TextBlock _statusCounts = new();
    private readonly TextBlock _statusEncoding = new();

    // Shown only away from 100%, where it is the answer to "why is this file suddenly huge?"; a permanent
    // "100%" would just be furniture.
    private readonly TextBlock _statusZoom = new() { IsVisible = false };

    // The strip that holds the four blocks above; Preferences can hide it.
    private readonly Border _statusBar;
    private readonly MenuItem _recentMenu = new() { Header = "Open _Recent" };

    // The macOS "Open Recent" submenu — the native counterpart of _recentMenu, and null off macOS (and on
    // macOS until InstallMenu runs). Which of the two RefreshRecentMenu fills is how it knows which bar
    // the window ended up with.
    private NativeMenuItem? _nativeRecentMenu;
    private readonly OverlayHost _overlay = new() { Background = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)) };

    // What had the keyboard when the overlay opened, to give it back when the overlay closes.
    private IInputElement? _focusBeforeOverlay;

    // The catalog's shape (titles and chords) for building the menu and key bindings. Every tab's editor
    // has the same catalog; what runs is always the active tab's (RunCommand).
    private readonly IReadOnlyDictionary<string, AppCommand> _commands;

    // The unified title bar: the document's name, centred, in the app's own chrome.
    private readonly DocumentTitleBar _titleBar = new();

    // Where the active tab's editor sits; switching tabs swaps its child.
    private readonly Border _editorHost = new();

    /// <summary>The app icon (generated from assets/icon.svg), for the window and the About screen.</summary>
    private static readonly Uri AppIconUri = new("avares://Plaintain/Assets/icon.png");

    public MainWindow()
        : this(new SettingsService(), new RecoveryService("Plaintain"))
    {
    }

    public MainWindow(SettingsService settings)
        : this(settings, new RecoveryService("Plaintain"))
    {
    }

    /// <summary>
    /// Test seam: point crash recovery at a scratch directory instead of the user's profile. A snapshot
    /// left there by any unclean shutdown would otherwise greet every headless window with the "recover?"
    /// modal.
    /// </summary>
    internal MainWindow(SettingsService settings, RecoveryService recovery)
    {
        _settings = settings;
        _recovery = recovery;
        Title = "Untitled";
        Icon = new WindowIcon(AssetLoader.Open(AppIconUri));
        Width = 900;
        Height = 640;

        Errors = new ErrorLog(Path.Combine(_settings.Folder, "errors.log"));
        Themes = new ThemeLibrary(Path.Combine(_settings.Folder, "themes"));
        _active = CreateTab();
        _commands = _active.Commands;
        _editorHost.Child = _active.View;
        ApplyTheme(_settings.Settings); // the saved appearance and colour themes, before the first paint

        PlainTextEditingCommands.GoToLineRequested += OnGoToLineRequested;
        PlainTextEditingCommands.NormalizeLineEndingsRequested += OnNormalizeLineEndingsRequested;

        var root = new DockPanel { LastChildFill = true };

        // The title bar is the topmost strip, above even the in-window menu, because on macOS it *is* the
        // window's title bar — the traffic lights are drawn over it.
        DockPanel.SetDock(_titleBar, Dock.Top);
        root.Children.Add(_titleBar);
        DocumentTitleBar.Extend(this);

        InstallMenu(root);

        BuildTabStrip();
        DockPanel.SetDock(_tabStrip, Dock.Top);
        root.Children.Add(_tabStrip);

        _statusBar = BuildStatusBar();
        _statusBar.IsVisible = _settings.Settings.ShowStatusBar;
        DockPanel.SetDock(_statusBar, Dock.Bottom);
        root.Children.Add(_statusBar);
        root.Children.Add(_editorHost);

        Content = new Panel { Children = { root, _overlay } };
        _overlay.Opened += (_, _) => _focusBeforeOverlay ??= FocusManager?.GetFocusedElement();
        _overlay.Closed += (_, _) => RestoreFocusAfterOverlay();
        BindShortcuts();
        RefreshRecentMenu();
        SetupRecoverySnapshots();
        UpdateChrome();
        Closing += OnWindowClosing;
    }

    /// <summary>The active tab's editor — the whole product; this window is chrome around it.</summary>
    public PlainTextEditorView EditorView => _active.View;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Activated += OnWindowActivated;
        Activate();
        EditorView.FocusEditor();
        _ = CheckForRecoveryAsync(); // a snapshot that survived means the last session didn't end cleanly
    }

    /// <summary>
    /// Whenever the window becomes active with nothing focused, or only a control that has since been hidden,
    /// the editor takes focus. On macOS the window can become key after <see cref="OnOpened"/> has already
    /// focused the editor, and that focus is sometimes lost. Avalonia raises <see cref="WindowBase.Activated"/>
    /// before it restores the window's own focus, so the check runs once that has settled. A control that
    /// has focus, such as the find box, keeps it, and an open dialog is left alone.
    /// </summary>
    private void OnWindowActivated(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(SettleFocus, DispatcherPriority.Input);

    /// <summary>
    /// Give the keyboard back to the editor when nothing visible has it: after the window becomes active,
    /// and after a menu in the macOS menu bar closes. Leaves a focused control and an open dialog alone.
    /// </summary>
    private void SettleFocus()
    {
        if (!IsActive || _overlay.IsOpen)
        {
            return;
        }

        var focused = FocusManager?.GetFocusedElement();
        if (focused is null || focused is Visual { IsEffectivelyVisible: false })
        {
            EditorView.FocusEditor();
        }
    }

    /// <summary>
    /// A closing dialog takes the focused control with it, which left nothing focused, so the next keys
    /// went nowhere until the editor was clicked. Focus goes back to what had it before the dialog opened,
    /// such as the find box, or to the editor when that is gone (a tab closed while the dialog was up).
    /// </summary>
    private void RestoreFocusAfterOverlay()
    {
        var before = _focusBeforeOverlay;
        _focusBeforeOverlay = null;
        if (before is InputElement { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } element
            && ReferenceEquals(TopLevel.GetTopLevel(element), this))
        {
            element.Focus();
        }
        else
        {
            EditorView.FocusEditor();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        foreach (var tab in _tabs)
        {
            tab.Dispose();
        }

        _snapshotTimer?.Stop();
        _statsTimer?.Stop();
        _recovery.ClearAll(); // a clean exit means there is nothing to recover next launch
        PlainTextEditingCommands.GoToLineRequested -= OnGoToLineRequested;
        PlainTextEditingCommands.NormalizeLineEndingsRequested -= OnNormalizeLineEndingsRequested;
    }

    /// <summary>
    /// Put the menu where the platform keeps menus: the system bar at the top of the screen on macOS, an
    /// in-window bar below the title bar everywhere else. The two are built from the same commands in the
    /// same order — the only thing that differs is which widget carries them. A Mac user expects menus
    /// in the system bar, not inside the window.
    /// </summary>
    private void InstallMenu(DockPanel root)
    {
        if (OperatingSystem.IsMacOS())
        {
            BuildNativeMenu();
            return;
        }

        var menu = BuildInWindowMenu();
        DockPanel.SetDock(menu, Dock.Top);
        root.Children.Add(menu);
    }

    private Menu BuildInWindowMenu()
    {
        MenuItem Item(string header, string commandId)
        {
            var command = _commands[commandId];
            return new MenuItem
            {
                Header = header,
                Command = new RelayCommand(() => RunCommand(commandId)),
                InputGesture = command.Gesture,
            };
        }

        MenuItem Action(string header, Action run, KeyGesture? gesture = null) => new()
        {
            Header = header,
            Command = new RelayCommand(run),
            InputGesture = gesture,
        };

        var file = new MenuItem { Header = "_File" };
        file.Items.Add(Action("_New", NewDocument, Shortcut.Cmd(Key.N).ToGesture()));
        file.Items.Add(Action("New _Tab", NewDocument, NewTabGesture));
        file.Items.Add(Action("_Open…", () => _ = OpenAsync(), Shortcut.Cmd(Key.O).ToGesture()));
        file.Items.Add(_recentMenu);
        file.Items.Add(new Separator());
        file.Items.Add(Action("_Close Tab", () => _ = CloseTabAsync(_active), CloseTabGesture));
        file.Items.Add(Action("_Reopen Closed Tab", ReopenClosedTab, ReopenClosedTabGesture));
        file.Items.Add(new Separator());
        file.Items.Add(Action("_Save", () => _ = SaveAsync(), Shortcut.Cmd(Key.S).ToGesture()));
        file.Items.Add(Action("Save _As…", () => _ = SaveAsAsync(), Shortcut.Cmd(Key.S, KeyModifiers.Shift).ToGesture()));
        file.Items.Add(Action("_Convert Encoding…", () => _ = ConvertEncodingAsync()));
        file.Items.Add(new Separator());
        file.Items.Add(Action("_Preferences…", ShowSettings, PreferencesGesture));

        var edit = new MenuItem { Header = "_Edit" };
        edit.Items.Add(Item("_Undo", "edit.undo"));
        edit.Items.Add(Item("_Redo", "edit.redo"));
        edit.Items.Add(new Separator());
        edit.Items.Add(Item("Cu_t", "edit.cut"));
        edit.Items.Add(Item("_Copy", "edit.copy"));
        edit.Items.Add(Item("_Paste", "edit.paste"));
        edit.Items.Add(Item("Select _All", "edit.selectAll"));
        edit.Items.Add(Item("Add _Next Occurrence", "edit.addNextOccurrence"));
        edit.Items.Add(new Separator());
        edit.Items.Add(Item("Move Line _Up", "edit.moveLinesUp"));
        edit.Items.Add(Item("Move Line _Down", "edit.moveLinesDown"));
        edit.Items.Add(Item("Copy Line U_p", "edit.duplicateLinesUp"));
        edit.Items.Add(Item("Copy Line Do_wn", "edit.duplicateLinesDown"));
        edit.Items.Add(new Separator());
        edit.Items.Add(Item("_Find…", "edit.find"));
        edit.Items.Add(Item("Find and R_eplace…", "edit.replace"));
        edit.Items.Add(Item("_Go to Line…", "view.goToLine"));
        edit.Items.Add(new Separator());
        edit.Items.Add(Item("_Normalise Line Endings…", "edit.normalizeLineEndings"));

        var view = new MenuItem { Header = "_View" };
        view.Items.Add(Item("_Word Wrap", "view.wordWrap"));
        view.Items.Add(Item("_Line Numbers", "view.lineNumbers"));
        view.Items.Add(Item("Show _Invisibles", "view.showInvisibles"));
        view.Items.Add(new Separator());
        view.Items.Add(Item("Zoom _In", ZoomCommands.ZoomInId));
        view.Items.Add(Item("Zoom _Out", ZoomCommands.ZoomOutId));
        view.Items.Add(Item("_Actual Size", ZoomCommands.ActualSizeId));
        view.Items.Add(new Separator());
        view.Items.Add(Action("Show _Next Tab", () => SelectAdjacentTab(+1), NextTabGesture));
        view.Items.Add(Action("Show _Previous Tab", () => SelectAdjacentTab(-1), PreviousTabGesture));

        // Off macOS there is no application menu to hold About, so Help carries it — the place someone
        // looks for it on Windows and Linux.
        var help = new MenuItem { Header = "_Help" };
        help.Items.Add(Action("_About Plaintain", ShowAbout));

        return new Menu { Items = { file, edit, view, help } };
    }

    // ----- macOS native menu bar -----

    /// <summary>
    /// The same three menus, in the system bar. Headers lose their <c>_</c> mnemonics: macOS has no
    /// Alt-letter menu access, and the underscore would be drawn literally.
    /// </summary>
    private void BuildNativeMenu()
    {
        NativeMenuItem Item(string header, string commandId)
        {
            var command = _commands[commandId];
            var item = new NativeMenuItem(header) { Command = new RelayCommand(() => RunCommand(commandId)) };

            // No key-equivalent for the standard editing chords: macOS routes a menu key-equivalent before
            // the focused view sees the key, so ⌘C/⌘A/⌘Z on the menu would be taken away from whatever text
            // field is being typed in. They still work — the window's key bindings carry them.
            if (command.Shortcut is { } shortcut && !shortcut.YieldsToTextInput)
            {
                item.Gesture = shortcut.ToGesture(mac: true);
            }

            return item;
        }

        static NativeMenuItem Action(string header, Action run, KeyGesture? gesture = null) =>
            new(header) { Command = new RelayCommand(run), Gesture = gesture };

        static NativeMenuItem Submenu(string header) => new(header) { Menu = [] };

        var file = Submenu("File");
        file.Menu!.Items.Add(Action("New", NewDocument, Shortcut.Cmd(Key.N).ToGesture(mac: true)));
        file.Menu.Items.Add(Action("New Tab", NewDocument, Shortcut.Cmd(Key.T).ToGesture(mac: true)));
        file.Menu.Items.Add(Action("Open…", () => _ = OpenAsync(), Shortcut.Cmd(Key.O).ToGesture(mac: true)));
        _nativeRecentMenu = Submenu("Open Recent");
        file.Menu.Items.Add(_nativeRecentMenu);
        file.Menu.Items.Add(new NativeMenuItemSeparator());
        file.Menu.Items.Add(Action("Close Tab", () => _ = CloseTabAsync(_active), Shortcut.Cmd(Key.W).ToGesture(mac: true)));
        file.Menu.Items.Add(Action("Reopen Closed Tab", ReopenClosedTab, Shortcut.Cmd(Key.T, KeyModifiers.Shift).ToGesture(mac: true)));
        file.Menu.Items.Add(new NativeMenuItemSeparator());
        file.Menu.Items.Add(Action("Save", () => _ = SaveAsync(), Shortcut.Cmd(Key.S).ToGesture(mac: true)));
        file.Menu.Items.Add(Action("Save As…", () => _ = SaveAsAsync(), Shortcut.Cmd(Key.S, KeyModifiers.Shift).ToGesture(mac: true)));
        file.Menu.Items.Add(Action("Convert Encoding…", () => _ = ConvertEncodingAsync()));
        file.Menu.Items.Add(new NativeMenuItemSeparator());
        file.Menu.Items.Add(Action("Preferences…", ShowSettings, PreferencesGesture));

        var edit = Submenu("Edit");
        foreach (var id in new[] { "edit.undo", "edit.redo", null, "edit.cut", "edit.copy", "edit.paste", "edit.selectAll", "edit.addNextOccurrence", null,
            "edit.moveLinesUp", "edit.moveLinesDown", "edit.duplicateLinesUp", "edit.duplicateLinesDown", null,
            "edit.find", "edit.replace", "view.goToLine", null, "edit.normalizeLineEndings" })
        {
            edit.Menu!.Items.Add(id is null ? new NativeMenuItemSeparator() : Item(_commands[id].Title, id));
        }

        var view = Submenu("View");
        foreach (var id in new[] { "view.wordWrap", "view.lineNumbers", "view.showInvisibles", null, ZoomCommands.ZoomInId, ZoomCommands.ZoomOutId, ZoomCommands.ActualSizeId })
        {
            view.Menu!.Items.Add(id is null ? new NativeMenuItemSeparator() : Item(_commands[id].Title, id));
        }

        view.Menu!.Items.Add(new NativeMenuItemSeparator());
        view.Menu.Items.Add(Action("Show Next Tab", () => SelectAdjacentTab(+1), Shortcut.Cmd(Key.OemCloseBrackets, KeyModifiers.Shift).ToGesture(mac: true)));
        view.Menu.Items.Add(Action("Show Previous Tab", () => SelectAdjacentTab(-1), Shortcut.Cmd(Key.OemOpenBrackets, KeyModifiers.Shift).ToGesture(mac: true)));

        // Help carries About here too, even though the application menu has one: that is where macOS apps
        // put it, and the two items are the same screen.
        var help = Submenu("Help");
        help.Menu!.Items.Add(Action("About Plaintain", ShowAbout));

        var menu = new NativeMenu();
        foreach (var submenu in new[] { file, edit, view, help })
        {
            // A menu that closes without running anything must leave the editor ready to type into.
            submenu.Menu!.Closed += (_, _) => Dispatcher.UIThread.Post(SettleFocus, DispatcherPriority.Input);
            menu.Items.Add(submenu);
        }

        NativeMenu.SetMenu(this, menu);
    }

    /// <summary>
    /// Bind the editor catalog's shortcuts on the window. The catalog is the only list of chords, so a
    /// command's shortcut is right in the menu, in the key binding, and in a host palette at once.
    /// </summary>
    private void BindShortcuts()
    {
        foreach (var command in _commands.Values)
        {
            // AllShortcuts, so a command's unadvertised aliases bind too — Zoom In shows ⌘= and also
            // answers to the ⇧= that actually carries the "+" glyph, and to the keypad's own key.
            foreach (var shortcut in command.AllShortcuts)
            {
                // Arrow chords (⌥↑ to move a line) are the editor's own: it handles them while it has focus.
                // A window binding would also catch them from the find box, whose single line lets ⌥↑
                // through, and move the document's lines while you type a query.
                if (shortcut.Key is Key.Up or Key.Down or Key.Left or Key.Right)
                {
                    continue;
                }

                string id = command.Id;
                KeyBindings.Add(new KeyBinding
                {
                    Gesture = shortcut.ToGesture(),
                    Command = new RelayCommand(() => RunCommand(id)),
                });
            }
        }

        KeyBindings.Add(new KeyBinding { Gesture = Shortcut.Cmd(Key.N).ToGesture(), Command = new RelayCommand(NewDocument) });
        BindTabShortcuts();
        KeyBindings.Add(new KeyBinding { Gesture = Shortcut.Cmd(Key.O).ToGesture(), Command = new RelayCommand(() => _ = OpenAsync()) });
        KeyBindings.Add(new KeyBinding { Gesture = Shortcut.Cmd(Key.S).ToGesture(), Command = new RelayCommand(() => _ = SaveAsync()) });
        KeyBindings.Add(new KeyBinding { Gesture = Shortcut.Cmd(Key.S, KeyModifiers.Shift).ToGesture(), Command = new RelayCommand(() => _ = SaveAsAsync()) });
        KeyBindings.Add(new KeyBinding { Gesture = PreferencesGesture, Command = new RelayCommand(ShowSettings) });
    }

    /// <summary>⌘, (Ctrl+, off macOS) — the platform's Preferences chord, and the same one in every app here.</summary>
    private static KeyGesture PreferencesGesture => Shortcut.Cmd(Key.OemComma).ToGesture();

    /// <summary>
    /// The About screen. Public because the macOS application menu's About item is built on the
    /// <c>Application</c>, before this window exists, and reaches it back through the desktop lifetime.
    /// </summary>
    public void ShowAbout()
    {
        if (!_overlay.IsOpen)
        {
            _ = _overlay.ShowModalAsync(new AboutDialog(
                "Plaintain",
                "A Notepad-class plaintext editor: the tool for a file that is just text, which opens anything "
                + "decodable and never pretends to understand its format.",
                new Bitmap(AssetLoader.Open(AppIconUri)),
                subtitle: "from plain + plantain"));
        }
    }

    private Border BuildStatusBar()
    {
        var palette = Tokens.Active;
        foreach (var block in new[] { _statusPosition, _statusCounts, _statusEncoding, _statusZoom })
        {
            block.VerticalAlignment = VerticalAlignment.Center;
            block.Foreground = palette.MutedText;
            block.FontSize = 11;
        }

        var row = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(_statusPosition, Dock.Left);
        DockPanel.SetDock(_statusZoom, Dock.Left);
        DockPanel.SetDock(_statusEncoding, Dock.Right);
        DockPanel.SetDock(_statusCounts, Dock.Right);
        _statusZoom.Margin = new Thickness(16, 0, 0, 0);
        _statusCounts.Margin = new Thickness(0, 0, 16, 0);
        row.Children.Add(_statusPosition);
        row.Children.Add(_statusZoom);
        row.Children.Add(_statusEncoding);
        row.Children.Add(_statusCounts);

        return new Border
        {
            Background = palette.Surface,
            BorderBrush = palette.SurfaceBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 4),
            Child = row,
        };
    }

    /// <summary>Refresh the title and status bar from the editor's current state.</summary>
    private void UpdateChrome()
    {
        UpdateCheapChrome();
        UpdateDocumentStatus();
    }

    /// <summary>
    /// The parts that cost nothing to work out: the title, the dirty mark, the caret's position, the zoom.
    /// Safe to run on every keystroke, which is what separates them from the counts below.
    /// </summary>
    private void UpdateCheapChrome()
    {
        string name = _active.DisplayName;
        Title = $"{(EditorView.IsDirty ? "● " : string.Empty)}{name}";
        _titleBar.DocumentName = name;
        _titleBar.IsDirty = EditorView.IsDirty;
        RefreshTabStrip();

        var caret = EditorView.CaretPosition;
        _statusPosition.Text = $"Ln {caret.DisplayLine}, Col {caret.DisplayColumn}";

        _statusZoom.Text = ZoomScale.Format(EditorView.Zoom);
        _statusZoom.IsVisible = EditorView.Zoom != ZoomScale.Default;
    }

    /// <summary>
    /// The parts that scan the document: the character count (graphemes, so it cannot be arithmetic) and
    /// the line-ending style. <see cref="DocumentBuffer.Stats"/> caches its answer only until the next
    /// change, so asking for it per keystroke means a full pass over the file per keystroke — measured at
    /// <b>494 ms and 392 MB for one character typed into a 50 MB log</b>, against 23 ms for the edit
    /// itself. Debounced to 200 ms for exactly that reason.
    ///
    /// <para>This is the refresh for opening, saving and anything else that isn't typing: the counts
    /// should be right the moment the document appears. Below <see cref="CountInBackgroundFrom"/> they
    /// are, because counting costs a few milliseconds. Above it (half a second for a 50 MB log, after a
    /// read that takes 30 ms) the status bar shows the line count, which is already known, and counts the
    /// rest on a background thread. After a typing pause the scan always runs in the background
    /// (<see cref="UpdateDocumentStatusInBackground"/>).</para>
    /// </summary>
    private void UpdateDocumentStatus()
    {
        _statsTimer?.Stop(); // this refresh supersedes any pending debounced one
        var document = EditorView.Editor.Buffer.Document;
        if (document.Length < CountInBackgroundFrom)
        {
            ShowDocumentStatus(EditorView.Stats);
            return;
        }

        // Counts already cached (a save, a zoom) come back at once and are shown before this returns.
        var pending = UpdateDocumentStatusInBackground();
        if (!pending.IsCompleted)
        {
            ShowCounting(document.LineCount);
        }

        PendingStatusForTest = pending;
    }

    /// <summary>
    /// A document at least this long (in characters) has its counts worked out in the background when it
    /// appears. Settable so a test can push a small document down that path.
    /// </summary>
    internal int CountInBackgroundFrom { get; set; } = 1_000_000;

    /// <summary>Test seam: the background count the last refresh started, or a completed task.</summary>
    internal Task PendingStatusForTest { get; private set; } = Task.CompletedTask;

    /// <summary>The status bar while a large document is still being counted: what is already known.</summary>
    private void ShowCounting(int lines)
    {
        _statusCounts.Text = $"{lines} lines · counting…";
        _statusEncoding.Text = EncodingStatus(newlineLabel: null);
    }

    /// <summary>
    /// The refresh after a typing pause. The scan still has to happen, but on the UI thread it held every
    /// key pressed during it for up to half a second on a 50 MB file. Off it, the status bar keeps showing
    /// the previous counts until the new ones arrive. A result for text that has since changed comes back
    /// null and is dropped; the edit that changed it has already restarted the timer.
    /// </summary>
    private async Task UpdateDocumentStatusInBackground()
    {
        var tab = _active;
        if (await tab.View.StatsInBackgroundAsync() is { } stats && tab == _active)
        {
            ShowDocumentStatus(stats); // dropped if another tab came to the front while counting
        }
    }

    private void ShowDocumentStatus(DocumentStats stats)
    {
        _statusCounts.Text = $"{stats.Lines} lines · {stats.Characters} chars";

        // The encoding is not decoration here: it is the one fact that decides whether this file can be
        // written back at all, so it says so rather than leaving the greyed-out Save to be discovered.
        // An unresolved external write outranks it: until that is settled there is a second copy of this
        // document on disk, and knowing which encoding it would be written in is the smaller question.
        _statusEncoding.Text = EncodingStatus(stats.NewlineLabel);
    }

    /// <summary>The encoding part of the status bar; <paramref name="newlineLabel"/> is null until counted.</summary>
    private string EncodingStatus(string? newlineLabel) => _active.DiskChangedUnderEdits
        ? "changed on disk — Save will ask"
        : _active.EncodingUnconfirmed
            ? $"{_active.Format.DisplayName} (unconfirmed — read-only)"
            : newlineLabel is null ? _active.Format.DisplayName : $"{_active.Format.DisplayName} · {newlineLabel}";

    private DispatcherTimer? _statsTimer;

    /// <summary>Cheap chrome now, the document scan once the typing pauses.</summary>
    private void UpdateChromeWhileEditing()
    {
        UpdateCheapChrome();

        _statsTimer ??= BuildStatsTimer();
        _statsTimer.Stop();
        _statsTimer.Start();
    }

    private DispatcherTimer BuildStatsTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            await UpdateDocumentStatusInBackground();
        };

        return timer;
    }

    /// <summary>Test seam: run the debounced document scan now, rather than waiting out the pause.</summary>
    internal void FlushStatusForTest() => UpdateDocumentStatus();

    /// <summary>Test seam: the refresh a typing pause runs, which counts on a background thread.</summary>
    internal Task RefreshStatusAfterTypingForTest() => UpdateDocumentStatusInBackground();

    /// <summary>Test seam: the status bar's caret line, which must stay immediate.</summary>
    internal string StatusPositionForTest => _statusPosition.Text ?? string.Empty;

    /// <summary>Test seam: the status bar's counts, which are the debounced part.</summary>
    internal string StatusCountsForTest => _statusCounts.Text ?? string.Empty;

    /// <summary>Test seam: whether the status bar is shown.</summary>
    internal bool StatusBarVisibleForTest => _statusBar.IsVisible;

    /// <summary>Test seam: the status bar's encoding and line-ending label.</summary>
    internal string StatusEncodingForTest => _statusEncoding.Text ?? string.Empty;

    /// <summary>
    /// Ask which convention to keep, and rewrite the file that way. Both answers are offered plainly with
    /// their counts, because the interesting case is a file that is 900 lines of LF and 3 of CRLF — the
    /// numbers are what tell you which one is the accident. Cancel is the dismiss value: a file with both
    /// is sometimes deliberate, and nothing here rewrites a file for looking untidy.
    /// </summary>
    private async void OnNormalizeLineEndingsRequested(PlainTextEditorView view)
    {
        if (!ReferenceEquals(view, EditorView))
        {
            return; // another window's editor asked; not ours to answer
        }

        var counts = await EditorView.LineEndingCountsAsync().ConfigureAwait(true);
        var choice = await _overlay.ShowModalAsync(new ChoiceDialog<NewlineStyle?>(
            heading: "Mixed line endings",
            message: $"This file has {counts.CrLf} Windows (CRLF) and {counts.Lf} Unix (LF) line endings. " +
                     "Rewriting them all one way changes every line the other convention was on.",
            dismiss: null,
            new Choice<NewlineStyle?>("Use CRLF", NewlineStyle.CrLf, IsDefault: counts.Dominant == NewlineStyle.CrLf),
            new Choice<NewlineStyle?>("Use LF", NewlineStyle.Lf, IsDefault: counts.Dominant == NewlineStyle.Lf),
            new Choice<NewlineStyle?>("Leave As Is", null, IsCancel: true)));

        if (choice is { } style)
        {
            await EditorView.NormalizeLineEndingsAsync(style).ConfigureAwait(true);
            UpdateChrome();
            EditorView.FocusEditor();
        }
    }

    private async void OnGoToLineRequested(PlainTextEditorView view)
    {
        if (!ReferenceEquals(view, EditorView))
        {
            return; // another window's editor asked; not ours to answer
        }

        var input = new TextBox { PlaceholderText = "Line number", Width = 200 };
        var dialog = new FormDialog("Go to Line", input, okLabel: "Go");
        if (await _overlay.ShowModalAsync(dialog)
            && int.TryParse(input.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.CurrentCulture, out int line))
        {
            EditorView.GoToLine(line);
            EditorView.FocusEditor();
        }
    }
}
