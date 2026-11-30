using System.Linq;
using System.Reflection;

namespace MicroVMStudio.App;

/// <summary>The release version, e.g. "0.1.4" ("dev" for a build without one).</summary>
public static class AppVersion
{
    public static string Current { get; } = typeof(AppVersion).Assembly
        .GetCustomAttributes<AssemblyInformationalVersionAttribute>()
        .FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "dev";
}
