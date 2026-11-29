using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MicroVMStudio.Core.Orchestration;

public enum RecipeSource { BuiltIn, User }

/// <summary>
/// A buildable rootfs: one folder holding a Dockerfile, plus an optional
/// recipe.json with a friendly title and description. Built-in recipes ship
/// with the app (read-only when installed); user recipes live in
/// <see cref="StudioOptions.UserRecipesDir"/> and are the user's to edit.
/// </summary>
public sealed record ImageRecipe(
    string Name,
    string Title,
    string Description,
    RecipeSource Source,
    string Directory,
    string? PrebuiltAsset)
{
    public bool IsUser => Source == RecipeSource.User;
    public string DockerfilePath => Path.Combine(Directory, "Dockerfile");
}

internal sealed record RecipeMetadata(string? Title, string? Description, string? Prebuilt);

/// <summary>A ready-made image published with each release.</summary>
public sealed record PrebuiltImage(string Asset, Models.ImageKind Kind, string Name, string Title, string? Distro);

/// <summary>One host tool the build pipeline needs, and how to fix it if missing.</summary>
public sealed record BuildPrerequisite(string Name, bool Ok, string Detail, string? Fix);

/// <summary>
/// The steps a rootfs build goes through, in order. The build is `make`, so the
/// current step is recognised from the `>>>` lines the Makefile prints.
/// </summary>
public static class BuildStages
{
    public static readonly IReadOnlyList<string> Rootfs =
        ["Prepare", "Docker build", "Export filesystem", "Install init", "Create ext4 image", "Add to library"];

    public static readonly IReadOnlyList<string> Download =
        ["Download", "Verify checksum", "Unpack", "Add to library"];

    /// Returns the index of the rootfs stage a log line starts, or null.
    public static int? RootfsStageFor(string line)
    {
        if (!line.StartsWith(">>>", StringComparison.Ordinal)) return null;
        if (line.Contains("Building Docker image", StringComparison.Ordinal)) return 1;
        if (line.Contains("Exporting rootfs", StringComparison.Ordinal)) return 2;
        if (line.Contains("Wiring /sbin/init", StringComparison.Ordinal)) return 3;
        if (line.Contains("Staged content", StringComparison.Ordinal)
            || line.Contains("SIZE_MB=", StringComparison.Ordinal)
            || line.Contains("ext4 image at", StringComparison.Ordinal)) return 4;
        if (line.Contains("Registering", StringComparison.Ordinal)) return 5;
        return null;
    }
}

public static partial class RecipeNames
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex ValidName();

    /// Recipe names become Docker tags, file names and Makefile variables, so
    /// they are kept to lower-case letters, digits and dashes.
    public static string? Validate(string name) => ValidName().IsMatch(name)
        ? null
        : "Use 1-40 lower-case letters, digits or dashes, starting with a letter or digit.";

    public static string Slugify(string text)
    {
        var slug = Regex.Replace(text.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length > 40 ? slug[..40].TrimEnd('-') : slug;
    }
}

internal static class RecipeFiles
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static ImageRecipe? Load(string dir, RecipeSource source)
    {
        if (!File.Exists(Path.Combine(dir, "Dockerfile"))) return null;
        var name = Path.GetFileName(dir.TrimEnd('/'));

        RecipeMetadata? meta = null;
        var metaPath = Path.Combine(dir, "recipe.json");
        if (File.Exists(metaPath))
        {
            try { meta = JsonSerializer.Deserialize<RecipeMetadata>(File.ReadAllText(metaPath), Json); }
            catch (JsonException) { /* a broken recipe.json must not hide the recipe */ }
        }

        return new ImageRecipe(
            name,
            string.IsNullOrWhiteSpace(meta?.Title) ? name : meta.Title,
            meta?.Description ?? "",
            source,
            dir,
            source == RecipeSource.BuiltIn ? meta?.Prebuilt : null);
    }

    public static void Save(string dir, string title, string description) =>
        File.WriteAllText(Path.Combine(dir, "recipe.json"),
            JsonSerializer.Serialize(new RecipeMetadata(title, description, null), Json) + "\n");

    /// Copies a tree keeping modification times, so make can tell unchanged
    /// inputs from changed ones across builds.
    public static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        }
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            File.Copy(file, target, overwrite: true);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
            File.SetUnixFileMode(target, File.GetUnixFileMode(file) | UnixFileMode.UserWrite);
        }
    }
}

internal static class Prerequisites
{
    public static async Task<IReadOnlyList<BuildPrerequisite>> CheckAsync(CancellationToken ct)
    {
        var results = new List<BuildPrerequisite>
        {
            Tool("make", ["/usr/bin/make"], "sudo apt install make"),
            Tool("mkfs.ext4", ["/usr/sbin/mkfs.ext4", "/sbin/mkfs.ext4", "/usr/bin/mkfs.ext4"], "sudo apt install e2fsprogs"),
            Tool("tar", ["/usr/bin/tar", "/bin/tar"], "sudo apt install tar"),
            Tool("curl", ["/usr/bin/curl"], "sudo apt install curl"),
            // Lets an unprivileged build give the image root-owned files.
            Tool("fakeroot", ["/usr/bin/fakeroot"], "sudo apt install fakeroot"),
        };

        var docker = Find(["/usr/bin/docker", "/usr/local/bin/docker", "/snap/bin/docker"]);
        if (docker is null)
        {
            results.Add(new("Docker", false, "not installed",
                "Install Docker Engine: https://docs.docker.com/engine/install/"));
        }
        else
        {
            var (exit, output) = await RunAsync(docker, ["info", "--format", "{{.ServerVersion}}"], ct);
            if (exit == 0)
            {
                results.Add(new("Docker", true, $"engine {output.Trim()}", null));
            }
            else if (output.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new("Docker", false, "your user cannot reach the Docker daemon",
                    "sudo usermod -aG docker $USER   (then log out and back in)"));
            }
            else
            {
                results.Add(new("Docker", false, "the Docker daemon is not running",
                    "sudo systemctl enable --now docker"));
            }
        }
        return results;
    }

    private static BuildPrerequisite Tool(string name, string[] paths, string fix)
    {
        var found = Find(paths);
        return found is null
            ? new(name, false, "not found", fix)
            : new(name, true, found, null);
    }

    private static string? Find(string[] paths) => paths.FirstOrDefault(File.Exists);

    private static async Task<(int, string)> RunAsync(string file, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            return (proc.ExitCode, await stdout + await stderr);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            return (-1, ex.Message);
        }
    }
}
