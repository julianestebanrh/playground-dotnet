using System.Text.Json;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

public class PreferencesTests : IDisposable
{
    static string FilePath => Path.Combine(Paths.Data, "preferences.json");

    public PreferencesTests() => File.Delete(FilePath);
    public void Dispose() => File.Delete(FilePath);

    static Dictionary<string, JsonElement> Patch(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void Preferences_survive_a_restart_and_a_patch_only_changes_its_own_keys()
    {
        new PreferencesService().Update(Patch("""{"pg.theme":"light","pg.last":"alpha","pg.tabs.alpha":{"tabs":[],"active":null}}"""));
        new PreferencesService().Update(Patch("""{"pg.last":"beta","pg.tabs.alpha":null}"""));

        var saved = new PreferencesService().Load();
        Assert.Equal("light", saved["pg.theme"].GetString());
        Assert.Equal("beta", saved["pg.last"].GetString());
        Assert.False(saved.ContainsKey("pg.tabs.alpha"));
    }

    [Fact]
    public void The_page_carries_the_saved_preferences_without_letting_them_close_the_script()
    {
        var prefs = new PreferencesService();
        prefs.Update(Patch("""{"pg.sql.x":"select '</script><script>alert(1)</script>'"}"""));

        var page = prefs.InjectInto("""<script type="application/json" id="pg-prefs">{}</script><body>""");

        const string open = """<script type="application/json" id="pg-prefs">""";
        const string close = "</script><body>";
        Assert.StartsWith(open, page);
        Assert.EndsWith(close, page);
        var json = page[open.Length..^close.Length];
        Assert.DoesNotContain("<", json);
        Assert.Equal("select '</script><script>alert(1)</script>'", Patch(json)["pg.sql.x"].GetString());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    public void A_damaged_file_reads_as_empty_and_is_replaced_on_the_next_write(string content)
    {
        File.WriteAllText(FilePath, content);
        var prefs = new PreferencesService();

        Assert.Empty(prefs.Load());
        prefs.Update(Patch("""{"pg.theme":"dark"}"""));
        Assert.Equal("dark", prefs.Load()["pg.theme"].GetString());
    }

    [Fact]
    public void Foreign_keys_and_oversized_writes_are_rejected_and_change_nothing()
    {
        var prefs = new PreferencesService();
        prefs.Update(Patch("""{"pg.theme":"light"}"""));

        Assert.Equal(400, Assert.Throws<ApiException>(() => prefs.Update(Patch("""{"other":1}"""))).Status);
        var huge = new Dictionary<string, JsonElement> { ["pg.sql.x"] = JsonSerializer.SerializeToElement(new string('a', 1 << 20)) };
        Assert.Equal(413, Assert.Throws<ApiException>(() => prefs.Update(huge)).Status);

        Assert.Equal(["pg.theme"], prefs.Load().Keys);
    }
}
