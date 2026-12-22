using Photino.NET;

namespace Playground.App.Core;

/// <summary>Native file dialogs of the desktop window. <see cref="Window"/> is null in --browser mode.</summary>
public sealed class DesktopShell
{
    static readonly (string Name, string[] Extensions)[] ZipFilter = [("Zip archive", ["zip"])];

    public PhotinoWindow? Window { get; set; }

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
