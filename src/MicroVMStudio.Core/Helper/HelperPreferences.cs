using MicroVMStudio.Core.Data;
using MicroVMStudio.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MicroVMStudio.Core.Helper;

/// <summary>
/// The user's choice of whether the privileged helper keeps running after the
/// app closes. Off by default: a root process should not outlive the app that
/// needs it. On saves a password prompt at the next launch.
/// Stored in HostSettings; pushed to the helper's lease straight away.
/// </summary>
public sealed class HelperPreferences(IServiceScopeFactory scopes, ISqliteWriter writer, HelperClient client)
{
    public const string KeepRunningKey = "helper.keep_running";

    public bool KeepRunning => client.KeepRunning;

    /// Reads the saved choice. Call before the first helper connect.
    public async Task LoadAsync(CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StudioDbContext>();
        var row = await db.HostSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == KeepRunningKey, ct);
        client.KeepRunning = row?.Value == "true";
    }

    public async Task SetKeepRunningAsync(bool keep, CancellationToken ct = default)
    {
        await writer.WriteAsync(async (db, c) =>
        {
            var row = await db.HostSettings.FirstOrDefaultAsync(s => s.Key == KeepRunningKey, c);
            if (row is null)
            {
                db.HostSettings.Add(new HostSetting { Key = KeepRunningKey, Value = keep ? "true" : "false" });
            }
            else
            {
                row.Value = keep ? "true" : "false";
            }
            await db.SaveChangesAsync(c);
        }, ct);

        await client.SetKeepRunningAsync(keep, ct);
    }
}
