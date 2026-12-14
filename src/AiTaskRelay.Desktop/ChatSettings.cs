using System.Text.Json;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>One agent's saved choices: the composer's model, effort and permission mode, and its Settings → Agents preferences.</summary>
internal sealed record SavedAgent(string? Model, string? Effort, PermissionMode Mode, string? PreferredModel, string[]? Levels, bool Enabled, bool Fast = false);

/// <summary>
/// Live chat settings kept between launches, written when the window closes. Each value is applied only if it is still valid:
/// a model or effort the provider no longer lists, or a mode the agent no longer offers, is skipped and the default stays.
/// </summary>
internal sealed record ChatSettings(int View, bool ShowTurnStats, bool[] Share, Dictionary<AgentKind, SavedAgent> Agents, bool AutoSwitch = false,
    double FiveHourReserve = 5, double WeeklyReserve = 3, int UsageView = 0,
    Dictionary<AgentKind, UsageReserve>? Reserves = null, string? Shell = null,
    bool Collaborate = false, Dictionary<string, string[]>? Checks = null,
    bool Auto = false, Dictionary<string, string>? Tiers = null)
{
    internal static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiTaskRelay", "settings.json");

    /// <summary>The Codex and Claude installs the operator chose when more than one was found.</summary>
    internal static readonly string ExecutablesPath = Path.Combine(Path.GetDirectoryName(DefaultPath)!, "executables.json");

    internal static ChatSettings? Load(string path)
    {
        try { return JsonSerializer.Deserialize<ChatSettings>(File.ReadAllText(path)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // a lost save only means defaults next time
    }

    internal static SavedAgent Capture(LiveChatSession chat, AgentKind kind)
    {
        var selection = chat.Selection(kind);
        var preference = chat.Preference(kind);
        return new(selection?.Model, selection?.Effort, chat.Mode(kind), preference.PreferredModel, preference.Levels?.ToArray(), preference.Enabled, chat.Fast(kind));
    }

    /// <summary>Restores what the provider still allows; call after the model lists are read.</summary>
    internal void Apply(LiveChatSession chat)
    {
        foreach (var (kind, saved) in Agents)
        {
            chat.SetPreference(kind, new AgentPreference(saved.PreferredModel,
                saved.Levels?.ToHashSet(StringComparer.OrdinalIgnoreCase), saved.Enabled));
            if (saved is { Model: { } model, Effort: { } effort })
            {
                try { chat.Select(kind, new RequestedSettings(model, effort)); }
                catch (ArgumentException) { } // no longer listed or allowed: the preferred default stays
            }
            chat.SetFast(kind, saved.Fast);
            if (PermissionModes.For(kind).Contains(saved.Mode))
                chat.SetMode(kind, saved.Mode);
        }
    }
}
