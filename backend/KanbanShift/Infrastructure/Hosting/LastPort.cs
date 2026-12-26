using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace KanbanShift.Infrastructure.Hosting;

/// <summary>
/// Terminal agents that went on while the app was closed still call its old address, for their MCP tools and hooks (D41). So the app takes the
/// same port again while the terminal daemon runs.
/// </summary>
internal static class LastPort
{
    /// <returns>0 when the system has to choose a free one.</returns>
    public static int Choose(AppPaths paths, int preferred)
    {
        if (File.Exists(Path.Combine(paths.Runtime, "terminals", "daemon.json")) && Read(paths) is { } last && IsFree(last))
        {
            return last;
        }

        return IsFree(preferred) ? preferred : 0;
    }

    public static void Save(AppPaths paths, int port)
    {
        try
        {
            File.WriteAllText(FileOf(paths), port.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start then uses the usual port.
        }
    }

    private static string FileOf(AppPaths paths) => Path.Combine(paths.Runtime, "port");

    private static int? Read(AppPaths paths)
    {
        try
        {
            return int.TryParse(File.ReadAllText(FileOf(paths)), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsFree(int port)
    {
        if (port is <= 0 or > 65535)
        {
            return false;
        }

        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
