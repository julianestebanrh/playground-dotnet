using System.Text;
using System.Text.Json;
using Playground.App.Core;

namespace Playground.App.Services;

/// <summary>
/// UI preferences (theme, last project, open tabs…). They are kept under PG_HOME and not in the browser's
/// localStorage, because the app listens on a new port at every launch and so has a new origin each time.
/// </summary>
public sealed class PreferencesService
{
    const string Placeholder = "id=\"pg-prefs\">{}</script>";
    const int MaxBytes = 1 << 20;
    readonly Lock gate = new();

    static string FilePath => Path.Combine(Paths.Data, "preferences.json");

    public Dictionary<string, JsonElement> Load()
    {
        lock (gate)
        {
            try { return Read(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        }
    }

    /// <summary>Changes only the keys in <paramref name="patch"/>; a null value removes its key.</summary>
    public void Update(Dictionary<string, JsonElement> patch)
    {
        if (patch.Keys.FirstOrDefault(k => !k.StartsWith("pg.", StringComparison.Ordinal)) is { } foreign)
            throw new ApiException(400, $"Unknown preference '{foreign}'.");
        lock (gate)
        {
            var prefs = Read();
            foreach (var (key, value) in patch)
            {
                if (value.ValueKind == JsonValueKind.Null) prefs.Remove(key);
                else prefs[key] = value;
            }
            var json = JsonSerializer.Serialize(prefs);
            if (Encoding.UTF8.GetByteCount(json) > MaxBytes) throw new ApiException(413, "Preferences are too large.");
            // Replace in one step, so a crash never leaves a half-written file. SQL drafts may hold secrets.
            var temp = $"{FilePath}.{Environment.ProcessId}.tmp";
            Paths.WriteSecret(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
    }

    /// <summary>Puts the preferences into the page, so the UI has them before its first paint.
    /// The default JSON encoder escapes "&lt;", so no value can close the script element.</summary>
    public string InjectInto(string page) => page.Replace(Placeholder, $"id=\"pg-prefs\">{JsonSerializer.Serialize(Load())}</script>");

    static Dictionary<string, JsonElement> Read()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(FilePath)) ?? []; }
        catch (Exception e) when (e is JsonException or FileNotFoundException) { return []; }
    }
}
