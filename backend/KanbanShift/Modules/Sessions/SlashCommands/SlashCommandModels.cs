using System.Text.Json.Serialization;

namespace KanbanShift.Modules.Sessions.SlashCommands;

/// <summary>Optional overrides for slash command discovery (tests inject a temporary home directory).</summary>
public sealed class SlashCommandOptions
{
    public string? UserHomeDirectory { get; init; }
}

/// <summary>Wire values for <see cref="SlashCommandDto.Source"/>.</summary>
internal static class SlashCommandSources
{
    public const string BuiltIn = "builtIn";
    public const string Project = "project";
    public const string User = "user";
    public const string Skill = "skill";
}

/// <summary>Wire values for <see cref="SlashCommandDto.Action"/>.</summary>
internal static class SlashCommandActions
{
    public const string Send = "send";
    public const string ApplySkill = "applySkill";
    public const string App = "app";
    public const string Terminal = "terminal";
}

/// <summary>KanbanShift actions mapped from provider slash commands.</summary>
internal static class SlashCommandAppActions
{
    public const string Model = "model";
    public const string Permissions = "permissions";
    public const string Compact = "compact";
    public const string Clear = "clear";
    public const string Stats = "stats";
    public const string Diff = "diff";
    public const string Plan = "plan";
}

/// <summary>One slash command offered by a provider in the ticket chat composer.</summary>
public sealed record SlashCommandDto(
    string Name,
    string Description,
    string? ArgumentHint,
    string Source,
    string Action,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AppAction = null);
