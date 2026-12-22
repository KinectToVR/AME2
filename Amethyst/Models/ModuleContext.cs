using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Amethyst.Classes;

namespace Amethyst.Models;

public class ModuleAssemblyLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly string _pluginDirectory;

    internal ModuleAssemblyLoadContext(string assemblyPath) : base(false)
    {
        _resolver = new AssemblyDependencyResolver(assemblyPath);
        _pluginDirectory = Path.GetDirectoryName(assemblyPath) ?? string.Empty;

        ResolvingUnmanagedDll += OnResolvingUnmanaged;
        Resolving += OnResolving;
    }

    private IntPtr OnResolvingUnmanaged(Assembly assembly, string unmanagedName)
    {
        var unmanagedPath = _resolver.ResolveUnmanagedDllToPath(unmanagedName);
        if (unmanagedPath != null)
            return LoadUnmanagedDllFromPath(unmanagedPath);

        if (string.IsNullOrEmpty(_pluginDirectory) || !Directory.Exists(_pluginDirectory))
            return IntPtr.Zero;

        foreach (var candidate in EnumerateNativeLibraryCandidates(_pluginDirectory, unmanagedName))
        {
            if (File.Exists(candidate))
                return LoadUnmanagedDllFromPath(candidate);
        }

        return IntPtr.Zero;
    }

    private static IEnumerable<string> EnumerateNativeLibraryCandidates(string pluginDir, string unmanagedName)
    {
        var searchDirs = new List<string> { pluginDir };

        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => string.Empty
        };

        var portableRid = OperatingSystem.IsWindows() ? $"win-{arch}"
            : OperatingSystem.IsLinux() ? $"linux-{arch}"
            : OperatingSystem.IsMacOS() ? $"osx-{arch}"
            : string.Empty;

        if (!string.IsNullOrEmpty(RuntimeInformation.RuntimeIdentifier))
            searchDirs.Add(Path.Combine(pluginDir, "runtimes", RuntimeInformation.RuntimeIdentifier, "native"));
        if (!string.IsNullOrEmpty(portableRid))
            searchDirs.Add(Path.Combine(pluginDir, "runtimes", portableRid, "native"));
        searchDirs.Add(Path.Combine(pluginDir, "runtimes", "any", "native"));

        var fileNames = new List<string> { unmanagedName };
        if (OperatingSystem.IsLinux())
        {
            if (!unmanagedName.EndsWith(".so", StringComparison.Ordinal))
            {
                if (!unmanagedName.StartsWith("lib", StringComparison.Ordinal))
                    fileNames.Add($"lib{unmanagedName}.so");
                fileNames.Add($"{unmanagedName}.so");
            }
            else if (!unmanagedName.StartsWith("lib", StringComparison.Ordinal))
            {
                fileNames.Add($"lib{unmanagedName}");
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (!unmanagedName.EndsWith(".dylib", StringComparison.Ordinal))
            {
                if (!unmanagedName.StartsWith("lib", StringComparison.Ordinal))
                    fileNames.Add($"lib{unmanagedName}.dylib");
                fileNames.Add($"{unmanagedName}.dylib");
            }
            else if (!unmanagedName.StartsWith("lib", StringComparison.Ordinal))
            {
                fileNames.Add($"lib{unmanagedName}");
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            if (!unmanagedName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                fileNames.Add($"{unmanagedName}.dll");
        }

        foreach (var dir in searchDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var fileName in fileNames)
                yield return Path.Combine(dir, fileName);
        }
    }

    private Assembly OnResolving(AssemblyLoadContext context, AssemblyName assemblyName)
    {
        // Keep host-loaded assemblies unified with the default ALC to avoid type-identity splits
        var loaded = Default.Assemblies.FirstOrDefault(a =>
            string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
        if (loaded != null)
            return loaded;

        // Share common managed dependencies from the host app directory so plugins don't need duplicate copies
        if (!string.IsNullOrEmpty(assemblyName.Name))
        {
            var hostAssemblyPath = Path.Combine(AppContext.BaseDirectory, $"{assemblyName.Name}.dll");
            if (File.Exists(hostAssemblyPath))
                return Default.LoadFromAssemblyPath(hostAssemblyPath);
        }

        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        return assemblyPath != null ? LoadFromAssemblyPath(assemblyPath) : null;
    }

    internal static MetadataLoadContext CreateMetadataLoadContext(string pluginAssemblyPath)
    {
        var assemblyPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void AddDirectory(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var dll in Directory.GetFiles(dir, "*.dll"))
                assemblyPaths.TryAdd(Path.GetFileName(dll), dll);
        }

        // Priority: runtime -> host app directory (includes Amethyst.Contract, MEF, Avalonia) -> plugin directory
        AddDirectory(RuntimeEnvironment.GetRuntimeDirectory());
        AddDirectory(Interfacing.ProgramLocation.DirectoryName);
        AddDirectory(Path.GetDirectoryName(pluginAssemblyPath));

        return new MetadataLoadContext(new PathAssemblyResolver(assemblyPaths.Values));
    }
}