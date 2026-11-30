using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MicroVMStudio.Core;
using MicroVMStudio.Core.Models;
using MicroVMStudio.Core.Orchestration;
using MicroVMStudio.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MicroVMStudio.App.ViewModels;

/// <summary>
/// Everything about one VM: state, what is listening inside it, its console
/// output, its secrets and its egress rules.
/// </summary>
public partial class VmDetailViewModel : ViewModelBase, IDisposable
{
    private readonly VmManager _manager;
    private readonly VmServiceRegistry _registry;
    private readonly VmLogHub _logs;
    private readonly VmReconciler _reconciler;
    private readonly ImageCatalog _catalog;
    private readonly SnapshotManager _snapshots;
    private readonly StudioOptions _options;
    private readonly string _vmId;

    private readonly Action<string, string> _lineHandler;
    private readonly Action<string> _servicesHandler;
    private readonly Action _reconcilerHandler;

    [ObservableProperty] public partial Vm? Vm { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial bool LogsPaused { get; set; }

    [ObservableProperty] public partial string NewSecretKey { get; set; } = "";
    [ObservableProperty] public partial string NewSecretValue { get; set; } = "";

    [ObservableProperty] public partial string NewRuleCidr { get; set; } = "";
    [ObservableProperty] public partial EgressEffect NewRuleEffect { get; set; } = EgressEffect.Allow;

    // image
    [ObservableProperty] public partial string KernelName { get; set; } = "—";
    [ObservableProperty] public partial string RootfsName { get; set; } = "—";
    [ObservableProperty] public partial bool ChangingImage { get; set; }
    [ObservableProperty] public partial bool ApplyingImage { get; set; }
    [ObservableProperty] public partial string? ImageProgress { get; set; }
    [ObservableProperty] public partial VmImage? NewKernel { get; set; }
    [ObservableProperty] public partial VmImage? NewRootfs { get; set; }
    [ObservableProperty] public partial bool CleanDisk { get; set; }
    [ObservableProperty] public partial string? ImageChangeWarning { get; set; }
    private VmImage? _currentRootfs;

    public ObservableCollection<VmImage> KernelChoices { get; } = [];
    public ObservableCollection<VmImage> RootfsChoices { get; } = [];
    public string ImageChangeRestartNote => Vm is not null && !VmManager.IsHalted(Vm)
        ? "The VM is running: it will be stopped, switched and started again."
        : "The VM is stopped: the new image is used the next time it starts.";
    public string DiskResizeRestartNote => Vm is not null && !VmManager.IsHalted(Vm)
        ? "The VM is running: it will be stopped, resized and started again."
        : "The VM is stopped: it sees the bigger disk the next time it starts.";

    public ObservableCollection<ServiceLinkViewModel> Services { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];
    public ObservableCollection<SecretSummary> Secrets { get; } = [];
    public ObservableCollection<VmEgressRule> EgressRules { get; } = [];
    public ObservableCollection<VmEvent> Events { get; } = [];

    public string ShellUrl => Vm is null
        ? ""
        : $"http://127.0.0.1:{_options.ProxyPort}/vms/{Vm.Name}/p/{VmServiceRegistry.Shell.Port}/ws";

    public VmDetailViewModel(IServiceProvider services, string vmId)
    {
        _vmId = vmId;
        _manager = services.GetRequiredService<VmManager>();
        _registry = services.GetRequiredService<VmServiceRegistry>();
        _logs = services.GetRequiredService<VmLogHub>();
        _options = services.GetRequiredService<IOptions<StudioOptions>>().Value;
        _catalog = services.GetRequiredService<ImageCatalog>();
        _snapshots = services.GetRequiredService<SnapshotManager>();

        _lineHandler = (id, line) =>
        {
            if (id != _vmId || LogsPaused) return;
            Dispatcher.UIThread.Post(() =>
            {
                LogLines.Add(line);
                // Match the hub's own retention so a long-running VM cannot grow
                // the UI's copy without bound.
                while (LogLines.Count > _options.LogBufferLines) LogLines.RemoveAt(0);
            });
        };
        _logs.LineAppended += _lineHandler;

        _servicesHandler = id =>
        {
            if (id == _vmId) Dispatcher.UIThread.Post(RefreshServices);
        };
        _registry.ServicesChanged += _servicesHandler;

        // Status changes (Booting → Running, crashes, restarts) are driven by the
        // reconciler, not by this view. Without this the view keeps the status it
        // loaded on open, and e.g. service Open buttons stay disabled forever if
        // the view was opened mid-boot.
        _reconciler = services.GetRequiredService<VmReconciler>();
        _reconcilerHandler = () => Dispatcher.UIThread.Post(() => _ = RefreshStatusAsync());
        _reconciler.Changed += _reconcilerHandler;

        foreach (var line in _logs.Tail(vmId, _options.LogBufferLines)) LogLines.Add(line);

        _ = RefreshAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            Vm = await _manager.GetAsync(_vmId);
            if (Vm is null) return;

            Replace(Secrets, await _manager.ListSecretsAsync(_vmId));
            Replace(EgressRules, await _manager.ListEgressRulesAsync(_vmId));
            Replace(Events, await _manager.GetEventsAsync(_vmId, 50));
            RefreshServices();
            await RefreshImageNamesAsync();
            await RefreshSnapshotsAsync();

            OnPropertyChanged(nameof(ShellUrl));
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    /// <summary>
    /// Reconciler-driven refresh: VM status, event timeline and services only.
    /// Deliberately does not reload secrets or egress rules — egress edits are
    /// local until Apply, and a background tick must not discard them.
    /// </summary>
    private async Task RefreshStatusAsync()
    {
        try
        {
            var vm = await _manager.GetAsync(_vmId);
            if (vm is null) return;

            Vm = vm;
            Replace(Events, await _manager.GetEventsAsync(_vmId, 50));
            RefreshServices();
            await RefreshImageNamesAsync();
            OnPropertyChanged(nameof(ShellUrl));
            OnPropertyChanged(nameof(ImageChangeRestartNote));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    /// <summary>
    /// Use case 4: what is running inside the VM, reachable from localhost.
    /// Stock services show immediately; guest-declared ones appear when the
    /// SERVICES handshake lands.
    /// </summary>
    private void RefreshServices()
    {
        if (Vm is null) return;

        var running = Vm.Status == VmStatus.Running;
        var declared = _registry.GetAll(_vmId, Vm.PrimaryPort);

        Services.Clear();
        foreach (var service in declared)
        {
            Services.Add(new ServiceLinkViewModel(
                service.Label,
                service.Port,
                $"http://127.0.0.1:{_options.ProxyPort}/vms/{Vm.Name}/p/{service.Port}/",
                running));
        }
    }

    [RelayCommand]
    private void OpenService(ServiceLinkViewModel service)
    {
        try
        {
            Process.Start(new ProcessStartInfo(service.Url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Error = $"Could not open a browser: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task AddSecretAsync()
    {
        try
        {
            await _manager.SetSecretAsync(_vmId, NewSecretKey.Trim(), NewSecretValue);
            NewSecretKey = "";
            NewSecretValue = "";
            Replace(Secrets, await _manager.ListSecretsAsync(_vmId));
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeleteSecretAsync(SecretSummary secret)
    {
        try
        {
            await _manager.DeleteSecretAsync(_vmId, secret.Id);
            Replace(Secrets, await _manager.ListSecretsAsync(_vmId));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private void AddEgressRule()
    {
        if (string.IsNullOrWhiteSpace(NewRuleCidr)) return;

        EgressRules.Add(new VmEgressRule
        {
            Id = Guid.NewGuid().ToString(),
            VmId = _vmId,
            Cidr = NewRuleCidr.Trim(),
            Effect = NewRuleEffect,
            Priority = (EgressRules.Count + 1) * 10,
        });
        NewRuleCidr = "";
    }

    [RelayCommand]
    private void RemoveEgressRule(VmEgressRule rule) => EgressRules.Remove(rule);

    /// <summary>
    /// Pushes the whole rule set to the host firewall — the helper rebuilds the
    /// chain from scratch, so local edits are not live until this runs.
    /// </summary>
    [RelayCommand]
    private async Task ApplyEgressRulesAsync()
    {
        try
        {
            await _manager.ReplaceEgressRulesAsync(_vmId,
                [.. EgressRules.Select(r => new EgressRuleInput(r.Cidr, r.Effect, r.Priority))]);
            Replace(EgressRules, await _manager.ListEgressRulesAsync(_vmId));
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    // ── image ───────────────────────────────────────────────────────────────

    private async Task RefreshImageNamesAsync()
    {
        if (Vm is null) return;
        var images = await _catalog.ListAsync();
        KernelName = images.FirstOrDefault(i => i.Id == Vm.KernelImageId)?.Name ?? "(removed)";
        _currentRootfs = images.FirstOrDefault(i => i.Id == Vm.RootfsImageId);
        RootfsName = _currentRootfs?.Name ?? "(removed)";
    }

    [RelayCommand]
    private async Task StartChangeImageAsync()
    {
        if (Vm is null) return;
        var images = await _catalog.ListAsync();
        var usable = images.Where(i => System.IO.File.Exists(i.PathOnHost)).ToList();
        Replace(KernelChoices, usable.Where(i => i.Kind == ImageKind.Kernel).ToList());
        Replace(RootfsChoices, usable.Where(i => i.Kind == ImageKind.Rootfs).ToList());

        NewKernel = KernelChoices.FirstOrDefault(i => i.Id == Vm.KernelImageId) ?? KernelChoices.FirstOrDefault();
        // Preselect a different rootfs: that is usually why the form was opened.
        NewRootfs = RootfsChoices.FirstOrDefault(i => i.Id != Vm.RootfsImageId && SameRecipe(i, _currentRootfs))
                    ?? RootfsChoices.FirstOrDefault(i => i.Id == Vm.RootfsImageId)
                    ?? RootfsChoices.FirstOrDefault();
        ImageProgress = null;
        ChangingImage = true;
        OnPropertyChanged(nameof(ImageChangeRestartNote));
    }

    [RelayCommand]
    private void CancelChangeImage()
    {
        if (!ApplyingImage) ChangingImage = false;
    }

    /// Defaults the clean-disk choice from what the switch is: the VM's own
    /// changes only make sense on top of the same distro.
    partial void OnNewRootfsChanged(VmImage? value)
    {
        if (value is null || _currentRootfs is null)
        {
            ImageChangeWarning = null;
            return;
        }
        var crossDistro = !SameRecipe(value, _currentRootfs);
        CleanDisk = crossDistro;
        ImageChangeWarning = crossDistro
            ? $"'{value.Name}' is a different image from '{_currentRootfs.Name}'. Files this VM changed or installed were made for "
              + $"{_currentRootfs.Name} and may break on {value.Name}, so starting from a clean disk is selected."
            : null;
    }

    private static bool SameRecipe(VmImage a, VmImage? b) =>
        b is not null && string.Equals(a.DistroDir ?? a.Name, b.DistroDir ?? b.Name, StringComparison.Ordinal);

    [RelayCommand]
    private async Task ApplyChangeImageAsync()
    {
        if (NewKernel is null || NewRootfs is null || ApplyingImage) return;

        ApplyingImage = true;
        try
        {
            var kernel = NewKernel;
            var rootfs = NewRootfs;
            var clean = CleanDisk;
            if (await WhileStoppedAsync(p => ImageProgress = p,
                    clean ? "Switching the image and erasing the disk…" : "Switching the image…",
                    () => _manager.ChangeImagesAsync(_vmId, kernel.Id, rootfs.Id, clean)))
            {
                ChangingImage = false;
            }
        }
        finally
        {
            ApplyingImage = false;
            ImageProgress = null;
        }
    }

    // ── snapshots ───────────────────────────────────────────────────────────

    [ObservableProperty] public partial string NewSnapshotName { get; set; } = "";
    [ObservableProperty] public partial bool SnapshotBusy { get; set; }
    [ObservableProperty] public partial string? SnapshotProgress { get; set; }

    public ObservableCollection<SnapshotRowViewModel> Snapshots { get; } = [];

    public string SnapshotRestartNote => Vm is not null && !VmManager.IsHalted(Vm)
        ? "The VM is running: it is stopped while the snapshot is taken or restored, then started again."
        : "The VM is stopped, so snapshots are taken and restored straight away.";

    private async Task RefreshSnapshotsAsync()
    {
        var images = (await _catalog.ListAsync()).ToDictionary(i => i.Id, i => i.Name);
        Replace(Snapshots, (await _snapshots.ListAsync(_vmId))
            .Select(s => new SnapshotRowViewModel(s,
                images.GetValueOrDefault(s.RootfsImageId, "(deleted image)"),
                images.GetValueOrDefault(s.KernelImageId, "(deleted image)")))
            .ToList());
    }

    [RelayCommand]
    private async Task TakeSnapshotAsync()
    {
        if (SnapshotBusy) return;
        SnapshotBusy = true;
        try
        {
            var name = NewSnapshotName;
            if (await WhileStoppedAsync(p => SnapshotProgress = p, "Copying the disk…",
                    () => _snapshots.TakeAsync(_vmId, name)))
            {
                NewSnapshotName = "";
            }
        }
        finally
        {
            SnapshotBusy = false;
            SnapshotProgress = null;
        }
    }

    [RelayCommand]
    private void AskRestoreSnapshot(SnapshotRowViewModel row) => Ask(row, SnapshotAction.Restore);

    [RelayCommand]
    private void AskDeleteSnapshot(SnapshotRowViewModel row) => Ask(row, SnapshotAction.Delete);

    [RelayCommand]
    private void CancelSnapshotAction(SnapshotRowViewModel row) => row.Pending = SnapshotAction.None;

    private void Ask(SnapshotRowViewModel row, SnapshotAction action)
    {
        foreach (var other in Snapshots) other.Pending = SnapshotAction.None;
        row.Pending = action;
    }

    [RelayCommand]
    private async Task ConfirmSnapshotActionAsync(SnapshotRowViewModel row)
    {
        if (SnapshotBusy) return;
        SnapshotBusy = true;
        try
        {
            if (row.Pending == SnapshotAction.Restore)
            {
                await WhileStoppedAsync(p => SnapshotProgress = p, $"Restoring \u201c{row.Name}\u201d…",
                    () => _snapshots.RestoreAsync(_vmId, row.Id));
            }
            else if (row.Pending == SnapshotAction.Delete)
            {
                SnapshotProgress = "Deleting…";
                try
                {
                    await _snapshots.DeleteAsync(row.Id);
                    await RefreshAsync();
                }
                catch (Exception ex)
                {
                    Error = ex is Grpc.Core.RpcException rpc ? rpc.Status.Detail : ex.Message;
                }
            }
        }
        finally
        {
            SnapshotBusy = false;
            SnapshotProgress = null;
        }
    }

    // ── disk size ───────────────────────────────────────────────────────────

    [ObservableProperty] public partial bool ResizingDisk { get; set; }
    [ObservableProperty] public partial bool ApplyingDiskSize { get; set; }
    [ObservableProperty] public partial decimal? NewDiskSizeGib { get; set; }
    [ObservableProperty] public partial string? DiskProgress { get; set; }

    public int DiskSizeGib => Vm?.Disk?.SizeGib ?? 0;
    public string DiskSizeLabel => Vm?.Disk is null ? "—" : $"{Vm.Disk.SizeGib} GiB";
    public decimal MinDiskSizeGib => Math.Max(1, DiskSizeGib);

    partial void OnVmChanged(Vm? value)
    {
        OnPropertyChanged(nameof(DiskSizeGib));
        OnPropertyChanged(nameof(DiskSizeLabel));
        OnPropertyChanged(nameof(MinDiskSizeGib));
        OnPropertyChanged(nameof(ImageChangeRestartNote));
        OnPropertyChanged(nameof(DiskResizeRestartNote));
        OnPropertyChanged(nameof(SnapshotRestartNote));
    }

    [RelayCommand]
    private void StartResizeDisk()
    {
        if (Vm?.Disk is null) return;
        NewDiskSizeGib = Math.Min(1024, DiskSizeGib * 2);
        DiskProgress = null;
        ResizingDisk = true;
    }

    [RelayCommand]
    private void CancelResizeDisk()
    {
        if (!ApplyingDiskSize) ResizingDisk = false;
    }

    [RelayCommand]
    private async Task ApplyResizeDiskAsync()
    {
        if (NewDiskSizeGib is not { } size || ApplyingDiskSize) return;
        var gib = (int)size;
        if (gib <= DiskSizeGib)
        {
            Error = $"Pick a size above the current {DiskSizeGib} GiB. Disks can only grow.";
            return;
        }

        ApplyingDiskSize = true;
        try
        {
            if (await WhileStoppedAsync(p => DiskProgress = p, $"Growing the disk to {gib} GiB…",
                    () => _manager.ResizeDiskAsync(_vmId, gib)))
            {
                ResizingDisk = false;
            }
        }
        finally
        {
            ApplyingDiskSize = false;
            DiskProgress = null;
        }
    }

    /// <summary>
    /// Runs <paramref name="change"/> with the VM stopped: a running VM is
    /// stopped first and started again afterwards. Returns false (with Error
    /// set) when it could not be done; a VM it stopped is then left stopped.
    /// </summary>
    private async Task<bool> WhileStoppedAsync(Action<string> progress, string doing, Func<Task> change)
    {
        if (Vm is null) return false;
        Error = null;
        var wasRunning = !VmManager.IsHalted(Vm);
        try
        {
            if (wasRunning)
            {
                progress("Stopping the VM…");
                await _manager.StopAsync(_vmId);
                var deadline = DateTime.UtcNow.AddSeconds(90);
                while (true)
                {
                    var vm = await _manager.GetAsync(_vmId) ?? throw new InvalidOperationException("The VM was deleted.");
                    if (VmManager.IsHalted(vm)) break;
                    if (DateTime.UtcNow > deadline)
                    {
                        throw new TimeoutException("The VM did not stop within 90 s. Nothing was changed.");
                    }
                    await Task.Delay(500);
                }
            }

            progress(doing);
            await change();

            if (wasRunning)
            {
                progress("Starting the VM…");
                await _manager.StartAsync(_vmId);
            }

            await RefreshAsync();
            return true;
        }
        catch (Exception ex)
        {
            var message = ex is Grpc.Core.RpcException rpc ? rpc.Status.Detail : ex.Message;
            Error = wasRunning && ex is not TimeoutException
                ? $"{message} The VM was left stopped; press Start when ready."
                : message;
            return false;
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        LogLines.Clear();
        _logs.Clear(_vmId);
    }

    [RelayCommand]
    private void TogglePauseLogs() => LogsPaused = !LogsPaused;

    private static void Replace<T>(ObservableCollection<T> target, System.Collections.Generic.IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source) target.Add(item);
    }

    public void Dispose()
    {
        _logs.LineAppended -= _lineHandler;
        _registry.ServicesChanged -= _servicesHandler;
        _reconciler.Changed -= _reconcilerHandler;
    }
}

public sealed record ServiceLinkViewModel(string Label, int Port, string Url, bool Available);

public enum SnapshotAction { None, Restore, Delete }

public partial class SnapshotRowViewModel(VmSnapshot snapshot, string rootfsName, string kernelName) : ObservableObject
{
    public string Id { get; } = snapshot.Id;
    public string Name { get; } = snapshot.Name;
    public string Taken { get; } = snapshot.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string Details { get; } =
        $"{rootfsName} · {kernelName} · {snapshot.DiskSizeGib} GiB disk · {FormatBytes(snapshot.UsedBytes)} used on the host";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Confirming), nameof(NotConfirming), nameof(Warning), nameof(ConfirmLabel))]
    public partial SnapshotAction Pending { get; set; }

    public bool Confirming => Pending != SnapshotAction.None;
    public bool NotConfirming => !Confirming;

    public string ConfirmLabel => Pending == SnapshotAction.Restore ? "Restore" : "Delete snapshot";

    public string Warning => Pending switch
    {
        SnapshotAction.Restore =>
            $"Replaces this VM's disk with the copy from {Taken}, and its images with {rootfsName} and {kernelName}. "
            + "Everything written since is lost. Take a snapshot first to keep it.",
        SnapshotAction.Delete => "Deletes this snapshot's copy of the disk. This cannot be undone.",
        _ => "",
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MiB",
        _ => $"{bytes / 1024.0:0.#} KiB",
    };
}
