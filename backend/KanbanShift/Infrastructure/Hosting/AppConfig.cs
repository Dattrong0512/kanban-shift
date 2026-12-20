using System.Text.Json;

namespace KanbanShift.Infrastructure.Hosting;

/// <summary>%LOCALAPPDATA%\KanbanShift\config.json (non-secret settings only).</summary>
public sealed record AppConfig(int PreferredPort = AppConfig.DefaultPort)
{
    public const int DefaultPort = 7420;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static AppConfig Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Options) ?? new AppConfig()
                : new AppConfig();
        }
        catch (JsonException)
        {
            return new AppConfig();
        }
    }
}
