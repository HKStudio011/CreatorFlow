using System.Text;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.Plugins;

/// <summary>Bounds and scopes plugin text operations to one project workspace.</summary>
public sealed class PluginWorkspaceAdapter : IPluginWorkspace
{
    private const int MaximumTextBytes = 65_536;
    private readonly IWorkspaceFiles _files;
    private readonly ITextFileReader _reader;
    private readonly bool _writeAllowed;
    private readonly bool _externalRestrictions;

    /// <summary>Binds plugin operations to an existing guarded workspace service.</summary>
    public PluginWorkspaceAdapter(IWorkspaceFiles files)
        : this(files, writeAllowed: true, externalRestrictions: false)
    {
    }

    internal PluginWorkspaceAdapter(
        IWorkspaceFiles files,
        bool writeAllowed,
        bool externalRestrictions)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
        _reader = files as ITextFileReader
            ?? throw new ArgumentException("The workspace must support guarded text streams.", nameof(files));
        _writeAllowed = writeAllowed;
        _externalRestrictions = externalRestrictions;
    }

    /// <inheritdoc />
    public string RootDirectory => _files.RootDirectory;

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(string path, CancellationToken ct = default)
    {
        var stream = await _reader.OpenReadAsync(path, ct).ConfigureAwait(false);
        return new BoundedReadStream(stream, MaximumTextBytes);
    }

    /// <inheritdoc />
    public async Task<string> ReadTextAsync(string path, CancellationToken ct = default)
    {
        await using var stream = await OpenReadAsync(path, ct).ConfigureAwait(false);
        var buffer = new byte[MaximumTextBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }

        if (total > MaximumTextBytes)
            throw new InvalidDataException("plugin_workspace_too_large");
        await using var bounded = new MemoryStream(buffer, 0, total, writable: false);
        using var reader = new StreamReader(bounded);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task WriteTextAsync(string path, string content, CancellationToken ct = default)
    {
        EnsureWriteAllowed(path);
        ArgumentNullException.ThrowIfNull(content);
        if (Encoding.UTF8.GetByteCount(content) > MaximumTextBytes)
            throw new InvalidDataException("plugin_workspace_too_large");
        return _files.WriteAsync(path, content, exclusive: false, ct);
    }

    /// <inheritdoc />
    public Task CreateDirectoryAsync(string path, CancellationToken ct = default)
    {
        EnsureWriteAllowed(path);
        return _files.MkdirAsync(path, ct);
    }

    private void EnsureWriteAllowed(string path)
    {
        if (!_writeAllowed) throw new InvalidOperationException("plugin_write_forbidden");
        if (_externalRestrictions) ExternalWorkspaceFilePolicy.ValidateGenericWrite(_files, path);
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _maximumBytes;
        private int _total;

        internal BoundedReadStream(Stream inner, int maximumBytes)
        {
            _inner = inner;
            _maximumBytes = maximumBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadCoreSync(buffer.AsMemory(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ReadCoreAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        private int ReadCoreSync(Memory<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (_total >= _maximumBytes)
            {
                Span<byte> probe = stackalloc byte[1];
                var probeRead = _inner.Read(probe);
                if (probeRead > 0) throw new InvalidDataException("plugin_workspace_too_large");
                return 0;
            }

            var allowed = _maximumBytes - _total;
            var length = (int)Math.Min(buffer.Length, allowed);
            var read = _inner.Read(buffer.Span[..length]);
            _total += read;
            return read;
        }

        private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.IsEmpty) return 0;
            if (_total >= _maximumBytes)
            {
                Memory<byte> probe = new byte[1];
                var probeRead = await _inner.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
                if (probeRead > 0) throw new InvalidDataException("plugin_workspace_too_large");
                return 0;
            }

            var allowed = _maximumBytes - _total;
            var length = (int)Math.Min(buffer.Length, allowed);
            var read = await _inner.ReadAsync(buffer[..length], cancellationToken).ConfigureAwait(false);
            _total += read;
            return read;
        }
    }
}
