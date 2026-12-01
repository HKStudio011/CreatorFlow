namespace CreatorFlow.Core.Workspace;

/// <summary>
/// A project inside the workspace: a directory with a <c>canvas.json</c> file
/// and any assets/agents/media content the app adds later.
/// </summary>
/// <param name="Name">Project name (also the directory name).</param>
/// <param name="Directory">Absolute path of the project directory.</param>
public sealed record ProjectInfo(string Name, string Directory);
