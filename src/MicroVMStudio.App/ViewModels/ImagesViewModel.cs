using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MicroVMStudio.Core.Models;
using MicroVMStudio.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;

namespace MicroVMStudio.App.ViewModels;

/// <summary>
/// Use case 1: get kernel and rootfs images, the friendly way.
///
/// Three routes, from least to most effort:
///  1. Download a ready-made image from the latest release (no Docker).
///  2. Build a recipe (a folder with a Dockerfile) with one click.
///  3. Customize a recipe: copy it to "My recipes", edit the Dockerfile, build.
///
/// Every job shows its steps, elapsed time and the full log, so a slow or
/// failing build is never a mystery.
/// </summary>
public partial class ImagesViewModel : ViewModelBase
{
    private readonly ImageCatalog _catalog;
    private CancellationTokenSource? _job;
    private DispatcherTimer? _clock;
    private DateTime _jobStarted;

    [ObservableProperty] public partial bool Building { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial string? Notice { get; set; }
    [ObservableProperty] public partial string? MissingWarning { get; set; }

    // job progress
    [ObservableProperty] public partial string JobTitle { get; set; } = "";
    [ObservableProperty] public partial string JobElapsed { get; set; } = "";
    [ObservableProperty] public partial double JobPercent { get; set; }
    [ObservableProperty] public partial bool JobHasPercent { get; set; }
    [ObservableProperty] public partial bool ShowLog { get; set; }
    [ObservableProperty] public partial bool HasJob { get; set; }
    [ObservableProperty] public partial string LogText { get; set; } = "";
    private bool _logDirty;

    // prerequisites
    [ObservableProperty] public partial bool PrerequisitesOk { get; set; } = true;
    [ObservableProperty] public partial string PrerequisitesSummary { get; set; } = "Checking build tools…";

    // library state
    [ObservableProperty] public partial bool HasKernel { get; set; }
    [ObservableProperty] public partial bool HasRootfs { get; set; }

    // customize form
    [ObservableProperty] public partial RecipeCardViewModel? CustomizeFrom { get; set; }
    [ObservableProperty] public partial string NewRecipeTitle { get; set; } = "";

    // import form
    [ObservableProperty] public partial string ImportPath { get; set; } = "";
    [ObservableProperty] public partial string ImportName { get; set; } = "";
    [ObservableProperty] public partial ImageKind ImportKind { get; set; } = ImageKind.Rootfs;

    public bool ShowGettingStarted => !HasKernel || !HasRootfs;
    public string GettingStartedText => (HasKernel, HasRootfs) switch
    {
        (false, false) => "A VM needs a kernel and a root filesystem. Download both below — no Docker or build tools needed.",
        (false, true) => "You have a root filesystem but no kernel yet. Download the kernel to create VMs.",
        _ => "You have a kernel. Add a root filesystem: download one below, or build a recipe.",
    };

    public ObservableCollection<RecipeCardViewModel> Recipes { get; } = [];
    public ObservableCollection<PrebuiltRowViewModel> Prebuilt { get; } = [];
    public ObservableCollection<BuildPrerequisite> Prerequisites { get; } = [];
    public ObservableCollection<StageViewModel> Stages { get; } = [];
    public ObservableCollection<ImageRowViewModel> Images { get; } = [];

    /// Streamed job output. A rootfs build takes minutes; without this the UI
    /// would look hung and a failing Dockerfile would be undiagnosable.
    public ObservableCollection<string> BuildLog { get; } = [];

    public string RecipesFolder { get; }

    public ImagesViewModel(IServiceProvider services)
    {
        _catalog = services.GetRequiredService<ImageCatalog>();
        RecipesFolder = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MicroVMStudio.Core.StudioOptions>>()
            .Value.UserRecipesDir;
        LoadRecipes();
        _ = CheckPrerequisitesAsync();
    }

    partial void OnHasKernelChanged(bool value) => NotifyGettingStarted();
    partial void OnHasRootfsChanged(bool value) => NotifyGettingStarted();

    private void NotifyGettingStarted()
    {
        OnPropertyChanged(nameof(ShowGettingStarted));
        OnPropertyChanged(nameof(GettingStartedText));
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        LoadRecipes();
        await LoadLibraryAsync();
        await CheckPrerequisitesAsync();
    }

    private void LoadRecipes()
    {
        try
        {
            Recipes.Clear();
            foreach (var recipe in _catalog.ListRecipes()) Recipes.Add(new RecipeCardViewModel(recipe));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    private async Task LoadLibraryAsync()
    {
        try
        {
            var images = await _catalog.ListAsync();
            var usage = await _catalog.GetUsageAsync();

            Images.Clear();
            foreach (var image in images)
            {
                Images.Add(new ImageRowViewModel(
                    image, usage.TryGetValue(image.Id, out var count) ? count : 0));
            }
            // A row whose file is gone is not usable: it must not count as
            // "installed", or the one-click start would skip what is missing.
            var present = images.Where(i => System.IO.File.Exists(i.PathOnHost)).ToList();
            HasKernel = present.Any(i => i.Kind == ImageKind.Kernel);
            HasRootfs = present.Any(i => i.Kind == ImageKind.Rootfs);

            var missing = images.Count - present.Count;
            MissingWarning = missing == 0 ? null : missing == 1
                    ? "One image in the library is missing its file, so VMs using it cannot boot. Download or build it again below; those VMs will use the new copy."
                    : $"{missing} images in the library are missing their files, so VMs using them cannot boot. Download or build them again below; those VMs will use the new copies.";

            var installed = present.Select(i => (i.Kind, i.Name)).ToHashSet();
            Prebuilt.Clear();
            foreach (var p in _catalog.ListPrebuilt())
            {
                Prebuilt.Add(new PrebuiltRowViewModel(p, installed.Contains((p.Kind, p.Name))));
            }

            foreach (var card in Recipes)
            {
                card.Built = present.FirstOrDefault(i => i.Kind == ImageKind.Rootfs && i.DistroDir == card.Recipe.Name)
                    is { } built ? $"In library · built {built.BuiltAt.ToLocalTime():yyyy-MM-dd HH:mm}" : null;
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private async Task CheckPrerequisitesAsync()
    {
        PrerequisitesSummary = "Checking build tools…";
        var results = await _catalog.CheckBuildPrerequisitesAsync();
        Prerequisites.Clear();
        foreach (var r in results) Prerequisites.Add(r);

        var missing = results.Where(r => !r.Ok).Select(r => r.Name).ToList();
        PrerequisitesOk = missing.Count == 0;
        PrerequisitesSummary = PrerequisitesOk
            ? "Build tools ready: " + string.Join(", ", results.Select(r => r.Name))
            : $"Building recipes needs {string.Join(", ", missing)}. Downloads still work.";
    }

    // ── jobs ────────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task BuildRecipeAsync(RecipeCardViewModel card)
    {
        if (Building) return;
        if (!PrerequisitesOk)
        {
            Error = "Fix the missing build tools listed above first, then press Check again.";
            return;
        }
        await RunJobAsync($"Building {card.Title}", BuildStages.Rootfs, hasPercent: false,
            (log, stage, _, ct) => _catalog.BuildRootfsAsync(card.Recipe.Name, log, ct, stage));
    }

    [RelayCommand]
    private async Task DownloadPrebuiltAsync(PrebuiltRowViewModel row)
    {
        if (Building) return;
        await RunJobAsync($"Downloading {row.Title}", BuildStages.Download, hasPercent: true,
            (log, stage, percent, ct) => _catalog.DownloadPrebuiltAsync(row.Image, log, stage, percent, ct));
    }

    /// Downloads every ready-made image the library is still missing for a first VM.
    [RelayCommand]
    private async Task QuickStartAsync()
    {
        var wanted = new List<PrebuiltRowViewModel>();
        if (!HasKernel) wanted.AddRange(Prebuilt.Where(p => p.Image.Kind == ImageKind.Kernel).Take(1));
        if (!HasRootfs) wanted.AddRange(Prebuilt.Where(p => p.Image.Kind == ImageKind.Rootfs).Take(1));
        foreach (var row in wanted)
        {
            await DownloadPrebuiltAsync(row);
            if (Error is not null) break;
        }
        if (Error is null && wanted.Count > 0) Notice = "Ready. Go to VMs and create your first VM.";
    }

    [RelayCommand]
    private async Task BuildKernelAsync()
    {
        if (Building) return;
        await RunJobAsync("Fetching the kernel with make", ["Download", "Add to library"], hasPercent: false,
            async (log, stage, _, ct) =>
            {
                stage(0);
                var image = await _catalog.BuildKernelAsync(l =>
                {
                    log(l);
                    if (l.StartsWith(">>> Kernel", StringComparison.Ordinal)) stage(1);
                }, ct);
                return image;
            });
    }

    [RelayCommand]
    private void CancelBuild() => _job?.Cancel();

    [RelayCommand]
    private void ToggleLog() => ShowLog = !ShowLog;

    [RelayCommand]
    private void DismissJob()
    {
        if (Building) return;
        HasJob = false;
        BuildLog.Clear();
        LogText = "";
        Stages.Clear();
    }

    private async Task RunJobAsync(
        string title, IReadOnlyList<string> stageNames, bool hasPercent,
        Func<Action<string>, Action<int>, Action<double>, CancellationToken, Task<VmImage>> job)
    {
        Building = true;
        HasJob = true;
        Error = null;
        Notice = null;
        JobTitle = title;
        JobHasPercent = hasPercent;
        JobPercent = 0;
        BuildLog.Clear();
        LogText = "";
        Stages.Clear();
        foreach (var name in stageNames) Stages.Add(new StageViewModel(name));

        _jobStarted = DateTime.UtcNow;
        // Ticks twice a second: updates the clock and flushes new log lines, so a
        // chatty docker build does not re-render the log once per line.
        _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
        {
            UpdateElapsed();
            FlushLog();
        });
        _clock.Start();
        UpdateElapsed();

        _job = new CancellationTokenSource();
        try
        {
            var image = await job(AppendLog, SetStage, p => Dispatcher.UIThread.Post(() => JobPercent = p), _job.Token);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var s in Stages) s.State = StageState.Done;
            });
            AppendLog(">>> Done.");
            JobTitle = $"{image.Name} is ready";
            Notice = $"{image.Kind} '{image.Name}' added to the library.";
        }
        catch (OperationCanceledException)
        {
            MarkActive(StageState.Failed);
            AppendLog(">>> Cancelled.");
            JobTitle = $"{title}: cancelled";
        }
        catch (Exception ex)
        {
            MarkActive(StageState.Failed);
            Error = ex.Message;
            AppendLog($">>> FAILED: {ex.Message}");
            JobTitle = $"{title}: failed";
            ShowLog = true;
        }
        finally
        {
            _clock?.Stop();
            UpdateElapsed();
            await Dispatcher.UIThread.InvokeAsync(FlushLog);
            _job?.Dispose();
            _job = null;
            Building = false;
            await LoadLibraryAsync();
        }
    }

    private void SetStage(int index) => Dispatcher.UIThread.Post(() =>
    {
        for (var i = 0; i < Stages.Count; i++)
        {
            Stages[i].State = i < index ? StageState.Done : i == index ? StageState.Active : StageState.Pending;
        }
    });

    private void MarkActive(StageState state) => Dispatcher.UIThread.Post(() =>
    {
        var active = Stages.FirstOrDefault(s => s.State == StageState.Active);
        if (active is not null) active.State = state;
    });

    private void UpdateElapsed()
    {
        var t = DateTime.UtcNow - _jobStarted;
        JobElapsed = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    private void AppendLog(string line) => Dispatcher.UIThread.Post(() =>
    {
        BuildLog.Add(line);
        while (BuildLog.Count > 2000) BuildLog.RemoveAt(0);
        _logDirty = true;
    }, DispatcherPriority.Background);

    private void FlushLog()
    {
        if (!_logDirty) return;
        _logDirty = false;
        LogText = string.Join('\n', BuildLog);
    }

    // ── recipes ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private void StartCustomize(RecipeCardViewModel card)
    {
        CustomizeFrom = card;
        NewRecipeTitle = $"My {card.Title}";
    }

    [RelayCommand]
    private void CancelCustomize() => CustomizeFrom = null;

    [RelayCommand]
    private void ConfirmCustomize()
    {
        if (CustomizeFrom is null) return;
        try
        {
            var created = _catalog.CreateRecipe(CustomizeFrom.Recipe, NewRecipeTitle);
            CustomizeFrom = null;
            LoadRecipes();
            _ = LoadLibraryAsync();
            Notice = $"Created '{created.Title}'. Edit its Dockerfile, then press Build.";
            OpenPath(created.Directory);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenFolder(RecipeCardViewModel card) => OpenPath(card.Recipe.Directory);

    [RelayCommand]
    private void OpenDockerfile(RecipeCardViewModel card) => OpenPath(card.Recipe.DockerfilePath);

    [RelayCommand]
    private void DeleteRecipe(RecipeCardViewModel card)
    {
        try
        {
            _catalog.DeleteRecipe(card.Recipe);
            LoadRecipes();
            _ = LoadLibraryAsync();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    private void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { path }, UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Error = $"Could not open {path}: {ex.Message}";
        }
    }

    // ── library ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task ImportAsync()
    {
        try
        {
            await _catalog.ImportAsync(ImportPath.Trim(), ImportKind, ImportName.Trim());
            ImportPath = "";
            ImportName = "";
            await LoadLibraryAsync();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(ImageRowViewModel row)
    {
        try
        {
            await _catalog.DeleteAsync(row.Id);
            await LoadLibraryAsync();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }
}

public partial class RecipeCardViewModel(ImageRecipe recipe) : ObservableObject
{
    public ImageRecipe Recipe { get; } = recipe;
    public string Title => Recipe.Title;
    public string Name => Recipe.Name;
    public string Description => string.IsNullOrWhiteSpace(Recipe.Description)
        ? "No description. Add one in recipe.json."
        : Recipe.Description;
    public bool IsUser => Recipe.IsUser;
    public string SourceLabel => Recipe.IsUser ? "MY RECIPE" : "BUILT-IN";
    public IBrush SourceBrush => Recipe.IsUser
        ? new SolidColorBrush(Color.FromRgb(0x14, 0xB8, 0xA6))
        : new SolidColorBrush(Color.FromRgb(0x5B, 0x6B, 0x9A));

    [ObservableProperty] public partial string? Built { get; set; }
}

public sealed class PrebuiltRowViewModel(PrebuiltImage image, bool installed)
{
    public PrebuiltImage Image { get; } = image;
    public string Title { get; } = image.Title;
    public string KindLabel { get; } = image.Kind == ImageKind.Kernel ? "kernel" : "rootfs";
    public bool Installed { get; } = installed;
    public string ActionLabel => Installed ? "Download again" : "Download";
}

public enum StageState { Pending, Active, Done, Failed }

public partial class StageViewModel(string title) : ObservableObject
{
    public string Title { get; } = title;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Glyph), nameof(Brush), nameof(TitleBrush))]
    public partial StageState State { get; set; }

    public string Glyph => State switch
    {
        StageState.Done => "✓",
        StageState.Active => "●",
        StageState.Failed => "✗",
        _ => "○",
    };

    public IBrush Brush => State switch
    {
        StageState.Done => new SolidColorBrush(Color.FromRgb(0x2E, 0xA0, 0x43)),
        StageState.Active => new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
        StageState.Failed => new SolidColorBrush(Color.FromRgb(0xCF, 0x22, 0x2E)),
        _ => new SolidColorBrush(Color.FromRgb(0x5A, 0x60, 0x6B)),
    };

    public IBrush TitleBrush => State == StageState.Pending
        ? new SolidColorBrush(Color.FromRgb(0x8A, 0x8F, 0x98))
        : Brushes.White;
}

public sealed class ImageRowViewModel(VmImage image, int usedByVms)
{
    public string Id { get; } = image.Id;
    public string Name { get; } = image.Name;
    public ImageKind Kind { get; } = image.Kind;
    public string ShortDigest { get; } = image.Digest.Length > 19 ? image.Digest[7..19] : image.Digest;
    public string Size { get; } = FormatBytes(image.SizeBytes);
    public string BuiltAt { get; } = image.BuiltAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string? DistroDir { get; } = image.DistroDir;
    public int UsedByVms { get; } = usedByVms;

    public bool Missing { get; } = !System.IO.File.Exists(image.PathOnHost);

    public bool CanDelete => UsedByVms == 0;
    public string UsageLabel => Missing
        ? "file missing: download or build again"
        : UsedByVms == 0 ? "unused" : $"used by {UsedByVms} VM(s)";
    public IBrush UsageBrush => Missing
        ? new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))
        : new SolidColorBrush(Color.FromRgb(0x6E, 0x77, 0x81));

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MiB",
        _ => $"{bytes / 1024.0:0.#} KiB",
    };
}
