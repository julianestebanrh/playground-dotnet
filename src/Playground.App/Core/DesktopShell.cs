using Photino.NET;

namespace Playground.App.Core;

/// <summary>Native file dialogs of the desktop window. <see cref="Window"/> is null in --browser mode.</summary>
public sealed class DesktopShell
{
    static readonly (string Name, string[] Extensions)[] ZipFilter = [("Zip archive", ["zip"])];

    public PhotinoWindow? Window { get; set; }

    /// <summary>
    /// Blocks in the window's message loop until it closes: the user closes it, or the host is asked to stop (SIGTERM,
    /// Ctrl+C) and <paramref name="close"/> does. <paramref name="waitForClose"/> calls its argument once the window exists.
    /// </summary>
    internal static void RunWindow(IHostApplicationLifetime lifetime, Action<Action> waitForClose, Action close)
    {
        var stopping = default(CancellationTokenRegistration);
        // Closed from another thread: close() waits for the UI thread, which may be waiting for the shutdown to finish.
        waitForClose(() => stopping = lifetime.ApplicationStopping.Register(() => Task.Run(close)));
        stopping.Unregister(); // does not wait, unlike Dispose
    }

    /// <summary>Asks where to save a zip; null when cancelled.</summary>
    public string? SaveZip(string suggestedName)
    {
        string? chosen = null;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Window!.Invoke(() => chosen = Window.ShowSaveFile("Export project", Path.Combine(folder, suggestedName), ZipFilter));
        if (string.IsNullOrWhiteSpace(chosen)) return null;
        return chosen.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? chosen : chosen + ".zip";
    }

    /// <summary>Asks for a zip to open; null when cancelled. Throws when there is no window to ask with.</summary>
    public string? OpenZip()
    {
        if (Window is null) throw new ApiException(400, "Type the path of the zip to import.");
        string[] chosen = [];
        Window.Invoke(() => chosen = Window.ShowOpenFile("Import project", filters: ZipFilter));
        return chosen is [var first, ..] && !string.IsNullOrWhiteSpace(first) ? first : null;
    }
}
