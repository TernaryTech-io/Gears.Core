using System.Text;
using MimeKit;

namespace Gears.Automation;

/// <summary>A part of what a call brings: a form's field, or a file.</summary>
/// <param name="Name">Its field's name; null for a body that is the file.</param>
/// <param name="Text">A field's text; null for a file.</param>
/// <param name="FileName">A file's name, with an extension when its type has one.</param>
/// <param name="Type">A file's MIME type, when it says; null to take it from the name.</param>
/// <param name="Content">A file's content; null for a field.</param>
internal sealed record HookPart(string? Name, string? Text, string? FileName, string? Type, byte[]? Content);

/// <summary>Reads the files a web hook's call brings: its body, or a form's (<c>multipart/form-data</c>).</summary>
internal static class HookForm
{
    /// <summary>What the body holds; null when it says it's a form and doesn't read as one. Empty files are left out.</summary>
    /// <param name="contentType">The call's.</param>
    /// <param name="disposition">Its <c>Content-Disposition</c>, which may name the file.</param>
    /// <param name="path">The web hook's path, to name a file that has none.</param>
    /// <param name="content">The body.</param>
    public static List<HookPart>? Read(string contentType, string? disposition, string path, byte[] content)
    {
        if (!ContentType.TryParse(contentType, out var type))
            return null;
        if (!type.IsMimeType("multipart", "*"))
        {
            var named = disposition is not null && ContentDisposition.TryParse(disposition, out var d) ? d.FileName : null;
            return [new HookPart(null, null, NameOf(named, path, type.MimeType), type.MimeType, content)];
        }
        if (string.IsNullOrEmpty(type.Boundary))
            return null;
        if (Split(content, type.Boundary) is not { } split)
            return null;
        List<HookPart> parts = [];
        foreach (var (headers, held) in split)
        {
            var given = headers.TryGetValue("Content-Disposition", out var written) && ContentDisposition.TryParse(written, out var parsed) ? parsed : null;
            var name = given?.Parameters["name"];
            // A form's field has no file name; without a name it isn't a field either.
            if (given?.FileName is null && name is not null)
            {
                parts.Add(new HookPart(name, Encoding.UTF8.GetString(held), null, null, null));
                continue;
            }
            if (held.Length == 0)
                continue;
            var media = headers.TryGetValue("Content-Type", out var said) && ContentType.TryParse(said, out var of) ? of.MimeType : null;
            parts.Add(new HookPart(name, null, NameOf(given?.FileName, path, media), media, held));
        }
        return parts;
    }

    /// <summary>
    /// A multipart body's parts, each content as it was sent (a mail parser would read a mail that's
    /// a file as parts of its own). Null when it isn't one, or is cut short.
    /// </summary>
    private static List<(Dictionary<string, string> Headers, byte[] Content)>? Split(byte[] body, string boundary)
    {
        var next = Encoding.UTF8.GetBytes($"\r\n--{boundary}");
        // The first may start the body; the others follow a line break, which isn't the content's.
        var all = body.AsSpan();
        var at = all.StartsWith(next.AsSpan(2)) ? next.Length - 2 : all.IndexOf(next) is >= 0 and var first ? first + next.Length : -1;
        if (at < 0)
            return null;
        List<(Dictionary<string, string>, byte[])> parts = [];
        while (!all[at..].StartsWith("--"u8))
        {
            while (at < all.Length && all[at] is (byte)' ' or (byte)'\t')
                at++;
            if (!all[at..].StartsWith("\r\n"u8))
                return null;
            // From the line break, so a part with nothing in it is found too.
            var rest = all[at..];
            var end = rest.IndexOf(next);
            if (end < 0)
                return null;
            var part = rest[..end];
            var blank = part.IndexOf("\r\n\r\n"u8);
            if (blank < 0)
                return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in Encoding.UTF8.GetString(part[..blank]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                if (line.IndexOf(':') is > 0 and var colon)
                    headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            parts.Add((headers, part[(blank + 4)..].ToArray()));
            at += end + next.Length;
        }
        return parts;
    }

    /// <summary>A file's name with no folders, or anything a file system refuses, in it; made from the path and the time when it has none.</summary>
    private static string NameOf(string? given, string path, string? type)
    {
        var name = (given ?? "").Replace('\\', '/');
        name = new string([.. name[(name.LastIndexOf('/') + 1)..].Where(c => !char.IsControl(c)).Select(c => "<>:\"|?*".Contains(c) ? '_' : c)]).Trim().TrimEnd('.');
        if (name.Length > 200)
            name = Path.GetFileNameWithoutExtension(name)[..(200 - Math.Min(20, Path.GetExtension(name).Length))] + (Path.GetExtension(name) is { Length: <= 20 } e ? e : "");
        if (name.Length > 0)
            return name;
        var extension = type is not null && MimeKit.MimeTypes.TryGetExtension(type, out var known) ? known : ".bin";
        return $"{path.Split('/')[^1]}-{DateTime.UtcNow:yyyyMMdd-HHmmss}{extension}";
    }
}
