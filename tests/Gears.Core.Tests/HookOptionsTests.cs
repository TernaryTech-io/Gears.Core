using System.Net;
using System.Text;
using Gears.Automation;
using Gears.Hosting;
using Gears.Pipelines;
using Gears.Pipelines.Standard;

namespace Gears.Core.Tests;

/// <summary>
/// Workflow-Builder-Plan phase 4: a Web hook trigger's options. Who may call (websites, addresses,
/// not bots), the headers it answers with, the files a call brings, and how the Studio's form shows them.
/// </summary>
public class HookOptionsTests
{
    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7", true)]
    [InlineData("203.0.113.7", "203.0.113.8", false)]
    [InlineData("198.51.100.1, 10.0.0.0/8", "10.200.3.4", true)]
    [InlineData("10.0.0.0/8", "11.0.0.1", false)]
    [InlineData("192.168.4.0/22", "192.168.7.255", true)]
    [InlineData("192.168.4.0/22", "192.168.8.0", false)]
    [InlineData("0.0.0.0/0", "8.8.8.8", true)]
    // An IPv4 caller seen as IPv6, and IPv6 itself.
    [InlineData("10.0.0.0/8", "::ffff:10.0.0.5", true)]
    [InlineData("::ffff:10.0.0.5", "10.0.0.5", true)]
    [InlineData("2001:db8::/32", "2001:db8:1::9", true)]
    [InlineData("2001:db8::/32", "2001:db9::1", false)]
    [InlineData("0.0.0.0/0", "::1", false)]
    // What isn't an address allows no one, rather than everyone.
    [InlineData("office", "203.0.113.7", false)]
    [InlineData("10.0.0.0/33", "10.0.0.1", false)]
    [InlineData("10.1", "10.0.0.1", false)]
    [InlineData(" , ", "203.0.113.7", true)]
    [InlineData(null, "203.0.113.7", true)]
    public void The_ip_allow_list_takes_addresses_and_ranges(string? list, string caller, bool allowed)
        => Assert.Equal(allowed, HookOptions.AllowsAddress(new WebHookSettings { AllowedIps = list }, IPAddress.Parse(caller)));

    [Fact]
    public void A_caller_whose_address_isnt_known_isnt_in_a_list()
    {
        Assert.False(HookOptions.AllowsAddress(new WebHookSettings { AllowedIps = "0.0.0.0/0" }, null));
        Assert.True(HookOptions.AllowsAddress(new WebHookSettings(), null));
    }

    [Theory]
    [InlineData("https://shop.example.com", "https://shop.example.com", "https://shop.example.com")]
    [InlineData("https://a.example.com, HTTPS://Shop.example.com/", "https://shop.example.com", "https://shop.example.com")]
    [InlineData("https://shop.example.com", "https://shop.example.com.evil.com", null)]
    [InlineData("https://shop.example.com", "http://shop.example.com", null)]
    [InlineData("https://shop.example.com", "null", null)]
    [InlineData("*", "https://anywhere.example.com", "*")]
    public void Allowed_origins_are_whole_origins_or_any(string list, string origin, string? told)
        => Assert.Equal(told, HookOptions.AllowOrigin(new WebHookSettings { AllowedOrigins = list }, origin));

    [Theory]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)", true)]
    [InlineData("Slackbot-LinkExpanding 1.0 (+https://api.slack.com/robots)", true)]
    [InlineData("TelegramBot (like TwitterBot)", true)]
    [InlineData("facebookexternalhit/1.1", true)]
    [InlineData("WhatsApp/2.23", true)]
    [InlineData("Mozilla/5.0 (X11) HeadlessChrome/120.0", true)]
    [InlineData("Baiduspider/2.0", true)]
    // Other systems' web hooks, people's browsers (a Cubot is a phone), and nothing said.
    [InlineData("GitHub-Hookshot/044aadd", false)]
    [InlineData("Stripe/1.0 (+https://stripe.com/docs/webhooks)", false)]
    [InlineData("Mozilla/5.0 (Linux; Android 11; CUBOT NOTE 20) Chrome/120.0", false)]
    [InlineData("curl/8.4.0", false)]
    [InlineData(null, false)]
    public void Bots_are_known_by_the_name_they_give(string? agent, bool bot) => Assert.Equal(bot, HookOptions.IsBot(agent));

    [Fact]
    public void Response_headers_leave_out_what_a_hook_cant_set()
    {
        List<string> skipped = [];
        var headers = HookOptions.Headers(new WebHookSettings
        {
            ResponseHeaders =
            [
                new NamedValue { Name = "X-Order", Value = "{{ body.id }}" }, new NamedValue { Name = "Cache-Control", Value = "no-store" },
                new NamedValue { Name = "Set-Cookie", Value = "a=b" }, new NamedValue { Name = "access-control-allow-origin", Value = "*" },
                new NamedValue { Name = "X-Bad", Value = "{{ body.text }}" }, new NamedValue { Name = "Not a name", Value = "1" },
                new NamedValue { Name = "X-Broken", Value = "{{ body. }}" }, new NamedValue { Name = "", Value = "nothing" }
            ]
        }, Expressions.Expressions.NamesOf(new System.Text.Json.Nodes.JsonObject
        {
            ["body"] = new System.Text.Json.Nodes.JsonObject { ["id"] = "A-1", ["text"] = "one\r\nSet-Cookie: a=b" }
        }), skipped.Add);

        Assert.Equal([("Cache-Control", "no-store"), ("X-Order", "A-1")], headers.OrderBy(h => h.Key).Select(h => (h.Key, h.Value)));
        Assert.Equal(5, skipped.Count);
    }

    [Fact]
    public void Options_that_cant_work_are_said()
    {
        Assert.Empty(HookOptions.Problems(new WebHookSettings
        {
            Check = HookCheck.ApiKey,
            AllowedOrigins = "https://shop.example.com, http://localhost:5173/, *", AllowedIps = "10.0.0.0/8, ::1", ResponseHeaders = [new NamedValue { Name = "X-Order" }]
        }));
        Assert.Equal(["secret", "allowedOrigins", "allowedOrigins", "allowedIps", "responseHeaders", "responseHeaders"], HookOptions.Problems(new WebHookSettings
        {
            Check = HookCheck.Secret, AllowedOrigins = "shop.example.com, https://shop.example.com/cart", AllowedIps = "10.0.0.0/40",
            ResponseHeaders = [new NamedValue { Name = "Set-Cookie" }, new NamedValue { Name = "A b" }]
        }).Select(p => p.Setting));
    }

    [Fact]
    public void A_web_hook_with_no_authentication_is_warned_about()
    {
        var (setting, problem) = Assert.Single(HookOptions.Problems(new WebHookSettings { Path = "orders" }));
        Assert.Equal("check", setting);
        Assert.Contains("no authentication", problem);
        Assert.Contains("runs as the service", problem);
    }

    [Theory]
    [InlineData("application/pdf", true)]
    [InlineData("image/svg+xml", true)]
    [InlineData("multipart/form-data; boundary=x", true)]
    [InlineData("application/octet-stream", true)]
    [InlineData("application/json; charset=utf-8", false)]
    [InlineData("application/problem+json", false)]
    [InlineData("application/soap+xml", false)]
    [InlineData("text/csv", false)]
    [InlineData("application/x-www-form-urlencoded", false)]
    [InlineData(null, false)]
    public void A_file_is_known_by_its_content_type(string? type, bool binary) => Assert.Equal(binary, HookOptions.IsBinary(type));

    [Fact]
    public void A_forms_files_are_kept_as_they_were_sent()
    {
        // A mail (with parts of its own), bytes that aren't text, and a name with a path in it.
        var mail = Encoding.UTF8.GetBytes("From: a@example.com\r\nContent-Type: multipart/mixed; boundary=in\r\n\r\n--in\r\n\r\nhello\n--in--\r\n");
        byte[] bytes = [0, 13, 10, 13, 10, 45, 45, 255, 13, 10];
        byte[] body =
        [
            .. Part("name=\"note\"", null, "Żółw"u8.ToArray()), .. Part("name=\"empty\"", null, []), .. Part("name=\"mail\"; filename=\"a.eml\"", "message/rfc822", mail),
            .. Part("name=\"scan\"; filename=\"C:\\\\scans\\\\größe?.bin\"", null, bytes), .. Part("name=\"none\"; filename=\"\"", "application/octet-stream", []), .. "--XX--\r\n"u8
        ];
        var parts = HookForm.Read("multipart/form-data; boundary=XX", null, "orders/new", body)!;

        Assert.Equal([("note", "Żółw", null), ("empty", "", null), ("mail", null, "a.eml"), ("scan", null, "größe_.bin")], parts.Select(p => (p.Name, p.Text, p.FileName)));
        Assert.Equal(mail, parts[2].Content);
        Assert.Equal(("message/rfc822", null), (parts[2].Type, parts[3].Type));
        Assert.Equal(bytes, parts[3].Content);

        // Cut short, or not a form at all.
        Assert.Null(HookForm.Read("multipart/form-data; boundary=XX", null, "orders", body[..^20]));
        Assert.Null(HookForm.Read("multipart/form-data; boundary=XX", null, "orders", "hello"u8.ToArray()));
        Assert.Null(HookForm.Read("multipart/form-data", null, "orders", body));

        static byte[] Part(string field, string? type, byte[] content)
            => [.. Encoding.UTF8.GetBytes($"--XX\r\nContent-Disposition: form-data; {field}\r\n{(type is null ? "" : $"Content-Type: {type}\r\n")}\r\n"), .. content, .. "\r\n"u8];
    }

    [Fact]
    public void A_body_thats_a_file_is_named_by_the_call_or_the_path()
    {
        Assert.Equal("scan.pdf", Assert.Single(HookForm.Read("application/pdf", "attachment; filename=\"scan.pdf\"", "orders/new", [1])!).FileName);
        var part = Assert.Single(HookForm.Read("application/pdf", null, "orders/new", [1])!);
        Assert.Matches(@"^new-\d{8}-\d{6}\.pdf$", part.FileName);
        Assert.Equal(("application/pdf", null), (part.Type, part.Name));
    }

    [Fact]
    public void The_options_are_a_group_and_show_for_the_replies_they_are_for()
    {
        var settings = NodeCatalogs.Standard.Single(t => t.Key == "WebHookTrigger").Settings;
        Assert.Equal(["path", "method", "check", "secret", "signature", "header", "algorithm", "reply"], settings.Where(s => s.Group is null).Select(s => s.Name));
        Assert.All(settings.Where(s => s.Group is not null), s => Assert.Equal("Options", s.Group));
        var named = settings.ToDictionary(s => s.Name);
        // Two conditions: when it's done, and with a body.
        var when = named["responseField"].When!;
        Assert.Equal(("reply", "whenDone", "noBody", "false"), (when.Setting, Assert.Single(when.Values), when.And!.Setting, Assert.Single(when.And.Values)));
        Assert.Null(when.And.And);
        Assert.Equal(["whenDone", "atOnce"], named["responseCode"].When!.Values);
        Assert.All(new[] { "allowedOrigins", "allowedIps", "ignoreBots", "responseHeaders", "rawBody", "fileField" }, n => Assert.Null(named[n].When));

        // What a choice is called, beside its value.
        var code = named["responseCode"];
        Assert.Equal(("default", null), (code.Options![0], code.Labels![0]));
        Assert.Equal("404 Not Found", code.Labels[code.Options.ToList().IndexOf("notFound")]);
        Assert.Null(named["reply"].Labels);
        var respond = NodeCatalogs.Standard.Single(t => t.Key == "Respond").Settings.Single(s => s.Name == "respondsWith");
        Assert.Equal("Binary file", respond.Labels![respond.Options!.ToList().IndexOf("file")]);
    }
}
