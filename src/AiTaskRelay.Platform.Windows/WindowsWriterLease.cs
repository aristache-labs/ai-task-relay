using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AiTaskRelay.Core;
using Microsoft.Win32.SafeHandles;

namespace AiTaskRelay.Platform.Windows;

public sealed class WindowsWriterLease(string canonicalWorktreePath) : IWriterLease, IDisposable
{
    private readonly object _gate = new();
    private readonly string _name = @"Local\AiTaskRelay-" + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(canonicalWorktreePath)).ToUpperInvariant())));
    private SafeFileHandle? _job;
    private Guid _run;
    private bool _launched;
    private bool _unverifiedProcess;
    private bool _disposed;

    public bool IsHeld
    {
        get
        {
            lock (_gate)
            {
                if (_job is not null)
                    return true;
                using var existing = OpenJobObject(4, false, _name);
                var error = Marshal.GetLastPInvokeError();
                if (!existing.IsInvalid)
                    return true;
                if (error == 2)
                    return false;
                throw new Win32Exception(error);
            }
        }
    }

    public bool TryAcquire(Guid runId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_job is not null)
                return false;
            var job = CreateJobObject(IntPtr.Zero, _name);
            var error = Marshal.GetLastPInvokeError();
            if (job.IsInvalid || error == 183)
            {
                job.Dispose();
                if (error == 183)
                    return false;
                throw new Win32Exception(error);
            }

            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
            {
                error = Marshal.GetLastPInvokeError();
                job.Dispose();
                throw new Win32Exception(error);
            }
            _job = job;
            _run = runId;
            _launched = false;
            _unverifiedProcess = false;
            return true;
        }
    }

    public int Launch(Guid runId, string executable, IReadOnlyList<string> arguments, string workingDirectory)
        => Launch(runId, executable, arguments, workingDirectory, null, null);

    /// <param name="environment">The child's complete environment; null inherits Relay's.</param>
    public WriterStdio LaunchStdio(Guid runId, string executable, IReadOnlyList<string> arguments, string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var pipes = new WriterStdio();
        try
        {
            Launch(runId, executable, arguments, workingDirectory, pipes, environment);
            pipes.CloseClientCopies();
            return pipes;
        }
        catch
        {
            pipes.Dispose();
            throw;
        }
    }

    private int Launch(Guid runId, string executable, IReadOnlyList<string> arguments, string workingDirectory, WriterStdio? pipes,
        IReadOnlyDictionary<string, string>? environment)
    {
        lock (_gate)
        {
            var job = OwnedJob(runId);
            if (_launched || _unverifiedProcess)
                throw new InvalidOperationException("This lease has already launched a process.");
            if (!Path.IsPathFullyQualified(executable) || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Expected an absolute native executable path.", nameof(executable));

            var command = new StringBuilder(string.Join(" ", arguments.Prepend(executable).Select(Quote)));
            using var attributes = new LaunchAttributes(job, pipes);
            var startup = attributes.Startup;
            var block = environment is null ? IntPtr.Zero : Marshal.StringToHGlobalUni(EnvironmentBlock(environment));
            ProcessInfo process;
            try
            {
                // CREATE_UNICODE_ENVIRONMENT (0x400) when Relay supplies the whole block.
                if (!CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, pipes is not null,
                        4 | 0x08000000 | 0x00080000 | (environment is null ? 0u : 0x400u), block, workingDirectory, ref startup, out process))
                    throw new Win32Exception();
            }
            finally
            {
                if (block != IntPtr.Zero)
                    Marshal.FreeHGlobal(block);
            }

            var child = new SafeFileHandle(process.Process, ownsHandle: true);
            using var thread = new SafeFileHandle(process.Thread, ownsHandle: true);
            try
            {
                if (ResumeThread(thread) == uint.MaxValue)
                    throw new Win32Exception();
                _launched = true;
                if (pipes is not null)
                    pipes.Process = child; // the pipes own it from here, so the caller can read the exit code
                else
                    child.Dispose();
                return process.Id;
            }
            catch
            {
                try
                {
                    if (!TerminateProcess(child, 1) || WaitForSingleObject(child, 5000) != 0)
                    {
                        _unverifiedProcess = true;
                        throw new InvalidOperationException("Could not verify termination of the suspended process.");
                    }
                }
                finally { child.Dispose(); }
                throw;
            }
        }
    }

    internal static string EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length == 0 || name.Contains('=') || name.Contains('\0') || value.Contains('\0'))
                throw new ArgumentException("Invalid environment entry.", nameof(environment));
            block.Append(name).Append('=').Append(value).Append('\0');
        }

        return block.Append('\0').ToString();
    }

    public bool ObserveExit(Guid runId)
    {
        lock (_gate)
        {
            if (!_launched || _unverifiedProcess || ActiveProcesses(OwnedJob(runId)) != 0)
                return false;
            CloseLease();
            return true;
        }
    }

    public void Terminate(Guid runId)
    {
        lock (_gate)
        {
            if (!TerminateJobObject(OwnedJob(runId), 1))
                throw new Win32Exception();
        }
    }

    public void ReleaseWithoutStarting(Guid runId)
    {
        lock (_gate)
        {
            var job = OwnedJob(runId);
            if (_launched || _unverifiedProcess || ActiveProcesses(job) != 0)
                throw new InvalidOperationException("A launched run requires independent exit confirmation.");
            CloseLease();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseLease();
        }
    }

    private void CloseLease()
    {
        _job?.Dispose();
        _job = null;
    }

    private SafeFileHandle OwnedJob(Guid runId) =>
        _job is not null && _run == runId ? _job : throw new InvalidOperationException("The run does not own the writer lease.");

    private static uint ActiveProcesses(SafeFileHandle job)
    {
        if (!QueryInformationJobObject(job, 1, out var accounting, (uint)Marshal.SizeOf<Accounting>(), IntPtr.Zero))
            throw new Win32Exception();
        return accounting.Active;
    }

    private static string Quote(string value) =>
        "\"" + System.Text.RegularExpressions.Regex.Replace(value, "(\\\\*)(\"|$)", match =>
            new string('\\', match.Groups[1].Length * 2 + (match.Groups[2].Length == 0 ? 0 : 1)) + match.Groups[2].Value) + "\"";

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveLimit;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, Total, Active, Terminated;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public ushort Show, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int Id, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Info;
        public IntPtr Attributes;
    }

    private sealed class LaunchAttributes : IDisposable
    {
        private readonly IntPtr _list;
        private readonly IntPtr _values;
        private bool _initialized;
        public StartupInfoEx Startup { get; }

        public LaunchAttributes(SafeFileHandle job, WriterStdio? pipes)
        {
            var count = pipes is null ? 1 : 2;
            nuint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref size);
            _list = Marshal.AllocHGlobal(checked((int)size));
            _values = Marshal.AllocHGlobal(IntPtr.Size * 4);
            try
            {
                if (!InitializeProcThreadAttributeList(_list, count, 0, ref size))
                    throw new Win32Exception();
                _initialized = true;
                Marshal.WriteIntPtr(_values, job.DangerousGetHandle());
                if (!UpdateProcThreadAttribute(_list, 0, 0x0002000D, _values, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();
                var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>() };
                if (pipes is not null)
                {
                    info.Flags = 0x100;
                    info.Input = pipes.Input.ClientSafePipeHandle.DangerousGetHandle();
                    info.Output = pipes.Output.ClientSafePipeHandle.DangerousGetHandle();
                    info.Error = pipes.Error.ClientSafePipeHandle.DangerousGetHandle();
                    Marshal.WriteIntPtr(_values, IntPtr.Size, info.Input);
                    Marshal.WriteIntPtr(_values, IntPtr.Size * 2, info.Output);
                    Marshal.WriteIntPtr(_values, IntPtr.Size * 3, info.Error);
                    if (!UpdateProcThreadAttribute(_list, 0, 0x00020002, _values + IntPtr.Size,
                            (nuint)(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception();
                }
                Startup = new StartupInfoEx { Info = info, Attributes = _list };
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_initialized)
                DeleteProcThreadAttributeList(_list);
            Marshal.FreeHGlobal(_values);
            Marshal.FreeHGlobal(_list);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenJobObject(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out Accounting accounting, uint size, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory,
        ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
}
