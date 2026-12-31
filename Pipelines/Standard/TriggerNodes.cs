using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gears.Expressions;
using Gears.Pipelines.Data;

namespace Gears.Pipelines.Standard;

/// <summary>
/// Timers &amp; Triggers: a run started by hand, from the Studio (Run, or Execute step) or the API.
/// The item it sends on holds the values the run was started with.
/// </summary>
[NodeType("Manual", Key = "ManualTrigger", Category = "Triggers", Kind = NodeKind.Trigger,
    Description = "Starts a run by hand: from the Studio, or the API. The values it's started with go on.")]
public sealed class ManualTriggerNode(GearsModels? models = null) : Node<ManualTriggerSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
        => Task.FromResult(TriggerFit.Problem(models, Settings.Model, context.State.Values, rows: false) is { } problem ? Failure(problem) : Success());
}

/// <summary>
/// The run check of a trigger with a model (Trigger-Models-Plan step 9): the values a Manual or Page
/// action run starts with must fit its model (<see cref="GearsModels.Misfits"/>), or the run fails
/// at the trigger, saying why. No model, no check.
/// </summary>
internal static class TriggerFit
{
    /// <summary>The most rows a failure names.</summary>
    private const int Named = 3;

    /// <summary>Why the values don't fit; null when they do. With <paramref name="rows"/>, each of their <c>rows</c> is checked instead.</summary>
    public static string? Problem(GearsModels? models, string? model, JsonObject values, bool rows)
    {
        if (models is null || string.IsNullOrWhiteSpace(model))
            return null;
        if (models.Find(model.Trim()) is not { } found)
            return $"There's no model, file type or shape {model.Trim()} any more: choose its model again.";
        if (!rows)
            return GearsModels.Misfits(found, values) is { Count: > 0 } misfits ? $"The values don't fit {found.Name}: {string.Join("; ", misfits)}." : null;
        var problems = (values["rows"] as JsonArray ?? []).Select((row, i) => (Row: i + 1, Misfits: row is JsonObject fields
                ? GearsModels.Misfits(found, fields) : [$"it isn't an object of values"]))
            .Where(r => r.Misfits.Count > 0).ToList();
        return problems.Count == 0 ? null
            : $"{problems.Count} {(problems.Count == 1 ? "row doesn't" : "rows don't")} fit {found.Name}: "
              + string.Join(" ", problems.Take(Named).Select(p => $"Row {p.Row}: {string.Join("; ", p.Misfits)}."))
              + (problems.Count > Named ? $" And {problems.Count - Named} more." : "");
    }
}

/// <summary>The Manual trigger's settings (Trigger-Models-Plan step 2).</summary>
public sealed class ManualTriggerSettings
{
    [Picks(SettingPicks.AnyModel)]
    [Display(Name = "Model", Description = "What the values it's started with are: a model, a file type or a shape. Shapes the steps after it and its test data, and a run whose values don't fit fails here.")]
    public string? Model { get; set; }
}

/// <summary>The method a web hook takes.</summary>
public enum HookMethod { Post, Get, Put, Patch, Delete, Any }

/// <summary>How a web hook's caller proves it may call.</summary>
public enum HookCheck
{
    /// <summary>Anyone who has the address.</summary>
    None,
    /// <summary>A secret in a header, the same as a Vault secret's value.</summary>
    Secret,
    /// <summary>A signature in a header: the HMAC of the body with a Vault secret (<see cref="HookSignature"/>).</summary>
    Signature,
    /// <summary>An API Builder Api Key of the project, as <c>Authorization: Bearer</c>.</summary>
    ApiKey
}

/// <summary>What a signature is made of, and how its header holds it.</summary>
public enum HookSignature
{
    /// <summary>The body's HMAC, as hex or Base64, with or without its name before it (<c>sha256=…</c>): GitHub's, and most others'.</summary>
    Standard,
    /// <summary>Stripe's: the HMAC of the time and the body, with the time (<c>t=…,v1=…</c>). One made over 5 minutes ago is refused, so a kept call can't be sent again.</summary>
    Stripe
}

/// <summary>The HMAC a signature is made with.</summary>
public enum HookAlgorithm { Sha256, Sha1 }

/// <summary>When and how a web hook's caller is answered.</summary>
public enum HookReply
{
    /// <summary>When the run is done: the last step's first item.</summary>
    WhenDone,
    /// <summary>At once, with 202: the run goes on.</summary>
    AtOnce,
    /// <summary>From the first Respond node the run reaches.</summary>
    RespondNode
}

/// <summary>The status a web hook answers with, when no Respond node does.</summary>
public enum HookStatus
{
    /// <summary>200; 202 at once; 204 when it's done and has no body.</summary>
    Default = 0,
    [Display(Name = "200 OK")] Ok = 200,
    [Display(Name = "201 Created")] Created = 201,
    [Display(Name = "202 Accepted")] Accepted = 202,
    [Display(Name = "204 No Content")] NoContent = 204,
    [Display(Name = "400 Bad Request")] BadRequest = 400,
    [Display(Name = "401 Unauthorized")] Unauthorized = 401,
    [Display(Name = "403 Forbidden")] Forbidden = 403,
    [Display(Name = "404 Not Found")] NotFound = 404,
    [Display(Name = "409 Conflict")] Conflict = 409,
    [Display(Name = "422 Unprocessable Content")] Unprocessable = 422,
    [Display(Name = "500 Internal Server Error")] ServerError = 500
}

/// <summary>The Web hook trigger's settings.</summary>
public sealed class WebHookSettings
{
    private const string Options = "Options";

    [Required]
    [Display(Name = "Path", Description = "Its address is /hooks/{environment}/{app}/{path}: orders, or github/push.")]
    public string? Path { get; set; }

    [Display(Name = "Method")]
    public HookMethod Method { get; set; } = HookMethod.Post;

    [Display(Name = "Authentication", Description = "How the caller proves it may call. A call that doesn't gets 401. An API key is one of the project's Api Keys for the environment, sent as Authorization: Bearer.")]
    public HookCheck Check { get; set; } = HookCheck.None;

    [Picks(SettingPicks.Secret), ShownWhen(nameof(Check), HookCheck.Secret, HookCheck.Signature)]
    [Display(Name = "Secret", Description = "The Vault secret the header's value must equal, or the signature is made with (each environment has its own value).")]
    public string? Secret { get; set; }

    [ShownWhen(nameof(Check), HookCheck.Signature)]
    [Display(Name = "Signature format", Description = "Standard signs the body alone, as GitHub does. Stripe signs the time with it, and a call over 5 minutes old is refused.")]
    public HookSignature Signature { get; set; } = HookSignature.Standard;

    [ShownWhen(nameof(Check), HookCheck.Secret, HookCheck.Signature)]
    [Display(Name = "Header", Description = "The header holding the secret or the signature. When it's empty: X-Gears-Secret for a secret, X-Signature-256 for a signature (GitHub's is X-Hub-Signature-256), Stripe-Signature for Stripe's.")]
    public string? Header { get; set; }

    [ShownWhen(nameof(Signature), HookSignature.Standard)]
    [Display(Name = "Algorithm", Description = "The signature's HMAC.")]
    public HookAlgorithm Algorithm { get; set; } = HookAlgorithm.Sha256;

    [Display(Name = "Reply", Description = "When the caller is answered, and with what. A step that fails with nothing on its Failure answers 500, unless the reply was at once or a Respond node already answered.")]
    public HookReply Reply { get; set; } = HookReply.WhenDone;

    [ShownWhen(nameof(Reply), HookReply.WhenDone, HookReply.AtOnce)]
    [Display(Name = "Response code", GroupName = Options, Description = "The status a call that went well gets. Default is 200, 202 when it's answered at once, or 204 when it's done and has no body.")]
    public HookStatus ResponseCode { get; set; } = HookStatus.Default;

    [ShownWhen(nameof(Reply), HookReply.WhenDone, HookReply.AtOnce)]
    [Display(Name = "No response body", GroupName = Options, Description = "Answers with the status alone.")]
    public bool NoBody { get; set; }

    [Picks(SettingPicks.Template, Fixed = nameof(ResponseDataFixed), Long = true), ShownWhen(nameof(NoBody), false), ShownWhen(nameof(Reply), HookReply.WhenDone, HookReply.AtOnce)]
    [Display(Name = "Response data", GroupName = Options, Description = "What to answer with: JSON, or plain text when it isn't JSON. {{ }} reads the last step's first item when it's done, and the call ({{ body.name }}) at once. When it's empty: that item, or { \"accepted\": true } at once.")]
    public string? ResponseData { get; set; }

    [Display(Name = "Response data is fixed", GroupName = Options, Description = "Sends the response data as it's typed: {{ }} isn't worked out.")]
    public bool ResponseDataFixed { get; set; }

    [ShownWhen(nameof(Reply), HookReply.WhenDone), ShownWhen(nameof(NoBody), false)]
    [Display(Name = "Response data field name", GroupName = Options, Description = "Answers with one value of the last step's first item, rather than all of it: total, or order.id. Not used with Response data.")]
    public string? ResponseField { get; set; }

    [Picks(SettingPicks.Pairs)]
    [Display(Name = "Response headers", GroupName = Options, Description = "Headers added to the answer, each value with {{ }} worked out on the call ({{ headers['x-request-id'] }}).")]
    public List<NamedValue> ResponseHeaders { get; set; } = [];

    [Display(Name = "Allowed origins", GroupName = Options, Description = "The websites whose pages may call it from a browser, separated by commas: https://shop.example.com, or * for any. A page from another site gets 403. When it's empty, no other site's page can read the answer.")]
    public string? AllowedOrigins { get; set; }

    [Display(Name = "IP allow list", GroupName = Options, Description = "The only addresses that may call it, separated by commas, with ranges: 203.0.113.7, 10.0.0.0/8. Any other gets 403. Behind a proxy, the server must trust it (Gears:TrustedProxies) to see the caller's address.")]
    public string? AllowedIps { get; set; }

    [Display(Name = "Ignore bots", GroupName = Options, Description = "Refuses crawlers and link previews (search engines, chat apps showing a link) with 403, by the name they give.")]
    public bool IgnoreBots { get; set; }

    [Display(Name = "Raw body", GroupName = Options, Description = "Keeps the call's body as the text it came as, rather than reading its JSON.")]
    public bool RawBody { get; set; }

    [Display(Name = "Field name for binary data", GroupName = Options, Description = "Takes files, up to 25 MB a call, and names the value each goes in (file, which the file nodes read). A file is kept in App files and its value is what List files gives; a form's other fields are the body. When it's empty, files aren't kept.")]
    public string? FileField { get; set; }
}

/// <summary>
/// Timers &amp; Triggers: a call to the workflow's address, from another system. The item it sends
/// on holds the call: <c>body</c> (its JSON, or its text), <c>query</c>, <c>headers</c> and
/// <c>method</c>. The Gears server checks the call before the run starts.
/// </summary>
[NodeType("Web hook", Key = "WebHookTrigger", Category = "Triggers", Kind = NodeKind.Trigger, Usage = NodeUsage.Workflow, Sends = Example,
    Description = "Starts a run when another system calls its address, checked by a secret, a signature or an Api Key.")]
public sealed class WebHookTriggerNode : Node<WebHookSettings>
{
    /// <summary>An example of the item it sends (<see cref="Automation.WebHooks"/>), for its node's window.</summary>
    private const string Example = """{ "body": { "name": "Jordan Lee" }, "query": { "page": "1" }, "headers": { "content-type": "application/json" }, "method": "POST" }""";

    public override Task<NodeResult> RunAsync(NodeContext context) => Task.FromResult(Success());
}

/// <summary>A workflow's reply to the call that started it, set by its first Respond node.</summary>
public sealed class WorkflowReply
{
    private readonly Lock _lock = new();

    public int? Status { get; private set; }
    public JsonNode? Body { get; private set; }
    public string ContentType { get; private set; } = "application/json";

    /// <summary>Whether a <see cref="Body"/> that's text is sent as it is, whatever the content type; as JSON it's in quotes.</summary>
    public bool AsText { get; private set; }

    /// <summary>For a redirect: the address the caller is sent to.</summary>
    public string? Location { get; private set; }

    /// <summary>For a file: which one, from File Storage.</summary>
    public ReplyFile? File { get; private set; }

    /// <summary>Sets the reply, unless one was set already; returns whether this one was.</summary>
    public bool TrySet(int status, JsonNode? body, string? contentType) => TrySet(status, body, contentType, asText: false);

    /// <summary>Sets the reply, unless one was set already; returns whether this one was.</summary>
    /// <param name="asText">Send text as it is (<see cref="AsText"/>).</param>
    /// <param name="location">Where to send the caller (<see cref="Location"/>).</param>
    /// <param name="file">The file to send (<see cref="File"/>).</param>
    public bool TrySet(int status, JsonNode? body, string? contentType, bool asText, string? location = null, ReplyFile? file = null)
    {
        lock (_lock)
        {
            if (Status is not null)
                return false;
            Status = status;
            Body = body;
            AsText = asText;
            Location = location;
            File = file;
            if (!string.IsNullOrWhiteSpace(contentType))
                ContentType = contentType;
            return true;
        }
    }
}

/// <summary>A file of the environment's File Storage a workflow answers with.</summary>
/// <param name="Id">Its id in the catalog.</param>
/// <param name="Name">The name the caller gets it by.</param>
/// <param name="Type">Its MIME type.</param>
/// <param name="Shown">Whether a browser shows it in place; it's downloaded otherwise.</param>
/// <param name="Item">The file as an item's <c>file</c>, for a page action.</param>
public sealed record ReplyFile(string Id, string Name, string Type, bool Shown, JsonObject Item);

/// <summary>What the text of an answer (a Respond node's body, a web hook's Response data) is: JSON, or text.</summary>
internal static class ReplyText
{
    /// <summary>Whether text is written as JSON's list or object (<c>{{</c> starts an expression).</summary>
    public static bool LooksLikeJson(string text) => text.AsSpan().TrimStart() is ['{', not '{', ..] or ['[', ..];

    public static bool Parsed(string text, out JsonNode? json)
    {
        try
        {
            json = JsonNode.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            json = null;
            return false;
        }
    }

    /// <summary>The answer a text gives: JSON when it is, with the values in it written so it still reads; plain text otherwise.</summary>
    /// <param name="text">The text.</param>
    /// <param name="asTyped">It's Fixed: its <c>{{ }}</c> isn't worked out.</param>
    /// <param name="names">The values it reads.</param>
    /// <exception cref="ExpressionException">An expression in it doesn't read.</exception>
    public static (JsonNode? Body, bool Json) Read(string text, bool asTyped, Func<string, object?> names)
    {
        if (asTyped || !Expressions.Expressions.Has(text))
            return Parsed(text, out var typed) ? (typed, true) : (JsonValue.Create(text), false);
        if (Expressions.Expressions.IsOne(text))
        {
            var value = Expressions.Expressions.Evaluate(text, names);
            return (Expressions.Expressions.ToJson(value), value is not string);
        }
        return LooksLikeJson(text) && Parsed(Expressions.Expressions.RenderJson(text, names), out var json) ? (json, true)
            : (JsonValue.Create(Expressions.Expressions.Render(text, names)), false);
    }
}

/// <summary>What a Respond node answers with.</summary>
public enum RespondWith
{
    /// <summary>JSON, or a text as JSON.</summary>
    Json,
    /// <summary>Text as it's written: plain, HTML, XML.</summary>
    Text,
    /// <summary>A file of File Storage, with its own type.</summary>
    [Display(Name = "Binary file")]
    File,
    /// <summary>A status alone.</summary>
    NoData,
    /// <summary>Another address for the caller to go to.</summary>
    Redirect
}

/// <summary>The Respond node's settings.</summary>
public sealed class RespondSettings
{
    [Display(Name = "Responds with", Description = "JSON when it isn't set.")]
    public RespondWith? RespondsWith { get; set; }

    [ShownWhen(nameof(RespondsWith), RespondWith.Json, RespondWith.Text, RespondWith.File, RespondWith.NoData)]
    [Display(Name = "Status", Description = "The HTTP status: 200, 201, 400… When it's empty: 200, or 204 for No data.")]
    public int? Status { get; set; }

    [ShownWhen(nameof(RespondsWith), RespondWith.Text)]
    [Display(Name = "Content type", Description = "What the text is: text/html, application/xml… text/plain when it's empty. A web page's scripts don't run.")]
    public string? ContentType { get; set; }

    [Picks(SettingPicks.Template, Fixed = nameof(BodyFixed), Long = true), ShownWhen(nameof(RespondsWith), RespondWith.Json, RespondWith.Text)]
    [Display(Name = "Body", Description = "What to answer with: text or JSON, with {{ }} for the item's values ({{ body.name }} for a web hook's). The item's values when it's empty.")]
    public string? Body { get; set; }

    [Display(Name = "Body is fixed", Description = "Sends the body as it's typed: {{ }} isn't worked out.")]
    public bool BodyFixed { get; set; }

    [ShownWhen(nameof(RespondsWith), RespondWith.File)]
    [Display(Name = "File", Description = OrganizeItems.FileHelp + " Get file finds one.")]
    public string? File { get; set; }

    [Picks(SettingPicks.Template), ShownWhen(nameof(RespondsWith), RespondWith.File)]
    [Display(Name = "File name", Description = "The name the caller gets it by, text or {{ }}; the file's own when it's empty.")]
    public string? FileName { get; set; }

    [ShownWhen(nameof(RespondsWith), RespondWith.File)]
    [Display(Name = "Show in the browser", Description = "A browser shows it (a PDF, an image) rather than downloading it.")]
    public bool FileShown { get; set; }

    [Picks(SettingPicks.Template), ShownWhen(nameof(RespondsWith), RespondWith.Redirect)]
    [Display(Name = "Address", Description = "Where the caller goes: https://…, or a path here (/…), with {{ }} for the item's values.")]
    public string? Address { get; set; }

    [ShownWhen(nameof(RespondsWith), RespondWith.Redirect)]
    [Display(Name = "Code", Description = "302, 303 or 307 for now; 301 or 308 for good. With 307 and 308 the caller sends the same method and body again.")]
    public int RedirectCode { get; set; } = 302;

    /// <summary>What it answers with. A flow saved before there was a choice says it by its content type.</summary>
    internal RespondWith Kind => RespondsWith ?? (string.IsNullOrWhiteSpace(ContentType) || IsJson(ContentType) ? RespondWith.Json : RespondWith.Text);

    internal static bool IsJson(string? contentType) => contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>
/// Core: answers the call that started the workflow (a web hook set to reply from a Respond node):
/// JSON or text worked out from the item, a file, a status alone, or a redirect. Only the first one reached
/// answers; the item goes on either way. In a run nothing called, it does nothing.
/// </summary>
[NodeType("Respond", Key = "Respond", Category = "Core", Kind = NodeKind.Core, Usage = NodeUsage.Workflow,
    Description = "Answers the web hook call that started the workflow: with JSON or text from the item, a file, a status alone, or a redirect.")]
public sealed class RespondNode(WorkflowReply? reply = null, IGearsStorages? storages = null) : Node<RespondSettings>
{
    private static readonly HashSet<int> RedirectCodes = [301, 302, 303, 307, 308];

    public override async Task<NodeResult> RunAsync(NodeContext context)
    {
        if (reply is null)
            return Success("Nothing called this run, so there's nothing to answer.");
        List<string> notes = [];
        List<string> missing = [];
        bool set;
        try
        {
            var names = NamesOf(context.State, missing);
            if (Settings.Kind == RespondWith.Redirect)
            {
                if (!RedirectCodes.Contains(Settings.RedirectCode))
                    return Failure($"{Settings.RedirectCode} isn't a redirect's code: use {string.Join(", ", RedirectCodes)}.");
                if (Address(names) is not { } address)
                    return Failure("The redirect's address isn't https://… or a path here (/…).");
                set = reply.TrySet(Settings.RedirectCode, null, null, false, address);
            }
            else
            {
                var status = Settings.Status ?? (Settings.Kind == RespondWith.NoData ? 204 : 200);
                if (status is < 200 or > 599)
                    return Failure($"{status} isn't a status to answer with: use 200 to 599.");
                if (Settings.Kind == RespondWith.NoData)
                    set = reply.TrySet(status, null, null);
                else if (Settings.Kind == RespondWith.Text)
                {
                    var type = string.IsNullOrWhiteSpace(Settings.ContentType) ? "text/plain" : Settings.ContentType.Trim();
                    if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(type, out _))
                        return Failure($"{type} isn't a content type: text/plain, text/html, application/xml…");
                    set = reply.TrySet(status, Text(context.State, names), type, asText: true);
                }
                else if (Settings.Kind == RespondWith.File)
                {
                    var (file, problem) = await FileAsync(context, names);
                    if (file is null)
                        return Failure(problem!);
                    set = reply.TrySet(status, null, null, false, file: file);
                }
                else
                    set = reply.TrySet(status, Json(context.State, names, notes), RespondSettings.IsJson(Settings.ContentType) ? Settings.ContentType!.Trim() : null);
            }
        }
        catch (ExpressionException e)
        {
            return Failure($"The {(Settings.Kind == RespondWith.Redirect ? "address" : Settings.Kind == RespondWith.File ? "file name" : "body")} doesn't read: {e.Message}");
        }
        if (missing.Count > 0)
            notes.Add(Missing(missing, context.State));
        return !set ? Success("The call was answered already, by a Respond node before this one.")
            : Success(notes.Count == 0 ? null : string.Join(" ", notes));
    }

    /// <summary>The file to answer with; or why there's none.</summary>
    private async Task<(ReplyFile? File, string? Problem)> FileAsync(NodeContext context, Func<string, object?> names)
    {
        var (catalog, key, file, problem) = await OrganizeItems.OpenAsync(storages, Settings.File, context);
        if (catalog is null)
            return (null, problem);
        if (file!.IsDeleted)
            return (null, $"{file.FileName} was deleted.");
        var name = Path.GetFileName(Expressions.Expressions.Render(Settings.FileName, names).Trim());
        return (new ReplyFile(key!.ToString(), name.Length > 0 ? name : file.FileName, string.IsNullOrWhiteSpace(file.MimeType) ? "application/octet-stream" : file.MimeType,
            Settings.FileShown, FileItems.Write(file, await FileItems.PathOfAsync(catalog, file.ParentFolderId, context.Cancellation))), null);
    }

    /// <summary>The text to answer with; the item's values as JSON when there's no body.</summary>
    private string Text(WorkState state, Func<string, object?> names)
        => string.IsNullOrWhiteSpace(Settings.Body) ? state.Values.ToJsonString()
            : Settings.BodyFixed ? Settings.Body
            : Expressions.Expressions.Render(Settings.Body, names);

    /// <summary>
    /// The JSON to answer with. One expression alone gives its value; text that's JSON is that JSON,
    /// with the values in it written so it still reads; other text is a JSON text (in quotes).
    /// </summary>
    private JsonNode? Json(WorkState state, Func<string, object?> names, List<string> notes)
    {
        if (string.IsNullOrWhiteSpace(Settings.Body))
            return state.Values.DeepClone();
        var body = Settings.Body;
        if (Settings.BodyFixed || !Expressions.Expressions.Has(body))
            return ReplyText.Parsed(body, out var fixedJson) ? fixedJson : AsText(body, body, notes);
        if (Expressions.Expressions.IsOne(body))
            return Expressions.Expressions.ToJson(Expressions.Expressions.Evaluate(body, names));
        // Only a list or an object: values that happen to read as a number or true (an order's 00 and 12) stay text.
        return ReplyText.LooksLikeJson(body) && ReplyText.Parsed(Expressions.Expressions.RenderJson(body, names), out var json) ? json
            : AsText(body, Expressions.Expressions.Render(body, names), notes);
    }

    private static JsonValue AsText(string body, string text, List<string> notes)
    {
        if (ReplyText.LooksLikeJson(body))
            notes.Add("The body isn't JSON, so it's sent as a text in quotes.");
        return JsonValue.Create(text);
    }

    /// <summary>The redirect's address, ready for its header: a web address, or a path on this server (not <c>//another.host</c>); null when it's neither.</summary>
    private string? Address(Func<string, object?> names)
    {
        var text = Expressions.Expressions.Render(Settings.Address, names).Trim();
        if (text is ['/', ..])
            return text is ['/', '/' or '\\', ..] || !Uri.TryCreate("http://here" + text, UriKind.Absolute, out var here) || here.Host != "here" ? null
                : here.PathAndQuery + here.Fragment;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
    }

    /// <summary>The item's values by name, for expressions; <paramref name="missing"/> gets the names read that the item doesn't have.</summary>
    private static Func<string, object?> NamesOf(WorkState state, List<string> missing)
    {
        var names = Correction.NamesOf(state);
        return name =>
        {
            var found = names(name);
            if (found is null && name is not ("fields" or "shape") && ExpressionDates.Named(name) is null && !missing.Contains(name)
                && !state.Values.Any(v => string.Equals(v.Key, name, StringComparison.OrdinalIgnoreCase)))
                missing.Add(name);
            return found;
        };
    }

    /// <summary>Says which names the answer reads that the item doesn't have, and what it has.</summary>
    private static string Missing(List<string> names, WorkState state)
        => $"The item has no value named {string.Join(" or ", names)}, so it's empty in the answer. "
           + (state.Values.Count == 0 ? "It has no values." : $"It has {string.Join(", ", state.Values.Take(6).Select(v => v.Key))}{(state.Values.Count > 6 ? "…" : "")}.");
}

/// <summary>The File arrived, File changed and File missing triggers' settings: which files they're for.</summary>
public sealed class FileEventSettings
{
    [Display(Name = "File name", Description = "Which files: a name, or a pattern with * and ? (*.csv). Any file when it's empty.")]
    public string? Name { get; set; }

    [Picks(SettingPicks.DataSource)]
    [Display(Name = "Data source", Description = "Only the files uploaded for this External Data Source.")]
    public string? DataSource { get; set; }

    [Picks(SettingPicks.Storage)]
    [Display(Name = "Storage", Description = "Only the files in this storage (App files for the Project Database's own); any storage when it's empty.")]
    public string? Storage { get; set; }

    [Display(Name = "Folder", Description = "Only the files in this folder or the folders in it, from the storage's root (/Invoices).")]
    public string? Folder { get; set; }
}

/// <summary>Examples of the items the file triggers send (<see cref="Automation.AutomationEvents.ItemOf"/>), for their node's window.</summary>
internal static class FileTriggerItems
{
    private const string Head = """{ "file": { "id": "0f8e2c4a6b1d4e3f9a7b5c8d2e1f0a9b", "name": "Contract.pdf", "size": 184320, "storage": "App files", "path": "/Contracts/Contract.pdf", "dataSource": null, "event": """;
    private const string Tail = """, "by": "Jordan Lee", "uploadedBy": "Jordan Lee", "at": "2026-01-15T09:30:00.0000000Z" } }""";

    /// <summary>File arrived's: uploaded (or found by a scan, or returned).</summary>
    public const string Arrived = Head + "\"uploaded\"" + Tail;

    /// <summary>File changed's: replaced (or modified outside Gears).</summary>
    public const string Changed = Head + "\"replaced\"" + Tail;

    /// <summary>File missing's.</summary>
    public const string Missing = Head + "\"missing\"" + Tail;
}

/// <summary>
/// Timers &amp; Triggers: a file arrived in the environment's File Storage: uploaded (in the
/// Studio, as an External Data Source's file, through the app's API), or found by a scan, or back
/// after it was Missing. The item it sends on holds <c>file</c>: its id, name, size, storage,
/// path, data source, what happened (<c>event</c>), and who did it.
/// </summary>
[NodeType("File arrived", Key = "FileArrivedTrigger", Category = "Triggers", Kind = NodeKind.Trigger, Usage = NodeUsage.Workflow, Sends = FileTriggerItems.Arrived,
    Description = "Starts a run when a file is uploaded, or a scan finds one, by its name, data source, storage or folder.")]
public sealed class FileArrivedTriggerNode : Node<FileEventSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context) => Task.FromResult(Success());
}

/// <summary>
/// Timers &amp; Triggers: a file's content changed: replaced through Gears, or changed outside it
/// (a scan found it). Renames, moves, tags and metadata don't start it. The item holds <c>file</c>, as File arrived's does.
/// </summary>
[NodeType("File changed", Key = "FileChangedTrigger", Category = "Triggers", Kind = NodeKind.Trigger, Usage = NodeUsage.Workflow, Sends = FileTriggerItems.Changed,
    Description = "Starts a run when a file's content changes, through Gears or outside it, by its name, storage or folder.")]
public sealed class FileChangedTriggerNode : Node<FileEventSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context) => Task.FromResult(Success());
}

/// <summary>
/// Timers &amp; Triggers: a scan found that a file is gone from its storage: it's Missing in the
/// catalog. The item holds <c>file</c>, as File arrived's does.
/// </summary>
[NodeType("File missing", Key = "FileMissingTrigger", Category = "Triggers", Kind = NodeKind.Trigger, Usage = NodeUsage.Workflow, Sends = FileTriggerItems.Missing,
    Description = "Starts a run when a scan finds a file gone from its storage, by its name, storage or folder.")]
public sealed class FileMissingTriggerNode : Node<FileEventSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context) => Task.FromResult(Success());
}

/// <summary>A change to a record.</summary>
public enum RecordChange { Any, Created, Updated, Deleted }

/// <summary>The Record changed trigger's settings.</summary>
public sealed class RecordChangedSettings
{
    [Required, Picks(SettingPicks.Model)]
    [Display(Name = "Model", Description = "Whose records: a model, or a file type (its records change as files are classified and their fields filled in).")]
    public string? Model { get; set; }

    [Display(Name = "Change", Description = "Which changes start a run.")]
    public RecordChange Change { get; set; } = RecordChange.Any;
}

/// <summary>
/// Timers &amp; Triggers: records of a model created, updated or deleted, by a call to the app's
/// API through Gears (an Api Key, the App Builder's pages), or by a workflow's nodes. The item it
/// sends on holds <c>model</c>, <c>change</c>, <c>ids</c> and, for Gears' own writes, <c>records</c>.
/// </summary>
/// <remarks>Writes made inside the app's own code come later, with a save hook in Gears.Data.</remarks>
[NodeType("Record changed", Key = "RecordChangedTrigger", Category = "Triggers", Kind = NodeKind.Trigger, Usage = NodeUsage.Workflow,
    Description = "Starts a run when a model's records are created, updated or deleted through the app's API or by a workflow.")]
public sealed class RecordChangedTriggerNode : Node<RecordChangedSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context) => Task.FromResult(Success());
}
