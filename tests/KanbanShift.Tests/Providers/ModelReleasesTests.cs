using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Providers.Gemini;

namespace KanbanShift.Tests;

/// <summary>Current defaults, supported earlier models, and new model requirements for official CLIs.</summary>
public class ModelReleasesTests
{
    [Fact]
    public void Claude_and_codex_pickers_follow_the_current_cli_catalogs()
    {
        var claude = ProviderModelCatalog.ParseClaudeModels(JsonNode.Parse("""
            [
              {"value":"default","description":"Use the default model (currently Opus 5.6)"},
              {"value":"opus","displayName":"Opus","description":"Opus 5.6 · For complex work","supportedEffortLevels":["low","medium","high","xhigh","max"]},
              {"value":"fable","displayName":"Fable","description":"Fable 5.2 · For your toughest challenges"},
              {"value":"sonnet","displayName":"Sonnet","description":"Sonnet 5.6 · Most efficient for simpler tasks"},
              {"value":"haiku","displayName":"Haiku","description":"Haiku 5.5 · Fastest for quick answers"}
            ]
            """)!.AsArray());
        Assert.Equal(["claude-opus-5-6", "claude-sonnet-5-6", "claude-fable-5-2", "claude-haiku-5-5"], claude.Select(m => m.ResolvedId));
        Assert.Equal("opus", Assert.Single(claude, m => m.IsDefault).Id);
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], claude[0].Efforts!);

        var codex = ProviderModelCatalog.ParseCodexModels(JsonNode.Parse("""
            [
              {"id":"gpt-6.3-astra","displayName":"GPT-6.3-Astra","isDefault":true},
              {"id":"gpt-6.2-astra","displayName":"GPT-6.2-Astra"},
              {"id":"gpt-6.2-sol","displayName":"GPT-6.2-Sol","supportedReasoningEfforts":[{"reasoningEffort":"high"}]},
              {"id":"gpt-6.1-terra","displayName":"GPT-6.1 Terra"},
              {"id":"gpt-6.1-sol","displayName":"GPT-6.1-Sol"},
              {"id":"gpt-6-astra","displayName":"GPT-6-Astra"},
              {"id":"gpt-6-sol","displayName":"GPT-6-Sol"},
              {"id":"gpt-6-luna","displayName":"GPT-6-Luna"},
              {"id":"gpt-5.6-luna","displayName":"GPT-5.6-Luna"},
              {"id":"hidden","hidden":true}
            ]
            """)!.AsArray().OfType<JsonObject>());
        Assert.Equal(
            ["gpt-6.3-astra", "gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6.1-sol", "gpt-6-astra", "gpt-6-sol", "gpt-6-luna", "gpt-5.6-luna"],
            codex.Select(m => m.Id));
        Assert.Equal("GPT-6.2 Sol (gpt-6.2-sol)", codex[2].DisplayName);
        Assert.Contains("high", codex[2].Efforts!);
    }

    [Fact]
    public void Claude_catalog_keeps_live_choices_and_adds_earlier_models_that_initialize_omits()
    {
        ModelDto[] models =
        [
            new("opus", "Opus 5.6", true, ResolvedId: "claude-opus-5-6"),
            new("sonnet", "Sonnet 5.6", false, ResolvedId: "claude-sonnet-5-6"),
            new("opus-previous", "Opus 5.5", false, ResolvedId: "claude-opus-5-5", Older: true),
        ];

        Assert.Same(models, ModelReleases.WithAdditionalClaudeModels("2.1.346", models));
        var combined = ModelReleases.WithAdditionalClaudeModels("2.1.358", models);
        Assert.Equal(12, combined.Count);
        Assert.Equal("opus", Assert.Single(combined, m => m.IsDefault).Id);
        Assert.Equal("opus-previous", Assert.Single(combined, m => m.ResolvedId == "claude-opus-5-5").Id);
        var opus46 = Assert.Single(combined, m => m.Id == "claude-opus-4-6");
        Assert.True(opus46.Older);
        Assert.Equal(["low", "medium", "high", "max"], opus46.Efforts!);
        Assert.Empty(Assert.Single(combined, m => m.Id == "claude-haiku-4-5-20251001").Efforts!);
    }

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
