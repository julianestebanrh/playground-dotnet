using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

public class SdkInstallTests
{
    [Fact]
    public void Windows_install_forces_the_zip_archive_and_keeps_the_download_where_it_can_be_measured()
    {
        var cmd = SdkService.BuildInstallCommand(windows: true, "install.ps1", "root", "11.0", preview: false, "archive.tmp");

        // For .NET 11+ the script would otherwise switch to tar.gz and extract it with whatever `tar` is on PATH.
        Assert.Equal("1", cmd.Env["DOTNET_INSTALL_SKIP_TAR"]);
        Assert.Equal("archive.tmp", cmd.Args[cmd.Args.IndexOf("-ZipPath") + 1]);
        Assert.Equal("11.0", cmd.Args[cmd.Args.IndexOf("-Channel") + 1]);
        Assert.DoesNotContain("-Quality", cmd.Args);
    }

    [Fact]
    public void Unix_install_passes_version_quality_and_download_path()
    {
        var cmd = SdkService.BuildInstallCommand(windows: false, "install.sh", "root", "10.0", preview: true, "archive.tmp");

        Assert.Equal("/bin/bash", cmd.Exe);
        Assert.Equal("archive.tmp", cmd.Args[cmd.Args.IndexOf("--zip-path") + 1]);
        Assert.Equal("preview", cmd.Args[cmd.Args.IndexOf("--quality") + 1]);
        Assert.Empty(cmd.Env);
    }

    [Fact]
    public void Channel_list_keeps_recent_out_of_support_releases_so_they_can_still_be_installed()
    {
        const string json = """
            {"releases-index":[
              {"channel-version":"11.0","latest-sdk":"11.0.101","support-phase":"active","release-type":"sts"},
              {"channel-version":"8.0","latest-sdk":"8.0.428","support-phase":"eol","release-type":"lts"},
              {"channel-version":"6.0","latest-sdk":"6.0.428","support-phase":"eol","release-type":"lts"},
              {"channel-version":"5.0","latest-sdk":"5.0.408","support-phase":"eol","release-type":"sts"}
            ]}
            """;

        var channels = SdkService.ParseChannels(json);

        Assert.Equal(["11.0", "8.0", "6.0"], channels.Select(c => c.Channel));
        Assert.Equal("eol", channels[1].Support);
    }

    [Fact]
    public async Task Install_reports_download_progress_and_removes_the_temporary_archive()
    {
        if (OperatingSystem.IsWindows()) return; // the fake installer below is a bash script
        // Stands in for dotnet-install.sh: a fresh file is used as-is, so nothing is downloaded.
        File.WriteAllText(Paths.InstallScript, """
            while [ $# -gt 0 ]; do [ "$1" = "--zip-path" ] && zip="$2"; [ "$1" = "--dry-run" ] && exit 0; shift; done
            echo "downloading"
            head -c 4096 /dev/zero > "$zip"
            sleep 1.5
            echo "Extracting archive from somewhere"
            """);
        var events = new List<InstallProgress>();
        try
        {
            var result = await new SdkService().InstallAsync("10.0", false, _ => { }, p => { lock (events) events.Add(p); }, CancellationToken.None);

            Assert.True(result.Ok);
            Assert.False(result.UpToDate);
            Assert.Equal("preparing", events[0].Phase);
            Assert.Contains(events, e => e is { Phase: "downloading", Bytes: 4096 });
            Assert.Equal("extracting", events[^1].Phase);
            Assert.Empty(Directory.GetFiles(Paths.Data, "sdk-download-*"));
        }
        finally { File.Delete(Paths.InstallScript); }
    }

    [Fact]
    public async Task Install_says_when_the_latest_version_is_already_there()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Paths.InstallScript, "echo \"dotnet-install: .NET Core SDK with version '10.0.101' is already installed.\"\n");
        try
        {
            var result = await new SdkService().InstallAsync("10.0", false, _ => { }, _ => { }, CancellationToken.None);

            Assert.True(result.Ok);
            Assert.True(result.UpToDate);
        }
        finally { File.Delete(Paths.InstallScript); }
    }
}
