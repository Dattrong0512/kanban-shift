using System.Text;
using System.Text.RegularExpressions;

namespace KanbanShift.Modules.Git;

internal sealed record ValidatedImage(
    string FileName,
    string Alt,
    string Extension,
    string ContentType,
    byte[] Data);

internal sealed record UploadedImage(
    string FileName,
    string Alt,
    string Url,
    string Markdown);

internal static partial class PullRequestImages
{
    internal const int MaxImages = 10;
    internal const long MaxImageBytes = 10 * 1024 * 1024;
    internal const string AssetBranch = "kanbanshift-assets";

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Gif87a = [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'7', (byte)'a'];
    private static readonly byte[] Gif89a = [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a'];
    private static readonly byte[] RiffSignature = [(byte)'R', (byte)'I', (byte)'F', (byte)'F'];
    private static readonly byte[] WebpSignature = [(byte)'W', (byte)'E', (byte)'B', (byte)'P'];

    internal static bool TryDetectType(ReadOnlySpan<byte> data, out string extension, out string contentType)
    {
        if (data.Length >= PngSignature.Length && data[..PngSignature.Length].SequenceEqual(PngSignature))
        {
            extension = ".png";
            contentType = "image/png";
            return true;
        }

        if (data.Length >= JpegSignature.Length && data[..JpegSignature.Length].SequenceEqual(JpegSignature))
        {
            extension = ".jpg";
            contentType = "image/jpeg";
            return true;
        }

        if (data.Length >= Gif89a.Length && (data[..Gif87a.Length].SequenceEqual(Gif87a) || data[..Gif89a.Length].SequenceEqual(Gif89a)))
        {
            extension = ".gif";
            contentType = "image/gif";
            return true;
        }

        if (data.Length >= 12 && data[..4].SequenceEqual(RiffSignature) && data.Slice(8, 4).SequenceEqual(WebpSignature))
        {
            extension = ".webp";
            contentType = "image/webp";
            return true;
        }

        extension = "";
        contentType = "";
        return false;
    }

    internal static ValidatedImage Validate(byte[] data, string? fileName, string? alt)
    {
        if (data.Length == 0)
        {
            throw new GitOperationException("invalid_image", "Image file is empty.");
        }

        if (data.Length > MaxImageBytes)
        {
            throw new GitOperationException("image_too_large", "Images must be 10 MB or smaller.");
        }

        if (!TryDetectType(data, out var extension, out var contentType))
        {
            throw new GitOperationException("invalid_image", "Only PNG, JPEG, GIF and WebP images are supported.");
        }

        var safeBase = SanitizeFileName(fileName);
        var cleanAlt = SanitizeAlt(string.IsNullOrWhiteSpace(alt) ? safeBase : alt);
        return new ValidatedImage(safeBase + extension, cleanAlt, extension, contentType, data);
    }

    internal static void ValidateCount(int count)
    {
        if (count > MaxImages)
        {
            throw new GitOperationException("too_many_images", $"Attach at most {MaxImages} images per pull request.");
        }
    }

    internal static byte[] DecodeBase64(string base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            throw new GitOperationException("invalid_image", "Image data is missing.");
        }

        var trimmed = base64.Trim();
        var comma = trimmed.IndexOf(',', StringComparison.Ordinal);
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
        {
            trimmed = trimmed[(comma + 1)..];
        }

        if (trimmed.Length > (MaxImageBytes * 4 / 3) + 64)
        {
            throw new GitOperationException("image_too_large", "Images must be 10 MB or smaller.");
        }

        try
        {
            return Convert.FromBase64String(trimmed);
        }
        catch (FormatException)
        {
            throw new GitOperationException("invalid_image", "Image data is not valid base64.");
        }
    }

    internal static string SanitizeFileName(string? fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName ?? "");
        var clean = UnsafeFileChars().Replace(stem.Trim(), "-").Trim('-', '.');
        if (clean.Length == 0)
        {
            return "image";
        }

        return clean.Length > 48 ? clean[..48] : clean;
    }

    internal static string SanitizeAlt(string? alt)
    {
        if (string.IsNullOrWhiteSpace(alt))
        {
            return "Screenshot";
        }

        var sb = new StringBuilder(alt.Length);
        foreach (var ch in alt.Trim())
        {
            if (char.IsControl(ch))
            {
                sb.Append(' ');
            }
            else if (ch is '[' or ']')
            {
                sb.Append('\\');
                sb.Append(ch);
            }
            else
            {
                sb.Append(ch);
            }
        }

        var collapsed = CollapseSpaces().Replace(sb.ToString(), " ").Trim();
        if (collapsed.Length == 0)
        {
            return "Screenshot";
        }

        return collapsed.Length > 200 ? collapsed[..200] : collapsed;
    }

    internal static string AppendMarkdown(string body, IReadOnlyList<UploadedImage> uploaded)
    {
        if (uploaded.Count == 0)
        {
            return body;
        }

        var lines = uploaded.Select(u => u.Markdown);
        var section = string.Join("\n\n", lines);
        if (string.IsNullOrWhiteSpace(body))
        {
            return section;
        }

        return body.TrimEnd() + "\n\n" + section;
    }

    [GeneratedRegex(@"[^A-Za-z0-9_-]+")]
    private static partial Regex UnsafeFileChars();

    [GeneratedRegex(@"\s+")]
    private static partial Regex CollapseSpaces();
}
