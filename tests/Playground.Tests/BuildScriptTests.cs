using Playground.App.Core;
using Xunit;

namespace Playground.Tests;

/// <summary>Runs a copy of scripts/build-mac.sh in a temporary tree, with stand-ins for every tool it calls.</summary>
public class BuildScriptTests
{
    [UnixFact("needs bash")]
    public async Task A_disk_image_gets_three_attempts_and_a_lasting_failure_fails_the_build()
    {
        var root = Directory.CreateTempSubdirectory("build-mac-").FullName;
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            var assets = Directory.CreateDirectory(Path.Combine(root, "src", "Playground.App", "Assets")).FullName;
            File.WriteAllText(Path.Combine(assets, "icon.icns"), "");
            var script = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "scripts")).FullName, "build-mac.sh");
            File.Copy(RepositoryFile("scripts", "build-mac.sh"), script);

            Stub(bin, "dotnet", "while [ \"$1\" != -o ]; do shift; done; : > \"$2/PlaygroundDotNet\"");
            // Fails the first FAILS calls.
            Stub(bin, "hdiutil", "echo x >> \"$CALLS\"; [ $(($(wc -l < \"$CALLS\"))) -gt \"$FAILS\" ]");
            foreach (var name in new[] { "codesign", "ditto", "sleep" }) Stub(bin, name, "");

            foreach (var (failures, code, calls) in new[] { (0, 0, 1), (2, 0, 3), (3, 1, 3) })
            {
                var log = Path.Combine(root, $"calls-{failures}");
                var env = new Dictionary<string, string?> { ["PATH"] = $"{bin}:/usr/bin:/bin", ["CALLS"] = log, ["FAILS"] = $"{failures}" };

                var (exit, output) = await Proc.Capture("/bin/bash", [script, "osx-arm64"], env: env);

                Assert.True(exit == code, $"{failures} failures: exit {exit}\n{output}");
                Assert.Equal(calls, File.ReadAllLines(log).Length);
                Assert.Equal(code == 0, output.Contains('✔'));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static void Stub(string folder, string name, string body)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, $"#!/bin/sh\n{body}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    internal static string RepositoryFile(params string[] parts)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine([folder.FullName, .. parts]);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }
}
