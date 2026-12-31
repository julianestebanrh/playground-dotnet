using Playground.App.Core;
using Xunit;

namespace Playground.Tests;

/// <summary>Runs a copy of scripts/install-hooks.sh in a temporary repository.</summary>
public class InstallHooksTests
{
    static readonly string[] Names = ["pre-commit", "pre-push"];

    [UnixFact("needs bash")]
    public async Task Both_hooks_are_installed_and_one_of_your_own_is_left_alone()
    {
        var root = Directory.CreateTempSubdirectory("install-hooks-").FullName;
        try
        {
            foreach (var parts in new[] { new[] { "scripts", "install-hooks.sh" }, [".githooks", "pre-commit"], [".githooks", "pre-push"] })
            {
                var copy = Path.Combine([root, .. parts]);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(BuildScriptTests.RepositoryFile(parts), copy);
            }
            var (init, initOutput) = await Proc.Capture("git", ["init", "-q", root], env: NoGit());
            Assert.True(init == 0, initOutput);
            var hooks = Path.Combine(root, ".git", "hooks");

            // A first install, and again over what it installed.
            for (var run = 0; run < 2; run++)
            {
                var (code, output) = await Install(root);

                Assert.True(code == 0, output);
                foreach (var name in Names)
                {
                    Assert.Equal(Source(root, name), File.ReadAllText(Path.Combine(hooks, name)));
                    Assert.True(IsExecutable(Path.Combine(hooks, name)), name);
                }
            }

            const string own = "#!/bin/sh\necho mine\n";
            File.WriteAllText(Path.Combine(hooks, "pre-commit"), own);
            File.Delete(Path.Combine(hooks, "pre-push"));

            var (refused, said) = await Install(root);

            Assert.Equal(1, refused);
            Assert.Contains("pre-commit already exists and was not installed by this script", said);
            Assert.Equal(own, File.ReadAllText(Path.Combine(hooks, "pre-commit")));
            Assert.Equal(Source(root, "pre-push"), File.ReadAllText(Path.Combine(hooks, "pre-push")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static Task<(int Code, string Output)> Install(string root) =>
        Proc.Capture("/bin/bash", [Path.Combine(root, "scripts", "install-hooks.sh")], env: NoGit());

    // A git hook runs the suite with GIT_DIR set (from a linked worktree): git would then act on the real repository.
    static Dictionary<string, string?> NoGit() => Environment.GetEnvironmentVariables().Keys.Cast<string>()
        .Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToDictionary(k => k, _ => (string?)null);

    static string Source(string root, string name) => File.ReadAllText(Path.Combine(root, ".githooks", name));

    static bool IsExecutable(string path) => !OperatingSystem.IsWindows() && File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute);
}
