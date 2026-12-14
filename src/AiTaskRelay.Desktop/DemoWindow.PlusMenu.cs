using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>The composer's "+" menu: attach files or folders, plan mode, and the agent's own slash commands.</summary>
public partial class DemoWindow
{
    public sealed record AttachmentChip(string Path)
    {
        public string Label => System.IO.Path.GetFileName(Path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : Path;
        public string RemoveName => $"Remove {Label}";
    }

    private IReadOnlyList<string> _attachments = [];
    private PermissionMode? _modeBeforePlan;

    // Test seam: the home folder whose agent command folders are read. Production uses the user profile.
    internal string CommandsHome { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal IReadOnlyList<string> Attachments => _attachments;

    internal IReadOnlyList<SlashCommand> Commands(LiveChatSession chat) =>
        SlashCommands.Discover(chat.Snapshot.Active, chat.WorktreePath, CommandsHome);

    // Built on every open, so the rows always match the active agent and the files on disk.
    internal MenuFlyout BuildPlusMenu(LiveChatSession chat)
    {
        var agent = chat.Snapshot.Active;
        var files = new MenuItem { Header = "Files…" };
        files.Click += (_, _) => PickAttachments(folders: false);
        var folder = new MenuItem { Header = "Folder…" };
        folder.Click += (_, _) => PickAttachments(folders: true);
        var plan = new MenuItem
        {
            Header = "Plan mode",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = chat.Planning(agent),
        };
        plan.Click += (_, _) => TogglePlan(chat);
        var commands = new MenuItem { Header = "Commands" };
        foreach (var item in CommandItems(chat))
            commands.Items.Add(item);

        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
        foreach (var item in new object[] { files, folder, new Separator(), plan, commands })
            menu.Items.Add(item);
        return menu;
    }

    private List<MenuItem> CommandItems(LiveChatSession chat)
    {
        var found = Commands(chat);
        if (found.Count == 0)
            return [new MenuItem { Header = $"No commands installed for {chat.Snapshot.Active}", IsEnabled = false }];
        return [.. found.Select(command =>
        {
            var item = new MenuItem { Header = $"/{command.Name}" };
            if (command.Description.Length > 0)
                ToolTip.SetTip(item, command.Description);
            item.Click += (_, _) => InsertCommand(command);
            return item;
        })];
    }

    private void OpenPlusMenu(object? sender, RoutedEventArgs args)
    {
        if (Chat is { } chat)
            BuildPlusMenu(chat).ShowAt(PlusButton);
    }

    private void ComposerTextChanged(object? sender, TextChangedEventArgs args)
    {
        // A lone "/" opens the commands list, like the agents' own apps.
        if (Composer.Text != "/" || Chat is not { } chat)
            return;
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
        foreach (var item in CommandItems(chat))
            menu.Items.Add(item);
        menu.ShowAt(Composer);
    }

    private void InsertCommand(SlashCommand command)
    {
        Composer.Text = $"/{command.Name} ";
        Composer.CaretIndex = Composer.Text.Length;
        Composer.Focus();
    }

    internal void TogglePlan(LiveChatSession chat)
    {
        var agent = chat.Snapshot.Active;
        if (agent == AgentKind.Codex)
        {
            chat.SetPlanning(agent, !chat.Planning(agent));
            return;
        }
        var current = chat.Mode(agent);
        var next = current == PermissionMode.Plan ? _modeBeforePlan ?? PermissionMode.Ask : PermissionMode.Plan;
        _modeBeforePlan = current == PermissionMode.Plan ? null : current;
        ApplyMode(chat, new ModeChoice(agent, next), null);
    }

    private void PickAttachments(bool folders) => RunAction(async () =>
    {
        var picked = folders
            ? (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Attach folders", AllowMultiple = true }))
                .Select(item => item.TryGetLocalPath())
            : (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Attach files", AllowMultiple = true }))
                .Select(item => item.TryGetLocalPath());
        AddAttachments(picked.OfType<string>());
    });

    internal void AddAttachments(IEnumerable<string> paths) => SetAttachments([.. _attachments.Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase)]);

    private void RemoveAttachment(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string path })
            SetAttachments([.. _attachments.Where(item => item != path)]);
    }

    private void SetAttachments(IReadOnlyList<string> paths)
    {
        _attachments = paths;
        AttachmentStrip.ItemsSource = paths.Select(path => new AttachmentChip(path)).ToList();
        AttachmentStrip.IsVisible = paths.Count > 0;
    }

    /// <summary>The text actually sent: a known "/command" expanded from its file, then the attached paths.</summary>
    private string Outgoing(LiveChatSession chat, string text) =>
        PromptAttachments.Render(text.StartsWith('/') ? SlashCommands.Expand(text, Commands(chat)) ?? text : text, _attachments);
}

public partial class DemoWindow
{
    private void ComposerDragOver(object? sender, DragEventArgs args) =>
        args.DragEffects = Chat is not null && args.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;

    private void ComposerDrop(object? sender, DragEventArgs args)
    {
        if (Chat is null || args.Data.GetFiles() is not { } items)
            return;
        AddAttachments(items.Select(item => item.TryGetLocalPath()).OfType<string>());
        args.Handled = true;
    }

    // Test seam: where pasted screenshots are saved. Files there are passed to the agent by path, like any attachment.
    internal string PasteFolder { get; set; } = Path.Combine(Path.GetTempPath(), "AiTaskRelay", "pasted");

    /// <summary>Ctrl+V with copied files or a screenshot attaches them; plain text pastes as usual.</summary>
    private async void PasteAttachments(KeyEventArgs args)
    {
        if (Clipboard is not { } clipboard)
            return;
        var formats = await clipboard.GetFormatsAsync();
        if (formats.Contains(DataFormats.Files) && await clipboard.GetDataAsync(DataFormats.Files) is IEnumerable<IStorageItem> items)
        {
            AddAttachments(items.Select(item => item.TryGetLocalPath()).OfType<string>());
            return;
        }
        // shortcut: only clipboard images offered as PNG bytes are caught (Windows screenshot tools do); a DIB-only image is ignored.
        var png = formats.FirstOrDefault(format => format is "PNG" or "image/png");
        if (png is null || await clipboard.GetDataAsync(png) is not byte[] { Length: > 0 } bytes)
            return;
        try
        {
            Directory.CreateDirectory(PasteFolder);
            var path = Path.Combine(PasteFolder, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            await File.WriteAllBytesAsync(path, bytes);
            AddAttachments([path]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ActivityText.Text = $"Couldn't save the pasted image: {error.Message}";
        }
    }
}
