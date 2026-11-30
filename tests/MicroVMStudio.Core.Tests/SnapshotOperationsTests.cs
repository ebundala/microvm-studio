using System.Diagnostics;
using MicroVMStudio.Helper.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Mvm.Helper.V1;
using Xunit;

namespace MicroVMStudio.Core.Tests;

/// The helper's snapshot copies against real ext4 images in a temp BaseDir.
public sealed class SnapshotOperationsTests : IDisposable
{
    private readonly DirectoryInfo _base = Directory.CreateTempSubdirectory("mvm-snap-");
    private readonly string _disks;
    private readonly string _snaps;
    private readonly SnapshotOperations _ops;

    public SnapshotOperationsTests()
    {
        _disks = Path.Combine(_base.FullName, "disks");
        _snaps = Path.Combine(_base.FullName, "snapshots");
        Directory.CreateDirectory(_disks);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Studio:BaseDir"] = _base.FullName })
            .Build();
        _ops = new SnapshotOperations(new Shell(NullLogger<Shell>.Instance), config, NullLogger<SnapshotOperations>.Instance);
    }

    public void Dispose() => _base.Delete(recursive: true);

    private static string Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private string Disk(string text)
    {
        var path = Path.Combine(_disks, "vm.img");
        Run("/usr/bin/truncate", "-s", "2G", path);
        Run("/usr/sbin/mkfs.ext4", "-q", "-F", path);
        WriteFile(path, text);
        return path;
    }

    private void WriteFile(string disk, string text)
    {
        var src = Path.Combine(_base.FullName, "note.txt");
        File.WriteAllText(src, text);
        Run("/usr/sbin/debugfs", "-w", "-R", "rm note.txt", disk);
        Run("/usr/sbin/debugfs", "-w", "-R", $"write {src} note.txt", disk);
    }

    private static string ReadFile(string disk) => Run("/usr/sbin/debugfs", "-R", "cat note.txt", disk);

    private DiskSnapshotRequest Req(string disk, string snap) =>
        new() { TraceId = "t", DiskPath = disk, SnapshotPath = Path.Combine(_snaps, snap) };

    [Fact]
    public async Task Snapshot_then_restore_brings_the_old_contents_back()
    {
        var disk = Disk("version one");
        var taken = await _ops.CreateAsync(Req(disk, "s1.img"), default);

        Assert.Equal(2L << 30, taken.SizeBytes);
        Assert.True(taken.UsedBytes < 200L << 20, $"copy should stay sparse, used {taken.UsedBytes}");

        WriteFile(disk, "version two");
        Assert.Contains("version two", ReadFile(disk));

        await _ops.RestoreAsync(Req(disk, "s1.img"), default);
        Assert.Contains("version one", ReadFile(disk));
        Assert.DoesNotContain("version two", ReadFile(disk));
        Assert.Empty(Directory.GetFiles(_disks, "*.partial"));
        Assert.Empty(Directory.GetFiles(_snaps, "*.partial"));
    }

    [Fact]
    public async Task Restore_works_when_the_disk_file_is_gone()
    {
        var disk = Disk("kept");
        await _ops.CreateAsync(Req(disk, "s1.img"), default);
        File.Delete(disk);
        await _ops.RestoreAsync(Req(disk, "s1.img"), default);
        Assert.Contains("kept", ReadFile(disk));
    }

    [Fact]
    public async Task Existing_snapshot_is_not_overwritten()
    {
        var disk = Disk("a");
        await _ops.CreateAsync(Req(disk, "s1.img"), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _ops.CreateAsync(Req(disk, "s1.img"), default));
    }

    [Fact]
    public async Task Delete_removes_the_snapshot()
    {
        var disk = Disk("a");
        await _ops.CreateAsync(Req(disk, "s1.img"), default);
        await _ops.DeleteAsync(new DeleteDiskSnapshotRequest { SnapshotPath = Path.Combine(_snaps, "s1.img") }, default);
        Assert.False(File.Exists(Path.Combine(_snaps, "s1.img")));
    }

    [Fact]
    public async Task Paths_outside_their_directories_and_symlinks_are_refused()
    {
        var disk = Disk("a");
        var outside = Path.Combine(_base.FullName, "precious.img");
        File.WriteAllText(outside, "keep me");

        // snapshot written outside the snapshots directory
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _ops.CreateAsync(
            new DiskSnapshotRequest { DiskPath = disk, SnapshotPath = outside }, default));
        // "disk" outside the disks directory, as a source or a restore target
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _ops.CreateAsync(
            new DiskSnapshotRequest { DiskPath = outside, SnapshotPath = Path.Combine(_snaps, "x.img") }, default));
        await _ops.CreateAsync(Req(disk, "s1.img"), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _ops.RestoreAsync(
            new DiskSnapshotRequest { DiskPath = outside, SnapshotPath = Path.Combine(_snaps, "s1.img") }, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _ops.DeleteAsync(
            new DeleteDiskSnapshotRequest { SnapshotPath = Path.Combine(_snaps, "..", "precious.img") }, default));

        var link = Path.Combine(_snaps, "link.img");
        File.CreateSymbolicLink(link, outside);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _ops.DeleteAsync(
            new DeleteDiskSnapshotRequest { SnapshotPath = link }, default));

        Assert.Equal("keep me", File.ReadAllText(outside));
    }
}
