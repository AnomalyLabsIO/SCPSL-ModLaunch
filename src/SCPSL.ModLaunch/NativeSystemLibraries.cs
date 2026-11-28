using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SCPSL.ModLaunch;

/// <summary>Uses Windows libraries for version queries and HTTP while the game directory contains a loader proxy.</summary>
internal static class NativeSystemLibraries
{
    private static readonly object Gate = new();
    private static bool initialized;
    // Retain these modules until process exit because their exports back cached P/Invoke stubs.
    private static IntPtr versionModule;
    private static IntPtr winHttpModule;

    internal static void Initialize()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate)
        {
            if (initialized) return;
            versionModule = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "version.dll"));
            winHttpModule = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "winhttp.dll"));
            // Register with the framework assemblies before the first version or system proxy query.
            NativeLibrary.SetDllImportResolver(typeof(FileVersionInfo).Assembly, Resolve);
            NativeLibrary.SetDllImportResolver(typeof(HttpClient).Assembly, Resolve);
            initialized = true;
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName.Equals("version.dll", StringComparison.OrdinalIgnoreCase)) return versionModule;
        if (libraryName.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase)) return winHttpModule;
        return IntPtr.Zero;
    }
}
