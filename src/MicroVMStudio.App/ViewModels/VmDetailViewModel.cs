using System;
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
        if (Vm is null || NewKernel is null || NewRootfs is null || ApplyingImage) return;

        ApplyingImage = true;
        Error = null;
        var wasRunning = !VmManager.IsHalted(Vm);
        try
        {
            if (wasRunning)
            {
                ImageProgress = "Stopping the VM…";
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

            ImageProgress = CleanDisk ? "Switching the image and erasing the disk…" : "Switching the image…";
            await _manager.ChangeImagesAsync(_vmId, NewKernel.Id, NewRootfs.Id, CleanDisk);

            if (wasRunning)
            {
                ImageProgress = "Starting the VM…";
                await _manager.StartAsync(_vmId);
            }

            ChangingImage = false;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Error = wasRunning && ex is not TimeoutException
                ? $"{ex.Message} The VM was left stopped; press Start when ready."
                : ex.Message;
        }
        finally
        {
            ApplyingImage = false;
            ImageProgress = null;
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
