namespace CreatorFlow.Core.Workspace;

/// <summary>Resolves where workspaces and app-level settings live (research R3).</summary>
public static class WorkspacePaths
{
    /// <summary>Environment variable that overrides the workspaces root (tests, custom setups).</summary>
    public const string WorkspacesOverrideVariable = "CREATORFLOW_WORKSPACES";

    /// <summary>
    /// Workspaces root: env override → dev `data/workspaces` under the app root →
    /// packaged `%AppData%/CreatorFlow/workspaces`.
    /// </summary>
    public static string ResolveWorkspacesRoot(string? appRoot = null)
    {
        var overridePath = Environment.GetEnvironmentVariable(WorkspacesOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overridePath))
            return Path.GetFullPath(overridePath);

        if (appRoot is not null)
            return Path.Combine(appRoot, "data", "workspaces");

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CreatorFlow", "workspaces");
    }

    /// <summary>App-level settings file (outside any single project, research R4).</summary>
    public static string ResolveSettingsPath(string? appRoot = null)
    {
        var overridePath = Environment.GetEnvironmentVariable(WorkspacesOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overridePath))
            return Path.Combine(Path.GetFullPath(overridePath), "settings.json");

        if (appRoot is not null)
            return Path.Combine(appRoot, "data", "settings.json");

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CreatorFlow", "settings.json");
    }

    /// <summary>
    /// Walks up from <paramref name="startDirectory"/> looking for the solution file
    /// (CreatorFlow.slnx). Returns null in packaged installs (no solution around),
    /// which makes <see cref="ResolveWorkspacesRoot"/> fall back to %AppData%.
    /// </summary>
    public static string? FindAppRoot(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CreatorFlow.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
