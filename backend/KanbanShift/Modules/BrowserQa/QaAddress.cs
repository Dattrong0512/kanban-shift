using System.Net;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>The one address a run may open: a loopback URL. Everything else is refused before the browser sees it.</summary>
internal static class QaAddress
{
    /// <summary>http(s)://localhost, 127.x.x.x or [::1], without user info.</summary>
    public static bool TryParse(string? text, out Uri url)
    {
        url = null!;
        if (!Uri.TryCreate((text ?? "").Trim(), UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https")
            || parsed.UserInfo.Length > 0
            || parsed.Fragment.Length > 0
            || !IsLoopback(parsed))
        {
            return false;
        }

        url = parsed;
        return true;
    }

    /// <summary>A page of the app from a path such as /orders?open=1. The result always has the origin of <paramref name="app"/>.</summary>
    public static bool TryResolve(Uri app, string? path, out Uri url)
    {
        url = null!;
        if (string.IsNullOrEmpty(path)
            || path.Length > 2000
            || path[0] != '/'
            || path.StartsWith("//", StringComparison.Ordinal)
            || path.Any(c => c == '\\' || char.IsControl(c)))
        {
            return false;
        }

        if (!Uri.TryCreate(app, path, out var resolved) || Origin(resolved) != Origin(app))
        {
            return false;
        }

        url = resolved;
        return true;
    }

    public static string Origin(Uri url) => url.GetLeftPart(UriPartial.Authority);

    private static bool IsLoopback(Uri url) =>
        url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(url.DnsSafeHost, out var address) && IPAddress.IsLoopback(address));
}
