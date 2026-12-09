using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Launches and owns a Windows process tree through a kill-on-close Job object.</summary>
internal sealed class WindowsOwnedProcess : IOwnedProcess
{
    private readonly object _sync = new();
    private readonly WindowsProcessNative.Api _native;
    private readonly SafeKernelHandle _processHandle;
    private readonly WindowsJobObject _job;
    private readonly SafeFileHandle _standardInputHandle;
    private readonly SafeFileHandle _standardOutputHandle;
    private readonly SafeFileHandle _standardErrorHandle;
    private readonly FileStream _standardInput;
    private readonly FileStream _standardOutput;
    private readonly FileStream _standardError;
    private bool _disposed;

    private WindowsOwnedProcess(
        int id,
        WindowsProcessNative.Api native,
        SafeKernelHandle processHandle,
        WindowsJobObject job,
        SafeFileHandle standardInputHandle,
        SafeFileHandle standardOutputHandle,
        SafeFileHandle standardErrorHandle,
        FileStream standardInput,
        FileStream standardOutput,
        FileStream standardError)
    {
        Id = id;
        _native = native;
        _processHandle = processHandle;
        _job = job;
        _standardInputHandle = standardInputHandle;
        _standardOutputHandle = standardOutputHandle;
        _standardErrorHandle = standardErrorHandle;
        _standardInput = standardInput;
        _standardOutput = standardOutput;
        _standardError = standardError;
    }

    public int Id { get; }

    public Stream StandardInput => _standardInput;

    public Stream StandardOutput => _standardOutput;

    public Stream StandardError => _standardError;

    public bool HasExited
    {
        get
        {
            lock (_sync)
                return _disposed || WaitForExitCore(TimeSpan.Zero);
        }
    }

    internal static WindowsOwnedProcess Start(
        StdioClientTransportOptions options,
        WindowsProcessNative.Api? native = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        native ??= WindowsProcessNative.Api.Default;
        var command = WindowsCommandLine.BuildApplicationCommand(options);
        WindowsJobObject? job = null;
        SafeKernelHandle? processHandle = null;
        SafeKernelHandle? threadHandle = null;
        SafeFileHandle? stdinRead = null;
        SafeFileHandle? stdinWrite = null;
        SafeFileHandle? stdoutRead = null;
        SafeFileHandle? stdoutWrite = null;
        SafeFileHandle? stderrRead = null;
        SafeFileHandle? stderrWrite = null;
        FileStream? standardInput = null;
        FileStream? standardOutput = null;
        FileStream? standardError = null;
        WindowsOwnedProcess? owned = null;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr jobList = IntPtr.Zero;
        IntPtr handleList = IntPtr.Zero;
        IntPtr environmentBlock = IntPtr.Zero;
        var attributeListInitialized = false;

        try
        {
            job = WindowsJobObject.Create(native);
            CreatePipe(out stdinRead, out stdinWrite);
            CreatePipe(out stdoutRead, out stdoutWrite);
            CreatePipe(out stderrRead, out stderrWrite);
            ClearInheritance(stdinWrite);
            ClearInheritance(stdoutRead);
            ClearInheritance(stderrRead);

            attributeList = InitializeAttributeList(attributeCount: 2, ref attributeListInitialized);
            jobList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobList, job.Handle.DangerousGetHandle());
            UpdateAttribute(attributeList, WindowsProcessNative.JOB_LIST, jobList, IntPtr.Size);

            var inheritedHandles = new[]
            {
                stdinRead.DangerousGetHandle(),
                stdoutWrite.DangerousGetHandle(),
                stderrWrite.DangerousGetHandle(),
            };
            handleList = Marshal.AllocHGlobal(IntPtr.Size * inheritedHandles.Length);
            for (var index = 0; index < inheritedHandles.Length; index++)
                Marshal.WriteIntPtr(handleList, index * IntPtr.Size, inheritedHandles[index]);
            UpdateAttribute(
                attributeList,
                WindowsProcessNative.HANDLE_LIST,
                handleList,
                IntPtr.Size * inheritedHandles.Length);

            environmentBlock = CreateEnvironmentBlock(options, out var searchPath);
            var startup = new WindowsProcessNative.STARTUPINFOEX
            {
                StartupInfo = new WindowsProcessNative.STARTUPINFO
                {
                    cb = (uint)Marshal.SizeOf<WindowsProcessNative.STARTUPINFOEX>(),
                    dwFlags = WindowsProcessNative.STARTF_USESTDHANDLES,
                    hStdInput = stdinRead.DangerousGetHandle(),
                    hStdOutput = stdoutWrite.DangerousGetHandle(),
                    hStdError = stderrWrite.DangerousGetHandle(),
                },
                lpAttributeList = attributeList,
            };
            var creationFlags = WindowsProcessNative.CREATE_SUSPENDED |
                                WindowsProcessNative.EXTENDED_STARTUPINFO_PRESENT |
                                WindowsProcessNative.CREATE_NO_WINDOW |
                                WindowsProcessNative.CREATE_UNICODE_ENVIRONMENT;
            var applicationName = ResolveApplicationName(command.ApplicationName, searchPath);
            if (!WindowsProcessNative.CreateProcessW(
                    applicationName,
                    new StringBuilder(command.CommandLine),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: true,
                    creationFlags,
                    environmentBlock,
                    options.WorkingDirectory ?? Environment.CurrentDirectory,
                    ref startup,
                    out var processInformation))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    $"Could not launch owned process '{options.Command}' with its Job and stdio handle lists.");
            }

            processHandle = new SafeKernelHandle(processInformation.hProcess);
            threadHandle = new SafeKernelHandle(processInformation.hThread);

            stdinRead.Dispose();
            stdinRead = null;
            stdoutWrite.Dispose();
            stdoutWrite = null;
            stderrWrite.Dispose();
            stderrWrite = null;

            standardInput = new FileStream(stdinWrite, FileAccess.Write, bufferSize: 4096, isAsync: false);
            standardOutput = new FileStream(stdoutRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
            standardError = new FileStream(stderrRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
            owned = new WindowsOwnedProcess(
                unchecked((int)processInformation.dwProcessId),
                native,
                processHandle,
                job,
                stdinWrite,
                stdoutRead,
                stderrRead,
                standardInput,
                standardOutput,
                standardError);
            processHandle = null;
            job = null;
            stdinWrite = null;
            stdoutRead = null;
            stderrRead = null;
            standardInput = null;
            standardOutput = null;
            standardError = null;

            // Ownership and all stdio state are published before user code can run.
            if (native.ResumeThread(threadHandle) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not resume the owned process initial thread.");

            return owned;
        }
        catch
        {
            if (owned is not null) owned.CleanupAfterFailedStart();
            else CleanupFailedLaunch(job, processHandle, native);
            throw;
        }
        finally
        {
            stdinRead?.Dispose();
            stdinWrite?.Dispose();
            stdoutRead?.Dispose();
            stdoutWrite?.Dispose();
            stderrRead?.Dispose();
            stderrWrite?.Dispose();
            standardInput?.Dispose();
            standardOutput?.Dispose();
            standardError?.Dispose();
            threadHandle?.Dispose();
            processHandle?.Dispose();
            job?.Dispose();
            if (attributeListInitialized) WindowsProcessNative.DeleteProcThreadAttributeList(attributeList);
            if (attributeList != IntPtr.Zero) Marshal.FreeHGlobal(attributeList);
            if (jobList != IntPtr.Zero) Marshal.FreeHGlobal(jobList);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (environmentBlock != IntPtr.Zero) Marshal.FreeHGlobal(environmentBlock);
        }
    }

    public bool WaitForExit(TimeSpan timeout)
    {
        lock (_sync)
            return _disposed || WaitForExitCore(timeout);
    }

    public void KillTree()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _job.Terminate();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            Exception? failure = null;
            try
            {
                _job.Terminate();
                if (!WaitForExitCore(Timeout.InfiniteTimeSpan))
                    throw new IOException("The owned process did not exit after its Job object was terminated.");
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                // Closing the last Job handle activates kill-on-close if terminate or wait failed.
                try { DisposeResources(); }
                catch when (failure is not null) { }
            }
        }
    }

    private bool WaitForExitCore(TimeSpan timeout)
    {
        if (timeout != Timeout.InfiniteTimeSpan && timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        var milliseconds = timeout == Timeout.InfiniteTimeSpan
            ? WindowsProcessNative.INFINITE
            : (uint)Math.Min(Math.Ceiling(timeout.TotalMilliseconds), WindowsProcessNative.INFINITE - 1d);
        var result = _native.WaitForSingleObject(_processHandle, milliseconds);
        return result switch
        {
            WindowsProcessNative.WAIT_OBJECT_0 => true,
            WindowsProcessNative.WAIT_TIMEOUT => false,
            WindowsProcessNative.WAIT_FAILED => throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                "Could not wait for the owned process handle."),
            _ => throw new IOException($"Unexpected wait result 0x{result:X8} for the owned process."),
        };
    }

    private void CleanupAfterFailedStart()
    {
        lock (_sync)
        {
            if (_disposed) return;
            try
            {
                try
                {
                    _job.Terminate();
                    WaitForExitCore(Timeout.InfiniteTimeSpan);
                }
                catch { }
            }
            finally
            {
                try { DisposeResources(); }
                catch { }
            }
        }
    }

    private void DisposeResources()
    {
        Exception? error = null;
        DisposeResource(_standardInput, ref error);
        DisposeResource(_standardOutput, ref error);
        DisposeResource(_standardError, ref error);
        DisposeResource(_standardInputHandle, ref error);
        DisposeResource(_standardOutputHandle, ref error);
        DisposeResource(_standardErrorHandle, ref error);
        DisposeResource(_processHandle, ref error);
        DisposeResource(_job, ref error);
        _disposed = true;
        if (error is not null) throw error;
    }

    private static void DisposeResource(IDisposable resource, ref Exception? error)
    {
        try { resource.Dispose(); }
        catch (Exception exception) { error ??= exception; }
    }

    private static void CleanupFailedLaunch(
        WindowsJobObject? job,
        SafeKernelHandle? processHandle,
        WindowsProcessNative.Api native)
    {
        if (job is null || processHandle is null) return;
        try
        {
            job.Terminate();
            native.WaitForSingleObject(processHandle, WindowsProcessNative.INFINITE);
        }
        catch { }
    }

    private static void CreatePipe(out SafeFileHandle readHandle, out SafeFileHandle writeHandle)
    {
        var attributes = new WindowsProcessNative.SECURITY_ATTRIBUTES
        {
            nLength = (uint)Marshal.SizeOf<WindowsProcessNative.SECURITY_ATTRIBUTES>(),
            bInheritHandle = true,
        };
        if (!WindowsProcessNative.CreatePipe(out var read, out var write, ref attributes, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create an owned-process stdio pipe.");
        readHandle = new SafeFileHandle(read, ownsHandle: true);
        writeHandle = new SafeFileHandle(write, ownsHandle: true);
    }

    private static void ClearInheritance(SafeFileHandle handle)
    {
        if (!WindowsProcessNative.SetHandleInformation(handle, WindowsProcessNative.HANDLE_FLAG_INHERIT, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not isolate an owned-process parent pipe handle.");
    }

    private static IntPtr InitializeAttributeList(int attributeCount, ref bool initialized)
    {
        var size = IntPtr.Zero;
        WindowsProcessNative.InitializeProcThreadAttributeList(IntPtr.Zero, attributeCount, 0, ref size);
        if (size == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not size the process attribute list.");

        var list = Marshal.AllocHGlobal(size);
        try
        {
            if (!WindowsProcessNative.InitializeProcThreadAttributeList(list, attributeCount, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not initialize the process attribute list.");
            initialized = true;
            return list;
        }
        catch
        {
            Marshal.FreeHGlobal(list);
            throw;
        }
    }

    private static void UpdateAttribute(IntPtr attributeList, int attribute, IntPtr value, int size)
    {
        if (!WindowsProcessNative.UpdateProcThreadAttribute(
                attributeList,
                0,
                attribute,
                value,
                new IntPtr(size),
                IntPtr.Zero,
                IntPtr.Zero))
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                $"Could not set process attribute 0x{attribute:X8}.");
        }
    }

    private static IntPtr CreateEnvironmentBlock(
        StdioClientTransportOptions options,
        out string? searchPath)
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (options.InheritEnvironmentVariables)
        {
            foreach (System.Collections.DictionaryEntry pair in Environment.GetEnvironmentVariables())
                environment[(string)pair.Key] = pair.Value?.ToString();
        }

        if (options.EnvironmentVariables is not null)
        {
            foreach (var pair in options.EnvironmentVariables)
            {
                if (pair.Value is null) environment.Remove(pair.Key);
                else environment[pair.Key] = pair.Value;
            }
        }

        searchPath = environment.TryGetValue("PATH", out var path) ? path : null;
        var block = new StringBuilder();
        foreach (var pair in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (pair.Key.Length == 0 || pair.Key.Contains('=') || pair.Key.Contains('\0') || pair.Value?.Contains('\0') == true)
                throw new ArgumentException("Process environment names and values contain invalid characters.", nameof(options));
            block.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }

        block.Append('\0');
        var characters = block.ToString().ToCharArray();
        var memory = Marshal.AllocHGlobal(characters.Length * sizeof(char));
        Marshal.Copy(characters, 0, memory, characters.Length);
        return memory;
    }

    private static string ResolveApplicationName(string applicationName, string? searchPath)
    {
        if (Path.IsPathRooted(applicationName) ||
            applicationName.Contains(Path.DirectorySeparatorChar) ||
            applicationName.Contains(Path.AltDirectorySeparatorChar))
        {
            return applicationName;
        }

        var capacity = 1024;
        while (capacity <= 32_768)
        {
            var buffer = new StringBuilder(capacity);
            var length = WindowsProcessNative.SearchPathW(
                string.IsNullOrEmpty(searchPath) ? null : searchPath,
                applicationName,
                ".exe",
                (uint)capacity,
                buffer,
                IntPtr.Zero);
            if (length == 0) return applicationName;
            if (length < capacity) return buffer.ToString();
            capacity = checked((int)length + 1);
        }

        return applicationName;
    }
}
