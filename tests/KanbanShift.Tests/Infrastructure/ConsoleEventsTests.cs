using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Redaction;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Tests;

public sealed class ConsoleEventsTests
{
    [Fact]
    public void Shows_events_and_errors_on_one_line_and_leaves_the_rest_to_the_log_file()
    {
        using var output = new StringWriter();
        using var provider = new ConsoleEventsProvider(new SecretRedactor(), TimeProvider.System, output);
        var events = provider.CreateLogger(ConsoleEventsProvider.Category);
        var other = provider.CreateLogger("KanbanShift.Infrastructure.Diagnostics.SlowRequestMiddleware");

        events.LogInformation("{Ticket}: {Step} is running", "SHOP-1", "Implement");
        other.LogInformation("Applied migrations: 1");
        other.LogWarning("Slow request GET /api took 2500 ms");
        other.LogError(new InvalidOperationException("stack"), "The database\r\nis locked");

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Matches(@"^\d\d:\d\d:\d\d  SHOP-1: Implement is running$", lines[0]);
        Assert.Matches(@"^\d\d:\d\d:\d\d  Error: The database is locked$", lines[1]);
    }
}
