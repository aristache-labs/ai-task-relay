using System.Text;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using AiTaskRelay.Core;
using AiTaskRelay.Harness;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The reviewed Codex and Claude diagnostic launches, wired to the real adapters and launch gate. Constructing it runs nothing: processes
/// start only from <see cref="CheckAsync"/> (Claude's read-only pre-checks) and from the adapters the session starts after a confirmation.
/// </summary>
internal sealed class RealLiveBackend(bool editVerify = false) : ILiveBackend
{
    internal static readonly string[] CodexArguments = ["app-server", "--listen", "stdio://"];
    private static readonly object ConsoleGate = new();
    private readonly string _profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiTaskRelay", "codex-profile");
    private readonly string _defaultHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    private readonly string _claudePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
    private ClaudeSmoke.ClaudeReady? _claudeReady;

    public TimeSpan CodexTimeout => TimeSpan.FromSeconds(120);
    public TimeSpan ClaudeTimeout => TimeSpan.FromSeconds(90);
    public TimeSpan SettleTimeout => TimeSpan.FromSeconds(15);

    public string StartDescription =>
        $"Receiver: Codex · {LaunchGate.CodexDiagnosticModel} at {LaunchGate.CodexDiagnosticEffort} effort · real provider, ChatGPT sign-in, dedicated Relay profile{Environment.NewLine}" +
        $"Executable: {CodexSmoke.Executable}{Environment.NewLine}{Environment.NewLine}" +
        $"Prompt sent to Codex, exactly as written:{Environment.NewLine}{HandoffSmokeLogic.CodexPrompt}{Environment.NewLine}{Environment.NewLine}" +
        "Before the turn Relay requires, on that same connection: ChatGPT authentication, the built-in OpenAI provider with the official endpoint and no overrides, " +
        "a read-only sandbox with command networking off, and a server-reported zero credit balance. Approvals are declined, and any tool use or approval request " +
        "stops the test. Relay cannot remove every tool in this Codex version. Auto-reload being off is your own confirmation; Relay cannot verify it." + Environment.NewLine + Environment.NewLine +
        "Workspace: a disposable linked Git worktree with synthetic content; history stays in memory." + Environment.NewLine +
        "Next: Windows must confirm Codex's job empty before Switch agent unlocks. Nothing is sent to Claude until you confirm a second, separate preview. " +
        "No Claude process is started before then.";

    /// <summary>Codex: the model and effort Relay sends in its thread and turn requests. Claude: read from the diagnostic launch arguments, which pass neither.</summary>
    public RequestedSettings Requested(AgentKind kind) => kind == AgentKind.Codex
        ? new(LaunchGate.CodexDiagnosticModel, LaunchGate.CodexDiagnosticEffort)
        : RequestedSettings.FromClaudeArguments(editVerify ? EditVerifyCommand.ClaudeArguments : ClaudeLaunchArguments.BuildDiagnostic());

    public async Task<LiveCheck> CheckAsync(AgentKind kind)
    {
        if (kind == AgentKind.Codex)
        {
            var executable = ExecutableResolver.Validate(CodexSmoke.Executable);
            var (route, reason) = CodexRoute.Create(CodexRoute.SupportedVersion, _profile, _defaultHome, Environment.GetEnvironmentVariable);
            return executable.Path is null ? new(false, executable.Error ?? "the Codex executable was not found")
                : route is null ? new(false, reason ?? "the dedicated Codex profile is not ready")
                : new(true, "the dedicated Codex profile is present");
        }

        var claude = ExecutableResolver.Validate(_claudePath);
        if (claude.Path is null)
            return new(false, claude.Error ?? "the Claude executable was not found");
        // The reviewed pre-checks print their results; capture them so the operator sees why one blocked, and print nothing else.
        var output = new StringWriter();
        ClaudeSmoke.ClaudeReady? ready;
        lock (ConsoleGate)
        {
            var previous = Console.Out;
            Console.SetOut(output);
            try { ready = ClaudeSmoke.PreflightAsync(claude.Path, ClaudeSmoke.SanitizedEnvironment(), editVerify ? EditVerifyCommand.ClaudeArguments : null).GetAwaiter().GetResult(); }
            finally { Console.SetOut(previous); }
        }

        await Task.CompletedTask;
        if (ready is null)
        {
            var why = output.ToString().Split('\n').Select(line => line.Trim())
                .Where(line => line.StartsWith("BLOCK", StringComparison.Ordinal) || line.StartsWith("STOPPED", StringComparison.Ordinal)).ToList();
            return new(false, why.Count == 0 ? "a reviewed check did not pass" : string.Join(" ", why));
        }

        if (editVerify && EditVerifyCommand.ReadClaudeWorkspaceEvidence() is not (not null, System.Text.Json.JsonValueKind.False))
            return new(false, "The Claude profile does not match the reviewed Team workspace with usage credits off.");

        _claudeReady = ready;
        return new(true, "Claude 2.1.345, isolation flags present, no endpoint, proxy or key route in user settings, claude.ai login (login context only; not billing)");
    }

    public LiveAgent CreateAgent(AgentKind kind, LiveContext context) => kind == AgentKind.Codex ? CreateCodex(context) : CreateClaude(context);

    private LiveAgent CreateCodex(LiveContext context)
    {
        var executable = ExecutableResolver.Validate(CodexSmoke.Executable);
        var (route, reason) = CodexRoute.Create(CodexRoute.SupportedVersion, _profile, _defaultHome, Environment.GetEnvironmentVariable);
        if (executable.Path is null || route is null)
            throw new InvalidOperationException(reason ?? executable.Error ?? "Codex is not ready.");
        var permit = LaunchGate.AuthorizeCodexDiagnostic(executable.Path, CodexArguments, route.Environment)
            ?? throw new InvalidOperationException("The launch gate refused the Codex diagnostic permit.");
        var adapter = new CodexAdapter(context.Lease, new CodexLaunch(executable.Path, CodexArguments, LaunchGate.CodexDiagnosticModel, LaunchGate.CodexDiagnosticEffort, permit, route),
            (_, _) => Task.FromResult(false), context.Delta, context.TurnEnded,
            line =>
            {
                // Item kinds are watched by the adapter itself. The server-reported model goes to this run's diagnostics; other route facts are shown as notes.
                if (line.StartsWith("reported-model=", StringComparison.Ordinal))
                    context.Reported(line["reported-model=".Length..], null);
                else if (!line.StartsWith("item:", StringComparison.Ordinal))
                    context.Note("Codex: " + line);
            });
        // Requested is exactly what the adapter sends in thread/start and turn/start. The thread reports a model; the effective effort is not reported per turn.
        return new(adapter, () => adapter.Completion, adapter.InterruptAsync,
            () => new(adapter.Refusal, adapter.TurnStartSent, adapter.ToolInvocationObserved, adapter.ReportedModel),
            new(LaunchGate.CodexDiagnosticModel, LaunchGate.CodexDiagnosticEffort));
    }

    private LiveAgent CreateClaude(LiveContext context)
    {
        var ready = Interlocked.Exchange(ref _claudeReady, null)
            ?? throw new InvalidOperationException("The Claude pre-checks have not passed for this launch.");
        var tool = false;
        string? reportedModel = null;
        var frames = new List<string>();
        var adapter = new ClaudeCodeAdapter(context.Lease, new ClaudeCodeLaunch(ready.Executable, ready.Arguments, "default", "default", ready.Permit),
            (_, _) => { tool = true; return Task.FromResult(false); }, context.Delta, context.TurnEnded, null,
            frame =>
            {
                // The model Claude reports in this session's system/init frame; the init frame is the only source used.
                if (frame.StartsWith("session-model=", StringComparison.Ordinal))
                {
                    reportedModel = frame["session-model=".Length..];
                    context.Reported(reportedModel, null);
                }

                lock (frames)
                    frames.Add(frame);
            });
        // Requested is read from the arguments actually passed to claude.exe, not from the adapter's placeholder model and effort.
        return new(adapter, () => adapter.Completion, adapter.InterruptAsync, () =>
        {
            lock (frames)
                return new(null, true, tool || frames.Any(frame => frame.Contains("tool", StringComparison.OrdinalIgnoreCase)), reportedModel);
        }, RequestedSettings.FromClaudeArguments(ready.Arguments));
    }
}
