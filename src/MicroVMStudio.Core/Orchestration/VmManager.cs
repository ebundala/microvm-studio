using System.Text.RegularExpressions;
using MicroVMStudio.Core.Data;
using MicroVMStudio.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MicroVMStudio.Core.Orchestration;

/// <summary>
/// What the UI calls. Every lifecycle method here writes DesiredStatus and
/// returns immediately — the reconciler is the only thing that touches the host.
/// That split is what keeps the UI responsive during a 30-second boot and makes
/// closing the app mid-operation safe.
/// </summary>
public sealed partial class VmManager(
    ISqliteWriter writer,
    VmOrchestrator orchestrator,
    SecretsProtector protector,
    IServiceScopeFactory scopes,
    Helper.HelperClient helper,
    IOptions<StudioOptions> options)
{
    private readonly StudioOptions _options = options.Value;

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]{0,30}[a-z0-9])?$")]
    private static partial Regex NameRegex { get; }

    [GeneratedRegex(@"^[A-Z_][A-Z0-9_]{0,63}$")]
    private static partial Regex SecretKeyRegex { get; }

    public async Task<IReadOnlyList<Vm>> ListAsync(CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.Vms.AsNoTracking()
            .Include(v => v.Disk)
            .OrderBy(v => v.Name)
            .ToListAsync(ct);
    }

    public async Task<Vm?> GetAsync(string vmId, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.Vms.AsNoTracking()
            .Include(v => v.Disk)
            .Include(v => v.EgressRules)
            .FirstOrDefaultAsync(v => v.Id == vmId, ct);
    }

    public async Task<IReadOnlyList<VmEvent>> GetEventsAsync(
        string vmId, int limit = 100, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.Events.AsNoTracking()
            .Where(e => e.VmId == vmId)
            .OrderByDescending(e => e.OccurredAt)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<string> CreateAsync(CreateVmRequest request, CancellationToken ct = default)
    {
        if (!NameRegex.IsMatch(request.Name))
        {
            throw new ArgumentException(
                "Name must be 1-32 lowercase letters, digits or hyphens, and cannot start or end with a hyphen. "
                + "It appears in the proxy URL, so the character set is not negotiable.");
        }

        if (request.Vcpu is < 1 or > 32) throw new ArgumentException("vCPU must be between 1 and 32.");
        if (request.MemoryMib is < 128 or > 65536) throw new ArgumentException("Memory must be 128–65536 MiB.");
        if (request.PrimaryPort is < 1 or > 65535) throw new ArgumentException("Primary port is out of range.");

        var vmId = Guid.NewGuid().ToString();

        return await writer.WriteAsync(async (db, c) =>
        {
            if (await db.Vms.AnyAsync(v => v.Name == request.Name, c))
            {
                throw new InvalidOperationException($"A VM named '{request.Name}' already exists.");
            }

            var now = DateTime.UtcNow;
            VmDisk disk;

            if (request.AdoptDiskId is { } adoptId)
            {
                // Adopting an orphan is how a deleted VM's data comes back: the
                // file is untouched, only the ownership row changes.
                disk = await db.Disks.FirstOrDefaultAsync(d => d.Id == adoptId, c)
                    ?? throw new InvalidOperationException($"Disk {adoptId} not found.");

                if (disk.State != DiskState.Orphaned)
                {
                    throw new InvalidOperationException("That disk is still attached to another VM.");
                }

                disk.VmId = vmId;
                disk.State = DiskState.InUse;
                disk.LastAttachedAt = now;
            }
            else
            {
                if (request.DiskSizeGib is < 1 or > 1024)
                {
                    throw new ArgumentException("Disk size must be between 1 and 1024 GiB.");
                }

                disk = new VmDisk
                {
                    Id = Guid.NewGuid().ToString(),
                    VmId = vmId,
                    PathOnHost = Path.Combine(_options.DisksDir, $"{vmId}.img"),
                    Format = DiskFormat.Raw,
                    SizeGib = request.DiskSizeGib,
                    State = DiskState.InUse,
                    CreatedAt = now,
                    LastAttachedAt = now,
                };
                db.Disks.Add(disk);
            }

            db.Vms.Add(new Vm
            {
                Id = vmId,
                Name = request.Name,
                Status = VmStatus.Pending,
                DesiredStatus = request.StartImmediately ? VmDesiredStatus.Running : VmDesiredStatus.Stopped,
                DiskId = disk.Id,
                Vcpu = request.Vcpu,
                MemoryMib = request.MemoryMib,
                KernelImageId = request.KernelImageId,
                RootfsImageId = request.RootfsImageId,
                PrimaryPort = request.PrimaryPort,
                RestartPolicy = request.RestartPolicy,
                CreatedAt = now,
                UpdatedAt = now,
                LastStateChangeAt = now,
            });

            db.Events.Add(new VmEvent
            {
                Id = Guid.NewGuid().ToString(),
                VmId = vmId,
                EventType = "created",
                NewStatus = VmStatus.Pending,
                OccurredAt = now,
            });

            await db.SaveChangesAsync(c);
            return vmId;
        }, ct);
    }

    public Task StartAsync(string vmId, CancellationToken ct = default) =>
        SetDesiredAsync(vmId, VmDesiredStatus.Running, vm =>
        {
            // A VM parked in CrashLoopBackoff or BootFailed needs its counters
            // cleared, otherwise the very first crash re-parks it immediately.
            if (vm.Status is VmStatus.CrashLoopBackoff or VmStatus.BootFailed or VmStatus.Crashed)
            {
                vm.RestartCount = 0;
                vm.LastRestartAt = null;
                vm.Status = VmStatus.Pending;
            }
            // The reconciler boots Pending VMs; a Stopped one has to be put back
            // there, or Start only changes the intent and nothing happens.
            else if (vm.Status == VmStatus.Stopped)
            {
                vm.Status = VmStatus.Pending;
            }
        }, ct);

    public Task StopAsync(string vmId, CancellationToken ct = default) =>
        SetDesiredAsync(vmId, VmDesiredStatus.Stopped, null, ct);

    /// <summary>
    /// Restart is a stop that leaves the intent at Running: teardown parks the VM
    /// at Pending instead of Stopped, and the next tick boots it again.
    /// </summary>
    public Task RestartAsync(string vmId, CancellationToken ct = default) =>
        writer.WriteAsync(async (db, c) =>
        {
            var vm = await db.Vms.FirstOrDefaultAsync(v => v.Id == vmId, c);
            if (vm is null) return;

            vm.DesiredStatus = VmDesiredStatus.Running;
            vm.RestartCount = 0;
            vm.LastRestartAt = null;

            var next = vm.Status == VmStatus.Running ? VmStatus.Stopping : VmStatus.Pending;
            await VmOrchestrator.TransitionAsync(db, vm, next, "restart_requested", c);
        }, ct);

    public Task DeleteAsync(string vmId, bool purgeDisk, CancellationToken ct = default) =>
        writer.WriteAsync(async (db, c) =>
        {
            var vm = await db.Vms.FirstOrDefaultAsync(v => v.Id == vmId, c);
            if (vm is null) return;

            // The purge choice is made here but acted on by a later reconciler
            // tick in a different scope, so it has to be persisted, not passed.
            vm.PurgeDiskOnDelete = purgeDisk;
            vm.DesiredStatus = VmDesiredStatus.Deleted;
            vm.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(c);
        }, ct);

    // ── Image ───────────────────────────────────────────────────────────────

    /// No Firecracker process is using the VM's files and the reconciler will
    /// not start one on its own. A Crashed VM still meant to run is about to be
    /// restarted by its restart policy, so it does not count until stopped.
    public static bool IsHalted(Vm vm) =>
        vm.Status is VmStatus.Stopped or VmStatus.CrashLoopBackoff or VmStatus.BootFailed
        || (vm.Status == VmStatus.Crashed && vm.DesiredStatus != VmDesiredStatus.Running);

    /// <summary>
    /// Points a stopped VM at another kernel and/or rootfs image, keeping its
    /// name, address, secrets, egress rules and data disk.
    ///
    /// The rootfs is the read-only lower layer of the VM's root; everything the
    /// VM changed or installed lives in the upper layer on its data disk. Keeping
    /// the disk therefore keeps those changes on top of the new image, which is
    /// what a newer build of the same image wants. <paramref name="cleanDisk"/>
    /// erases the disk instead (the next boot creates a fresh one of the same
    /// size), which is the safe choice when switching to a different distro.
    /// </summary>
    public async Task ChangeImagesAsync(
        string vmId, string kernelImageId, string rootfsImageId, bool cleanDisk, CancellationToken ct = default)
    {
        string? diskToErase = null;
        string? diskId = null;

        await writer.WriteAsync(async (db, c) =>
        {
            var vm = await db.Vms.Include(v => v.Disk).FirstOrDefaultAsync(v => v.Id == vmId, c)
                ?? throw new InvalidOperationException("This VM no longer exists.");
            if (!IsHalted(vm))
            {
                throw new InvalidOperationException($"Stop the VM before changing its image (it is {vm.Status}).");
            }

            var kernel = await db.Images.FirstOrDefaultAsync(i => i.Id == kernelImageId, c)
                ?? throw new ArgumentException("That kernel image is no longer in the library.");
            var rootfs = await db.Images.FirstOrDefaultAsync(i => i.Id == rootfsImageId, c)
                ?? throw new ArgumentException("That rootfs image is no longer in the library.");
            if (kernel.Kind != ImageKind.Kernel) throw new ArgumentException($"'{kernel.Name}' is not a kernel image.");
            if (rootfs.Kind != ImageKind.Rootfs) throw new ArgumentException($"'{rootfs.Name}' is not a rootfs image.");
            foreach (var image in new[] { kernel, rootfs })
            {
                if (!File.Exists(image.PathOnHost))
                {
                    throw new ArgumentException(
                        $"The file for '{image.Name}' is missing. Download or build it again on the Images page first.");
                }
            }

            var unchanged = vm.KernelImageId == kernel.Id && vm.RootfsImageId == rootfs.Id;
            if (unchanged && !cleanDisk) return;

            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                kernel = kernel.Name,
                rootfs = rootfs.Name,
                previous_kernel_id = vm.KernelImageId,
                previous_rootfs_id = vm.RootfsImageId,
                clean_disk = cleanDisk,
            });

            vm.KernelImageId = kernel.Id;
            vm.RootfsImageId = rootfs.Id;
            // A fresh image deserves a fresh start, not an inherited crash count.
            vm.RestartCount = 0;
            vm.LastRestartAt = null;
            vm.UpdatedAt = DateTime.UtcNow;

            db.Events.Add(new VmEvent
            {
                Id = Guid.NewGuid().ToString(),
                VmId = vm.Id,
                EventType = "image_changed",
                PrevStatus = vm.Status,
                NewStatus = vm.Status,
                PayloadJson = payload,
                OccurredAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(c);

            if (cleanDisk)
            {
                diskToErase = vm.Disk.PathOnHost;
                diskId = vm.Disk.Id;
            }
        }, ct);

        if (diskToErase is not null)
        {
            // The disk row stays: the next boot's CreateDiskImage finds no file
            // and makes a new, freshly formatted one of the recorded size.
            await helper.Client.DeleteDiskImageAsync(new Mvm.Helper.V1.DeleteDiskImageRequest
            {
                TraceId = Guid.NewGuid().ToString("N")[..12],
                DiskId = diskId!,
                PathOnHost = diskToErase,
            }, cancellationToken: ct);
        }
    }

    // ── Disk size ───────────────────────────────────────────────────────────

    /// <summary>
    /// Grows a stopped VM's data disk. The helper enlarges the sparse file and
    /// the ext4 filesystem on it; files on the disk are kept. Disks never
    /// shrink. A disk whose file does not exist yet (a clean disk not booted
    /// since) only has its recorded size changed: the next boot creates it at
    /// that size.
    /// </summary>
    public async Task ResizeDiskAsync(string vmId, int newSizeGib, CancellationToken ct = default)
    {
        if (newSizeGib is < 1 or > 1024) throw new ArgumentException("Disk size must be between 1 and 1024 GiB.");

        var (diskId, path, oldSize) = await writer.WriteAsync(async (db, c) =>
        {
            var vm = await db.Vms.Include(v => v.Disk).FirstOrDefaultAsync(v => v.Id == vmId, c)
                ?? throw new InvalidOperationException("This VM no longer exists.");
            if (!IsHalted(vm))
            {
                throw new InvalidOperationException($"Stop the VM before resizing its disk (it is {vm.Status}).");
            }
            if (newSizeGib < vm.Disk.SizeGib)
            {
                throw new ArgumentException($"Disks can only grow. This one is {vm.Disk.SizeGib} GiB.");
            }
            return (vm.Disk.Id, vm.Disk.PathOnHost, vm.Disk.SizeGib);
        }, ct);

        if (newSizeGib == oldSize) return;

        if (File.Exists(path))
        {
            await helper.Client.ResizeDiskImageAsync(new Mvm.Helper.V1.ResizeDiskImageRequest
            {
                TraceId = Guid.NewGuid().ToString("N")[..12],
                DiskId = diskId,
                PathOnHost = path,
                NewSizeGib = newSizeGib,
            }, cancellationToken: ct);
        }

        await writer.WriteAsync(async (db, c) =>
        {
            var disk = await db.Disks.FirstAsync(d => d.Id == diskId, c);
            disk.SizeGib = newSizeGib;
            var vm = await db.Vms.FirstAsync(v => v.Id == vmId, c);
            vm.UpdatedAt = DateTime.UtcNow;
            db.Events.Add(new VmEvent
            {
                Id = Guid.NewGuid().ToString(),
                VmId = vmId,
                EventType = "disk_resized",
                PrevStatus = vm.Status,
                NewStatus = vm.Status,
                PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { from_gib = oldSize, to_gib = newSizeGib }),
                OccurredAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(c);
        }, ct);
    }

    // ── Orphaned disks ──────────────────────────────────────────────────────

    /// <summary>
    /// Disks no VM uses: rows left Orphaned by deleting a VM with "keep disk",
    /// and .img files in the disks directory that have no row at all (a delete
    /// that failed half way, or a database that was reset). Both hold whatever
    /// the VM wrote, so they are listed for the user to decide, never removed
    /// in bulk. <see cref="OrphanDisk.UsedBytes"/> is the real space taken on
    /// the host (the files are sparse).
    /// </summary>
    public async Task<IReadOnlyList<OrphanDisk>> FindOrphanDisksAsync(CancellationToken ct = default)
    {
        List<VmDisk> rows;
        HashSet<string> inUse;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
            rows = await db.Disks.AsNoTracking().ToListAsync(ct);
            inUse = (await db.Vms.AsNoTracking().Select(v => v.DiskId).ToListAsync(ct)).ToHashSet();
        }

        var used = new Dictionary<string, long>(StringComparer.Ordinal);
        if (helper.IsConnected)
        {
            var files = await helper.Client.ListDiskFilesAsync(
                new Mvm.Helper.V1.ListDiskFilesRequest { DisksDir = _options.DisksDir }, cancellationToken: ct);
            foreach (var f in files.Files) used[f.PathOnHost] = f.SizeBytes;
        }

        var orphans = rows
            .Where(d => d.State == DiskState.Orphaned && !inUse.Contains(d.Id))
            .Select(d => new OrphanDisk(d.Id, d.PathOnHost, d.SizeGib,
                used.GetValueOrDefault(d.PathOnHost), d.CreatedAt, FileExists: used.ContainsKey(d.PathOnHost)))
            .ToList();

        var known = rows.Select(d => d.PathOnHost).ToHashSet(StringComparer.Ordinal);
        orphans.AddRange(used
            .Where(f => !known.Contains(f.Key))
            .Select(f => new OrphanDisk(null, f.Key, null, f.Value, null, FileExists: true)));

        return orphans;
    }

    /// <summary>
    /// Permanently deletes an orphaned disk. The row goes first, in the same
    /// write that re-checks that no VM has adopted it meanwhile; then the file.
    /// If removing the file fails it shows up again as an untracked file and
    /// can be deleted from there.
    /// </summary>
    public async Task DeleteOrphanDiskAsync(OrphanDisk disk, CancellationToken ct = default)
    {
        await writer.WriteAsync(async (db, c) =>
        {
            if (disk.DiskId is { } id)
            {
                var row = await db.Disks.FirstOrDefaultAsync(d => d.Id == id, c);
                if (row is null) return;   // already gone
                if (row.State != DiskState.Orphaned || await db.Vms.AnyAsync(v => v.DiskId == id, c))
                {
                    throw new InvalidOperationException("That disk is in use by a VM now; it was not deleted.");
                }
                db.Disks.Remove(row);
                await db.SaveChangesAsync(c);
            }
            else if (await db.Disks.AnyAsync(d => d.PathOnHost == disk.Path, c))
            {
                throw new InvalidOperationException("That file belongs to a disk the app knows about; it was not deleted.");
            }
        }, ct);

        await helper.Client.DeleteDiskImageAsync(new Mvm.Helper.V1.DeleteDiskImageRequest
        {
            TraceId = Guid.NewGuid().ToString("N")[..12],
            DiskId = disk.DiskId ?? "",
            PathOnHost = disk.Path,
        }, cancellationToken: ct);
    }

    // ── Secrets ─────────────────────────────────────────────────────────────

    /// <summary>Keys only. Values are never read back into the UI once written.</summary>
    public async Task<IReadOnlyList<SecretSummary>> ListSecretsAsync(
        string vmId, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.Secrets.AsNoTracking()
            .Where(s => s.VmId == vmId)
            .OrderBy(s => s.Key)
            .Select(s => new SecretSummary(s.Id, s.Key, s.UpdatedAt))
            .ToListAsync(ct);
    }

    public async Task SetSecretAsync(string vmId, string key, string value, CancellationToken ct = default)
    {
        if (!SecretKeyRegex.IsMatch(key))
        {
            throw new ArgumentException(
                "Secret keys must be uppercase letters, digits and underscores, starting with a letter or "
                + "underscore — the guest exports them as environment variables.");
        }

        await writer.WriteAsync(async (db, c) =>
        {
            var existing = await db.Secrets.FirstOrDefaultAsync(s => s.VmId == vmId && s.Key == key, c);
            var now = DateTime.UtcNow;

            if (existing is null)
            {
                db.Secrets.Add(new VmSecret
                {
                    Id = Guid.NewGuid().ToString(),
                    VmId = vmId,
                    Key = key,
                    ValueEncrypted = protector.Protect(value),
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            else
            {
                existing.ValueEncrypted = protector.Protect(value);
                existing.UpdatedAt = now;
            }

            await db.SaveChangesAsync(c);
        }, ct);

        // Push straight away: the guest polls MMDS every 10s, so a running VM
        // picks the change up without a restart.
        await orchestrator.RefreshSecretsAsync(vmId, ct);
    }

    public async Task DeleteSecretAsync(string vmId, string secretId, CancellationToken ct = default)
    {
        await writer.WriteAsync(async (db, c) =>
        {
            var secret = await db.Secrets.FirstOrDefaultAsync(s => s.Id == secretId, c);
            if (secret is null) return;
            db.Secrets.Remove(secret);
            await db.SaveChangesAsync(c);
        }, ct);

        await orchestrator.RefreshSecretsAsync(vmId, ct);
    }

    // ── Egress rules ────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<VmEgressRule>> ListEgressRulesAsync(
        string vmId, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.EgressRules.AsNoTracking()
            .Where(r => r.VmId == vmId)
            .OrderBy(r => r.Priority)
            .ToListAsync(ct);
    }

    public async Task ReplaceEgressRulesAsync(
        string vmId, IReadOnlyList<EgressRuleInput> rules, CancellationToken ct = default)
    {
        foreach (var rule in rules)
        {
            if (!IsValidCidr(rule.Cidr)) throw new ArgumentException($"'{rule.Cidr}' is not a valid CIDR.");
        }

        await writer.WriteAsync(async (db, c) =>
        {
            var existing = await db.EgressRules.Where(r => r.VmId == vmId).ToListAsync(c);
            db.EgressRules.RemoveRange(existing);

            foreach (var rule in rules)
            {
                db.EgressRules.Add(new VmEgressRule
                {
                    Id = Guid.NewGuid().ToString(),
                    VmId = vmId,
                    Cidr = rule.Cidr,
                    Effect = rule.Effect,
                    Priority = rule.Priority,
                    CreatedAt = DateTime.UtcNow,
                });
            }

            await db.SaveChangesAsync(c);
        }, ct);

        await orchestrator.ApplyEgressRulesAsync(vmId, ct);
    }

    // ── Disks ───────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<VmDisk>> ListDisksAsync(CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.Disks.AsNoTracking().OrderByDescending(d => d.CreatedAt).ToListAsync(ct);
    }

    private Task SetDesiredAsync(
        string vmId, VmDesiredStatus desired, Action<Vm>? mutate, CancellationToken ct) =>
        writer.WriteAsync(async (db, c) =>
        {
            var vm = await db.Vms.FirstOrDefaultAsync(v => v.Id == vmId, c);
            if (vm is null) return;

            vm.DesiredStatus = desired;
            vm.UpdatedAt = DateTime.UtcNow;
            mutate?.Invoke(vm);

            db.Events.Add(new VmEvent
            {
                Id = Guid.NewGuid().ToString(),
                VmId = vmId,
                EventType = desired == VmDesiredStatus.Running ? "start_requested" : "stop_requested",
                PrevStatus = vm.Status,
                NewStatus = vm.Status,
                OccurredAt = DateTime.UtcNow,
            });

            await db.SaveChangesAsync(c);
        }, ct);

    private static bool IsValidCidr(string cidr)
    {
        var slash = cidr.IndexOf('/');
        if (slash < 0) return false;
        return System.Net.IPAddress.TryParse(cidr[..slash], out _)
            && int.TryParse(cidr[(slash + 1)..], out var prefix)
            && prefix is >= 0 and <= 32;
    }
}

public sealed record CreateVmRequest
{
    public required string Name { get; init; }
    public required string KernelImageId { get; init; }
    public required string RootfsImageId { get; init; }
    public short Vcpu { get; init; } = 1;
    public int MemoryMib { get; init; } = 512;
    public int PrimaryPort { get; init; } = 8080;
    public int DiskSizeGib { get; init; } = 5;

    /// Adopt an orphaned disk instead of creating one, keeping its data.
    public string? AdoptDiskId { get; init; }

    public RestartPolicy RestartPolicy { get; init; } = RestartPolicy.OnFailure;
    public bool StartImmediately { get; init; } = true;
}

public sealed record SecretSummary(string Id, string Key, DateTime UpdatedAt);

public sealed record EgressRuleInput(string Cidr, EgressEffect Effect, int Priority);

/// <summary>A disk no VM uses. DiskId is null for a file with no database row.</summary>
public sealed record OrphanDisk(
    string? DiskId, string Path, int? SizeGib, long UsedBytes, DateTime? CreatedAt, bool FileExists);
