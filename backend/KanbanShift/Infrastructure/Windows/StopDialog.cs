using System.Runtime.InteropServices;
using KanbanShift.Infrastructure.MacOs;

namespace KanbanShift.Infrastructure.Windows;

internal enum StopChoice
{
    Cancel,
    KeepTerminals,
    StopAll,
}

/// <summary>What happens with the terminal agents when the user stops KanbanShift. It needs version 6 of the common controls, see app.manifest.</summary>
internal static partial class StopDialog
{
    private const string Keep = "Keep terminal agents";
    private const string All = "Stop all";
    private const int KeepId = 101;
    private const int AllId = 102;
    private const int CancelButton = 8;
    private const int AllowCancel = 0x8;
    private const int SetForeground = 0x10000;

    public static StopChoice Ask(int terminals, IReadOnlyList<string> busy)
    {
        var (question, text) = Texts(terminals, busy);
        if (OperatingSystem.IsMacOS())
        {
            return AppleScript.Choose($"{question}\n\n{text}", Keep, All) switch
            {
                Keep => StopChoice.KeepTerminals,
                All => StopChoice.StopAll,
                _ => StopChoice.Cancel,
            };
        }

        return Show(question, text) switch
        {
            KeepId => StopChoice.KeepTerminals,
            AllId => StopChoice.StopAll,
            _ => StopChoice.Cancel,
        };
    }

    internal static (string Question, string Text) Texts(int terminals, IReadOnlyList<string> busy)
    {
        var question = terminals == 1 ? "1 terminal agent is running." : $"{terminals} terminal agents are running.";
        var text = "Keep them, and they go on without KanbanShift. You find them again at the next start.";
        if (busy.Count > 0)
        {
            text += $"\n\nThis stops in both cases:\n{string.Join('\n', busy.Take(8))}{(busy.Count > 8 ? "\n…" : "")}";
        }

        return (question, text);
    }

    private static unsafe int Show(string question, string text)
    {
        fixed (char* title = "KanbanShift", main = question, content = text, keep = Keep, all = All)
        {
            var buttons = stackalloc Button[2];
            buttons[0] = new Button
            {
                Id = KeepId,
                Text = keep,
            };
            buttons[1] = new Button
            {
                Id = AllId,
                Text = all,
            };
            var config = new Config
            {
                Size = (uint)sizeof(Config),
                Flags = AllowCancel | SetForeground,
                CommonButtons = CancelButton,
                Title = title,
                MainInstruction = main,
                Content = content,
                ButtonCount = 2,
                Buttons = buttons,
                DefaultButton = KeepId,
            };
            Marshal.ThrowExceptionForHR(TaskDialogIndirect(&config, out var pressed, 0, 0));
            return pressed;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private unsafe struct Button
    {
        public int Id;
        public char* Text;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private unsafe struct Config
    {
        public uint Size;
        public nint Parent;
        public nint Instance;
        public int Flags;
        public int CommonButtons;
        public char* Title;
        public nint MainIcon;
        public char* MainInstruction;
        public char* Content;
        public uint ButtonCount;
        public Button* Buttons;
        public int DefaultButton;
        public uint RadioButtonCount;
        public nint RadioButtons;
        public int DefaultRadioButton;
        public char* VerificationText;
        public char* ExpandedInformation;
        public char* ExpandedControlText;
        public char* CollapsedControlText;
        public nint FooterIcon;
        public char* Footer;
        public nint Callback;
        public nint CallbackData;
        public uint Width;
    }

    [LibraryImport("comctl32.dll")]
    private static unsafe partial int TaskDialogIndirect(Config* config, out int button, nint radioButton, nint verification);
}
