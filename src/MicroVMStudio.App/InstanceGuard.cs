using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace MicroVMStudio.App;

/// <summary>
/// One MicroVM Studio per user. A new version closes an older one that is still
/// running, so an upgrade (a new AppImage or tarball, or a .deb whose install
/// scripts could not do it) never leaves the old copy holding the proxy port.
///
/// The running copy records its pid and version in the user's runtime folder.
/// A launch that finds another copy alive:
///   - closes it if it is a different version, or if its files were replaced
///     (its executable shows as deleted), then carries on;
///   - otherwise, being the same version, leaves it alone and reports that one
///     is already running.
/// Closing is SIGTERM, which shuts the app down cleanly; running VMs keep going
/// and the new copy adopts them.
/// </summary>
internal static class InstanceGuard
{
    private const int SigTerm = 15;
    private const int SigKill = 9;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport("libc")]
    private static extern uint getuid();

    private static string? _recordPath;

    /// <summary>Returns false when the same version is already running.</summary>
    public static bool Acquire(string version)
    {
        try
        {
            var dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime
                ? Path.Combine(runtime, "microvm-studio")
                : Path.Combine(Path.GetTempPath(), $"microvm-studio-{getuid()}");
            Directory.CreateDirectory(dir);
            _recordPath = Path.Combine(dir, "instance");

            if (ReadRecord() is { } other && other.Pid != Environment.ProcessId && IsStudio(other.Pid, out var replaced))
            {
                if (other.Version == version && !replaced)
                {
                    Console.Error.WriteLine(
                        $"MicroVM Studio {version} is already running (pid {other.Pid}). Close it first, or use that window.");
                    return false;
                }

                Console.Error.WriteLine(replaced
                    ? $"Closing the previous MicroVM Studio (pid {other.Pid}); it was updated on disk."
                    : $"Closing MicroVM Studio {other.Version} (pid {other.Pid}) to start {version}.");
                Stop(other.Pid);
            }

            File.WriteAllText(_recordPath, $"{Environment.ProcessId}\n{version}\n");
        }
        catch (Exception ex)
        {
            // Never block startup on this: worst case is the old behaviour, a
            // second copy that cannot bind the proxy port.
            Console.Error.WriteLine($"Instance check skipped: {ex.Message}");
        }
        return true;
    }

    /// <summary>Removes the record if it is still ours.</summary>
    public static void Release()
    {
        try
        {
            if (_recordPath is not null && ReadRecord() is { } rec && rec.Pid == Environment.ProcessId)
            {
                File.Delete(_recordPath);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static (int Pid, string Version)? ReadRecord()
    {
        if (_recordPath is null || !File.Exists(_recordPath)) return null;
        var lines = File.ReadAllLines(_recordPath);
        return lines.Length >= 2 && int.TryParse(lines[0], out var pid) ? (pid, lines[1]) : null;
    }

    /// Whether pid is a MicroVM Studio, and whether its executable was replaced.
    /// Checking the executable guards against a stale record whose pid now
    /// belongs to an unrelated process.
    private static bool IsStudio(int pid, out bool replaced)
    {
        replaced = false;
        string target;
        try
        {
            target = new FileInfo($"/proc/{pid}/exe").LinkTarget ?? "";
        }
        catch (Exception)
        {
            return false;   // gone, or not ours to inspect
        }

        replaced = target.EndsWith(" (deleted)", StringComparison.Ordinal);
        var name = Path.GetFileName(replaced ? target[..^" (deleted)".Length] : target);
        return name.StartsWith("MicroVMStudio", StringComparison.Ordinal);
    }

    private static void Stop(int pid)
    {
        if (kill(pid, SigTerm) != 0) return;

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (!Alive(pid)) return;
            Thread.Sleep(200);
        }

        Console.Error.WriteLine($"Previous MicroVM Studio (pid {pid}) did not close within 15 s; ending it.");
        kill(pid, SigKill);
        for (var i = 0; i < 25 && Alive(pid); i++) Thread.Sleep(200);
    }

    private static bool Alive(int pid)
    {
        // kill(pid, 0) also succeeds for a zombie; a zombie has released the port.
        if (kill(pid, 0) != 0) return false;
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var state = stat[(stat.LastIndexOf(')') + 2)..][0];
            return state != 'Z';
        }
        catch (IOException)
        {
            return false;
        }
    }
}
