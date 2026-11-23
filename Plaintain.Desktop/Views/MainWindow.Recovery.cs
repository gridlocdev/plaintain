using Avalonia.Threading;
using Plaintain.Components.Core.Documents;
using Plaintain.Components.Overlays;

namespace Plaintain.Desktop.Views;

/// <summary>
/// Crash recovery: a periodic sidecar snapshot of an edited buffer, offered back on the next launch if
/// the app did not shut down cleanly.
/// <para>
/// This is the case Plaintain most needed and least had. Its auto-save is deliberately narrow by
/// design — it refuses an untitled buffer, and it refuses a file whose encoding was only guessed, because
/// writing that guess back is the step that damages the file. Both refusals are right, and both leave the
/// text with nowhere to go. A snapshot has no such problem: it is our own file, in our own directory, in
/// UTF-8, and it is not the document. So it covers exactly the buffers auto-save cannot.
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    private readonly RecoveryService _recovery;
    private DispatcherTimer? _snapshotTimer;
    private bool _recoveryChecked;

    private void SetupRecoverySnapshots()
    {
        _snapshotTimer?.Stop();
        int seconds = _settings.Settings.RecoverySnapshotSeconds;
        if (seconds <= 0)
        {
            _snapshotTimer = null; // snapshots turned off
            return;
        }

        _snapshotTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        _snapshotTimer.Tick += (_, _) => RecoverySnapshotTick();
        _snapshotTimer.Start();
    }

    /// <summary>
    /// Snapshot each tab's buffer while it has unsaved changes, into that tab's own slot; drop a stale
    /// snapshot once it hasn't.
    /// </summary>
    private void RecoverySnapshotTick()
    {
        foreach (var tab in _tabs)
        {
            if (tab.View.IsDirty)
            {
                tab.Recovery.Save(tab.Path, tab.View.Text);
            }
            else
            {
                tab.Recovery.Clear();
            }
        }
    }

    /// <summary>Test seam: run one snapshot cycle (a DispatcherTimer can't tick headlessly).</summary>
    internal void RecoverySnapshotTickForTest() => RecoverySnapshotTick();

    /// <summary>Test seam: whether the snapshot timer is running at all (an interval of 0 stops it).</summary>
    internal bool RecoverySnapshotsRunningForTest => _snapshotTimer?.IsEnabled == true;

    /// <summary>
    /// On startup, a surviving snapshot means the last session ended without a clean save or exit. Offer
    /// it back rather than restoring it unasked: the file on disk may well be the version the user wants,
    /// and silently replacing it with a buffer from a crash is its own kind of data loss.
    /// </summary>
    private async Task CheckForRecoveryAsync()
    {
        if (_recoveryChecked)
        {
            return;
        }

        _recoveryChecked = true;
        var snapshots = _recovery.LoadAll();
        if (snapshots.Count == 0)
        {
            return;
        }

        static string Name(RecoverySnapshot s) => s.Path is null ? "an untitled document" : $"“{Path.GetFileName(s.Path)}”";
        string what = snapshots.Count == 1 ? Name(snapshots[0]) : $"{snapshots.Count} documents";
        bool restore = await _overlay.ShowModalAsync(new ConfirmDialog(
            heading: "Unsaved changes were recovered",
            message: $"Plaintain closed without saving {what} " +
                     $"on {snapshots.Max(s => s.SavedAtUtc).ToLocalTime():g}. Restore what was in {(snapshots.Count == 1 ? "the buffer" : "them")}?",
            confirmLabel: "Restore",
            denyLabel: "Discard"));

        // The slots are about to be reused by whichever tabs the restored documents land in, so the old
        // files go either way; a restored buffer is snapshotted again straight away below.
        _recovery.ClearAll();
        if (!restore)
        {
            return;
        }

        foreach (var snapshot in snapshots)
        {
            // Re-adopt the original file first — its encoding and its place on disk — then lay the
            // recovered text over the top as an unsaved edit. Without the first half, a recovered Latin-1
            // file would be saved back as UTF-8, which is the exact damage the read-only guard exists to
            // prevent.
            if (snapshot.Path is { } path && File.Exists(path))
            {
                OpenPath(path);
            }
            else if (!_active.IsPristine)
            {
                SelectTab(CreateTab());
            }

            // markSaved: false — recovered text is unsaved work by definition, and a buffer that looked
            // clean would let the next auto-save tick decide it had nothing to do.
            _active.View.LoadText(snapshot.Text, markSaved: false);
        }

        RecoverySnapshotTick();
        UpdateChrome();
    }

    /// <summary>Test seam: run the startup recovery check now.</summary>
    internal Task CheckForRecoveryForTest() => CheckForRecoveryAsync();
}
