using MicroVMStudio.Core.Data;
using MicroVMStudio.Core.Helper;
using MicroVMStudio.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Mvm.Helper.V1;

namespace MicroVMStudio.Core.Orchestration;

/// <summary>
/// Disk snapshots of a VM: take one, restore it, delete it. A snapshot is a
/// copy of the VM's data disk plus the kernel and rootfs the VM used at the
/// time, so restoring brings back the VM's files and the images under them.
/// All three need the VM stopped (see VmManager.IsHalted): copying a disk a
/// running guest is writing to would capture a torn filesystem.
/// </summary>
public sealed class SnapshotManager(
    ISqliteWriter writer,
    HelperClient helper,
    IServiceScopeFactory scopes,
    IOptions<StudioOptions> options)
{
    private readonly StudioOptions _options = options.Value;

    public string SnapshotsDir => Path.Combine(_options.BaseDir, "snapshots");

    public async Task<IReadOnlyList<VmSnapshot>> ListAsync(string vmId, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.Snapshots.AsNoTracking()
            .Where(s => s.VmId == vmId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<VmSnapshot> TakeAsync(string vmId, string? name, CancellationToken ct = default)
    {
        name = string.IsNullOrWhiteSpace(name) ? $"Snapshot {DateTime.Now:yyyy-MM-dd HH:mm}" : name.Trim();
        if (name.Length > 80) throw new ArgumentException("Keep the snapshot name to 80 characters.");

        var vm = await LoadHaltedAsync(vmId, "taking a snapshot", ct);
        if (!File.Exists(vm.Disk.PathOnHost))
        {
            throw new InvalidOperationException("This VM's disk has not been created yet: start it once first.");
        }

        var id = Guid.NewGuid().ToString();
        var path = Path.Combine(SnapshotsDir, $"{id}.img");
        var copy = await helper.Client.CreateDiskSnapshotAsync(new DiskSnapshotRequest
        {
            TraceId = Trace(),
            DiskPath = vm.Disk.PathOnHost,
            SnapshotPath = path,
        }, cancellationToken: ct);

        var snapshot = new VmSnapshot
        {
            Id = id,
            VmId = vmId,
            Name = name,
            PathOnHost = path,
            DiskSizeGib = vm.Disk.SizeGib,
            UsedBytes = copy.UsedBytes,
            KernelImageId = vm.KernelImageId,
            RootfsImageId = vm.RootfsImageId,
            CreatedAt = DateTime.UtcNow,
        };

        try
        {
            await writer.WriteAsync(async (db, c) =>
            {
                db.Snapshots.Add(snapshot);
                AddEvent(db, vm, "snapshot_taken", new { snapshot = name, used_bytes = copy.UsedBytes });
                await db.SaveChangesAsync(c);
            }, ct);
        }
        catch
        {
            // No row, no file: never leave an untracked copy behind.
            await helper.Client.DeleteDiskSnapshotAsync(
                new DeleteDiskSnapshotRequest { TraceId = Trace(), SnapshotPath = path }, cancellationToken: ct);
            throw;
        }
        return snapshot;
    }

    /// <summary>
    /// Replaces the VM's disk with the snapshot's copy and points the VM back
    /// at the snapshot's kernel and rootfs. Everything written since is lost.
    /// </summary>
    public async Task RestoreAsync(string vmId, string snapshotId, CancellationToken ct = default)
    {
        var vm = await LoadHaltedAsync(vmId, "restoring a snapshot", ct);

        VmSnapshot snapshot;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
            snapshot = await db.Snapshots.AsNoTracking().FirstOrDefaultAsync(s => s.Id == snapshotId && s.VmId == vmId, ct)
                ?? throw new InvalidOperationException("That snapshot no longer exists.");
            foreach (var imageId in new[] { snapshot.KernelImageId, snapshot.RootfsImageId })
            {
                var image = await db.Images.AsNoTracking().FirstOrDefaultAsync(i => i.Id == imageId, ct);
                if (image is null || !File.Exists(image.PathOnHost))
                {
                    throw new InvalidOperationException(
                        $"The {(imageId == snapshot.KernelImageId ? "kernel" : "rootfs")} image this snapshot was taken with "
                        + $"({image?.Name ?? "deleted"}) is missing. Download or build it again first.");
                }
            }
        }

        await helper.Client.RestoreDiskSnapshotAsync(new DiskSnapshotRequest
        {
            TraceId = Trace(),
            DiskPath = vm.Disk.PathOnHost,
            SnapshotPath = snapshot.PathOnHost,
        }, cancellationToken: ct);

        await writer.WriteAsync(async (db, c) =>
        {
            var fresh = await db.Vms.Include(v => v.Disk).FirstAsync(v => v.Id == vmId, c);
            fresh.KernelImageId = snapshot.KernelImageId;
            fresh.RootfsImageId = snapshot.RootfsImageId;
            fresh.Disk.SizeGib = snapshot.DiskSizeGib;
            fresh.RestartCount = 0;
            fresh.LastRestartAt = null;
            fresh.UpdatedAt = DateTime.UtcNow;
            AddEvent(db, fresh, "snapshot_restored", new { snapshot = snapshot.Name, taken_at = snapshot.CreatedAt });
            await db.SaveChangesAsync(c);
        }, ct);
    }

    public async Task DeleteAsync(string snapshotId, CancellationToken ct = default)
    {
        var snapshot = await writer.WriteAsync(async (db, c) =>
        {
            var row = await db.Snapshots.FirstOrDefaultAsync(s => s.Id == snapshotId, c);
            if (row is null) return null;
            db.Snapshots.Remove(row);
            await db.SaveChangesAsync(c);
            return row;
        }, ct);
        if (snapshot is null) return;

        await helper.Client.DeleteDiskSnapshotAsync(
            new DeleteDiskSnapshotRequest { TraceId = Trace(), SnapshotPath = snapshot.PathOnHost }, cancellationToken: ct);
    }

    private async Task<Vm> LoadHaltedAsync(string vmId, string doing, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        var vm = await db.Vms.AsNoTracking().Include(v => v.Disk).FirstOrDefaultAsync(v => v.Id == vmId, ct)
            ?? throw new InvalidOperationException("This VM no longer exists.");
        if (!VmManager.IsHalted(vm))
        {
            throw new InvalidOperationException($"Stop the VM before {doing} (it is {vm.Status}).");
        }
        return vm;
    }

    private static void AddEvent(StudioDbContext db, Vm vm, string type, object payload) =>
        db.Events.Add(new VmEvent
        {
            Id = Guid.NewGuid().ToString(),
            VmId = vm.Id,
            EventType = type,
            PrevStatus = vm.Status,
            NewStatus = vm.Status,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(payload),
            OccurredAt = DateTime.UtcNow,
        });

    private static string Trace() => Guid.NewGuid().ToString("N")[..12];
}
