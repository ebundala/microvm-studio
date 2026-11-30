using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MicroVMStudio.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;

namespace MicroVMStudio.App.ViewModels;

/// <summary>
/// Disks no VM uses, with a per-disk delete that asks for confirmation. Shown
/// in Host cleanup and on the Disks page. Never part of a bulk reclaim: an
/// orphaned disk holds whatever its VM wrote, and can still be attached to a
/// new VM instead.
/// </summary>
public partial class OrphanDisksViewModel(IServiceProvider services) : ViewModelBase
{
    private readonly VmManager _manager = services.GetRequiredService<VmManager>();

    [ObservableProperty] public partial string? Error { get; set; }

    public ObservableCollection<OrphanDiskRowViewModel> Items { get; } = [];

    public event Action? Changed;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var disks = await _manager.FindOrphanDisksAsync();
            Items.Clear();
            foreach (var d in disks) Items.Add(new OrphanDiskRowViewModel(d));
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        Changed?.Invoke();
    }

    [RelayCommand]
    private void AskDelete(OrphanDiskRowViewModel row)
    {
        foreach (var other in Items) other.Confirming = false;
        row.Confirming = true;
    }

    [RelayCommand]
    private void CancelDelete(OrphanDiskRowViewModel row) => row.Confirming = false;

    [RelayCommand]
    private async Task ConfirmDeleteAsync(OrphanDiskRowViewModel row)
    {
        row.Deleting = true;
        try
        {
            await _manager.DeleteOrphanDiskAsync(row.Disk);
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex is Grpc.Core.RpcException rpc ? rpc.Status.Detail : ex.Message;
        }
        await RefreshAsync();
    }
}

public partial class OrphanDiskRowViewModel(OrphanDisk disk) : ObservableObject
{
    public OrphanDisk Disk { get; } = disk;
    public string FileName { get; } = System.IO.Path.GetFileName(disk.Path);
    public string Path { get; } = disk.Path;

    public string Kind => Disk.DiskId is null
        ? "File with no record: left by a delete that failed part way, or a reset database."
        : Disk.FileExists
            ? "Kept when its VM was deleted. Can be attached to a new VM instead."
            : "Kept when its VM was deleted; its file is already gone.";

    public string SizeLabel
    {
        get
        {
            var used = FormatBytes(Disk.UsedBytes);
            return Disk.SizeGib is { } gib ? $"{gib} GiB disk · {used} used on the host" : $"{used} used on the host";
        }
    }

    public string CreatedLabel => Disk.CreatedAt is { } at ? $"created {at.ToLocalTime():yyyy-MM-dd HH:mm}" : "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotConfirming))]
    public partial bool Confirming { get; set; }

    [ObservableProperty] public partial bool Deleting { get; set; }

    public bool NotConfirming => !Confirming;

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MiB",
        _ => $"{bytes / 1024.0:0.#} KiB",
    };
}
