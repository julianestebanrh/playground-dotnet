using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>Adding a package restores for real, so that a version that cannot be had never stays in the project.</summary>
[Collection("dotnet root")] // restores for real, so it must not see the fake runtime of the uninstall tests
public sealed class AddPackageTests : IDisposable
{
    const string Id = "Humanizer.Core";

    readonly SdkService sdks = new();
    readonly ProjectService projects;
    readonly List<string> created = [];

    public AddPackageTests() => projects = new ProjectService(sdks, new NuGetService());

    public void Dispose() { foreach (var name in created) projects.Delete(name); }

    async Task<(string Name, string File)> New(string template)
    {
        var sdk = sdks.Installed().First(s => s.Major >= 10);
        var name = (await projects.CreateAsync("pkg-" + Guid.NewGuid().ToString("N")[..6], template, sdk.Version, CancellationToken.None)).Name;
        created.Add(name);
        return (name, ProjectService.BuildFile(projects.Dir(name)));
    }

    Task<AddedPackage> Add(string name, string version, CancellationToken ct = default) => projects.AddPackageAsync(name, Id, version, ct);

    [Theory]
    [InlineData("hello")]
    [InlineData("single")]
    public async Task A_package_that_restores_is_added(string template)
    {
        var (name, file) = await New(template);
        var added = await Add(name, "2.14.1");
        Assert.Equal((Id, "2.14.1"), (added.Id, added.Version));
        Assert.Contains(new PackageRef(Id, "2.14.1"), added.Packages);
        Assert.Contains("2.14.1", File.ReadAllText(file));
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("single")]
    public async Task A_version_above_every_published_one_is_refused_and_the_project_is_left_as_it_was(string template)
    {
        var (name, file) = await New(template);
        var before = File.ReadAllText(file);
        var ex = await Assert.ThrowsAsync<ApiException>(() => Add(name, "999.0.0"));
        Assert.Equal(422, ex.Status);
        Assert.StartsWith("Restore failed: ", ex.Message);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public async Task Giving_up_while_the_restore_runs_leaves_the_project_as_it_was()
    {
        var (name, file) = await New("hello");
        var before = File.ReadAllText(file);
        using var gone = new CancellationTokenSource(); // the request of a client that goes away
        projects.BeforeRestore = gone.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Add(name, "999.0.0", gone.Token));
        Assert.Equal(before, File.ReadAllText(file));
    }

    /// <summary>Runs the action once, while the next add is between writing its reference and restoring it.</summary>
    void WhileRestoring(Action action)
    {
        var done = false;
        projects.BeforeRestore = () =>
        {
            if (done) return;
            done = true;
            action();
        };
    }

    [Theory]
    [InlineData("0.0.1-nope")]
    [InlineData("999.0.0")]
    public async Task A_refused_add_does_not_take_one_made_meanwhile_with_it(string refusedVersion)
    {
        var (name, _) = await New("hello");
        Task<AddedPackage>? other = null;
        WhileRestoring(() => other = projects.AddPackageAsync(name, "Newtonsoft.Json", "13.0.3", CancellationToken.None));
        await Assert.ThrowsAsync<ApiException>(() => Add(name, refusedVersion));
        await other!;
        Assert.Equal([new PackageRef("Newtonsoft.Json", "13.0.3")], projects.Packages(name));
    }

    [Theory]
    [InlineData("hello", null)]
    [InlineData("hello", "2.14.1")]
    [InlineData("single", null)]
    [InlineData("single", "2.14.1")]
    public async Task Undoing_a_refused_add_keeps_what_was_edited_meanwhile(string template, string? had)
    {
        var (name, file) = await New(template);
        // Ids are not case sensitive, and the reference keeps the casing it was written with.
        if (had is not null) await projects.AddPackageAsync(name, Id.ToLowerInvariant(), had, CancellationToken.None);
        var edit = template == "single" ? "// typed while restoring" : "<!-- typed while restoring -->";
        WhileRestoring(() => File.AppendAllText(file, edit + "\n"));
        await Assert.ThrowsAsync<ApiException>(() => Add(name, "999.0.0"));
        Assert.Contains(edit, File.ReadAllText(file));
        Assert.Equal(had is null ? [] : [had], projects.Packages(name).Select(p => p.Version));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Changing_packages_keeps_the_format_of_the_project_file(string newline)
    {
        var (name, file) = await New("hello");
        File.WriteAllText(file, File.ReadAllText(file).ReplaceLineEndings(newline)); // no BOM, no XML declaration

        void AssertSameFormat()
        {
            var text = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)); // keeps a BOM as a character
            Assert.StartsWith("<Project", text);
            Assert.EndsWith("</Project>" + newline, text);
            Assert.Equal(text.ReplaceLineEndings(newline), text);
        }

        projects.SetPackage(name, Id, "2.14.1");
        AssertSameFormat();
        projects.RemovePackage(name, Id);
        AssertSameFormat();
        projects.UpdateSettings(name, new ProjectService.SettingsPatch(projects.Get(name).Sdk, "Debug", null, null));
        AssertSameFormat();
    }

    [Fact]
    public async Task A_project_file_keeps_the_BOM_and_the_declaration_it_had()
    {
        var (name, file) = await New("hello");
        File.WriteAllText(file, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + File.ReadAllText(file), new System.Text.UTF8Encoding(true));
        projects.SetPackage(name, Id, "2.14.1");
        var bytes = File.ReadAllBytes(file);
        Assert.True(bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble));
        Assert.StartsWith("<?xml", System.Text.Encoding.UTF8.GetString(bytes.AsSpan(3)));
    }

    [UnixFact("a file that is open there cannot always be renamed over")]
    public async Task Changing_packages_replaces_the_project_file_and_never_writes_over_it()
    {
        var (name, file) = await New("hello");
        var before = File.ReadAllText(file);
        using var old = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

        projects.SetPackage(name, Id, "2.14.1");

        Assert.Equal(before, old.ReadToEnd()); // what was there stays whole until the new file takes its place
        Assert.Contains(Id, File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(projects.Dir(name), "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_write_cut_short_leaves_the_project_file_whole()
    {
        var (name, file) = await New("hello");
        var before = File.ReadAllText(file);
        var written = "";

        Assert.Throws<IOException>(() => ProjectService.Replace(file, copy =>
        {
            written = copy;
            File.WriteAllText(copy, "<Proj");
            throw new IOException("The disk is full.");
        }));

        Assert.Equal(before, File.ReadAllText(file));
        Assert.False(File.Exists(written));
        // Out of sight of the file list, export and duplicate, which all skip .pg/.
        Assert.Equal(Path.Combine(projects.Dir(name), ".pg"), Path.GetDirectoryName(written));
    }

    [UnixFact("it has folder modes of its own")]
    public async Task A_project_folder_that_refuses_a_rename_is_still_changed()
    {
        if (OperatingSystem.IsWindows()) return; // the attribute already skips it; this is for the platform analyzer
        var (name, file) = await New("hello");
        var dir = projects.Dir(name);
        var pg = Path.Combine(dir, ".pg"); // where the copy of the file would be made
        Directory.CreateDirectory(pg);
        var (folder, kit) = (File.GetUnixFileMode(dir), File.GetUnixFileMode(pg));
        const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        try
        {
            void Changes(string version)
            {
                projects.SetPackage(name, Id, version);
                Assert.Contains(version, File.ReadAllText(file));
            }

            File.SetUnixFileMode(dir, readOnly); // the copy is made, the rename refused
            Changes("2.14.1");
            File.SetUnixFileMode(pg, readOnly); // no copy can be made
            Changes("2.13.26");
            File.SetUnixFileMode(dir, folder);
            File.SetUnixFileMode(pg, kit);
            Directory.Delete(pg, recursive: true);
            File.SetUnixFileMode(dir, readOnly); // nor the folder for it
            Changes("2.11.10");
        }
        finally
        {
            File.SetUnixFileMode(dir, folder);
            if (Directory.Exists(pg)) File.SetUnixFileMode(pg, kit);
        }
    }

    [Fact]
    public async Task A_hidden_project_file_is_still_changed_and_stays_hidden()
    {
        var (name, file) = await New("hello");
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.Hidden);
        var hidden = File.GetAttributes(file) & FileAttributes.Hidden; // Linux hides by name only

        projects.SetPackage(name, Id, "2.14.1");

        Assert.Contains("2.14.1", File.ReadAllText(file));
        Assert.Equal(hidden, File.GetAttributes(file) & FileAttributes.Hidden);
    }

    // The copy inherits the list, so it can be neither renamed nor removed.
    [MacFact("access lists are set with its chmod tool")]
    public async Task A_project_file_that_may_not_be_deleted_is_still_changed_every_time()
    {
        var (name, file) = await New("hello");
        var (set, output) = await Proc.Capture("/bin/chmod", ["+a", "everyone deny delete", file]);
        Assert.True(set == 0, output);
        try
        {
            foreach (var version in (string[])["2.14.1", "2.13.26"])
            {
                projects.SetPackage(name, Id, version);
                Assert.Contains(version, File.ReadAllText(file));
            }
        }
        finally
        {
            var pg = Path.Combine(projects.Dir(name), ".pg");
            foreach (var copy in Directory.GetFiles(pg, "*.tmp").Append(file)) await Proc.Capture("/bin/chmod", ["-N", copy]);
        }
    }

    [MacFact("extended attributes are set with its xattr tool")]
    public async Task Changing_packages_keeps_the_extended_attributes_of_the_project_file()
    {
        var (name, file) = await New("hello");
        var (set, output) = await Proc.Capture("/usr/bin/xattr", ["-w", "user.tag", "mine", file]);
        Assert.True(set == 0, output);

        projects.SetPackage(name, Id, "2.14.1");

        Assert.Equal("mine", (await Proc.Capture("/usr/bin/xattr", ["-p", "user.tag", file])).Output.Trim());
    }

    [UnixFact("it has links of its own")]
    public async Task A_relative_link_in_a_linked_project_folder_is_followed_the_way_the_system_follows_it()
    {
        var (name, file) = await New("hello");
        var dir = projects.Dir(name);
        var repo = Directory.CreateTempSubdirectory("linked-repo-").FullName;
        var real = Path.Combine(repo, "shared.xml");
        File.Move(file, real);
        Directory.Move(dir, Path.Combine(repo, "proj"));
        Directory.CreateSymbolicLink(dir, Path.Combine(repo, "proj"));
        File.CreateSymbolicLink(file, "../shared.xml");
        var unrelated = Path.Combine(Path.GetDirectoryName(dir)!, "shared.xml"); // what "../shared.xml" reads as on paper
        File.WriteAllText(unrelated, "unrelated");
        try
        {
            projects.SetPackage(name, Id, "2.14.1");

            Assert.Equal("unrelated", File.ReadAllText(unrelated));
            Assert.Contains(Id, File.ReadAllText(real));
        }
        finally
        {
            File.Delete(unrelated);
            Directory.Delete(dir); // the link only
            Directory.Move(Path.Combine(repo, "proj"), dir); // where the cleanup of the test looks for it
            Directory.Delete(repo, recursive: true);
        }
    }

    [UnixFact("it has file modes and links of its own")]
    public async Task Changing_packages_keeps_the_mode_of_the_project_file_and_a_link_to_it()
    {
        if (OperatingSystem.IsWindows()) return; // as above
        var (name, file) = await New("hello");
        var target = Path.Combine(projects.Dir(name), "linked.props");
        File.Move(file, target);
        File.CreateSymbolicLink(file, target);
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite;
        File.SetUnixFileMode(target, mode);

        projects.SetPackage(name, Id, "2.14.1");

        Assert.Equal(target, new FileInfo(file).LinkTarget);
        Assert.Contains(Id, File.ReadAllText(target));
        Assert.Equal(mode, File.GetUnixFileMode(target));
    }

    [UnixFact("it has file modes of its own")]
    public async Task A_read_only_project_file_is_refused_and_left_as_it_was()
    {
        if (OperatingSystem.IsWindows()) return; // as above
        var (name, file) = await New("hello");
        var before = File.ReadAllText(file);
        File.SetUnixFileMode(file, UnixFileMode.UserRead);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => projects.SetPackage(name, Id, "2.14.1"));
            Assert.Equal(before, File.ReadAllText(file));
        }
        finally { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Theory] // NuGet reads a version as a minimum: when it does not exist, it installs the next one up
    [InlineData("hello")]
    [InlineData("single")]
    public async Task A_version_NuGet_would_replace_with_another_is_refused(string template)
    {
        var (name, file) = await New(template);
        var before = File.ReadAllText(file);
        var ex = await Assert.ThrowsAsync<ApiException>(() => Add(name, "0.0.1-nope"));
        Assert.Equal((422, $"'{Id}' has no version '0.0.1-nope'. Pick one of its published versions."), (ex.Status, ex.Message));
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Theory] // versions that name a set rather than one release still install
    [InlineData("2.14.*")]
    [InlineData("[2.14.1,3.0.0)")]
    [InlineData("[1.0,3.0)")] // nothing was ever published as 1.0.0: a lower bound need not exist
    public async Task A_floating_version_or_a_range_is_still_accepted(string version)
    {
        var (name, file) = await New("hello");
        await Add(name, version);
        Assert.Contains(version, File.ReadAllText(file));
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("single")]
    public async Task Undoing_keeps_a_reference_that_had_no_version_without_one(string template)
    {
        var (name, file) = await New(template);
        var single = template == "single";
        var text = File.ReadAllText(file);
        File.WriteAllText(file, single
            ? $"#:package {Id}\n{text}"
            : text.Replace("</Project>", $"  <ItemGroup>\n    <PackageReference Include=\"{Id}\" />\n  </ItemGroup>\n</Project>"));
        WhileRestoring(() => File.AppendAllText(file, single ? "// typed while restoring\n" : "<!-- typed while restoring -->\n"));
        await Assert.ThrowsAsync<ApiException>(() => Add(name, "999.0.0"));
        Assert.Contains(new PackageRef(Id, ""), projects.Packages(name));
        Assert.DoesNotContain("999.0.0", File.ReadAllText(file));
    }

    [Fact] // the undo cannot read a half-typed file: the caller must still learn why the package was refused
    public async Task A_failed_undo_does_not_replace_the_reason_the_add_failed()
    {
        var (name, file) = await New("hello");
        WhileRestoring(() => File.WriteAllText(file, "<Project"));
        var ex = await Assert.ThrowsAsync<ApiException>(() => Add(name, "999.0.0"));
        Assert.Equal(422, ex.Status);
        Assert.StartsWith("Restore failed: ", ex.Message);
    }

    [Fact]
    public async Task A_UTF_16_project_file_stays_UTF_16()
    {
        var (name, file) = await New("hello");
        File.WriteAllText(file, File.ReadAllText(file).ReplaceLineEndings("\r\n"), System.Text.Encoding.Unicode);
        projects.SetPackage(name, Id, "2.14.1");
        Assert.True(File.ReadAllBytes(file).AsSpan().StartsWith(System.Text.Encoding.Unicode.Preamble));
        var text = File.ReadAllText(file);
        Assert.Equal(text.ReplaceLineEndings("\r\n"), text);
    }
}
