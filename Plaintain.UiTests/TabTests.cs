using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Plaintain.Components.Core.Documents;
using Plaintain.Desktop.Services;
using Plaintain.Desktop.Views;
using Xunit;

namespace Plaintain.UiTests;

/// <summary>
/// Tabs: several documents in one window. Each keeps its own text, file and encoding; opening a file never
/// replaces a document that is already open; closing asks about unsaved work; and crash recovery keeps a
/// snapshot per tab.
/// </summary>
public class TabTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"plaintain-tabs-{Guid.NewGuid():N}");

    public TabTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a green test over.
        }

        GC.SuppressFinalize(this);
    }

    private SettingsService NewSettings() => new(Path.Combine(_dir, $"settings-{Guid.NewGuid():N}.json"));

    private MainWindow Open(RecoveryService? recovery = null)
    {
        var window = recovery is null ? TestShell.NewWindow(NewSettings()) : new MainWindow(NewSettings(), recovery);
        window.Show();
        return window;
    }

    private string WriteFile(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static void SetText(MainWindow window, string text)
    {
        var buffer = window.EditorView.Editor.Buffer;
        buffer.ReplaceRange(0, buffer.Document.Length, text);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void One_document_shows_no_tab_strip()
    {
        var window = Open();

        Assert.Equal(1, window.TabCountForTest);
        Assert.False(window.TabStripVisibleForTest);
    }

    [AvaloniaFact]
    public void New_tab_opens_an_untitled_document_in_front_and_shows_the_strip()
    {
        var window = Open();
        SetText(window, "first");

        window.NewTabForTest();

        Assert.Equal(2, window.TabCountForTest);
        Assert.Equal(1, window.ActiveTabIndexForTest);
        Assert.True(window.TabStripVisibleForTest);
        Assert.Equal(string.Empty, window.EditorView.Text);
        Assert.Equal(["● Untitled", "Untitled"], window.TabLabelsForTest);
    }

    [AvaloniaFact]
    public void A_new_tab_puts_the_caret_in_its_editor()
    {
        var window = Open();
        Dispatcher.UIThread.RunJobs();

        window.NewTabForTest();
        Dispatcher.UIThread.RunJobs();

        Assert.Same(window.EditorView.Editor, window.FocusManager!.GetFocusedElement());
    }

    [AvaloniaFact]
    public void Switching_tabs_puts_the_caret_in_the_editor_in_front()
    {
        var window = Open();
        window.NewTabForTest();
        Dispatcher.UIThread.RunJobs();

        window.SelectTabForTest(0);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(window.EditorView.Editor, window.FocusManager!.GetFocusedElement());
    }

    [AvaloniaFact]
    public void Each_tab_keeps_its_own_text()
    {
        var window = Open();
        SetText(window, "first");
        window.NewTabForTest();
        SetText(window, "second");

        window.SelectTabForTest(0);
        Assert.Equal("first", window.EditorView.Text);

        window.SelectAdjacentTabForTest(+1);
        Assert.Equal("second", window.EditorView.Text);
    }

    [AvaloniaFact]
    public void Stepping_through_tabs_wraps_at_either_end()
    {
        var window = Open();
        window.NewTabForTest();
        window.NewTabForTest();

        window.SelectAdjacentTabForTest(+1);
        Assert.Equal(0, window.ActiveTabIndexForTest);

        window.SelectAdjacentTabForTest(-1);
        Assert.Equal(2, window.ActiveTabIndexForTest);
    }

    [AvaloniaFact]
    public void Number_chords_pick_a_tab_and_nine_is_the_last()
    {
        var window = Open();
        window.NewTabForTest();
        window.NewTabForTest();

        window.SelectTabByNumberForTest(1);
        Assert.Equal(0, window.ActiveTabIndexForTest);

        window.SelectTabByNumberForTest(9);
        Assert.Equal(2, window.ActiveTabIndexForTest);

        window.SelectTabByNumberForTest(5); // no fifth tab: stays put
        Assert.Equal(2, window.ActiveTabIndexForTest);
    }

    [AvaloniaFact]
    public void A_file_opens_in_the_empty_untitled_tab_rather_than_beside_it()
    {
        var path = WriteFile("notes.txt", "hello");
        var window = Open();

        window.OpenPath(path);

        Assert.Equal(1, window.TabCountForTest);
        Assert.Equal(path, window.CurrentPathForTest);
    }

    [AvaloniaFact]
    public void A_second_file_opens_in_a_new_tab()
    {
        var a = WriteFile("a.txt", "alpha");
        var b = WriteFile("b.txt", "beta");
        var window = Open();

        window.OpenPath(a);
        window.OpenPath(b);

        Assert.Equal(2, window.TabCountForTest);
        Assert.Equal(["a.txt", "b.txt"], window.TabLabelsForTest);
        Assert.Equal("beta", window.EditorView.Text);
    }

    [AvaloniaFact]
    public void Opening_a_file_that_is_already_open_brings_its_tab_forward()
    {
        var a = WriteFile("a.txt", "alpha");
        var b = WriteFile("b.txt", "beta");
        var window = Open();
        window.OpenPath(a);
        window.OpenPath(b);

        window.OpenPath(a);

        Assert.Equal(2, window.TabCountForTest);
        Assert.Equal(0, window.ActiveTabIndexForTest);
    }

    [AvaloniaFact]
    public void A_file_that_cannot_be_read_leaves_no_empty_tab_behind()
    {
        var window = Open();
        SetText(window, "work");

        window.OpenPath(Path.Combine(_dir, "missing.txt"));
        window.DismissDialogForTest();

        Assert.Equal(1, window.TabCountForTest);
        Assert.Equal("work", window.EditorView.Text);
    }

    [AvaloniaFact]
    public void Closing_a_clean_tab_selects_its_neighbour()
    {
        var window = Open();
        SetText(window, "first");
        window.NewTabForTest();
        window.NewTabForTest();
        window.SelectTabForTest(1);

        Assert.True(window.CloseTabForTest(1).GetAwaiter().GetResult());

        Assert.Equal(2, window.TabCountForTest);
        Assert.Equal(1, window.ActiveTabIndexForTest);
    }

    [AvaloniaFact]
    public void Closing_a_tab_with_unsaved_work_asks_and_cancel_keeps_it()
    {
        var window = Open();
        window.NewTabForTest();
        SetText(window, "unsaved");
        window.SelectTabForTest(0);

        var closing = window.CloseTabForTest(1);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, window.ActiveTabIndexForTest); // brought forward to be asked about
        window.DismissDialogForTest();                  // dismissed = Cancel
        Assert.False(closing.GetAwaiter().GetResult());
        Assert.Equal(2, window.TabCountForTest);
        Assert.Equal("unsaved", window.EditorView.Text);
    }

    [AvaloniaFact]
    public void View_settings_follow_across_tabs()
    {
        var window = Open();
        window.NewTabForTest();

        window.EditorView.Editor.WordWrap = !window.EditorView.Editor.WordWrap;
        bool wrap = window.EditorView.Editor.WordWrap;
        window.SelectTabForTest(0);

        Assert.Equal(wrap, window.EditorView.Editor.WordWrap);
    }

    [AvaloniaFact]
    public void Each_dirty_tab_gets_its_own_recovery_snapshot_and_both_come_back()
    {
        var recovery = new RecoveryService("Plaintain", Path.Combine(_dir, "recovery"));
        var window = Open(recovery);
        SetText(window, "first buffer");
        window.NewTabForTest();
        SetText(window, "second buffer");

        window.RecoverySnapshotTickForTest();
        Assert.Equal(["first buffer", "second buffer"], recovery.LoadAll().Select(s => s.Text));

        // A fresh window over the same folder, as the next launch after a crash would be.
        var next = Open(recovery);
        var check = next.CheckForRecoveryForTest();
        Dispatcher.UIThread.RunJobs();
        var restore = next.GetVisualDescendants().OfType<Button>().Single(b => (b.Content as string) == "Restore");
        restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        check.GetAwaiter().GetResult();

        Assert.Equal(2, next.TabCountForTest);
        next.SelectTabForTest(0);
        Assert.Equal("first buffer", next.EditorView.Text);
        next.SelectTabForTest(1);
        Assert.Equal("second buffer", next.EditorView.Text);
        Assert.True(next.EditorView.IsDirty);
    }

    [AvaloniaFact]
    public async Task Reopen_closed_tab_brings_back_the_last_file_closed()
    {
        var window = Open();
        window.OpenPath(WriteFile("a.txt", "a"));
        window.OpenPath(WriteFile("b.txt", "b"));
        window.OpenPath(WriteFile("c.txt", "c"));
        Assert.True(await window.CloseTabForTest(1));
        Assert.True(await window.CloseTabForTest(1));
        Assert.Equal(["a.txt"], window.TabLabelsForTest);

        window.ReopenClosedTabForTest();
        Assert.Equal(["a.txt", "c.txt"], window.TabLabelsForTest);
        Assert.Equal("c", window.EditorView.Editor.Buffer.Document.GetText());

        window.ReopenClosedTabForTest();
        Assert.Equal(["a.txt", "c.txt", "b.txt"], window.TabLabelsForTest);

        window.ReopenClosedTabForTest(); // nothing left to reopen
        Assert.Equal(3, window.TabCountForTest);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Close_other_tabs_keeps_only_the_chosen_one()
    {
        var window = Open();
        window.OpenPath(WriteFile("a.txt", "a"));
        window.OpenPath(WriteFile("b.txt", "b"));
        window.OpenPath(WriteFile("c.txt", "c"));

        await window.CloseOtherTabsForTest(1);

        Assert.Equal(["b.txt"], window.TabLabelsForTest);
        Assert.False(window.TabStripVisibleForTest);
        window.Close();
    }

    [AvaloniaFact]
    public void Moving_a_tab_reorders_the_strip_and_keeps_it_in_front()
    {
        var window = Open();
        window.OpenPath(WriteFile("a.txt", "a"));
        window.OpenPath(WriteFile("b.txt", "b"));
        window.OpenPath(WriteFile("c.txt", "c"));
        window.SelectTabForTest(0);

        window.MoveTabForTest(0, 2);

        Assert.Equal(["b.txt", "c.txt", "a.txt"], window.TabLabelsForTest);
        Assert.Equal(2, window.ActiveTabIndexForTest);
        Assert.Equal("a", window.EditorView.Editor.Buffer.Document.GetText());
        window.Close();
    }

    [AvaloniaFact]
    public void Open_tabs_are_reopened_at_the_next_launch_in_order_with_the_same_one_in_front()
    {
        string settingsPath = Path.Combine(_dir, "settings.json");
        string a = WriteFile("a.txt", "a");
        string b = WriteFile("b.txt", "b");
        string gone = WriteFile("gone.txt", "gone");

        var first = TestShell.NewWindow(new SettingsService(settingsPath));
        first.Show();
        first.OpenPath(a);
        first.OpenPath(gone);
        first.OpenPath(b);
        first.NewTabForTest(); // untitled: not remembered
        first.SelectTabForTest(2);
        first.Close();
        File.Delete(gone);

        var next = TestShell.NewWindow(new SettingsService(settingsPath));
        next.Show();
        next.RestoreOpenTabs();

        Assert.Equal(["a.txt", "b.txt"], next.TabLabelsForTest);
        Assert.Equal(1, next.ActiveTabIndexForTest);
        next.Close();
    }

    [AvaloniaFact]
    public void Restored_tabs_do_not_crowd_the_recent_files_list()
    {
        string settingsPath = Path.Combine(_dir, "settings.json");
        var settings = new SettingsService(settingsPath);
        settings.Settings.OpenFiles.Add(WriteFile("a.txt", "a"));
        settings.Settings.ActiveOpenFile = 0;
        settings.Save();

        var window = TestShell.NewWindow(new SettingsService(settingsPath));
        window.Show();
        window.RestoreOpenTabs();

        Assert.Equal(["a.txt"], window.TabLabelsForTest);
        Assert.Empty(new SettingsService(settingsPath).Settings.RecentFiles);
        window.Close();
    }

    [Theory]
    [InlineData(800, 2, 800)]
    [InlineData(800, 5, 800)]
    [InlineData(800, 6, 900)]
    [InlineData(300, 3, 450)]
    public void Tab_row_fills_the_strip_until_tabs_reach_their_minimum_width(double viewport, int count, double expected) =>
        Assert.Equal(expected, MainWindow.TabRowWidth(viewport, count));
}
