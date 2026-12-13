using Plaintain.Components.Overlays;
using Plaintain.Desktop.Services;

namespace Plaintain.Desktop.Views;

/// <summary>
/// What happens to an error nothing else caught. It used to end the app on the spot, taking whatever had
/// been typed since the last recovery snapshot with it. Now it is written to <see cref="Errors"/>, every
/// edited tab is snapshotted at once, and the app keeps running with a message saying so.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>More errors than this within <see cref="StormWindowMs"/> and the app stops trying to carry on.</summary>
    private const int StormCount = 5;
    private const long StormWindowMs = 10_000;

    private readonly Queue<long> _recentErrors = new();
    private bool _handlingError;

    /// <summary>The log unexpected errors are written to.</summary>
    internal ErrorLog Errors { get; }

    /// <summary>
    /// Deal with an error that reached the UI thread's top: log it, snapshot every edited tab, and say so.
    /// Returns whether the app should keep running. It doesn't when the errors come in a storm (one that
    /// repeats on every frame would otherwise bury the window in messages), or when handling one error
    /// raises another; by then the log and the snapshots are written, so letting it close loses nothing
    /// the next launch can't offer back.
    /// </summary>
    internal bool HandleUnexpectedError(Exception exception)
    {
        Errors.Write(exception, "on the UI thread");
        if (_handlingError)
        {
            return false;
        }

        _handlingError = true;
        try
        {
            RecoverySnapshotTick();
            if (IsErrorStorm())
            {
                return false;
            }

            // One card at a time: an open dialog may be a question nobody has answered yet, and the log
            // already has this error.
            if (!_overlay.IsOpen)
            {
                _ = _overlay.ShowModalAsync(new MessageDialog(
                    "Something went wrong",
                    "Plaintain hit an error but kept running, and your unsaved changes are saved for recovery. "
                    + "If anything looks wrong, save your work and restart Plaintain.",
                    detail: $"{exception.GetType().Name}: {exception.Message}{Environment.NewLine}The details are in {Errors.Path}."));
            }

            return true;
        }
        finally
        {
            _handlingError = false;
        }
    }

    private bool IsErrorStorm()
    {
        long now = Environment.TickCount64;
        _recentErrors.Enqueue(now);
        while (_recentErrors.Count > 0 && now - _recentErrors.Peek() > StormWindowMs)
        {
            _recentErrors.Dequeue();
        }

        return _recentErrors.Count >= StormCount;
    }
}
