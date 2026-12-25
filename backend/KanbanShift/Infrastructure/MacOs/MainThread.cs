using System.Collections.Concurrent;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>macOS allows its menu bar only on the first thread of a process, so the program itself goes on in the thread pool.</summary>
internal static class MainThread
{
    private static readonly BlockingCollection<Action> Work = [];
    private static Task<int>? _program;

    /// <summary>Runs the program and, when it asks for it, the menu bar.</summary>
    public static int Run(Func<Task<int>> program)
    {
        _program = program();
        _ = _program.ContinueWith(static _ => Work.CompleteAdding(), TaskScheduler.Default);
        foreach (var work in Work.GetConsumingEnumerable())
        {
            work();
        }

        return _program.GetAwaiter().GetResult();
    }

    /// <summary>For the event loop of AppKit, which never returns. The process then ends with the exit code of the program.</summary>
    public static void RunUntilExit(Action loop)
    {
        Work.Add(() =>
        {
            _ = _program!.ContinueWith(static finished =>
            {
                if (finished.IsFaulted)
                {
                    Console.Error.WriteLine(finished.Exception.GetBaseException());
                }

                Environment.Exit(finished.IsCompletedSuccessfully ? finished.Result : 1);
            }, TaskScheduler.Default);
            loop();
        });
    }
}
