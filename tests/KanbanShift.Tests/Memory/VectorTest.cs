using KanbanShift.Modules.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class VectorTest
{
    [Fact]
    public void Sqlite_vec_is_verified_per_connection_and_sql_loading_is_disabled()
    {
        using var dir = new TempDir();
        using var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        MemoryVectors.LoadExtension(c, dir.Path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT vec_version()";
        Assert.Contains("0.1.9", (string?)cmd.ExecuteScalar(), StringComparison.Ordinal);
        cmd.CommandText = "SELECT load_extension('vec0')";
        var ex = Assert.Throws<SqliteException>(() => cmd.ExecuteScalar());
        Assert.Contains("not authorized", ex.Message, StringComparison.OrdinalIgnoreCase);
        using var invalid = new TempDir();
        File.WriteAllText(Path.Combine(invalid.Path, "vec0.dll"), "invalid");
        Assert.Throws<InvalidDataException>(() => MemoryVectors.LoadExtension(c, invalid.Path));
    }

    [Fact]
    public void Rank_fusion_combines_both_lists_without_duplicate_entries()
    {
        var a = new MemoryItem { Id = "a" };
        var b = new MemoryItem { Id = "b" };
        var c = new MemoryItem { Id = "c" };
        Assert.Equal([b, a, c], MemoryStore.Fuse([a, b], [c, b]));
    }

    [Fact]
    public async Task Local_embedding_matches_reference_tokens_and_recalls_a_verified_fact()
    {
        var folder = Environment.GetEnvironmentVariable("KANBANSHIFT_POTION_TEST");
        if (string.IsNullOrWhiteSpace(folder))
        {
            Assert.Skip("Opt in with the path to the pinned model and tokenizer.");
        }

        var model = new PotionModel(folder);
        Assert.Equal([24897, 11818], model.Tokenize(VietnameseSamples.SignIn));
        Assert.Equal([260517, 651, 29858], model.Tokenize(VietnameseSamples.SignInFolded));
        Assert.Equal([35731, 5828, 15421, 11818, 548, 1006, 8454, 4, 3], model.Tokenize(VietnameseSamples.SyncUserSignInSentence));
        Assert.Equal([250241, 246, 73653, 4, 3, 61634], model.Tokenize("src/login.ts"));
        Assert.InRange(model.Embed("Login").Sum(x => x * x), 0.999, 1.001);
        await using var host = await HostFixture.StartAsync();
        var services = host.App.Services;
        var paths = services.GetRequiredService<KanbanShift.Infrastructure.AppPaths>();
        var destination = Directory.CreateDirectory(Path.Combine(paths.Models, PotionModel.Revision));
        foreach (var file in new[] { "tokenizer.json", "model.safetensors" })
        {
            File.Copy(Path.Combine(folder, file), Path.Combine(destination.FullName, file));
        }

        var vectors = services.GetRequiredService<MemoryVectors>();
        await vectors.ConfigureAsync("p", new VectorRequest("local", null, null, null), default);
        var memory = services.GetRequiredService<MemoryStore>();
        await memory.ChangeAsync("p", new MemoryChange("add", null, 0, VietnameseSamples.SignInWithEmail, null), default);
        var item = Assert.Single(await memory.ListAsync("p", null, false, default));
        await memory.ChangeAsync("p", new MemoryChange("verify", item.Id, 1, null, null), default);
        Assert.Single(await vectors.FindAsync("p", "Sign in with email", default));
        Assert.Empty(await vectors.FindAsync("other", "Sign in with email", default));
        await memory.ChangeAsync("p", new MemoryChange("add", null, 0, "Sign in with email", null), default);
        var other = (await memory.ListAsync("p", null, false, default)).Single(i => i.Id != item.Id);
        Assert.Empty(await memory.RelatedAsync("p", other.Id, 1, default));
        await memory.ChangeAsync("p", new MemoryChange("verify", other.Id, 1, null, null), default);
        Assert.Equal(item.Id, Assert.Single(await memory.RelatedAsync("p", other.Id, 2, default)).Id);
        Assert.Empty(await memory.RelatedAsync("other", other.Id, 2, default));
        Assert.Empty(await memory.RelatedAsync("p", other.Id, 1, default));
        Assert.All(await memory.ListAsync("p", null, false, default), entry => Assert.Equal("verified", entry.State));
    }
}
