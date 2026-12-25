using KanbanShift.Infrastructure;

namespace KanbanShift.Cli;

/// <summary>Where everything is. Shown only after an install or a new version.</summary>
internal static class StartSummary
{
    public static void Write(AppPaths paths, bool firstStart, string? shortcut)
    {
        if (!firstStart && shortcut is null)
        {
            return;
        }

        Console.WriteLine($"  Main folder:  {paths.Root}");
        Console.WriteLine($"  Program:      {Environment.ProcessPath}");
        if (shortcut is not null)
        {
            Console.WriteLine($"  {(OperatingSystem.IsMacOS() ? "App:         " : "Desktop icon:")} {shortcut}");
        }
    }
}
