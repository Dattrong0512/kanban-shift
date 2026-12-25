namespace KanbanShift.Infrastructure.MacOs;

internal static class Trash
{
    /// <summary>Moves a file to the Trash of its disk. False when it stays, for example on a disk without a Trash.</summary>
    public static bool TryMove(string file)
    {
        var pool = ObjectiveC.PushPool();
        try
        {
            var url = ObjectiveC.Call(ObjectiveC.Class("NSURL"), "fileURLWithPath:", ObjectiveC.Text(file));
            var manager = ObjectiveC.Call(ObjectiveC.Class("NSFileManager"), "defaultManager");
            return ObjectiveC.IsTrue(ObjectiveC.Call(manager, "trashItemAtURL:resultingItemURL:error:", url, 0, 0));
        }
        finally
        {
            ObjectiveC.PopPool(pool);
        }
    }
}
