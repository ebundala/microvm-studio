using Mvm.Helper.V1;

namespace MicroVMStudio.Helper.Services;

/// <summary>
/// Disk file lifecycle: create a sized, formatted, per-VM-owned image; link it
/// into the jailer chroot so Firecracker can open it post-chroot; delete it.
/// </summary>
public sealed class DiskOperations(Shell shell, IConfiguration config, ILogger<DiskOperations> logger)
{
    private const long GiB = 1024L * 1024L * 1024L;

    private readonly string _disksDir = Path.GetFullPath(Path.Combine(
        config.GetValue<string>("Studio:BaseDir") ?? "/var/lib/microvm-studio", "disks"));

    /// <summary>
    /// Grows a stopped VM's disk: the sparse file, then the ext4 filesystem on it.
    ///
    /// Root runs this on a path the unprivileged app names, so the path must be
    /// a regular .img file directly inside the disks directory (no symlink, no
    /// "..", nothing elsewhere). Growing only: shrinking ext4 can lose data.
    /// e2fsck -f is required by resize2fs and also replays the journal of a VM
    /// that crashed rather than shut down.
    /// </summary>
    public async Task<ResizeDiskImageResponse> ResizeDiskImageAsync(ResizeDiskImageRequest req, CancellationToken ct)
    {
        var path = CheckDiskPath(req.PathOnHost);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new InvalidOperationException(
                $"Disk file {path} does not exist yet; it is created at the next boot.");
        }
        if (req.NewSizeGib is < 1 or > 1024)
        {
            throw new InvalidOperationException("Disk size must be between 1 and 1024 GiB.");
        }

        var newBytes = req.NewSizeGib * GiB;
        if (newBytes < info.Length)
        {
            throw new InvalidOperationException(
                $"Disks can only grow: {path} is {info.Length / GiB} GiB, asked for {req.NewSizeGib} GiB.");
        }
        if (newBytes == info.Length)
        {
            return new ResizeDiskImageResponse { SizeBytes = info.Length };
        }

        // Check first, before anything changes: exit 0 = clean, 1 = errors
        // fixed; 4 and up = errors left, and the file is left as it was.
        var fsck = await shell.RunAsync("/usr/sbin/e2fsck", ["-f", "-y", path],
            timeout: TimeSpan.FromMinutes(30), ct: ct);
        if (fsck.ExitCode >= 4)
        {
            throw new InvalidOperationException(
                $"The filesystem on {path} has errors e2fsck could not fix (exit {fsck.ExitCode}); "
                + $"the disk was not resized.\n{fsck.Stdout}{fsck.Stderr}".TrimEnd());
        }

        // Sparse growth: instant, takes no space until the guest writes.
        await shell.RunAsync("/usr/bin/truncate", ["-s", $"{req.NewSizeGib}G", path],
            throwOnNonZero: true, ct: ct);
        await shell.RunAsync("/usr/sbin/resize2fs", [path],
            timeout: TimeSpan.FromMinutes(30), throwOnNonZero: true, ct: ct);

        logger.LogInformation("Disk {DiskId} resized at {Path} to {Size}GiB (fsck exit {Fsck}) trace={Trace}",
            req.DiskId, path, req.NewSizeGib, fsck.ExitCode, req.TraceId);

        return new ResizeDiskImageResponse
        {
            SizeBytes = new FileInfo(path).Length,
            FsckOutput = fsck.ExitCode == 0 ? "" : fsck.Stdout,
        };
    }

    public async Task CreateDiskImageAsync(CreateDiskImageRequest req, CancellationToken ct)
    {
        var path = req.PathOnHost;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        if (File.Exists(path))
        {
            // Idempotent, but a size mismatch means the caller and the host
            // disagree about what this disk is — fail loudly rather than boot a
            // VM against a wrongly-sized disk.
            var actual = new FileInfo(path).Length;
            var expected = (long)req.SizeGib * 1024L * 1024L * 1024L;
            if (actual != expected)
            {
                throw new InvalidOperationException(
                    $"Disk file at {path} already exists with size {actual} bytes; expected {expected}.");
            }
            return;
        }

        // Sparse allocation: instant and near-zero IO. Firecracker is perfectly
        // happy with sparse backing files.
        await shell.RunAsync("/usr/bin/truncate", ["-s", $"{req.SizeGib}G", path],
            throwOnNonZero: true, ct: ct);

        // Format on the host, at creation time only. The guest rootfs is minimal
        // and has no e2fsprogs, and the already-exists branch above returns early
        // so a rebooting VM can never be reformatted out from under the overlay
        // that uses this disk as its upper layer.
        await shell.RunAsync("/usr/sbin/mkfs.ext4", ["-q", "-F", path],
            throwOnNonZero: true, ct: ct);

        await shell.RunAsync("/bin/chown", [$"{req.OwnerUid}:{req.OwnerGid}", path],
            throwOnNonZero: true, ct: ct);
        await shell.RunAsync("/bin/chmod", ["0600", path], throwOnNonZero: true, ct: ct);

        logger.LogInformation(
            "Disk {DiskId} created at {Path} size={Size}GiB owner={Uid}:{Gid} trace={Trace}",
            req.DiskId, path, req.SizeGib, req.OwnerUid, req.OwnerGid, req.TraceId);
    }

    /// <summary>
    /// Root acts on disk paths the unprivileged app names, so every destructive
    /// disk operation accepts only a .img file directly inside the disks
    /// directory: no "..", no other directory, and not a symbolic link (which
    /// could point anywhere). Returns the normalized path.
    /// </summary>
    private string CheckDiskPath(string requested)
    {
        var path = Path.GetFullPath(requested);
        if (!string.Equals(Path.GetDirectoryName(path), _disksDir, StringComparison.Ordinal)
            || !path.EndsWith(".img", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"{requested} is not a disk in {_disksDir}.");
        }
        if (new FileInfo(path).LinkTarget is not null)
        {
            throw new UnauthorizedAccessException($"{path} is a symbolic link; refusing to touch it.");
        }
        return path;
    }

    public async Task LinkDiskIntoChrootAsync(LinkDiskIntoChrootRequest req, CancellationToken ct)
    {
        var rootDir = req.ChrootRootPath;
        Directory.CreateDirectory(rootDir);

        var targetName = string.IsNullOrEmpty(req.TargetName) ? "rootfs.img" : req.TargetName;
        var linkPath = Path.Combine(rootDir, targetName);

        if (File.Exists(linkPath))
        {
            // Already linked. If it points at a different inode it is stale from
            // a prior boot with a different image — unlink and relink.
            if (await SameInodeAsync(linkPath, req.DiskHostPath, ct)) return;
            File.Delete(linkPath);
        }

        if (req.UseBindMount)
        {
            await shell.RunAsync("/bin/mount", ["--bind", req.DiskHostPath, linkPath],
                throwOnNonZero: true, ct: ct);
        }
        else
        {
            // Hard link: same inode, so kernel and rootfs images are shared
            // across every VM using them. Requires source and chroot to be on
            // the same filesystem — both live under BaseDir, so they are.
            await shell.RunAsync("/bin/ln", [req.DiskHostPath, linkPath],
                throwOnNonZero: true, ct: ct);
        }

        logger.LogInformation("Disk {DiskId} linked into chroot at {LinkPath} mode={Mode} trace={Trace}",
            req.DiskId, linkPath, req.UseBindMount ? "bind" : "hardlink", req.TraceId);
    }

    public async Task DeleteDiskImageAsync(DeleteDiskImageRequest req, CancellationToken ct)
    {
        var path = CheckDiskPath(req.PathOnHost);
        if (!File.Exists(path)) return;
        req.PathOnHost = path;

        if (req.SecureOverwrite)
        {
            var shred = await shell.RunAsync("/usr/bin/shred", ["-uz", "-n", "1", req.PathOnHost], ct: ct);
            if (shred.Succeeded)
            {
                logger.LogInformation("Disk {DiskId} shredded trace={Trace}", req.DiskId, req.TraceId);
                return;
            }
            // shred missing or failed — fall through to a single zero pass.
            await shell.RunAsync("/bin/dd",
                ["if=/dev/zero", $"of={req.PathOnHost}", "bs=1M", "conv=notrunc,fdatasync"], ct: ct);
        }

        File.Delete(req.PathOnHost);
        logger.LogInformation("Disk {DiskId} deleted at {Path} secure={Secure} trace={Trace}",
            req.DiskId, req.PathOnHost, req.SecureOverwrite, req.TraceId);
    }

    /// <summary>
    /// Every *.img in the disks directory with its real on-disk usage. The app
    /// diffs this against live VmDisk rows to find files whose database row was
    /// hard-deleted while the unlink failed.
    /// </summary>
    public async Task<ListDiskFilesResponse> ListDiskFilesAsync(ListDiskFilesRequest req, CancellationToken ct)
    {
        var response = new ListDiskFilesResponse();
        if (!Directory.Exists(req.DisksDir)) return response;

        // `--block-size=1 --all` reports actual on-disk usage. Not `-b`, which is
        // shorthand for --apparent-size and would report the logical size — for a
        // sparse image that is exactly the wrong number. `-s` is omitted because
        // it conflicts with --all.
        var r = await shell.RunAsync("/usr/bin/du", ["--block-size=1", "--all", req.DisksDir], ct: ct);
        if (!r.Succeeded) return response;

        foreach (var line in r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            if (tab < 0) continue;
            var path = line[(tab + 1)..].Trim();
            if (!path.EndsWith(".img", StringComparison.Ordinal)) continue;
            if (!long.TryParse(line[..tab], out var bytes)) continue;

            response.Files.Add(new HostDiskFile { PathOnHost = path, SizeBytes = bytes });
        }
        return response;
    }

    private async Task<bool> SameInodeAsync(string a, string b, CancellationToken ct)
    {
        var ra = await shell.RunAsync("/usr/bin/stat", ["-c", "%i", a], ct: ct);
        var rb = await shell.RunAsync("/usr/bin/stat", ["-c", "%i", b], ct: ct);
        if (!ra.Succeeded || !rb.Succeeded) return false;
        return ra.Stdout.Trim() == rb.Stdout.Trim();
    }
}
