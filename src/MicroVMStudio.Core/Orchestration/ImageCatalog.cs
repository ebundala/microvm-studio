using System.Diagnostics;
using Google.Protobuf;
using MicroVMStudio.Core.Data;
using MicroVMStudio.Core.Helper;
using MicroVMStudio.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mvm.Helper.V1;

namespace MicroVMStudio.Core.Orchestration;

/// <summary>
/// Use case 1: define rootfs images from the vendored build pipeline.
///
/// A build is `make` shelled out to as the *unprivileged* user, because it needs
/// the docker group and nothing more. Only the final artifact crosses the
/// privilege boundary — streamed to the helper, which content-addresses it into
/// the root-owned images directory and hands back a digest to register here.
///
/// Recipe discovery is a directory listing: a folder with a Dockerfile under
/// images/rootfs/distros/ (built-in) or the user's recipe folder appears in the
/// UI with no code change. That is the extension point. Users who would rather
/// not build at all can download the ready-made images published with each
/// release.
/// </summary>
public sealed class ImageCatalog(
    ISqliteWriter writer,
    HelperClient helper,
    IServiceScopeFactory scopes,
    IOptions<StudioOptions> options,
    ILogger<ImageCatalog> logger)
{
    private const int UploadChunkBytes = 256 * 1024;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };

    private readonly StudioOptions _options = options.Value;

    public async Task<IReadOnlyList<VmImage>> ListAsync(CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        return await db.Images.AsNoTracking()
            .OrderBy(i => i.Kind).ThenBy(i => i.Name)
            .ToListAsync(ct);
    }

    /// <summary>How many VMs reference each image, so the UI can block deletes.</summary>
    public async Task<IReadOnlyDictionary<string, int>> GetUsageAsync(CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();

        var kernels = await db.Vms.AsNoTracking()
            .GroupBy(v => v.KernelImageId)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var rootfs = await db.Vms.AsNoTracking()
            .GroupBy(v => v.RootfsImageId)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        // A snapshot restores the images it was taken with, so they count too.
        var snapKernels = await db.Snapshots.AsNoTracking()
            .GroupBy(s => s.KernelImageId).Select(g => new { Id = g.Key, Count = g.Count() }).ToListAsync(ct);
        var snapRootfs = await db.Snapshots.AsNoTracking()
            .GroupBy(s => s.RootfsImageId).Select(g => new { Id = g.Key, Count = g.Count() }).ToListAsync(ct);

        var usage = new Dictionary<string, int>();
        foreach (var row in kernels.Concat(rootfs).Concat(snapKernels).Concat(snapRootfs))
        {
            usage[row.Id] = usage.GetValueOrDefault(row.Id) + row.Count;
        }
        return usage;
    }

    // ── recipes ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Every buildable rootfs: the built-in recipes shipped with the app plus the
    /// user's own. A folder with a Dockerfile is a recipe — no registration step.
    /// </summary>
    public IReadOnlyList<ImageRecipe> ListRecipes()
    {
        var recipes = new List<ImageRecipe>();
        recipes.AddRange(LoadRecipes(Path.Combine(ResolveImagesSourceDir(), "rootfs", "distros"), RecipeSource.BuiltIn));

        // A user recipe with a built-in's name would be ambiguous in the image
        // list and the Docker tag, so CreateRecipe refuses that; skip any made by hand.
        var builtIn = recipes.Select(r => r.Name).ToHashSet();
        recipes.AddRange(LoadRecipes(_options.UserRecipesDir, RecipeSource.User)
            .Where(r => !builtIn.Contains(r.Name)));
        return recipes;
    }

    /// <summary>Kept for callers that only need names.</summary>
    public IReadOnlyList<string> ListDistros() => [.. ListRecipes().Select(r => r.Name)];

    /// <summary>
    /// Copies a recipe into the user's recipe folder under a new name, ready to
    /// edit. Paths in the Dockerfile that name the old folder are rewritten so
    /// the copy builds as-is.
    /// </summary>
    public ImageRecipe CreateRecipe(ImageRecipe from, string title)
    {
        var name = RecipeNames.Slugify(title);
        if (RecipeNames.Validate(name) is { } problem) throw new ArgumentException(problem);
        if (ListRecipes().Any(r => r.Name == name))
        {
            throw new InvalidOperationException($"A recipe named '{name}' already exists.");
        }

        var dir = Path.Combine(_options.UserRecipesDir, name);
        RecipeFiles.CopyTree(from.Directory, dir);

        var dockerfile = Path.Combine(dir, "Dockerfile");
        File.WriteAllText(dockerfile, File.ReadAllText(dockerfile)
            .Replace($"distros/{from.Name}/", $"distros/{name}/", StringComparison.Ordinal));
        RecipeFiles.Save(dir, title.Trim(), from.Description is { Length: > 0 }
            ? $"Based on {from.Title}. {from.Description}"
            : $"Based on {from.Title}.");

        return RecipeFiles.Load(dir, RecipeSource.User)!;
    }

    public void DeleteRecipe(ImageRecipe recipe)
    {
        if (!recipe.IsUser) throw new InvalidOperationException("Built-in recipes cannot be deleted.");
        Directory.Delete(recipe.Directory, recursive: true);
    }

    public Task<IReadOnlyList<BuildPrerequisite>> CheckBuildPrerequisitesAsync(CancellationToken ct = default) =>
        Prerequisites.CheckAsync(ct);

    // ── builds ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds a recipe's rootfs and registers the result. Build output is
    /// streamed line by line, and the current step reported through
    /// <paramref name="onStage"/>: a rootfs build takes minutes and a silent
    /// progress bar is useless for diagnosing a failing Dockerfile.
    ///
    /// The build runs in a staged copy under the user's cache, never in the
    /// source tree, so it works the same from a read-only package install.
    /// </summary>
    public async Task<VmImage> BuildRootfsAsync(
        string distro, Action<string> onOutput, CancellationToken ct = default, Action<int>? onStage = null)
    {
        var recipe = ListRecipes().FirstOrDefault(r => r.Name == distro)
            ?? throw new ImageBuildException($"No recipe named '{distro}'.");

        onStage?.Invoke(0);
        var context = StageBuildContext(recipe);
        var outDir = Path.Combine(_options.BuildCacheDir, "out");
        onOutput($">>> Build context staged at {context}");

        void Output(string line)
        {
            onOutput(line);
            if (BuildStages.RootfsStageFor(line) is { } stage) onStage?.Invoke(stage);
        }

        var exitCode = await RunMakeAsync(context, ["all", $"DISTRO={distro}", $"BUILD_DIR={outDir}"], Output, ct);
        if (exitCode != 0)
        {
            throw new ImageBuildException(
                $"The build of '{recipe.Title}' failed (make exited with {exitCode}). The log shows the failing step.");
        }

        var artifact = Path.Combine(outDir, $"rootfs-{distro}.ext4");
        if (!File.Exists(artifact))
        {
            throw new ImageBuildException(
                $"The build reported success but produced no artifact at {artifact}.");
        }

        Output($">>> Registering {Path.GetFileName(artifact)} in the image library…");
        var image = await RegisterAsync(artifact, ImageKind.Rootfs, distro, "ext4", distro, ct);

        // The library now holds its own copy; the staging tree is the bulk of
        // the cache and is rebuilt from the Docker image next time anyway.
        TryDelete(Path.Combine(outDir, $"rootfs-staging-{distro}"));
        TryDelete(Path.Combine(outDir, $"rootfs-staging-{distro}.fakeroot"));
        return image;
    }

    /// <summary>Downloads the Firecracker CI kernel and registers it.</summary>
    public async Task<VmImage> BuildKernelAsync(
        Action<string> onOutput, CancellationToken ct = default)
    {
        var kernelDir = Path.Combine(ResolveImagesSourceDir(), "kernel");
        var outDir = Path.Combine(_options.BuildCacheDir, "out");
        Directory.CreateDirectory(outDir);

        var exitCode = await RunMakeAsync(kernelDir, [$"BUILD_DIR={outDir}"], onOutput, ct);
        if (exitCode != 0) throw new ImageBuildException($"The kernel download failed (make exited with {exitCode}).");

        var artifact = Path.Combine(outDir, "vmlinux.bin");
        if (!File.Exists(artifact))
        {
            throw new ImageBuildException($"No kernel produced at {artifact}.");
        }

        return await RegisterAsync(artifact, ImageKind.Kernel, "vmlinux", "bin", null, ct);
    }

    // ── ready-made images ───────────────────────────────────────────────────

    /// <summary>Images published with each release: the kernel and the recipes that name an asset.</summary>
    public IReadOnlyList<PrebuiltImage> ListPrebuilt()
    {
        var list = new List<PrebuiltImage> { new("vmlinux.bin.gz", ImageKind.Kernel, "vmlinux", "Linux kernel", null) };
        list.AddRange(ListRecipes()
            .Where(r => r.PrebuiltAsset is not null)
            .Select(r => new PrebuiltImage(r.PrebuiltAsset!, ImageKind.Rootfs, r.Name, r.Title, r.Name)));
        return list;
    }

    /// <summary>
    /// Downloads a ready-made image from the latest release, checks it against
    /// the release's SHA256SUMS and registers it. No Docker needed.
    /// </summary>
    public async Task<VmImage> DownloadPrebuiltAsync(
        PrebuiltImage prebuilt, Action<string> onOutput, Action<int> onStage, Action<double> onPercent,
        CancellationToken ct = default)
    {
        var baseUrl = _options.PrebuiltImagesUrl.TrimEnd('/');
        var dir = Path.Combine(_options.BuildCacheDir, "downloads");
        Directory.CreateDirectory(dir);
        var gzPath = Path.Combine(dir, prebuilt.Asset);
        var outPath = Path.Combine(dir, prebuilt.Asset[..^3]);

        try
        {
            onStage(0);
            onOutput($">>> Fetching checksums from {baseUrl}/SHA256SUMS");
            var sums = await Http.GetStringAsync($"{baseUrl}/SHA256SUMS", ct);
            var expected = sums.Split('\n')
                .Select(l => l.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .FirstOrDefault(p => p.Length == 2 && p[1].TrimStart('*') == prebuilt.Asset)?[0]
                ?? throw new ImageBuildException($"The latest release has no {prebuilt.Asset}.");

            onOutput($">>> Downloading {prebuilt.Asset}");
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256);
            using (var response = await Http.GetAsync($"{baseUrl}/{prebuilt.Asset}",
                       HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(gzPath);
                var buffer = new byte[UploadChunkBytes];
                long done = 0;
                var lastReport = 0L;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.AppendData(buffer, 0, read);
                    done += read;
                    if (total is > 0 && done - lastReport > 512 * 1024)
                    {
                        lastReport = done;
                        onPercent(100.0 * done / total.Value);
                    }
                }
                onPercent(100);
                onOutput($">>> Downloaded {done / (1024 * 1024)} MiB");
            }

            onStage(1);
            var actual = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new ImageBuildException(
                    $"Checksum mismatch for {prebuilt.Asset}: expected {expected}, got {actual}. Nothing was installed.");
            }
            onOutput($">>> SHA256 ok ({actual[..12]}…)");

            onStage(2);
            onOutput($">>> Unpacking to {outPath}");
            await using (var gz = new System.IO.Compression.GZipStream(File.OpenRead(gzPath),
                             System.IO.Compression.CompressionMode.Decompress))
            await using (var target = File.Create(outPath))
            {
                await gz.CopyToAsync(target, ct);
            }

            onStage(3);
            onOutput(">>> Adding to the image library…");
            return prebuilt.Kind == ImageKind.Kernel
                ? await RegisterAsync(outPath, ImageKind.Kernel, prebuilt.Name, "bin", null, ct)
                : await RegisterAsync(outPath, ImageKind.Rootfs, prebuilt.Name, "ext4", prebuilt.Distro, ct);
        }
        finally
        {
            TryDelete(gzPath);
            TryDelete(outPath);
        }
    }

    /// <summary>Registers a file the user already has, without building anything.</summary>
    public Task<VmImage> ImportAsync(
        string path, ImageKind kind, string name, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"No such file: {path}", path);

        var extension = kind == ImageKind.Kernel ? "bin" : "ext4";
        return RegisterAsync(path, kind, name, extension, null, ct);
    }

    public async Task DeleteAsync(string imageId, CancellationToken ct = default)
    {
        var usage = await GetUsageAsync(ct);
        if (usage.TryGetValue(imageId, out var count) && count > 0)
        {
            throw new InvalidOperationException(
                $"{count} VM(s) or snapshot(s) still use this image. Delete them first.");
        }

        var path = await writer.WriteAsync(async (db, c) =>
        {
            var image = await db.Images.FirstOrDefaultAsync(i => i.Id == imageId, c);
            if (image is null) return null;

            db.Images.Remove(image);
            await db.SaveChangesAsync(c);
            return image.PathOnHost;
        }, ct);

        if (path is null) return;

        await helper.Client.DeleteImageFileAsync(new DeleteImageFileRequest
        {
            TraceId = Guid.NewGuid().ToString("N")[..12],
            PathOnHost = path,
        }, cancellationToken: ct);
    }

    // ── internals ───────────────────────────────────────────────────────────

    private async Task<VmImage> RegisterAsync(
        string artifactPath, ImageKind kind, string name, string extension,
        string? distroDir, CancellationToken ct)
    {
        var written = await UploadAsync(artifactPath, kind, name, extension, ct);
        var sizeBytes = new FileInfo(artifactPath).Length;

        return await writer.WriteAsync(async (db, c) =>
        {
            // Content-addressed, so rebuilding an unchanged Dockerfile yields the
            // same digest and simply refreshes the existing row rather than
            // accumulating duplicates.
            var existing = await db.Images.FirstOrDefaultAsync(i => i.Digest == written.Digest, c);

            // A library row whose file has disappeared from disk is repaired in
            // place rather than duplicated: VMs reference images by row id, so
            // re-downloading or rebuilding the same image makes them bootable again.
            if (existing is null)
            {
                var candidates = await db.Images.Where(i => i.Kind == kind && i.Name == name).ToListAsync(c);
                existing = candidates.FirstOrDefault(i => !File.Exists(i.PathOnHost));
                if (existing is not null)
                {
                    logger.LogInformation("Repairing {Kind} image {Name}: file {Old} was missing, now {New}",
                        kind, name, existing.PathOnHost, written.PathOnHost);
                    existing.Digest = written.Digest;
                }
            }

            if (existing is not null)
            {
                existing.Name = name;
                existing.PathOnHost = written.PathOnHost;
                existing.DistroDir = distroDir;
                existing.SizeBytes = sizeBytes;
                existing.BuiltAt = DateTime.UtcNow;
                await db.SaveChangesAsync(c);
                return existing;
            }

            var image = new VmImage
            {
                Id = Guid.NewGuid().ToString(),
                Kind = kind,
                Name = name,
                Digest = written.Digest,
                PathOnHost = written.PathOnHost,
                DistroDir = distroDir,
                SizeBytes = sizeBytes,
                BuiltAt = DateTime.UtcNow,
            };
            db.Images.Add(image);
            await db.SaveChangesAsync(c);

            logger.LogInformation("Registered {Kind} image {Name} ({Digest}) at {Path}",
                kind, name, written.Digest, written.PathOnHost);
            return image;
        }, ct);
    }

    private async Task<WriteImageFileResponse> UploadAsync(
        string sourcePath, ImageKind kind, string slug, string extension, CancellationToken ct)
    {
        using var call = helper.Client.WriteImageFile(cancellationToken: ct);

        // Client-streaming gRPC has no separate header message, so the first
        // chunk carries metadata with no payload and every chunk after is data.
        await call.RequestStream.WriteAsync(new WriteImageFileChunk
        {
            TraceId = Guid.NewGuid().ToString("N")[..12],
            ImagesDir = _options.ImagesDir,
            KindPrefix = kind == ImageKind.Kernel ? "kernel" : "rootfs",
            Slug = slug,
            Extension = extension,
        }, ct);

        await using (var source = File.OpenRead(sourcePath))
        {
            var buffer = new byte[UploadChunkBytes];
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await call.RequestStream.WriteAsync(new WriteImageFileChunk
                {
                    Data = ByteString.CopyFrom(buffer, 0, read),
                }, ct);
            }
        }

        await call.RequestStream.CompleteAsync();
        return await call.ResponseAsync;
    }

    private static async Task<int> RunMakeAsync(
        string workingDir, string[] args, Action<string> onOutput, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/make",
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutput(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutput(e.Data); };

        if (!proc.Start()) throw new ImageBuildException("Failed to start make.");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw;
        }

        return proc.ExitCode;
    }

    /// <summary>
    /// Lays out a Docker build context for one recipe under the cache:
    /// the shared rootfs Makefile, init.go and go.mod, plus the recipe folder at
    /// distros/&lt;name&gt;/. Only that recipe is copied, keeping the context small.
    /// </summary>
    private string StageBuildContext(ImageRecipe recipe)
    {
        var rootfsSrc = Path.Combine(ResolveImagesSourceDir(), "rootfs");
        var context = Path.Combine(_options.BuildCacheDir, "context", recipe.Name);
        TryDelete(context);
        Directory.CreateDirectory(context);

        foreach (var file in new[] { "Makefile", "init.go", "go.mod", "go.sum" })
        {
            var src = Path.Combine(rootfsSrc, file);
            if (!File.Exists(src)) continue;
            var dst = Path.Combine(context, file);
            File.Copy(src, dst, overwrite: true);
            File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
        }
        // Shared helpers every image gets (see the Makefile).
        var lifecycle = Path.Combine(rootfsSrc, "lifecycle");
        if (Directory.Exists(lifecycle)) RecipeFiles.CopyTree(lifecycle, Path.Combine(context, "lifecycle"));
        RecipeFiles.CopyTree(recipe.Directory, Path.Combine(context, "distros", recipe.Name));
        return context;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { /* best effort: cache cleanup only */ }
        catch (UnauthorizedAccessException) { }
    }

    private static IEnumerable<ImageRecipe> LoadRecipes(string dir, RecipeSource source) =>
        Directory.Exists(dir)
            ? Directory.EnumerateDirectories(dir)
                .Order(StringComparer.Ordinal)
                .Select(d => RecipeFiles.Load(d, source))
                .OfType<ImageRecipe>()
            : [];

    /// <summary>
    /// Locates the vendored images/ tree. It sits beside the app when installed
    /// and two levels up from bin/ when running from a build directory, so both
    /// are probed rather than requiring configuration to run from source.
    /// </summary>
    private string ResolveImagesSourceDir()
    {
        if (Path.IsPathRooted(_options.ImagesSourceDir)) return _options.ImagesSourceDir;

        var probe = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && probe is not null; i++)
        {
            var candidate = Path.Combine(probe, _options.ImagesSourceDir);
            if (Directory.Exists(Path.Combine(candidate, "rootfs"))) return candidate;
            probe = Path.GetDirectoryName(probe.TrimEnd('/'));
        }

        throw new ImageBuildException(
            $"Could not find the '{_options.ImagesSourceDir}' build tree relative to "
            + $"{AppContext.BaseDirectory}. Set ImagesSourceDir to an absolute path.");
    }
}

public sealed class ImageBuildException(string message) : Exception(message);
