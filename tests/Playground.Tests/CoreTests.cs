using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

public class PathsTests
{
    static readonly string Root = Path.Combine(Path.GetTempPath(), "pg-tests-root");

    [Theory]
    [InlineData("Program.cs")]
    [InlineData("sub/dir/file.cs")]
    [InlineData("sub\\dir\\file.cs")]
    public void Inside_resolves_paths_under_the_root(string rel)
    {
        var full = Paths.Inside(Root, rel);
        Assert.StartsWith(Path.GetFullPath(Root), full);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("a/../../outside.txt")]
    [InlineData("..\\outside.txt")]
    [InlineData("/etc/passwd")]
    public void Inside_rejects_traversal(string rel)
    {
        var ex = Assert.Throws<ApiException>(() => Paths.Inside(Root, rel));
        Assert.Equal(400, ex.Status);
    }

    [Fact]
    public void Inside_rejects_sibling_folder_with_same_prefix()
    {
        // "<root>-evil" starts with "<root>" as a string but is not inside it.
        Assert.Throws<ApiException>(() => Paths.Inside(Root, "../pg-tests-root-evil/x.cs"));
    }
}

public class SymlinkTests
{
    [Fact]
    public void Inside_rejects_paths_through_a_symlink()
    {
        if (OperatingSystem.IsWindows()) return; // creating symlinks needs elevated rights there
        var root = Directory.CreateTempSubdirectory("pg-link-").FullName;
        var outside = Directory.CreateTempSubdirectory("pg-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "s");
            Directory.CreateSymbolicLink(Path.Combine(root, "link"), outside);
            File.CreateSymbolicLink(Path.Combine(root, "file-link"), Path.Combine(outside, "secret.txt"));
            Assert.Throws<ApiException>(() => Paths.Inside(root, "link/secret.txt"));
            Assert.Throws<ApiException>(() => Paths.Inside(root, "file-link"));
            File.WriteAllText(Path.Combine(root, "plain.txt"), "ok");
            Assert.EndsWith("plain.txt", Paths.Inside(root, "plain.txt"));
        }
        finally { Directory.Delete(root, true); Directory.Delete(outside, true); }
    }
}

public class LineSplitterTests
{
    [Fact]
    public void Reassembles_lines_split_across_chunks()
    {
        var lines = new List<string>();
        var s = new LineSplitter(lines.Add);
        s.Append("hel"); s.Append("lo\nwor"); s.Append("ld\n\nlast");
        Assert.Equal(["hello", "world", ""], lines);
        s.Flush();
        Assert.Equal("last", lines[^1]);
    }
}
