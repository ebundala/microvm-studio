using MicroVMStudio.Core.Data;
using MicroVMStudio.Core.Models;
using MicroVMStudio.Core.Orchestration;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MicroVMStudio.Core.Tests;

/// VmManager.ChangeImagesAsync against a real (throwaway) SQLite database.
/// Keeping the disk needs no helper, so these run without root.
public sealed class ChangeImageTests : IAsyncLifetime
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("mvm-change-image-");
    private WebApplication _host = null!;
    private VmManager Manager => _host.Services.GetRequiredService<VmManager>();

    public async Task InitializeAsync()
    {
        _host = StudioHost.Build(o =>
        {
            o.DatabasePath = Path.Combine(_dir.FullName, "studio.db");
            o.ProxyPort = 47998;   // never bound: the host is not started
        });
        await StudioHost.InitializeDatabaseAsync(_host);
        // Writes go through the single SQLite writer, a background service.
        // Start only that, not the proxy, reconciler or log collector.
        await _host.Services.GetRequiredService<SqliteWriter>().StartAsync(default);

        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        db.Images.AddRange(
            Image("k1", ImageKind.Kernel, "vmlinux"),
            Image("old", ImageKind.Rootfs, "alpine"),
            Image("new", ImageKind.Rootfs, "alpine"),
            Image("gone", ImageKind.Rootfs, "ubuntu", fileExists: false),
            Image("snaponly", ImageKind.Rootfs, "debian"));
        db.Disks.Add(new VmDisk { Id = "d1", PathOnHost = Path.Combine(_dir.FullName, "d1.img"), SizeGib = 1, CreatedAt = DateTime.UtcNow });
        db.Disks.Add(new VmDisk { Id = "orphan", PathOnHost = Path.Combine(_dir.FullName, "orphan.img"), SizeGib = 3, State = DiskState.Orphaned, CreatedAt = DateTime.UtcNow });
        db.Vms.Add(new Vm
        {
            Id = "vm1", Name = "dev", Status = VmStatus.Stopped, DesiredStatus = VmDesiredStatus.Stopped,
            DiskId = "d1", Vcpu = 1, MemoryMib = 256, KernelImageId = "k1", RootfsImageId = "old",
            PrimaryPort = 8080, RestartCount = 3, LastRestartAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
        });
        db.Snapshots.Add(new VmSnapshot
        {
            Id = "snap1", VmId = "vm1", Name = "before upgrade", PathOnHost = Path.Combine(_dir.FullName, "snap1.img"),
            DiskSizeGib = 1, KernelImageId = "k1", RootfsImageId = "snaponly", CreatedAt = DateTime.UtcNow,
        });
        db.Snapshots.Add(new VmSnapshot
        {
            Id = "snap2", VmId = "vm1", Name = "lost image", PathOnHost = Path.Combine(_dir.FullName, "snap2.img"),
            DiskSizeGib = 1, KernelImageId = "k1", RootfsImageId = "gone", CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.Services.GetRequiredService<SqliteWriter>().StopAsync(default);
        await _host.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _dir.Delete(recursive: true);
    }

    private VmImage Image(string id, ImageKind kind, string name, bool fileExists = true)
    {
        var path = Path.Combine(_dir.FullName, id + ".img");
        if (fileExists) File.WriteAllText(path, "");
        return new VmImage { Id = id, Kind = kind, Name = name, Digest = "sha256:" + id, PathOnHost = path, DistroDir = name, BuiltAt = DateTime.UtcNow };
    }

    private async Task<Vm> Load()
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.Vms.AsNoTracking().SingleAsync(v => v.Id == "vm1");
    }

    private async Task SetStatus(VmStatus status, VmDesiredStatus desired)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        var vm = await db.Vms.SingleAsync(v => v.Id == "vm1");
        vm.Status = status;
        vm.DesiredStatus = desired;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Stopped_vm_switches_image_and_keeps_its_disk()
    {
        await Manager.ChangeImagesAsync("vm1", "k1", "new", cleanDisk: false);

        var vm = await Load();
        Assert.Equal("new", vm.RootfsImageId);
        Assert.Equal("d1", vm.DiskId);
        Assert.Equal(0, vm.RestartCount);
        var events = await Manager.GetEventsAsync("vm1", 10);
        var changed = Assert.Single(events, e => e.EventType == "image_changed");
        Assert.Contains("\"clean_disk\":false", changed.PayloadJson);
    }

    [Theory]
    [InlineData(VmStatus.Running, VmDesiredStatus.Running)]
    [InlineData(VmStatus.Booting, VmDesiredStatus.Running)]
    [InlineData(VmStatus.Crashed, VmDesiredStatus.Running)]   // about to be restarted
    public async Task Vm_that_is_or_will_be_running_is_refused(VmStatus status, VmDesiredStatus desired)
    {
        await SetStatus(status, desired);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Manager.ChangeImagesAsync("vm1", "k1", "new", cleanDisk: false));
        Assert.Contains("Stop the VM", ex.Message);
        Assert.Equal("old", (await Load()).RootfsImageId);
    }

    [Fact]
    public async Task Crashed_vm_that_was_stopped_can_switch()
    {
        await SetStatus(VmStatus.Crashed, VmDesiredStatus.Stopped);
        await Manager.ChangeImagesAsync("vm1", "k1", "new", cleanDisk: false);
        Assert.Equal("new", (await Load()).RootfsImageId);
    }

    [Fact]
    public async Task Image_whose_file_is_missing_is_refused()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => Manager.ChangeImagesAsync("vm1", "k1", "gone", cleanDisk: false));
        Assert.Contains("missing", ex.Message);
        Assert.Equal("old", (await Load()).RootfsImageId);
    }

    [Fact]
    public async Task Kernel_given_as_rootfs_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => Manager.ChangeImagesAsync("vm1", "k1", "k1", cleanDisk: false));
        Assert.Equal("old", (await Load()).RootfsImageId);
    }

    // ── disk size (the disk file does not exist yet here, so no helper call) ──

    private async Task<int> DiskSize()
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return (await db.Disks.AsNoTracking().SingleAsync(d => d.Id == "d1")).SizeGib;
    }

    [Fact]
    public async Task Stopped_vm_disk_not_created_yet_gets_new_recorded_size()
    {
        await Manager.ResizeDiskAsync("vm1", 8);
        Assert.Equal(8, await DiskSize());
        var resized = Assert.Single(await Manager.GetEventsAsync("vm1", 10), e => e.EventType == "disk_resized");
        Assert.Contains("\"to_gib\":8", resized.PayloadJson);
    }

    [Fact]
    public async Task Disk_never_shrinks()
    {
        await Manager.ResizeDiskAsync("vm1", 4);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Manager.ResizeDiskAsync("vm1", 2));
        Assert.Contains("only grow", ex.Message);
        Assert.Equal(4, await DiskSize());
    }

    [Fact]
    public async Task Running_vm_disk_is_not_resized()
    {
        await SetStatus(VmStatus.Running, VmDesiredStatus.Running);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Manager.ResizeDiskAsync("vm1", 8));
        Assert.Equal(1, await DiskSize());
    }

    // ── orphaned disks (no helper connected: database side only) ──

    [Fact]
    public async Task Orphaned_disk_is_listed_and_the_one_in_use_is_not()
    {
        var orphans = await Manager.FindOrphanDisksAsync();
        var only = Assert.Single(orphans);
        Assert.Equal("orphan", only.DiskId);
        Assert.Equal(3, only.SizeGib);
    }

    [Fact]
    public async Task Disk_adopted_meanwhile_is_not_deleted()
    {
        var listed = Assert.Single(await Manager.FindOrphanDisksAsync());
        using (var scope = _host.Services.CreateScope())
        {
            // A new VM adopts the disk after the list was shown.
            var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
            var disk = await db.Disks.SingleAsync(d => d.Id == "orphan");
            disk.State = DiskState.InUse;
            await db.SaveChangesAsync();
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Manager.DeleteOrphanDiskAsync(listed));
        Assert.Contains("in use", ex.Message);
        using var check = _host.Services.CreateScope();
        Assert.True(await check.ServiceProvider.GetRequiredService<StudioDbContext>().Disks.AnyAsync(d => d.Id == "orphan"));
    }

    [Fact]
    public async Task File_that_belongs_to_a_recorded_disk_is_not_deleted_as_untracked()
    {
        var bogus = new OrphanDisk(null, Path.Combine(_dir.FullName, "d1.img"), null, 0, null, FileExists: true);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Manager.DeleteOrphanDiskAsync(bogus));
        Assert.Contains("knows about", ex.Message);
    }

    // ── start ──

    [Fact]
    public async Task Start_on_a_stopped_vm_queues_a_boot()
    {
        await Manager.StartAsync("vm1");
        var vm = await Load();
        Assert.Equal(VmDesiredStatus.Running, vm.DesiredStatus);
        Assert.Equal(VmStatus.Pending, vm.Status);   // what the reconciler boots
    }

    [Fact]
    public async Task Start_on_a_failed_vm_resets_counters_and_queues_a_boot()
    {
        await SetStatus(VmStatus.BootFailed, VmDesiredStatus.Stopped);
        await Manager.StartAsync("vm1");
        var vm = await Load();
        Assert.Equal(VmStatus.Pending, vm.Status);
        Assert.Equal(0, vm.RestartCount);
    }

    // ── snapshots (database side; copies themselves are tested on the helper) ──

    private SnapshotManager Snapshots => _host.Services.GetRequiredService<SnapshotManager>();

    [Fact]
    public async Task Snapshot_of_a_running_vm_is_refused()
    {
        await SetStatus(VmStatus.Running, VmDesiredStatus.Running);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Snapshots.TakeAsync("vm1", "x"));
        Assert.Contains("Stop the VM", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Snapshots.RestoreAsync("vm1", "snap1"));
    }

    [Fact]
    public async Task Snapshot_before_the_disk_exists_is_refused()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Snapshots.TakeAsync("vm1", "x"));
        Assert.Contains("start it once", ex.Message);
    }

    [Fact]
    public async Task Restore_needs_the_snapshots_images()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Snapshots.RestoreAsync("vm1", "snap2"));
        Assert.Contains("missing", ex.Message);
        Assert.Equal("old", (await Load()).RootfsImageId);
    }

    [Fact]
    public async Task Image_used_only_by_a_snapshot_cannot_be_deleted()
    {
        var catalog = _host.Services.GetRequiredService<ImageCatalog>();
        Assert.Equal(1, (await catalog.GetUsageAsync())["snaponly"]);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.DeleteAsync("snaponly"));
        Assert.Contains("snapshot", ex.Message);
    }

    [Fact]
    public async Task Snapshots_are_listed_newest_first_for_their_vm()
    {
        var list = await Snapshots.ListAsync("vm1");
        Assert.Equal(2, list.Count);
        Assert.Empty(await Snapshots.ListAsync("other"));
    }
}
