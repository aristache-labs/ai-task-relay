using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The Changes panel in Live chat: what changed in the checkout during this chat, one row per file that opens inline to its hunks,
/// with open, Show in Explorer, copy and discard actions, like the Claude and Codex apps' diff panels.
/// </summary>
public partial class DemoWindow
{
    private string? _panelPatch, _panelRoot, _panelStart;
    private IReadOnlyList<PanelFile> _panelFiles = [];
    private bool _diffLoading;

    private async Task RefreshDiffPanel(bool force = false)
    {
        var chatMode = Chat is not null;
        DiffHeader.IsVisible = DiffSection.IsVisible = SetUpChecksButton.IsVisible = chatMode;
        FilesLabel.IsVisible = FileRows.IsVisible = !chatMode;
        if (!chatMode)
            return;
        NoFiles.IsVisible = false;
        if (Chat is not { } chat || !ChangesPanel.IsVisible || _diffLoading)
            return;
        _diffLoading = true;
        try
        {
            var result = await Task.Run(() =>
            {
                try { return ((string Branch, string? Start, string Patch)?)chat.ChatPatch(); }
                catch (IOException) { return null; }
            });
            if (result is not var (branch, start, patch) || !ReferenceEquals(chat, Chat))
                return;
            DiffBranch.Text = ProjectName.Text;
            ToolTip.SetTip(DiffBranch, chat.PlainFolder ? chat.WorktreePath : $"Worktree branch {branch}");
            var root = chat.WorktreePath;
            if (!force && patch == _panelPatch && root == _panelRoot)
                return;
            (_panelPatch, _panelRoot, _panelStart) = (patch, root, start);
            var open = _panelFiles.Where(file => file.Expanded).Select(file => file.Full).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _panelFiles = [.. ToolStep.FromPatch(root, patch).Select(text =>
            {
                var parts = text.Split('\n', 2);
                var full = parts[0]["Edit `".Length..^1];
                return new PanelFile(full, Path.GetRelativePath(root, full).Replace('\\', '/'), parts.Length > 1 ? parts[1] : "")
                    { Expanded = open.Contains(full) };
            })];
            DiffAdded.Text = $"+{_panelFiles.Sum(file => file.Added)}";
            DiffRemoved.Text = $"−{_panelFiles.Sum(file => file.Removed)}";
            ApplyDiffFilter();
        }
        finally { _diffLoading = false; }
    }

    private void UnfoldRows(object? sender, RoutedEventArgs args)
    {
        if ((sender as Control)?.DataContext is DiffRow { Owner: { } file } fold)
            file.Unfold(fold);
    }

    private void ApplyDiffFilter()
    {
        var filter = DiffSearchToggle.IsChecked == true ? DiffFilter.Text?.Trim() ?? "" : "";
        var shown = filter.Length == 0 ? _panelFiles
            : [.. _panelFiles.Where(file => file.Relative.Contains(filter, StringComparison.OrdinalIgnoreCase))];
        DiffFiles.ItemsSource = shown;
        DiffFilesLabel.Text = $"FILES · {_panelFiles.Count}";
        DiffEmpty.IsVisible = shown.Count == 0;
        DiffEmpty.Text = _panelFiles.Count == 0 ? "No changes yet." : "No files match the filter.";
    }

    private void DiffFilterChanged(object? sender, TextChangedEventArgs args) => ApplyDiffFilter();

    private void ToggleDiffSearch(object? sender, RoutedEventArgs args)
    {
        ApplyDiffFilter();
        if (DiffSearchToggle.IsChecked == true)
            DiffFilter.Focus();
    }

    private void RefreshDiffClicked(object? sender, RoutedEventArgs args) => _ = RefreshDiffPanel(force: true);

    /// <summary>Writes the whole diff (every file this chat changed) to a .diff file and opens it in the default app.</summary>
    private async void OpenDiffClicked(object? sender, RoutedEventArgs args)
    {
        if (string.IsNullOrEmpty(_panelPatch))
        {
            await Add("Relay", "There are no changes to open yet.");
            return;
        }
        // One fixed file, overwritten each time, so pressing it again never piles up copies in Temp.
        var path = Path.Combine(Path.GetTempPath(), "relay-changes.diff");
        try { await File.WriteAllTextAsync(path, _panelPatch); }
        catch (IOException) { await Add("Relay", "The diff file is open in another program. Close it and press Open diff again."); return; }
        LinkActions.Open(path);
    }

    private void RerunChecksClicked(object? sender, RoutedEventArgs args)
    {
        if (Chat is not { } chat)
            return;
        if (!chat.RerunChecks())
            _ = Add("Relay", chat.Checks.Count == 0
                ? "No checks are approved for this project yet. Turn on Collaborate and approve its checks first."
                : "Wait for the current turn or check to finish, then rerun.");
    }

    private void OpenPanelFile(object? sender, RoutedEventArgs args)
    {
        if ((sender as Control)?.DataContext is PanelFile file)
            LinkActions.Open(file.Full);
    }

    private void PanelFileMenu(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control button || button.DataContext is not PanelFile file)
            return;
        var menu = LinkActions.Menu(file.Full, button);
        menu.Items.Add(new Separator());
        var discard = new MenuItem { Header = "Discard changes…", Classes = { "danger" } };
        discard.Click += (_, _) => ConfirmDiscard(button, [file], $"Discard the changes to \"{file.Name}\"? It goes back to how it was before this chat changed it.");
        menu.Items.Add(discard);
        menu.Open(button);
    }

    private void DiffPanelMenu(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control button)
            return;
        var menu = new ContextMenu();
        var expand = new MenuItem { Header = "Expand all", IsEnabled = _panelFiles.Count > 0 };
        expand.Click += (_, _) => { foreach (var file in _panelFiles) file.Expanded = true; };
        var collapse = new MenuItem { Header = "Collapse all", IsEnabled = _panelFiles.Count > 0 };
        collapse.Click += (_, _) => { foreach (var file in _panelFiles) file.Expanded = false; };
        var discard = new MenuItem { Header = "Discard all changes…", Classes = { "danger" }, IsEnabled = _panelFiles.Count > 0 };
        discard.Click += (_, _) => ConfirmDiscard(button, _panelFiles,
            $"Discard the changes to all {_panelFiles.Count} files? They go back to how they were before this chat; files it created are deleted.");
        menu.Items.Add(expand);
        menu.Items.Add(collapse);
        menu.Items.Add(new Separator());
        menu.Items.Add(discard);
        menu.Open(button);
    }

    private void ConfirmDiscard(Control anchor, IReadOnlyList<PanelFile> files, string question)
    {
        var flyout = new Flyout { Placement = Avalonia.Controls.PlacementMode.Left };
        var cancel = new Button { Content = "Cancel" };
        var confirm = new Button { Content = "Discard", Classes = { "danger" } };
        cancel.Click += (_, _) => flyout.Hide();
        confirm.Click += (_, _) =>
        {
            flyout.Hide();
            RunAction(async () =>
            {
                if (Chat is not { } chat || _panelStart is not { } start)
                    return;
                var paths = files.Select(file => file.Full).ToArray();
                var error = await Task.Run(() => paths.Select(path => chat.Discard(path, start)).FirstOrDefault(message => message is not null));
                if (error is not null)
                    await Add("Relay", error);
                await Refresh(); // the header's file count is read on chat changes only; a discard is not one
                await RefreshDiffPanel(force: true);
            });
        };
        flyout.Content = new StackPanel
        {
            Spacing = 8, MaxWidth = 300,
            Children =
            {
                new TextBlock { Text = question, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Children = { cancel, confirm } },
            },
        };
        flyout.ShowAt(anchor);
    }
}
