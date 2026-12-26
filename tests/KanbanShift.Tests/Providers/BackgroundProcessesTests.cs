using KanbanShift.Modules.Providers.Agents;

namespace KanbanShift.Tests;

public sealed class BackgroundProcessesTests
{
    private int _running = 1;

    [Fact]
    public void A_cli_that_is_still_starting_does_not_look_busy_later()
    {
        var background = new BackgroundProcesses(() => _running);
        Assert.False(background.Any());

        // The shim runs first. The CLI and its console come a moment later.
        _running = 3;
        background.Answered();

        Assert.False(background.Any());
    }

    [Fact]
    public void A_command_that_a_tool_left_behind_counts_until_it_ends()
    {
        var background = new BackgroundProcesses(() => _running);
        _running = 3;
        background.Answered();

        _running = 4;
        background.ToolStarts();
        background.Answered();
        Assert.True(background.Any());

        _running = 3;
        Assert.False(background.Any());
    }

    [Fact]
    public void A_helper_of_the_cli_that_starts_after_its_first_answer_is_no_command()
    {
        var background = new BackgroundProcesses(() => _running);
        background.Answered();

        _running = 2;
        background.Answered();
        background.ToolStarts();

        Assert.False(background.Any());
    }
}
