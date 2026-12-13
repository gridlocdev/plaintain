using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Plaintain.Components.Core.Documents;
using Plaintain.Components.Input;
using Plaintain.Components.Shell;
using Plaintain.Components.Theming;
using Plaintain.Desktop.Views;

namespace Plaintain.Desktop;

/// <summary>
/// The application object. Built entirely in code (no XAML), so the shell carries no
/// compiled-resource dependencies and instantiates cleanly under the headless UI tests.
/// </summary>
public class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(CaretBlink.TextBoxStyles()); // find bar and dialogs blink at the surface's rate
        DropDownFocus.Install(); // a drop-down keeps its focus ring after its list closes
        Tokens.Current = new PlaintainTheme(Color.FromRgb(0x8B, 0x8B, 0x8B)); // grey: plaintext has no opinion

        // No variant is requested here: the window applies the saved appearance (Preferences ▸ Appearance ▸
        // Theme) as it opens, and that setting defaults to following the system — which is what leaving
        // RequestedThemeVariant unset already does, so nothing flashes dark on the way to a light desktop.
        Tokens.Follow(this);

        // The macOS application menu: the app's own name in the menu bar and its
        // own About screen, rather than Avalonia's. Has to be here, in Initialize — see MacAppMenu.
        MacAppMenu.Install(this, "Plaintain", ShowAbout);
    }

    /// <summary>
    /// The About screen, resolved through the live window so it lands on that window's overlay. Nothing
    /// exists yet when the menu is built, which is why this is a callback rather than a reference.
    /// </summary>
    private void ShowAbout()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window })
        {
            window.ShowAbout();
        }
    }

    /// <summary>
    /// Route every error nothing else caught to the window, which logs it, snapshots the open documents
    /// and keeps the app running (see <c>MainWindow.HandleUnexpectedError</c>). An error on another thread
    /// still ends the process, as .NET insists, but is logged first, so its cause isn't lost.
    /// </summary>
    private static void CatchUnexpectedErrors(MainWindow window)
    {
        Dispatcher.UIThread.UnhandledException += (_, e) => e.Handled = window.HandleUnexpectedError(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
            {
                window.Errors.Write(exception, "on a background thread");
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            window.Errors.Write(e.Exception, "in a background task nobody awaited");
            e.SetObserved();
        };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Any document lock this process takes is removed before it exits, down every path —
            // including the ones that never close a window. Plaintain takes none today, so the sweep is
            // empty; it is installed so the guarantee is already in place if that changes. See
            // DocumentLocks.
            DocumentLocks.Install("Plaintain");
            desktop.Exit += (_, _) => DocumentLocks.ReleaseAll();

            if (StartupProbe.Directory is { } probeDirectory)
            {
                desktop.MainWindow = StartupProbe.OpenWindow(desktop, probeDirectory);
                base.OnFrameworkInitializationCompleted();
                return;
            }

            var window = new MainWindow();
            desktop.MainWindow = window;
            CatchUnexpectedErrors(window);
            window.RestoreOpenTabs(); // the files that were in tabs when Plaintain last quit

            // Open a file passed on the command line — `plaintain <file>`, and the file association on the
            // platforms whose shell launches an app with the document in argv.
            if (DocumentToOpen(desktop.Args ?? []) is { } path)
            {
                window.OpenPath(path);
            }

            // macOS is not one of those platforms, which is what made "Open With" — and `plaintain
            // <file>`, which goes through Launch Services — land on an empty "Untitled" buffer: Finder
            // hands a *bundled* app its document as an Apple Event, and argv never sees it. See
            // DocumentActivation, which is where the app's half of that bargain lives.
            DocumentActivation.Install(this, files =>
            {
                if (DocumentToOpen(files) is { } path)
                {
                    window.OpenFromDesktop(path);
                }
            });
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// The document to open, or null to stay on the buffer that is already there. Pure and internal so
    /// both arrival routes are testable without a window.
    /// </summary>
    internal static string? DocumentToOpen(IReadOnlyList<string?>? candidates) =>
        DocumentActivation.FirstExistingFile(candidates);
}
