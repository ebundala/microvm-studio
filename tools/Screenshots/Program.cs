using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MicroVMStudio.App;
using MicroVMStudio.App.ViewModels;
using MicroVMStudio.App.Views;
using MicroVMStudio.Core;
using MicroVMStudio.Core.Data;
using MicroVMStudio.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// Maintenance check: SHOT_DB_UPGRADE=<path> opens that database through the
// normal start-up path (adds missing tables) and exits.
if (Environment.GetEnvironmentVariable("SHOT_DB_UPGRADE") is { Length: > 0 } upgradePath)
{
    var up = StudioHost.Build(o => { o.DatabasePath = upgradePath; o.ProxyPort = 47997; });
    await StudioHost.InitializeDatabaseAsync(up);
    Console.WriteLine("upgraded " + upgradePath);
    return 0;
}

// Renders the Images page with sample data into PNGs. Uses a throwaway database
// and recipe folder under /tmp, never starts the privileged helper, and reads the
// built-in recipes from this checkout's images/ tree.
var outDir = Path.GetFullPath(args.FirstOrDefault() ?? "docs/screenshots");
Directory.CreateDirectory(outDir);

var repo = FindRepoRoot();
var scratch = Directory.CreateTempSubdirectory("mvm-shots-");
var userRecipes = Path.Combine(scratch.FullName, "recipes");
var myRecipe = Path.Combine(userRecipes, "python-tools");
Directory.CreateDirectory(myRecipe);
File.WriteAllText(Path.Combine(myRecipe, "Dockerfile"), "FROM alpine:3.20\n");
File.WriteAllText(Path.Combine(myRecipe, "recipe.json"),
    "{\"title\":\"Python tools\",\"description\":\"Based on Alpine Linux. Adds python3, pip and uv for quick scripts.\"}");

// Only the recipes in git: local, untracked ones stay out of the docs.
var imagesCopy = Path.Combine(scratch.FullName, "images");
var git = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", "ls-files images")
{
    WorkingDirectory = repo,
    RedirectStandardOutput = true,
})!;
foreach (var file in git.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries))
{
    var target = Path.Combine(scratch.FullName, file);
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.Copy(Path.Combine(repo, file), target);
}
git.WaitForExit();

var host = StudioHost.Build(o =>
{
    o.DatabasePath = Path.Combine(scratch.FullName, "studio.db");
    o.ImagesSourceDir = imagesCopy;
    o.UserRecipesDir = userRecipes;
    o.BuildCacheDir = Path.Combine(scratch.FullName, "cache");
    o.ProxyPort = 47999; // never bound: the host is not started
});
await StudioHost.InitializeDatabaseAsync(host);

AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .WithInterFont()
    .SetupWithoutStarting();
Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;

// 1. First run: empty library, the one-click start is front and centre.
Shot("images-first-run.png", 1180, 1180, _ => Task.CompletedTask);

// 2. A build in progress, with its steps and log.
Run(() => Seed(host.Services, scratch.FullName));
Shot("images-building.png", 1180, 1500, vm =>
{
    vm.HasJob = true;
    vm.Building = true;
    vm.JobTitle = "Building Python tools";
    vm.JobElapsed = "1:42";
    vm.ShowLog = true;
    string[] stages = ["Prepare", "Docker build", "Export filesystem", "Install init", "Create ext4 image", "Add to library"];
    for (var i = 0; i < stages.Length; i++)
    {
        vm.Stages.Add(new StageViewModel(stages[i]) { State = i < 2 ? StageState.Done : i == 2 ? StageState.Active : StageState.Pending });
    }
    vm.LogText = string.Join('\n',
        ">>> Build context staged at ~/.cache/microvm-studio/context/python-tools",
        ">>> Building Docker image: mvm-stock-rootfs-python-tools:dev",
        "#8 [stage-1 3/6] RUN apk add --no-cache python3 py3-pip uv",
        "#8 DONE 9.4s",
        "#12 exporting to image",
        "#12 naming to docker.io/library/mvm-stock-rootfs-python-tools:dev done",
        ">>> Exporting rootfs to ~/.cache/microvm-studio/out/rootfs-staging-python-tools");
    return Task.CompletedTask;
});

if (Environment.GetEnvironmentVariable("SHOT_MISSING") == "1")
{
    Run(async () =>
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        db.Images.Add(new VmImage { Id = "u", Kind = ImageKind.Rootfs, Name = "ubuntu", Digest = "sha256:e78b34c47742a45dd137", PathOnHost = "/nonexistent/rootfs-ubuntu.ext4", DistroDir = "ubuntu", SizeBytes = 244_318_208, BuiltAt = DateTime.UtcNow.AddDays(-20) });
        await db.SaveChangesAsync();
    });
    Shot("images-missing.png", 1180, 1500, _ => Task.CompletedTask);
}

// Accessibility audit: every page in both themes, with banners, pills and the
// create dialog showing, so missing contrast is visible at a glance.
if (Environment.GetEnvironmentVariable("SHOT_AUDIT") == "1")
{
    foreach (var (variant, suffix) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
    {
        Application.Current!.RequestedThemeVariant = variant;

        Shot($"audit-images-{suffix}.png", 1180, 1250, vm =>
        {
            vm.Error = "Example error: the build of 'Python tools' failed (make exited with 2).";
            vm.Notice = "Example notice: Rootfs 'alpine' added to the library.";
            vm.MissingWarning = "Example warning: one image in the library is missing its file.";
            vm.HasJob = true;
            vm.Building = true;
            vm.JobTitle = "Building Python tools";
            vm.JobElapsed = "0:42";
            string[] stages = ["Prepare", "Docker build", "Export filesystem", "Install init"];
            for (var i = 0; i < stages.Length; i++)
            {
                vm.Stages.Add(new StageViewModel(stages[i]) { State = i == 0 ? StageState.Done : i == 1 ? StageState.Failed : i == 2 ? StageState.Active : StageState.Pending });
            }
            vm.ShowLog = true;
            vm.LogText = ">>> Building Docker image: mvm-stock-rootfs-python-tools:dev";
            return Task.CompletedTask;
        });

        var images = (IReadOnlyList<VmImage>)[
            new VmImage { Id = "k", Kind = ImageKind.Kernel, Name = "vmlinux", Digest = "sha256:1", PathOnHost = "/k" },
            new VmImage { Id = "a", Kind = ImageKind.Rootfs, Name = "alpine", Digest = "sha256:2", PathOnHost = "/a" }];
        var list = new VmListViewModel(host.Services);
        foreach (var (name, status) in new[] { ("web", VmStatus.Running), ("agent", VmStatus.Booting), ("ubuntu", VmStatus.BootFailed), ("scratch", VmStatus.Stopped) })
        {
            list.Items.Add(new VmRowViewModel(new Vm { Id = name, Name = name, Status = status, Vcpu = 1, MemoryMib = 1024, PrivateIp = "10.100.0.4", PrimaryPort = 8080, LastStateChangeAt = DateTime.UtcNow.AddMinutes(-12) }));
        }
        list.Error = "Example error: the helper is not connected.";
        ShotView($"audit-vms-{suffix}.png", 1180, 700, new VmListView { DataContext = list });

        list.CreateForm = new VmCreateViewModel(images, [], _ => Task.CompletedTask, () => { }) { Error = "Example error: a VM named 'web' already exists." };
        ShotView($"audit-create-{suffix}.png", 1180, 900, new VmListView { DataContext = list });
        list.CreateForm = null;

        var disks = new DisksViewModel(host.Services);
        Run(disks.RefreshAsync);
        SampleOrphans(disks.OrphanDisks);
        disks.Error = "Example error: could not list disk files.";
        ShotView($"audit-disks-{suffix}.png", 1180, 600, new DisksView { DataContext = disks });

        SeedVm();
        var detail = new VmDetailViewModel(host.Services, "vm-audit");
        Run(detail.RefreshAsync);
        Run(() => detail.StartChangeImageCommand.ExecuteAsync(null));
        detail.NewRootfs = detail.RootfsChoices.First(i => i.Name == "ubuntu");
        ShotView($"audit-change-image-{suffix}.png", 560, 900, new VmDetailView { DataContext = detail });

        SeedSnapshots();
        var snaps = new VmDetailViewModel(host.Services, "vm-audit");
        Run(snaps.RefreshAsync);
        snaps.Snapshots[0].Pending = SnapshotAction.Restore;
        var snapsView = new VmDetailView { DataContext = snaps };
        var snapWindow = new Window { Width = 560, Height = 760, Content = snapsView };
        snapWindow.Show();
        Pump();
        snapsView.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        Pump();
        using (var frame = snapWindow.CaptureRenderedFrame()!) frame.Save(Path.Combine(outDir, $"audit-snapshots-{suffix}.png"));
        snapWindow.Close();
        Console.WriteLine($"audit-snapshots-{suffix}.png");

        var resize = new VmDetailViewModel(host.Services, "vm-audit");
        Run(resize.RefreshAsync);
        resize.StartResizeDiskCommand.Execute(null);
        ShotView($"audit-resize-disk-{suffix}.png", 560, 720, new VmDetailView { DataContext = resize });

        var hostPage = new HostViewModel(host.Services, () => Task.CompletedTask);
        hostPage.AdoptionSummary = "Example: adopted 2 running VMs from the last session.";
        hostPage.Error = "Example error: helper did not answer.";
        hostPage.OrphanVeths.Add("veth-mvm-1a2b3c");
        SampleOrphans(hostPage.OrphanDisks);
        ShotView($"audit-host-{suffix}.png", 1180, 1100, new HostView { DataContext = hostPage });
    }
}

// A VM "dev" (alpine, with an ubuntu image to switch to) and two snapshots of
// it, for the VM screens. Idempotent.
void SeedVm()
{
    Run(async () =>
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        if (await db.Vms.AnyAsync(v => v.Id == "vm-audit")) return;
        var ubuntuPath = Path.Combine(scratch.FullName, "rootfs-ubuntu.ext4");
        File.WriteAllText(ubuntuPath, "");
        db.Images.Add(new VmImage { Id = "u2", Kind = ImageKind.Rootfs, Name = "ubuntu", Digest = "sha256:u2", PathOnHost = ubuntuPath, DistroDir = "ubuntu", BuiltAt = DateTime.UtcNow });
        db.Disks.Add(new VmDisk { Id = "d-audit", PathOnHost = Path.Combine(scratch.FullName, "d.img"), SizeGib = 5, CreatedAt = DateTime.UtcNow });
        db.Vms.Add(new Vm { Id = "vm-audit", Name = "dev", Status = VmStatus.Running, DesiredStatus = VmDesiredStatus.Running, DiskId = "d-audit", Vcpu = 1, MemoryMib = 1024, KernelImageId = "k", RootfsImageId = "a", PrimaryPort = 8080, PrivateIp = "10.100.0.4", CreatedAt = DateTime.UtcNow, LastStateChangeAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    });
}

void SeedSnapshots()
{
    Run(async () =>
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        if (await db.Snapshots.AnyAsync()) return;
        db.Snapshots.Add(new VmSnapshot { Id = "s1", VmId = "vm-audit", Name = "Before upgrading Python", PathOnHost = "/x/s1.img", DiskSizeGib = 5, UsedBytes = 412_000_000, KernelImageId = "k", RootfsImageId = "a", CreatedAt = DateTime.UtcNow.AddHours(-3) });
        db.Snapshots.Add(new VmSnapshot { Id = "s2", VmId = "vm-audit", Name = "Snapshot 2026-11-28 09:12", PathOnHost = "/x/s2.img", DiskSizeGib = 5, UsedBytes = 138_000_000, KernelImageId = "k", RootfsImageId = "a", CreatedAt = DateTime.UtcNow.AddDays(-2) });
        await db.SaveChangesAsync();
    });
}

// Website screenshots: clean (no example banners), light and dark.
if (Environment.GetEnvironmentVariable("SHOT_DOCS") == "1")
{
    SeedVm();
    SeedSnapshots();
    foreach (var (variant, suffix) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
    {
        Application.Current!.RequestedThemeVariant = variant;

        // VM list with dev selected: list on the left, its detail on the right.
        var list = new VmListViewModel(host.Services);
        Run(list.RefreshAsync);
        foreach (var (name, status) in new[] { ("agent", VmStatus.Running), ("scratch", VmStatus.Stopped) })
        {
            list.Items.Add(new VmRowViewModel(new Vm { Id = name, Name = name, Status = status, Vcpu = 2, MemoryMib = 2048, PrivateIp = status == VmStatus.Running ? "10.100.0.5" : null, PrimaryPort = 8080, LastStateChangeAt = DateTime.UtcNow.AddHours(-5) }));
        }
        list.Selected = list.Items.First(i => i.Id == "vm-audit");
        Run(() => list.Detail!.RefreshAsync());
        ShotView($"vms-{suffix}.png", 1280, 470, new VmListView { DataContext = list });

        var snaps = new VmDetailViewModel(host.Services, "vm-audit");
        Run(snaps.RefreshAsync);
        var snapsView = new VmDetailView { DataContext = snaps };
        var w = new Window { Width = 560, Height = 640, Content = snapsView };
        w.Show();
        Pump();
        snapsView.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        Pump();
        using (var frame = w.CaptureRenderedFrame()!) frame.Save(Path.Combine(outDir, $"snapshots-{suffix}.png"));
        w.Close();
        Console.WriteLine($"snapshots-{suffix}.png");

        var change = new VmDetailViewModel(host.Services, "vm-audit");
        Run(change.RefreshAsync);
        Run(() => change.StartChangeImageCommand.ExecuteAsync(null));
        change.NewRootfs = change.RootfsChoices.First(i => i.Name == "ubuntu");
        ShotView($"change-image-{suffix}.png", 560, 860, new VmDetailView { DataContext = change });
    }
}

Console.WriteLine($"Wrote screenshots to {outDir}");
scratch.Delete(recursive: true);
return 0;

void Shot(string file, int width, int height, Func<ImagesViewModel, Task> arrange)
{
    var vm = new ImagesViewModel(host.Services);
    Run(vm.RefreshAsync);
    Run(() => arrange(vm));
    var window = new Window
    {
        Width = width,
        Height = height,
        Content = new ImagesView { DataContext = vm },
    };
    window.Show();
    Pump();
    using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame rendered");
    frame.Save(Path.Combine(outDir, file));
    window.Close();
    Console.WriteLine(file);
}

static async Task Seed(IServiceProvider services, string dir)
{
    // Real (empty) files: the library flags rows whose file is missing.
    var kernelPath = Path.Combine(dir, "vmlinux.bin");
    var rootfsPath = Path.Combine(dir, "rootfs-alpine.ext4");
    File.WriteAllText(kernelPath, "");
    File.WriteAllText(rootfsPath, "");
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
    db.Images.AddRange(
        new VmImage { Id = "k", Kind = ImageKind.Kernel, Name = "vmlinux", Digest = "sha256:4b1f0c9e7d2a5f3b8c6e1a9d", PathOnHost = kernelPath, SizeBytes = 38_357_896, BuiltAt = DateTime.UtcNow.AddDays(-2) },
        new VmImage { Id = "a", Kind = ImageKind.Rootfs, Name = "alpine", Digest = "sha256:9e3c7b21f0d8a4e6c2b5f1a7", PathOnHost = rootfsPath, DistroDir = "alpine", SizeBytes = 158_334_976, BuiltAt = DateTime.UtcNow.AddDays(-2) });
    await db.SaveChangesAsync();
}

// Avalonia owns the main thread's synchronization context once set up, so an
// await here would wait for a dispatcher nobody runs. Pump it instead.
static void Run(Func<Task> work)
{
    var task = work();
    var until = DateTime.UtcNow.AddSeconds(30);
    while (!task.IsCompleted && DateTime.UtcNow < until)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(10);
    }
    task.GetAwaiter().GetResult();
}

static void SampleOrphans(OrphanDisksViewModel target)
{
    target.Items.Clear();
    target.Items.Add(new OrphanDiskRowViewModel(new MicroVMStudio.Core.Orchestration.OrphanDisk(
        "d1", "/var/lib/microvm-studio/disks/0aa137ab-0c7f-4ac1-8e2f-41a5d29fbcfe.img", 5, 142_000_000, DateTime.UtcNow.AddDays(-1), true)));
    target.Items.Add(new OrphanDiskRowViewModel(new MicroVMStudio.Core.Orchestration.OrphanDisk(
        null, "/var/lib/microvm-studio/disks/7c1e90aa-55d1-4c6e-9a2f-3b8d7e6f1a20.img", null, 312_000_000, null, true)) { Confirming = true });
}

void ShotView(string file, int width, int height, Control view)
{
    var window = new Window { Width = width, Height = height, Content = view };
    window.Show();
    Pump();
    using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame rendered");
    frame.Save(Path.Combine(outDir, file));
    window.Close();
    Console.WriteLine(file);
}

static void Pump()
{
    for (var i = 0; i < 40; i++)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Thread.Sleep(20);
    }
}

static string FindRepoRoot()
{
    var dir = AppContext.BaseDirectory;
    while (dir is not null && !File.Exists(Path.Combine(dir, "MicroVMStudio.slnx"))) dir = Path.GetDirectoryName(dir);
    return dir ?? throw new InvalidOperationException("Run from inside the repository.");
}
