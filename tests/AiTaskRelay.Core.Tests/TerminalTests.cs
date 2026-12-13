using AiTaskRelay.Desktop;
using Avalonia.Input;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class TerminalTests
{
    [Fact]
    public void ShellDiscoveryListsOnlyInstalledShellsByFullPathAndPrefersPowerShell7()
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\PF\PowerShell\7\pwsh.exe", @"C:\Win\System32\WindowsPowerShell\v1.0\powershell.exe", @"C:\Win\System32\cmd.exe",
        };
        var shells = TerminalShells.Find(installed.Contains, @"C:\PF", @"C:\Win\System32");

        Assert.Equal(["PowerShell 7", "Windows PowerShell", "Command Prompt"], shells.Select(shell => shell.Name));
        Assert.All(shells, shell => Assert.True(Path.IsPathFullyQualified(shell.Path)));
        Assert.Equal("PowerShell 7", TerminalShells.Pick(shells, null)!.Name);
        Assert.Equal("Command Prompt", TerminalShells.Pick(shells, @"c:\win\system32\CMD.exe")!.Name);
        Assert.Equal("PowerShell 7", TerminalShells.Pick(shells, @"C:\gone\bash.exe")!.Name); // an uninstalled saved shell falls back
    }

    [Fact]
    public void WithoutPowerShell7TheDefaultIsWindowsPowerShellAndGitBashIsListed()
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Win\System32\WindowsPowerShell\v1.0\powershell.exe", @"C:\PF\Git\bin\bash.exe", @"C:\Win\System32\wsl.exe",
        };
        var shells = TerminalShells.Find(installed.Contains, @"C:\PF", @"C:\Win\System32");

        Assert.Equal(["Windows PowerShell", "Git Bash", "WSL"], shells.Select(shell => shell.Name));
        Assert.Equal("Windows PowerShell", TerminalShells.Pick(shells, null)!.Name);
        Assert.Null(TerminalShells.Pick([], null));
    }

    [Fact]
    public void ScreenFollowsColorsCursorMovesErasesAndTheAlternateScreen()
    {
        using var screen = new XTerm.Terminal(new XTerm.Options.TerminalOptions { Cols = 20, Rows = 4 });
        screen.Write("\x1b[31mred\x1b[0m \x1b[38;2;1;2;3mrgb\x1b[0m \x1b[7mrev\x1b[0m\r\nsecond line");

        var line = screen.Buffer.Lines[0]!;
        Assert.Equal(screen.Colors[1] & 0xFFFFFF, TerminalView.CellColors(screen, line[0].Attributes).Fg);
        Assert.Equal(0x010203, TerminalView.CellColors(screen, line[4].Attributes).Fg);
        Assert.Equal((0x0F1214, 0xC9CED4), TerminalView.CellColors(screen, line[8].Attributes)); // inverse swaps the defaults

        screen.Write("\x1b[2;8H\x1b[K!"); // move the cursor, erase to the end of the line
        Assert.StartsWith("red rgb rev\nsecond !", TerminalView.ScreenTextOf(screen));

        screen.Write("\x1b[?1049h\x1b[2J\x1b[Hfull screen");
        Assert.StartsWith("full screen\n", TerminalView.ScreenTextOf(screen));
        screen.Write("\x1b[?1049l");
        Assert.StartsWith("red rgb rev\nsecond !", TerminalView.ScreenTextOf(screen));
    }

    [Fact]
    public void SelectionCopiesAcrossRowsAndJoinsWrappedOnes()
    {
        using var screen = new XTerm.Terminal(new XTerm.Options.TerminalOptions { Cols = 10, Rows = 4 });
        screen.Write("first\r\n0123456789wrapped");

        Assert.Equal("rst" + Environment.NewLine + "0123", TerminalView.SelectionText(screen, (0, 2), (1, 3)));
        Assert.Equal("89wrap", TerminalView.SelectionText(screen, (1, 8), (2, 3)));
    }

    [Fact]
    public void KeysBecomeTheBytesAShellExpects()
    {
        using var screen = new XTerm.Terminal();

        Assert.Equal("\x03", TerminalView.KeyInput(screen, Key.C, KeyModifiers.Control)); // interrupt
        Assert.Equal("\r", TerminalView.KeyInput(screen, Key.Enter, KeyModifiers.None));
        Assert.Equal("\x1b[A", TerminalView.KeyInput(screen, Key.Up, KeyModifiers.None));
        Assert.Equal("\u001bb", TerminalView.KeyInput(screen, Key.B, KeyModifiers.Alt));
        Assert.Null(TerminalView.KeyInput(screen, Key.A, KeyModifiers.None)); // printable: arrives as text input
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task GitBashShowsOnlyTheFolderNameInItsPrompt()
    {
        if (TerminalShells.Find().FirstOrDefault(shell => shell.Name == "Git Bash") is not { } bash)
            return; // not installed on this machine
        using var session = new TerminalSession(80, 10);
        await session.StartAsync(bash, Environment.SystemDirectory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!TerminalView.ScreenTextOf(session.Screen).Contains("System32$", StringComparison.OrdinalIgnoreCase))
            await Task.Delay(50, timeout.Token);
    }
}
