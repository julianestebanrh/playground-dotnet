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

    /// <summary>Changes only the keys in <paramref name="patch"/>; a null value removes its key.
    /// SQL drafts and settings have separate size limits, so long drafts never stop the settings from being saved.
    /// Whatever fits is written; a 413 reports that something did not.</summary>
    public void Update(Dictionary<string, JsonElement> patch)
    {
        if (patch.Keys.FirstOrDefault(k => !k.StartsWith("pg.", StringComparison.Ordinal)) is { } foreign)
            throw new ApiException(400, $"Unknown preference '{foreign}'.");
        lock (gate)
        {
            var prefs = Read();
            var refused = false;
            // Removals first: they make room for the rest of the same patch.
            foreach (var (key, value) in patch.OrderBy(p => p.Value.ValueKind != JsonValueKind.Null))
            {
                if (value.ValueKind == JsonValueKind.Null) { prefs.Remove(key); continue; }
                var had = prefs.TryGetValue(key, out var old);
                prefs[key] = value;
                if (Size(prefs, IsDraft(key)) <= MaxBytes) continue;
                refused = true;
                if (had) prefs[key] = old; else prefs.Remove(key);
            }
            var json = JsonSerializer.Serialize(prefs);
            // Replace in one step, so a crash never leaves a half-written file. SQL drafts may hold secrets.
            var temp = $"{FilePath}.{Environment.ProcessId}.tmp";
            Paths.WriteSecret(temp, json);
            File.Move(temp, FilePath, overwrite: true);
            if (refused) throw new ApiException(413, "Preferences are too large: not everything was saved.");
        }
    }

    static bool IsDraft(string key) => key.StartsWith("pg.sql.", StringComparison.Ordinal);

    static int Size(Dictionary<string, JsonElement> prefs, bool drafts) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(prefs.Where(p => IsDraft(p.Key) == drafts).ToDictionary()));

    /// <summary>Puts the preferences into the page, so the UI has them before its first paint.
    /// The default JSON encoder escapes "&lt;", so no value can close the script element.</summary>
    public string InjectInto(string page) => page.Replace(Placeholder, $"id=\"pg-prefs\">{JsonSerializer.Serialize(Load())}</script>");

    static Dictionary<string, JsonElement> Read()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(FilePath)) ?? []; }
        catch (Exception e) when (e is JsonException or FileNotFoundException) { return []; }
    }
}
