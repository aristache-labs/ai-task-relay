using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AiTaskRelay.Platform.Windows;

public sealed class WriterStdio : IDisposable
{
    internal WriterStdio() { }
    public AnonymousPipeServerStream Input { get; } = new(PipeDirection.Out, HandleInheritability.Inheritable);
    public AnonymousPipeServerStream Output { get; } = new(PipeDirection.In, HandleInheritability.Inheritable);
    public AnonymousPipeServerStream Error { get; } = new(PipeDirection.In, HandleInheritability.Inheritable);

    /// <summary>The launched process, kept open so its exit code can still be read after it ends.</summary>
    internal SafeFileHandle? Process { get; set; }

    /// <summary>The process's exit code, or null while it still runs (or when it was never launched).</summary>
    public int? ExitCode() => Process is { IsInvalid: false } process && GetExitCodeProcess(process, out var code) && code != StillActive ? (int)code : null;

    private const uint StillActive = 259;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);

    internal void CloseClientCopies()
    {
        Input.DisposeLocalCopyOfClientHandle();
        Output.DisposeLocalCopyOfClientHandle();
        Error.DisposeLocalCopyOfClientHandle();
    }

    public void Dispose()
    {
        Input.Dispose();
        Output.Dispose();
        Error.Dispose();
        Process?.Dispose();
    }
}
