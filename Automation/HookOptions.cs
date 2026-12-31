using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Gears.Expressions;
using Gears.Pipelines.Standard;

namespace Gears.Automation;

/// <summary>
/// What a Web hook trigger's options say, read from their text: who may call (websites, addresses,
/// not bots), the headers its answer has, and which calls bring files.
/// </summary>
internal static partial class HookOptions
{
    /// <summary>
    /// Headers a hook doesn't set: the server's own (how the answer is sent), those Allowed origins
    /// sets, and those that would change the Studio for whoever is signed in, as hooks answer on its address.
    /// </summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Content-Encoding", "Content-Length", "Date", "Host", "Keep-Alive", "Proxy-Authenticate", "Server", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Alt-Svc", "Clear-Site-Data", "Content-Security-Policy", "Content-Security-Policy-Report-Only", "NEL", "Report-To", "Reporting-Endpoints",
        "Service-Worker-Allowed", "Set-Cookie", "Strict-Transport-Security", "X-Content-Type-Options"
    };

    /// <summary>What's wrong with a trigger's options, each by its setting's JSON name.</summary>
    public static IEnumerable<(string Setting, string Problem)> Problems(WebHookSettings settings)
    {
        if (settings.Check == HookCheck.None)
            yield return ("check", "It has no authentication, so anyone who has its address can run this workflow. It runs as the service, not as a user, so it can reach every file and record in the environment. Choose a Secret, a Signature or an API key.");
        if (settings.Check is HookCheck.Secret or HookCheck.Signature && string.IsNullOrWhiteSpace(settings.Secret))
            yield return ("secret", "Its Authentication needs a secret from the Vault: without one, every call is refused.");
        foreach (var origin in Items(settings.AllowedOrigins).Where(o => !IsOrigin(o)))
            yield return ("allowedOrigins", $"{origin} isn't a website's origin: write https://shop.example.com, with no path.");
        foreach (var range in Items(settings.AllowedIps).Where(r => Range(r) is null))
            yield return ("allowedIps", $"{range} isn't an address or a range of them (203.0.113.7, 10.0.0.0/8), so it allows no one.");
        foreach (var name in settings.ResponseHeaders.Select(h => h.Name.Trim()).Where(n => n.Length > 0))
            if (!HeaderName().IsMatch(name))
                yield return ("responseHeaders", $"{name} isn't a header's name.");
            else if (IsReserved(name))
                yield return ("responseHeaders", name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)
                    ? $"{name} comes from Allowed origins, so it's left out." : $"{name} is the server's to set, so it's left out.");
    }

    /// <summary>The parts of a comma-separated list.</summary>
    private static string[] Items(string? list)
        => (list ?? "").Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // ---- Origins ----

    private static bool IsOrigin(string text)
        => text is "*" or "null" || Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.PathAndQuery is "/" or "" && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0;

    /// <summary>The <c>Access-Control-Allow-Origin</c> for a page of <paramref name="origin"/>; null when it isn't one of those allowed.</summary>
    public static string? AllowOrigin(WebHookSettings settings, string origin)
    {
        var allowed = Items(settings.AllowedOrigins);
        return allowed.Contains("*") ? "*"
            : allowed.Any(a => string.Equals(a.TrimEnd('/'), origin, StringComparison.OrdinalIgnoreCase)) ? origin : null;
    }

    // ---- Addresses ----

    /// <summary>Whether <paramref name="address"/> may call: it's in the list, or there's none. A caller whose address isn't known isn't in one.</summary>
    public static bool AllowsAddress(WebHookSettings settings, IPAddress? address)
    {
        var allowed = Items(settings.AllowedIps);
        return allowed.Length == 0 || address is not null && allowed.Select(Range).Any(r => r is { } range && In(Plain(address), range.Address, range.Bits));
    }

    private static (IPAddress Address, int Bits)? Range(string text)
    {
        var slash = text.IndexOf('/');
        // An IPv4 address of fewer than four parts reads as something else (10.1 is 10.0.0.1).
        var written = (slash < 0 ? text : text[..slash]).Trim();
        if (!IPAddress.TryParse(written, out var parsed) || !written.Contains(':') && written.Count(c => c == '.') != 3)
            return null;
        var address = Plain(parsed);
        var most = address.GetAddressBytes().Length * 8;
        if (slash < 0)
            return (address, most);
        return int.TryParse(text[(slash + 1)..].Trim(), System.Globalization.NumberStyles.None, null, out var bits) && bits <= most ? (address, bits) : null;
    }

    /// <summary>An IPv4 address as itself when it came as IPv6 (<c>::ffff:10.0.0.5</c>).</summary>
    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool In(IPAddress address, IPAddress network, int bits)
    {
        var (a, n) = (address.GetAddressBytes(), network.GetAddressBytes());
        if (a.Length != n.Length)
            return false;
        var whole = bits / 8;
        if (!a.AsSpan(0, whole).SequenceEqual(n.AsSpan(0, whole)))
            return false;
        var rest = bits % 8;
        return rest == 0 || (a[whole] ^ n[whole]) >> (8 - rest) == 0;
    }

    // ---- Bots ----

    /// <summary>Whether the caller says it's a crawler or a link preview. Not other systems' web hooks (GitHub-Hookshot, Stripe), nor Cubot's phones.</summary>
    public static bool IsBot(string? userAgent) => userAgent is not null && Bot().IsMatch(userAgent);

    [GeneratedRegex(@"(?<!cu)bot\b|(?<!cu)bot[/_-]|crawler|crawling|spider|slurp|archiver|facebookexternalhit|facebookcatalog|whatsapp|skypeuripreview|embedly|bingpreview|link ?preview|mediapartners-google|google-read-aloud|headlesschrome|lighthouse",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bot();

    // ---- Response headers ----

    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")]
    private static partial Regex HeaderName();

    private static bool IsReserved(string name) => Reserved.Contains(name) || name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase);

    /// <summary>The headers the trigger adds, worked out on the call. One that can't be sent is left out, and <paramref name="skipped"/> told.</summary>
    public static Dictionary<string, string> Headers(WebHookSettings settings, Func<string, object?> names, Action<string> skipped)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in settings.ResponseHeaders)
        {
            var name = header.Name.Trim();
            if (name.Length == 0)
                continue;
            if (!HeaderName().IsMatch(name) || IsReserved(name))
            {
                skipped($"{name} can't be set.");
                continue;
            }
            try
            {
                var value = ValuePaths.Text(header.Value, names).Trim();
                // A line break would start another header; HTTP's are ASCII.
                if (value.All(c => c is >= ' ' and <= '~' or '\t'))
                    headers[name] = value;
                else
                    skipped($"{name}'s value has a character a header can't have.");
            }
            catch (ExpressionException e)
            {
                skipped($"{name} doesn't read: {e.Message}");
            }
        }
        return headers;
    }

    // ---- What a call brings ----

    /// <summary>Whether a body of <paramref name="contentType"/> is a file, or a form that may hold some: not text, JSON, XML or a plain form.</summary>
    public static bool IsBinary(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var type) || type.MediaType?.ToLowerInvariant() is not { } media)
            return false;
        return !(media.StartsWith("text/", StringComparison.Ordinal) || media.EndsWith("+json", StringComparison.Ordinal) || media.EndsWith("+xml", StringComparison.Ordinal)
            && media != "image/svg+xml"
            || media is "application/json" or "application/xml" or "application/x-www-form-urlencoded" or "application/javascript" or "application/x-ndjson" or "application/graphql"
                or "application/yaml" or "application/x-yaml");
    }
}
