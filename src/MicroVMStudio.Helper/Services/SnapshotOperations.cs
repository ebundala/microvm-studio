using Mvm.Helper.V1;

namespace MicroVMStudio.Helper.Services;

/// <summary>
/// Disk snapshots: copies of a stopped VM's data disk, kept root-only under
/// &lt;BaseDir&gt;/snapshots. Copies are sparse (and reflinked where the host
/// filesystem allows), so a snapshot takes the space the disk really uses.
///
/// Every path comes from the unprivileged app, so each must be a .img file
/// directly inside its own directory (disks or snapshots), never a symlink.
/// Copies are written to a temporary name and renamed into place, so a failed
/// or interrupted copy never leaves a half-written snapshot or disk behind.
/// </summary>
public sealed class SnapshotOperations(Shell shell, IConfiguration config, ILogger<SnapshotOperations> logger)
{
    /// Kept free on the host after a copy, so a snapshot never fills the disk.
    private const long Headroom = 512L * 1024 * 1024;

    private readonly string _baseDir = config.GetValue<string>("Studio:BaseDir") ?? "/var/lib/microvm-studio";
    private string DisksDir => Path.GetFullPath(Path.Combine(_baseDir, "disks"));
    private string SnapshotsDir => Path.GetFullPath(Path.Combine(_baseDir, "snapshots"));

    public async Task<DiskSnapshotResponse> CreateAsync(DiskSnapshotRequest req, CancellationToken ct)
    {
        var disk = CheckPath(req.DiskPath, DisksDir);
        var snapshot = CheckPath(req.SnapshotPath, SnapshotsDir);
        if (!File.Exists(disk)) throw new InvalidOperationException("The VM's disk has not been created yet; start the VM once first.");
        if (File.Exists(snapshot)) throw new InvalidOperationException($"A snapshot already exists at {snapshot}.");

        Directory.CreateDirectory(SnapshotsDir);
        File.SetUnixFileMode(SnapshotsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await CopyAsync(disk, snapshot, ct);
        var used = await UsedBytesAsync(snapshot, ct);
        logger.LogInformation("Snapshot of {Disk} written to {Snapshot} ({Used} bytes used) trace={Trace}",
            disk, snapshot, used, req.TraceId);
        return new DiskSnapshotResponse { UsedBytes = used, SizeBytes = new FileInfo(snapshot).Length };
    }

    public async Task<DiskSnapshotResponse> RestoreAsync(DiskSnapshotRequest req, CancellationToken ct)
    {
        var disk = CheckPath(req.DiskPath, DisksDir);
        var snapshot = CheckPath(req.SnapshotPath, SnapshotsDir);
        if (!File.Exists(snapshot)) throw new InvalidOperationException($"The snapshot file {snapshot} is missing.");

        Directory.CreateDirectory(DisksDir);
        await CopyAsync(snapshot, disk, ct);
        logger.LogInformation("Disk {Disk} restored from {Snapshot} trace={Trace}", disk, snapshot, req.TraceId);
        return new DiskSnapshotResponse
        {
            UsedBytes = await UsedBytesAsync(disk, ct),
            SizeBytes = new FileInfo(disk).Length,
        };
    }

    public Task DeleteAsync(DeleteDiskSnapshotRequest req, CancellationToken ct)
    {
        var snapshot = CheckPath(req.SnapshotPath, SnapshotsDir);
        if (File.Exists(snapshot))
        {
            File.Delete(snapshot);
            logger.LogInformation("Snapshot {Snapshot} deleted trace={Trace}", snapshot, req.TraceId);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Copies with holes kept, ownership and mode kept (the disk belongs to the
    /// VM's runtime uid), into a temporary file beside the target that is then
    /// renamed over it. Refuses up front when the target filesystem lacks room.
    /// </summary>
    private async Task CopyAsync(string from, string to, CancellationToken ct)
    {
        var needed = await UsedBytesAsync(from, ct);
        var free = new DriveInfo(Path.GetDirectoryName(to)!).AvailableFreeSpace;
        if (free - needed < Headroom)
        {
            throw new InvalidOperationException(
                $"Not enough free space: copying needs {needed / (1024 * 1024)} MiB and "
                + $"{free / (1024 * 1024)} MiB is free (512 MiB is kept in reserve).");
        }

        var temp = to + ".partial";
        try
        {
            await shell.RunAsync("/bin/cp",
                ["--sparse=always", "--reflink=auto", "--preserve=mode,ownership,timestamps", "--", from, temp],
                timeout: TimeSpan.FromMinutes(60), throwOnNonZero: true, ct: ct);
            File.Move(temp, to, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private async Task<long> UsedBytesAsync(string path, CancellationToken ct)
    {
        var r = await shell.RunAsync("/usr/bin/du", ["--block-size=1", "--", path], ct: ct);
        var first = r.Stdout.Split('\t', 2)[0];
        return long.TryParse(first, out var bytes) ? bytes : new FileInfo(path).Length;
    }

    private static string CheckPath(string requested, string dir)
    {
        var path = Path.GetFullPath(requested);
        if (!string.Equals(Path.GetDirectoryName(path), dir, StringComparison.Ordinal)
            || !path.EndsWith(".img", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"{requested} is not a .img file in {dir}.");
        }
        if (new FileInfo(path).LinkTarget is not null)
        {
            throw new UnauthorizedAccessException($"{path} is a symbolic link; refusing to touch it.");
        }
        return path;
    }
}
