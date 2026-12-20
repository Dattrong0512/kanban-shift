using System.Text;
using KanbanShift.Modules.Terminals;

namespace KanbanShift.Tests;

public sealed class TerminalModeTrackerTests
{
    [Fact]
    public void Mode_controls_survive_every_byte_split_and_only_latest_settings_are_replayed()
    {
        var modes = new[] { 1, 6, 7, 12, 25, 47, 1000, 1002, 1003, 1004, 1005, 1006, 1015, 1047, 1049, 2004 };
        var controls = "\x1b[?" + string.Join(';', modes) + "h";
        const string suffix = "\x1b[?25l\x1b=\x1b[3;9r\x1b[>1u\x1b[>4;2m";
        var stream = Encoding.ASCII.GetBytes("\x1b>\x1b[2;5r\x1b[>0u\x1b[>4m" + controls + "text" + suffix);
        var expected = string.Concat(modes.Where(m => m != 25).Select(m => $"\x1b[?{m}h")) + suffix;
        for (var cut = 0; cut <= stream.Length; cut++)
        {
            var tracker = new TerminalModeTracker();
            tracker.Consume(stream.AsSpan(0, cut));
            tracker.Consume(stream.AsSpan(cut));
            Assert.Equal(expected, tracker.Prefix());
        }
    }

    [Fact]
    public void Truncated_snapshot_contains_modes_at_replay_boundary_and_keeps_byte_offsets()
    {
        const string enabled = "\x1b[?2004h";
        var ring = new ScrollbackRingBuffer(2 * 1024 * 1024);
        ring.Append(Encoding.ASCII.GetBytes(enabled));
        ring.Append(new byte[1024 * 1024]);
        ring.Append("\nlast line\x1b[?2004l"u8);
        Assert.Null(ring.ReadSince(null).ModePrefix);
        var tail = ring.ReadSince(null, 512 * 1024);
        Assert.True(tail.Truncated);
        Assert.Equal(enabled, tail.ModePrefix);
        Assert.Equal("last line\x1b[?2004l", tail.Text);
        Assert.Equal(tail.EndOffset - tail.StartOffset, tail.Text.Length);
        Assert.Null(ring.ReadSince(tail.EndOffset).ModePrefix);
        ring.Append("\nnext"u8);
        Assert.Equal("\x1b[?2004l", ring.ReadSince(null, 4).ModePrefix);
    }

    [Fact]
    public void Wrapped_ring_preserves_split_controls_without_replaying_unrelated_payloads()
    {
        var ring = new ScrollbackRingBuffer(7);
        ring.Append("private output\x1b[?2004h"u8);
        ring.Append("abc"u8);
        var tail = ring.ReadSince(null);
        Assert.Equal("\x1b[?2004habc", tail.ModePrefix + tail.Text);
        foreach (var value in "\x1b[?2004l\x1b[?25h\x1b[?2004h"u8)
        {
            ring.Append([value]);
        }

        ring.Append("1234567"u8);
        Assert.Equal("\x1b[?25h\x1b[?2004h", ring.ReadSince(null).ModePrefix);
        ring.Append("\u001bc\x1b[6n1234567"u8);
        Assert.Equal(string.Empty, ring.ReadSince(null).ModePrefix);
    }
}
