using System.Text;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

/// <summary>A newline-delimited JSON connection to a provider CLI. Tests supply a scripted one; Relay uses <see cref="JobConnection"/>.</summary>
internal interface IJsonLineConnection : IAsyncDisposable
{
    Task WriteAsync(string line);
    /// <summary>The next line, or null when the provider closed its output.</summary>
    Task<string?> ReadAsync(CancellationToken cancel);
}

/// <summary>Starts a provider CLI for a status, login or catalog probe.</summary>
internal delegate Task<IJsonLineConnection> ConnectProbe(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment);

/// <summary>
/// A probe process in its own Windows Job Object, in a scratch directory that is never a task worktree, so a probe can never hold or
/// block a task's writer. Disposing ends the job.
/// </summary>
internal sealed class JobConnection : IJsonLineConnection
{
    private readonly DirectoryInfo _directory;
    private readonly WindowsWriterLease _lease;
    private readonly Guid _run = Guid.NewGuid();
    private readonly WriterStdio _pipes;
    private readonly StreamWriter _input;
    private readonly StreamReader _output;
    private readonly Task _drain;

    private JobConnection(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment)
    {
        _directory = Directory.CreateTempSubdirectory("relay-probe-");
        _lease = new WindowsWriterLease(_directory.FullName);
        try
        {
            if (!_lease.TryAcquire(_run))
                throw new InvalidOperationException("The probe could not reserve its scratch directory.");
            _pipes = _lease.LaunchStdio(_run, executable, arguments, _directory.FullName, environment);
        }
        catch
        {
            _lease.Dispose();
            throw;
        }

        _input = new StreamWriter(_pipes.Input, new UTF8Encoding(false)) { AutoFlush = true };
        _output = new StreamReader(_pipes.Output);
        _drain = _pipes.Error.CopyToAsync(Stream.Null);
    }

    internal static Task<IJsonLineConnection> Start(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment) =>
        Task.Run<IJsonLineConnection>(() => new JobConnection(executable, arguments, environment));

    public Task WriteAsync(string line) => _input.WriteLineAsync(line);
    public async Task<string?> ReadAsync(CancellationToken cancel) => await _output.ReadLineAsync(cancel);

    public async ValueTask DisposeAsync()
    {
        try { _input.Dispose(); } catch (IOException) { }
        try { _lease.Terminate(_run); } catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        for (var attempt = 0; attempt < 100 && !_lease.ObserveExit(_run); attempt++)
            await Task.Delay(20);
        _pipes.Dispose();
        try { await _drain; } catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        _lease.Dispose();
        try { _directory.Delete(recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
