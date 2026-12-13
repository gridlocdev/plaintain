using Plaintain.Components.Overlays;

namespace Plaintain.Desktop.Services;

/// <summary>
/// <c>errors.log</c> beside <c>settings.json</c>: every error nothing else caught, with its full stack. A
/// crash report from macOS only shows where the error was rethrown, not where it happened, so this is the
/// one place the cause survives. Past half a megabyte the file becomes <c>errors.old.log</c> and a new one
/// starts, so it never grows without bound.
/// </summary>
public sealed class ErrorLog(string path)
{
    private const long MaxBytes = 512 * 1024;

    /// <summary>Where the log is written.</summary>
    public string Path { get; } = path;

    /// <summary>Append <paramref name="exception"/>, saying where it was caught. Never throws.</summary>
    public void Write(Exception exception, string where)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            if (File.Exists(Path) && new FileInfo(Path).Length > MaxBytes)
            {
                File.Move(Path, System.IO.Path.ChangeExtension(Path, ".old.log"), overwrite: true);
            }

            File.AppendAllText(Path,
                $"{DateTime.Now:O}  Plaintain {AboutDialog.Version}  {where}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nowhere to write it. The error itself is already being dealt with; this is only its record.
        }
    }
}
