using System.IO.Pipes;

namespace AiTaskRelay.Platform.Windows;

public sealed class WriterStdio : IDisposable
{
    internal WriterStdio() { }
    public AnonymousPipeServerStream Input { get; } = new(PipeDirection.Out, HandleInheritability.Inheritable);
    public AnonymousPipeServerStream Output { get; } = new(PipeDirection.In, HandleInheritability.Inheritable);
    public AnonymousPipeServerStream Error { get; } = new(PipeDirection.In, HandleInheritability.Inheritable);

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
    }
}
