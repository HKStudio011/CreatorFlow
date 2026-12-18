using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.Plugins;

/// <summary>Loads one plugin package while sharing only framework and PluginSdk contracts.</summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private static readonly string SdkAssemblyName = typeof(ICreatorFlowPlugin).Assembly.GetName().Name!;
    private static readonly HashSet<string> FrameworkAssemblies = FindFrameworkAssemblies();
    private readonly string _packageDirectory;
    private readonly AssemblyDependencyResolver _resolver;

    internal PluginLoadContext(string name, string entryAssemblyPath)
        : base(name, isCollectible: true)
    {
        _packageDirectory = Path.GetDirectoryName(Path.GetFullPath(entryAssemblyPath))!;
        _resolver = new AssemblyDependencyResolver(Path.GetFullPath(entryAssemblyPath));
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.Equals(assemblyName.Name, SdkAssemblyName, StringComparison.Ordinal)
            || (assemblyName.Name is not null && FrameworkAssemblies.Contains(assemblyName.Name)))
        {
            return null;
        }

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        if (path is null && assemblyName.Name is not null)
            path = Path.Combine(_packageDirectory, assemblyName.Name + ".dll");
        if (path is null || !File.Exists(path))
            throw new FileNotFoundException("Plugin dependency was not found in its package.", assemblyName.FullName);

        return LoadFromAssemblyPath(ResolvePackageFile(path));
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is not null && File.Exists(path)
            ? LoadUnmanagedDllFromPath(ResolvePackageFile(path))
            : nint.Zero;
    }

    private string ResolvePackageFile(string path)
    {
        var relativePath = Path.GetRelativePath(_packageDirectory, Path.GetFullPath(path));
        return WorkspacePaths.ResolveWithinNoReparsePoints(_packageDirectory, relativePath);
    }

    private static HashSet<string> FindFrameworkAssemblies()
    {
        var names = new HashSet<string>(StringComparer.Ordinal)
        {
            "mscorlib", "netstandard", "System", "WindowsBase",
        };
        var runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
        var sharedRoot = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", ".."));
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string trustedAssemblies)
        {
            foreach (var path in trustedAssemblies.Split(Path.PathSeparator))
            {
                if (IsWithin(sharedRoot, path))
                    names.Add(Path.GetFileNameWithoutExtension(path));
            }
        }

        return names;
    }

    private static bool IsWithin(string root, string path)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison);
    }
}
