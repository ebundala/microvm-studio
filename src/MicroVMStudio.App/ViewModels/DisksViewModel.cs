using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MicroVMStudio.Core;
using MicroVMStudio.Core.Helper;
using MicroVMStudio.Core.Models;
using MicroVMStudio.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Mvm.Helper.V1;

namespace MicroVMStudio.App.ViewModels;

/// <summary>
/// Data disks, including the orphans left behind when a VM is deleted with
/// "keep disk". Also diffs the host's disks directory against the database, so
/// a file left over from a delete that failed halfway is visible rather than
/// quietly consuming space forever.
/// </summary>
public partial class DisksViewModel(IServiceProvider services) : ViewModelBase
{
    private readonly VmManager _manager = services.GetRequiredService<VmManager>();

    [ObservableProperty] public partial string? Error { get; set; }

    public ObservableCollection<DiskRowViewModel> Disks { get; } = [];
    /// Orphaned disks and files with no record, with a per-disk delete.
    public OrphanDisksViewModel OrphanDisks { get; } = new(services);

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var disks = await _manager.ListDisksAsync();

            Disks.Clear();
            foreach (var disk in disks) Disks.Add(new DiskRowViewModel(disk));

            await OrphanDisks.RefreshAsync();

            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }
}

public sealed class DiskRowViewModel(VmDisk disk)
{
    public string Id { get; } = disk.Id;
    public string Path { get; } = disk.PathOnHost;
    public string Size { get; } = $"{disk.SizeGib} GiB";
    public DiskState State { get; } = disk.State;
    public string? VmId { get; } = disk.VmId;
    public string CreatedAt { get; } = disk.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public bool IsOrphaned => State == DiskState.Orphaned;
}
