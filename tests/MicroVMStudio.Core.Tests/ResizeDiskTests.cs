using System.Diagnostics;
using MicroVMStudio.Helper.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Mvm.Helper.V1;
using Xunit;

namespace MicroVMStudio.Core.Tests;

/// The helper's ResizeDiskImage against real ext4 images in a temp BaseDir.
public sealed class ResizeDiskTests : IDisposable
{
    private const long GiB = 1024L * 1024L * 1024L;
    private readonly DirectoryInfo _base = Directory.CreateTempSubdirectory("mvm-resize-");
    private readonly string _disks;
    private readonly DiskOperations _ops;

    public ResizeDiskTests()
    {
        _disks = Path.Combine(_base.FullName, "disks");
        Directory.CreateDirectory(_disks);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Studio:BaseDir"] = _base.FullName })
            .Build();
        _ops = new DiskOperations(new Shell(NullLogger<Shell>.Instance), config, NullLogger<DiskOperations>.Instance);
    }

    public void Dispose() => _base.Delete(recursive: true);

    private string NewDisk(string name, int gib)
    {
        var path = Path.Combine(_disks, name);
        Run("/usr/bin/truncate", "-s", $"{gib}G", path);
        Run("/usr/sbin/mkfs.ext4", "-q", "-F", path);
        return path;
    }

    private static string Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private static int ExitCode(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }

    private static long BlockCount(string path) =>
        long.Parse(Run("/usr/sbin/dumpe2fs", "-h", path).Split('\n')
            .First(l => l.StartsWith("Block count:")).Split(':')[1].Trim());

    private Task<ResizeDiskImageResponse> Resize(string path, int gib) =>
        _ops.ResizeDiskImageAsync(new ResizeDiskImageRequest { DiskId = "d", PathOnHost = path, NewSizeGib = gib }, default);

    [Fact]
    public async Task Grows_file_and_filesystem_and_keeps_data()
    {
        var path = NewDisk("vm.img", 1);
        var marker = Path.Combine(_base.FullName, "marker.txt");
        File.WriteAllText(marker, "still here");
        Run("/usr/sbin/debugfs", "-w", "-R", $"write {marker} marker.txt", path);
        var blocksBefore = BlockCount(path);

        var result = await Resize(path, 2);

        Assert.Equal(2 * GiB, result.SizeBytes);
        Assert.Equal(2 * GiB, new FileInfo(path).Length);
        Assert.Equal(blocksBefore * 2, BlockCount(path));
        Assert.Contains("still here", Run("/usr/sbin/debugfs", "-R", "cat marker.txt", path));
        Assert.Equal(0, ExitCode("/usr/sbin/e2fsck", "-n", "-f", path));   // 0 = no errors
    }

    [Fact]
    public async Task Same_size_is_a_no_op()
    {
        var path = NewDisk("vm.img", 1);
        Assert.Equal(GiB, (await Resize(path, 1)).SizeBytes);
    }

    [Fact]
    public async Task Shrinking_is_refused()
    {
        var path = NewDisk("vm.img", 2);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Resize(path, 1));
        Assert.Contains("only grow", ex.Message);
        Assert.Equal(2 * GiB, new FileInfo(path).Length);
    }

    [Fact]
    public async Task Path_outside_the_disks_directory_is_refused()
    {
        var outside = Path.Combine(_base.FullName, "elsewhere.img");
        File.WriteAllText(outside, "");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Resize(outside, 2));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Resize(Path.Combine(_disks, "..", "elsewhere.img"), 2));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Resize(Path.Combine(_disks, "notadisk.txt"), 2));
    }

    [Fact]
    public async Task Symlink_is_refused()
    {
        var target = Path.Combine(_base.FullName, "target.img");
        File.WriteAllText(target, "");
        var link = Path.Combine(_disks, "link.img");
        File.CreateSymbolicLink(link, target);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Resize(link, 2));
        Assert.Equal(0, new FileInfo(target).Length);
    }

    [Fact]
    public async Task Missing_file_is_reported()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Resize(Path.Combine(_disks, "none.img"), 2));
        Assert.Contains("next boot", ex.Message);
    }

    // ── delete: same path rules ──

    private Task Delete(string path) =>
        _ops.DeleteDiskImageAsync(new DeleteDiskImageRequest { DiskId = "d", PathOnHost = path }, default);

    [Fact]
    public async Task Delete_removes_a_disk_file()
    {
        var path = NewDisk("old.img", 1);
        await Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Delete_refuses_paths_outside_the_disks_directory_and_symlinks()
    {
        var outside = Path.Combine(_base.FullName, "precious.img");
        File.WriteAllText(outside, "keep me");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Delete(outside));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Delete(Path.Combine(_disks, "..", "precious.img")));

        var link = Path.Combine(_disks, "link.img");
        File.CreateSymbolicLink(link, outside);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Delete(link));

        Assert.Equal("keep me", File.ReadAllText(outside));
    }
}
