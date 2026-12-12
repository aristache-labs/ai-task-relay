using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class ExecutableChoiceTests
{
    [Fact]
    public void AChosenExecutableIsRememberedAcrossLaunchesWhileItExists()
    {
        var folder = Directory.CreateTempSubdirectory("relay-exe-").FullName;
        var choices = Path.Combine(folder, "executables.json");
        var codex = Path.Combine(folder, "codex.exe");
        File.WriteAllText(codex, "");

        new RealLiveChatBackend(choices).SelectExecutable(AgentKind.Codex, codex);
        Assert.Equal(codex, new RealLiveChatBackend(choices).Chosen(AgentKind.Codex));

        File.Delete(codex);
        Assert.Null(new RealLiveChatBackend(choices).Chosen(AgentKind.Codex));
        Directory.Delete(folder, true);
    }

    [Fact]
    public void ACheckCommandMayNameTheProgramWithItsExeExtension()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var path = Environment.GetEnvironmentVariable("PATH");
        Assert.Equal(CheckPlan.Resolve("where /q x", path)?.Executable, CheckPlan.Resolve("where.exe /q x", path)?.Executable);
        Assert.NotNull(CheckPlan.Resolve("where.exe /q x", path));
    }
}
