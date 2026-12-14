using System.ComponentModel;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Agents;

/// <summary>Tools for reading and writing files inside the project workspace.</summary>
public sealed class WorkspaceTools
{
    private readonly IWorkspaceFiles _files;
    private readonly bool _externalRestrictions;

    /// <summary>Binds the tools to a project's file service.</summary>
    public WorkspaceTools(IWorkspaceFiles files, bool externalRestrictions = false)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
        _externalRestrictions = externalRestrictions;
    }

    /// <summary>Reads a UTF-8 text file inside the workspace.</summary>
    [Description("Reads a UTF-8 text file inside the project workspace.")]
    public Task<string> ReadWorkspaceFile(
        [Description("Workspace-relative file path, e.g. 'note.txt'")] string path) =>
        _externalRestrictions
            ? ExternalWorkspaceFilePolicy.ReadBoundedTextAsync(_files, path)
            : _files.ReadTextAsync(path);

    /// <summary>Writes text content to a file inside the workspace (atomic; exclusive by default).</summary>
    [Description("Writes text content to a file inside the project workspace (atomic, no overwrite unless overwrite=true).")]
    public Task WriteWorkspaceFile(
        [Description("Workspace-relative file path")] string path,
        [Description("Text content to write")] string content,
        [Description("Allow overwriting an existing file (default false)")] bool overwrite = false)
    {
        if (_externalRestrictions) ExternalWorkspaceFilePolicy.ValidateGenericWrite(_files, path);
        return _files.WriteAsync(path, content, exclusive: !overwrite);
    }
}
