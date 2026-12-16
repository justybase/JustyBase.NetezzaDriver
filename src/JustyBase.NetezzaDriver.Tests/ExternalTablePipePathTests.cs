using System.IO.Pipes;
using System.Text;

namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// External-table path safety: device paths other than a simple Windows named
/// pipe are refused, and ordinary files require LocalDataDir.
/// </summary>
public sealed class ExternalTablePipePathTests
{
    [Fact]
    public void DevicePaths_AreRecognized()
    {
        Assert.True(NzConnection.IsDevicePath(@"\\.\pipe\JDE_probe"));
        Assert.True(NzConnection.IsDevicePath(@"\\.\COM1"));
        Assert.True(NzConnection.IsDevicePath(@"\\?\C:\data\file.csv"));
        Assert.True(NzConnection.IsDevicePath("//./C:/data/file.csv"));
        Assert.True(NzConnection.IsDevicePath("//?/C:/data/file.csv"));
        Assert.False(NzConnection.IsDevicePath(@"C:\data\file.csv"));
        Assert.False(NzConnection.IsDevicePath(@"\\server\share\file.csv"));
    }

    [Fact]
    public void NamedPipes_OnlyAcceptASimpleWindowsPipeName()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.True(NzConnection.IsNamedPipePath(@"\\.\pipe\JDE_probe"));
            Assert.True(NzConnection.IsNamedPipePath(@"\\.\PIPE\JDE_probe"));
        }
        else
        {
            Assert.False(NzConnection.IsNamedPipePath(@"\\.\pipe\JDE_probe"));
        }

        Assert.False(NzConnection.IsNamedPipePath(@"\\.\COM1"));
        Assert.False(NzConnection.IsNamedPipePath(@"\\.\pipe\"));
        Assert.False(NzConnection.IsNamedPipePath(@"\\.\pipe\name\child"));
        Assert.False(NzConnection.IsNamedPipePath(@"\\.\pipe\name/child"));
        Assert.False(NzConnection.IsNamedPipePath(@"\\.\pipe\..\x"));
        Assert.False(NzConnection.IsNamedPipePath(@"\\.\pipe\name:stream"));
        Assert.False(NzConnection.IsNamedPipePath("//./pipe/name"));
        Assert.False(NzConnection.IsNamedPipePath(@"\\?\pipe\name"));
    }

    [Fact]
    public void DevicePaths_OtherThanWindowsNamedPipes_AreRefused()
    {
        using var connection = new NzConnection();
        string[] refused =
        [
            @"\\.\C:\Windows\win.ini",
            @"\\.\COM1",
            @"\\?\C:\Windows\win.ini",
            "//./C:/Windows/win.ini",
            "//?/C:/Windows/win.ini",
            @"\\.\pipe\name\child",
            @"\\.\pipe\..\escape",
            @"\\.\pipe\name:stream",
        ];

        foreach (string path in refused)
        {
            var error = Assert.Throws<NetezzaException>(() => connection.ResolveLocalFilePath(path));
            Assert.Contains("device paths are not allowed", error.Message, StringComparison.OrdinalIgnoreCase);
        }

        if (!OperatingSystem.IsWindows())
        {
            var crossPlatform = Assert.Throws<NetezzaException>(
                () => connection.ResolveLocalFilePath(@"\\.\pipe\JDE_probe"));
            Assert.Contains("device paths are not allowed", crossPlatform.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void RegularFiles_AreRefusedWithoutLocalDataDir()
    {
        using var connection = new NzConnection();
        string path = Path.Combine(Path.GetTempPath(), "nz-no-root.dat");

        var error = Assert.Throws<NetezzaException>(() => connection.ResolveLocalFilePath(path));
        Assert.Contains("LocalDataDir is not configured", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveLocalFilePath_LeavesPipePathUntouchedOnWindows()
    {
        using var connection = new NzConnection();
        const string pipePath = @"\\.\pipe\JDE_resolve_probe";

        if (OperatingSystem.IsWindows())
            Assert.Equal(pipePath, connection.ResolveLocalFilePath(pipePath));
        else
            Assert.Throws<NetezzaException>(() => connection.ResolveLocalFilePath(pipePath));
    }

    [Fact]
    public void ResolveLocalFilePath_LeavesPipePathUntouchedWithLocalDataDirOnWindows()
    {
        using var connection = new NzConnection(
            $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar)}");
        const string pipePath = @"\\.\pipe\JDE_resolve_probe_with_root";

        // A pipe is not "outside" a file root; the containment check only
        // applies to real file-system paths.
        if (OperatingSystem.IsWindows())
            Assert.Equal(pipePath, connection.ResolveLocalFilePath(pipePath));
        else
            Assert.Throws<NetezzaException>(() => connection.ResolveLocalFilePath(pipePath));
    }

    [Fact]
    public void RegularFileInLocalDataDir_IsAccepted()
    {
        string root = NewTempDir();
        try
        {
            using var connection = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={root}");
            string file = Path.Combine(root, "file.dat");
            Assert.Equal(Path.GetFullPath(file), connection.ResolveLocalFilePath(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PrefixSiblingOutsideLocalDataDir_IsRefused()
    {
        string parent = NewTempDir();
        string root = Path.Combine(parent, "root");
        string sibling = Path.Combine(parent, "root-sibling");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(sibling);
        try
        {
            using var connection = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={root}");

            Assert.Throws<NetezzaException>(
                () => connection.ResolveLocalFilePath(Path.Combine(sibling, "file.dat")));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public void SymlinkedAncestorBelowLocalDataDir_IsRefused()
    {
        string parent = NewTempDir();
        string root = Path.Combine(parent, "root");
        string outside = Path.Combine(parent, "outside");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string link = Path.Combine(root, "linked");
        try
        {
            if (!TryCreateDirectoryLink(link, outside))
                return;

            using var connection = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={root}");

            var error = Assert.Throws<NetezzaException>(
                () => connection.ResolveLocalFilePath(Path.Combine(link, "file.dat")));
            Assert.Contains("symbolic link or reparse point", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public void LocalDataDirRootItselfBeingALink_IsNotRejected()
    {
        string parent = NewTempDir();
        string target = Path.Combine(parent, "target");
        string linkRoot = Path.Combine(parent, "root-link");
        Directory.CreateDirectory(target);
        try
        {
            if (!TryCreateDirectoryLink(linkRoot, target))
                return;

            using var connection = new NzConnection(
                $"Host=127.0.0.1;Database=JUST_DATA;User=u;Password=p;LocalDataDir={linkRoot}");

            string file = Path.Combine(linkRoot, "file.dat");
            Assert.Equal(Path.GetFullPath(file), connection.ResolveLocalFilePath(file));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public void IsLinkOrReparsePoint_IsFalseForRegularAndMissingFiles()
    {
        string root = NewTempDir();
        try
        {
            string file = Path.Combine(root, "regular.dat");
            File.WriteAllText(file, "x");

            Assert.False(NzConnection.IsLinkOrReparsePoint(file));
            Assert.False(NzConnection.IsLinkOrReparsePoint(Path.Combine(root, "missing.dat")));
            Assert.True(NzConnection.IsLinkOrReparsePoint(@"\\.\C:\Windows\win.ini"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string NewTempDir()
    {
        string dir = Path.Combine(
            Path.GetTempPath(),
            "nz-external-path-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception)
        {
            // Fall through to a junction on Windows, which does not need the
            // symlink privilege.
        }

        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process is null)
                return false;
            process.WaitForExit(10_000);
            return process.HasExited && process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    [Fact]
    public async Task IsLinkOrReparsePoint_DoesNotConsumePipeInstance()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string pipeName = "JDE_link_probe_" + Guid.NewGuid().ToString("N")[..8];
        string pipePath = @"\\.\pipe\" + pipeName;

        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            await using (var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true))
            {
                await writer.WriteAsync("row");
                await writer.FlushAsync();
            }

            // Close the server so the client's ReadToEnd sees EOF.
            server.Dispose();
        });

        // The probe used to open (and leak) the only pipe instance here.
        Assert.False(NzConnection.IsLinkOrReparsePoint(pipePath));

        using var client = new FileStream(pipePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: false);
        using var reader = new StreamReader(client, Encoding.UTF8);
        Assert.Equal("row", await reader.ReadToEndAsync());

        await serverTask;
    }
}
