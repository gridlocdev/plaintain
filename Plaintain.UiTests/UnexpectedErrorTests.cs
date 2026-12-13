using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Plaintain.Components.Core.Documents;
using Plaintain.Components.Overlays;
using Plaintain.Desktop.Services;
using Plaintain.Desktop.Views;
using Xunit;

namespace Plaintain.UiTests;

/// <summary>
/// An error nothing else caught used to end the app, and everything typed since the last recovery snapshot
/// with it. Now it is logged, every edited tab is snapshotted at once, and the app keeps running and says so.
/// </summary>
public sealed class UnexpectedErrorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"plaintain-errors-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string RecoveryDir => Path.Combine(_dir, "recovery");

    private MainWindow Open()
    {
        var window = new MainWindow(new SettingsService(Path.Combine(_dir, "settings.json")), new RecoveryService("Plaintain", RecoveryDir));
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaFact]
    public void An_error_is_logged_the_work_is_snapshotted_and_the_app_keeps_running()
    {
        var window = Open();
        window.KeyTextInput("typed since the last snapshot");

        bool keepRunning = window.HandleUnexpectedError(new InvalidOperationException("boom"));
        Dispatcher.UIThread.RunJobs();

        Assert.True(keepRunning);
        string log = File.ReadAllText(window.Errors.Path);
        Assert.Contains("InvalidOperationException: boom", log, StringComparison.Ordinal);
        Assert.Contains("on the UI thread", log, StringComparison.Ordinal);

        var snapshot = Assert.Single(new RecoveryService("Plaintain", RecoveryDir).LoadAll());
        Assert.Equal("typed since the last snapshot", snapshot.Text);

        var message = Assert.Single(window.GetVisualDescendants().OfType<MessageDialog>());
        Assert.Contains(message.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(),
            t => t.Text?.Contains("boom", StringComparison.Ordinal) == true);
    }

    /// <summary>
    /// An error that repeats, as one in drawing would on every frame, stops being carried on through: by
    /// the fifth in ten seconds the app is let close, with the log and the snapshots already written.
    /// </summary>
    [AvaloniaFact]
    public void A_storm_of_errors_lets_the_app_close()
    {
        var window = Open();
        var answers = Enumerable.Range(0, 5).Select(i => window.HandleUnexpectedError(new InvalidOperationException($"again {i}"))).ToList();

        Assert.Equal([true, true, true, true, false], answers);
        Assert.Contains("again 4", File.ReadAllText(window.Errors.Path), StringComparison.Ordinal);
    }

    /// <summary>
    /// The hook the app relies on: an error thrown on the UI thread reaches Dispatcher.UnhandledException,
    /// and marking it handled keeps the dispatcher going.
    /// </summary>
    [AvaloniaFact]
    public void An_error_on_the_UI_thread_reaches_the_dispatchers_handler_and_can_be_survived()
    {
        Exception? caught = null;
        void Handler(object? sender, DispatcherUnhandledExceptionEventArgs e)
        {
            caught = e.Exception;
            e.Handled = true;
        }

        Dispatcher.UIThread.UnhandledException += Handler;
        try
        {
            Dispatcher.UIThread.Post(() => throw new InvalidOperationException("from a posted job"));
            Dispatcher.UIThread.RunJobs();

            bool ranAfter = false;
            Dispatcher.UIThread.Post(() => ranAfter = true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("from a posted job", caught?.Message);
            Assert.True(ranAfter);
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= Handler;
        }
    }
}
