using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Providers.Gemini;

namespace KanbanShift.Tests;

/// <summary>Pickers offer current models only, and say when just the CLI is too old. The lists are what the CLIs printed on 2026-12-26.</summary>
public class ModelReleasesTests
{
    [Fact]
    public void An_older_default_moves_to_the_newest_model_of_its_family()
    {
        var models = ProviderModelCatalog.Finish([
            new ModelDto("gpt-6.3-astra", "Astra", false),
            new ModelDto("gpt-6.1-sol", "Old Sol", true),
            new ModelDto("gpt-6.2-sol", "Sol", false),
            new ModelDto("gpt-6-luna", "Luna", false),
            new ModelDto("gpt-5.6-luna", "Old Luna", false),
        ]);

        Assert.Equal(["gpt-6.3-astra", "gpt-6.2-sol", "gpt-6-luna"], Current(models));
        Assert.Equal("gpt-6.2-sol", Assert.Single(models, m => m.IsDefault).Id);
    }

    [Fact]
    public void Gemini_models_that_Google_replaced_are_not_offered()
    {
        var (models, _) = AdditionalCli.ParseGeminiModelsJson("""
            [
              {"id":"auto","displayName":"Auto","description":"Let Gemini CLI decide the best model for the task: gemini-2.5-pro, gemini-3.5-flash"},
              {"id":"gemini-2.5-pro"},
              {"id":"gemini-3.5-flash"},
              {"id":"gemini-3.1-flash-lite"}
            ]
            """);

        Assert.Equal(["gemini-3.5-flash", "gemini-3.1-flash-lite"], Current(models));
        Assert.Equal("gemini-3.5-flash", Assert.Single(models, m => m.IsDefault).Id);
    }

    [Fact]
    public void A_list_with_only_replaced_models_keeps_its_default()
    {
        var (models, _) = AdditionalCli.ParseGeminiModelsJson("""[{"id":"gemini-2.5-flash"},{"id":"gemini-2.5-pro","isDefault":true}]""");

        Assert.Equal(["gemini-2.5-pro"], Current(models));
    }

    [Fact]
    public void Antigravity_offers_Gemini_models_only()
    {
        var (models, _) = Antigravity.ParseModels(new CommandOutput(0,
            "gemini-4-neon-high\tGemini Neon (High)\ngemini-4-neon-medium\tGemini Neon (Medium)\ngemini-4-carbon-high\tGemini Carbon (High)\n"
            + "claude-opus-5-5-high\tClaude Opus 5.5 (High)\n", "", false));

        Assert.Equal(["gemini-4-neon", "gemini-4-carbon"], Current(models));
        Assert.Equal(["medium", "high"], models[0].Efforts!);
    }

    [Theory]
    [InlineData("2.1.346", "claude-opus-5-5", "claude-sonnet-5-5", "Opus 5.6 and Sonnet 5.6 need Claude Code 2.1.354 or newer. Run `claude update`, then refresh.")]
    [InlineData("2.1.346", "claude-opus-5-6", "claude-sonnet-5-5", "Sonnet 5.6 needs Claude Code 2.1.354 or newer. Run `claude update`, then refresh.")]
    [InlineData("2.1.358", "claude-opus-5-6", "claude-sonnet-5-6", null)]
    [InlineData("2.1.358", "claude-opus-5-5", "claude-sonnet-5-5", null)]
    [InlineData(null, "claude-opus-5-5", "claude-sonnet-5-5", null)]
    public void An_old_Claude_Code_says_which_update_brings_the_newest_models(string? version, string opus, string sonnet, string? expected)
    {
        ModelDto[] models =
        [
            new("opus", "Opus", true, ResolvedId: opus),
            new("sonnet", "Sonnet", false, ResolvedId: sonnet),
        ];

        Assert.Equal(expected, ModelReleases.UpdateNotice(ProviderKind.ClaudeCode, version, models));
        Assert.Null(ModelReleases.UpdateNotice(ProviderKind.Codex, version, models));
    }

    private static IEnumerable<string> Current(IEnumerable<ModelDto> models) => models.Where(m => !m.Older).Select(m => m.Id);
}
