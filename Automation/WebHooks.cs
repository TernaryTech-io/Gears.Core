using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Gears.ApiBuilder;
using Gears.Data;
using Gears.Expressions;
using Gears.Files;
using Gears.Pipelines;
using Gears.Pipelines.Standard;
using Gears.Records;
using Gears.Vault;
using Gears.Workspaces;

namespace Gears.Automation;

/// <summary>A call to a web hook: its method, headers, query and body (read once the call may be made).</summary>
public sealed record HookCall(string Method, IReadOnlyDictionary<string, string> Headers, IReadOnlyDictionary<string, string> Query, Stream Body,
    string? ContentType)
{
    /// <summary>The caller's address, for the trigger's IP allow list; null when it isn't known.</summary>
    public System.Net.IPAddress? Address { get; init; }

    /// <summary>The server's own origin (<c>https://gears.example.com</c>), whose pages may always call.</summary>
    public string? Origin { get; init; }

    /// <summary>Told each header a browser needs to read the answer, whichever it is (an error too), before the call is checked further.</summary>
    public Action<string, string>? AllowBrowser { get; init; }
}

/// <summary>A file a web hook answers with; whoever sends it disposes its content.</summary>
public sealed record HookFile(Stream Content, string Name, string Type, bool Shown);

/// <summary>What a web hook answers: a status, and a body (JSON unless the content type says otherwise).</summary>
public sealed record HookAnswer(int Status, JsonNode? Body, string ContentType = "application/json")
{
    /// <summary>For a redirect: where the caller is sent.</summary>
    public string? Location { get; init; }

    /// <summary>For a file: it, in place of a body.</summary>
    public HookFile? File { get; init; }

    /// <summary>The headers the trigger adds.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>Whether a <see cref="Body"/> that's text is sent as it is, even with a JSON content type.</summary>
    public bool AsText { get; init; }

    /// <summary>The body as it's sent; null for none (a status alone, or one that can't have a body).</summary>
    public string? Text => Body is null || Status is 204 or 205 or 304 ? null
        : Body is JsonValue value && value.TryGetValue<string>(out var plain) && (AsText || !RespondSettings.IsJson(ContentType)) ? plain : Body.ToJsonString();
}

/// <summary>
/// Web hooks: a call to <c>/hooks/{environment}/{app}/{path}</c> starts the environment's
/// workflow whose Web hook trigger has that path and method, once the call passes the trigger's
/// check (a secret, a signature or an Api Key). The run's values hold the call; the caller is
/// answered when it's done, at once, or by a Respond node, as the trigger says. Its options
/// (<see cref="HookOptions"/>) say who may call, what the answer holds, and whether files are taken.
/// </summary>
public sealed class WebHooks(WorkflowService workflows, WorkflowRunner runner, ProjectVault vault, ApiKeyService keys, EnvironmentService environments,
    EnvironmentCatalogs catalogs, HookListeners listeners, ILogger<WebHooks> log)
{
    /// <summary>The largest body taken.</summary>
    public const int MaxBody = 1024 * 1024;

    /// <summary>The largest body taken by a trigger that takes files, for a call that brings some.</summary>
    public const int MaxFiles = 25 * 1024 * 1024;

    /// <summary>The most files one call may bring.</summary>
    public const int MostFiles = 20;

    /// <summary>How old (or how far ahead) a signature that holds its time may be.</summary>
    public static readonly TimeSpan SignatureAge = TimeSpan.FromMinutes(5);

    /// <summary>What the caller is told when what's wrong is ours, not its call's.</summary>
    private const string NotAllowed = "The call isn't allowed.";

    // Not passed on to the run (nor is the header holding the trigger's secret).
    private static readonly HashSet<string> Private = new(StringComparer.OrdinalIgnoreCase) { "Authorization", "Cookie", "Proxy-Authorization" };

    /// <summary>Answers a call to <paramref name="path"/> in <paramref name="environment"/>.</summary>
    /// <exception cref="GearsException">No workflow listens there (404), the call fails its check (401) or isn't from where it may be (403), or too many runs are going (429).</exception>
    public async Task<HookAnswer> CallAsync(GearsProject project, EnvironmentSlug environment, string path, HookCall call, CancellationToken token = default)
    {
        var wanted = Trim(path);
        var (_, definitions) = await workflows.DefinitionsAsync(project, environment, token);
        var found = definitions
            .SelectMany(w => w.Nodes.Where(n => string.Equals(n.Type, "WebHookTrigger", StringComparison.OrdinalIgnoreCase)).Select(n => (Workflow: w, Node: n)))
            .Select(x => (x.Workflow, x.Node, Settings: (WebHookSettings)NodeTypeRegistry.ReadSettings(NodeHost.Standard.Find("WebHookTrigger")!, x.Node.Settings)))
            .Where(x => string.Equals(Trim(x.Settings.Path ?? ""), wanted, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return await AnswerAsync(project, environment, wanted, found, call, null, token);
    }

    /// <summary>
    /// Answers a call to the test address of a trigger that's listening (<see cref="HookListeners"/>):
    /// checked, run and answered as a real one is, on Development, with the workflow as it was drawn.
    /// Only a call that passes the trigger's checks is taken; it goes on listening after another.
    /// </summary>
    /// <exception cref="GearsException">Nothing listens there (404), or as a real call is refused.</exception>
    public async Task<HookAnswer> TestAsync(string listenToken, string path, HookCall call, CancellationToken token = default)
    {
        const string nothing = "Nothing is listening here. Press Listen on the Web hook trigger, then call the address it gives.";
        var listening = listeners.Find(listenToken) ?? throw new GearsException(GearsError.NotFound, nothing);
        if (!string.Equals(Trim(path), listening.Path, StringComparison.OrdinalIgnoreCase))
        {
            listening.Refused($"It was made to {(Trim(path) is { Length: > 0 } made ? made : "no path")}, and the trigger's path is {listening.Path}.");
            throw new GearsException(GearsError.NotFound, nothing);
        }
        var test = new TestCall(listening);
        try
        {
            var answer = await AnswerAsync(listening.Project, EnvironmentSlug.Development, listening.Path,
                [(listening.Workflow, listening.Node, listening.Settings)], call, test, token);
            if (test.Taken)
                listening.Answered(answer);
            return answer;
        }
        catch (Exception e)
        {
            var reason = test.Reason ?? e switch
            {
                GearsException => e.Message,
                OperationCanceledException => "The caller hung up before it was answered.",
                _ => "The call couldn't be answered."
            };
            if (test.Taken)
                listening.Failed(reason);
            else if (!test.Late)
                listening.Refused(reason);
            throw;
        }
    }

    /// <summary>
    /// Listens for one test call to the workflow's Web hook trigger <paramref name="nodeId"/>, for the
    /// workflow as it's drawn. Its problems are said now, rather than to the caller.
    /// </summary>
    /// <exception cref="GearsException">It isn't a Web hook trigger, the workflow can't run, or the project has too many waiting.</exception>
    public HookListenInfo Listen(GearsProject project, GearsUser user, PipelineDefinition workflow, string nodeId)
    {
        runner.Check(project, EnvironmentSlug.Development, workflow);
        return listeners.Listen(project, user, workflow, nodeId);
    }

    /// <summary>A call to a test address, and how far it came.</summary>
    private sealed class TestCall(HookListening listening)
    {
        public HookListening Listening { get; } = listening;

        /// <summary>It's the one call listened for.</summary>
        public bool Taken { get; private set; }

        /// <summary>Another was taken while this one was checked.</summary>
        public bool Late { get; private set; }

        /// <summary>Why it was refused, which the caller isn't told.</summary>
        public string? Reason { get; set; }

        public bool Take(JsonObject values)
        {
            Taken = Listening.Take(values);
            Late = !Taken;
            return Taken;
        }
    }

    /// <summary>Answers a call to the first of the triggers at its path that takes it.</summary>
    /// <param name="test">The test call it is; null for a real one.</param>
    private async Task<HookAnswer> AnswerAsync(GearsProject project, EnvironmentSlug environment, string wanted,
        List<(PipelineDefinition Workflow, NodeDefinition Node, WebHookSettings Settings)> found, HookCall call, TestCall? test, CancellationToken token)
    {
        // A browser asking whether another site's page may call: answered for the method it asks about.
        var preflight = string.Equals(call.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase) ? Header(call, "Access-Control-Request-Method") : null;
        if (preflight is not null && found.FirstOrDefault(x => Takes(x.Settings, preflight) && !string.IsNullOrWhiteSpace(x.Settings.AllowedOrigins)) is { Workflow: not null } asked)
        {
            CheckOrigin(asked.Settings, call);
            call.AllowBrowser?.Invoke("Access-Control-Allow-Methods", preflight.ToUpperInvariant());
            if (Header(call, "Access-Control-Request-Headers") is { } wants && wants.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ',' or ' '))
                call.AllowBrowser?.Invoke("Access-Control-Allow-Headers", wants);
            call.AllowBrowser?.Invoke("Access-Control-Max-Age", "600");
            return new HookAnswer(204, null);
        }
        var hook = found.FirstOrDefault(x => Takes(x.Settings, call.Method));
        if (hook.Workflow is null)
            throw found.Count > 0
                ? new GearsException(GearsError.NotFound, $"The web hook {wanted} takes {string.Join(", ", found.Select(f => f.Settings.Method.ToString().ToUpperInvariant()))}.")
                : new GearsException(GearsError.NotFound, $"No workflow in {environments.Info(project, environment).Name} has the web hook {wanted}.");

        void Refuse(Refusal refused, GearsError error = GearsError.Unauthorized)
        {
            log.LogWarning("A call to the web hook {Path} in {Project} ({Environment}) was refused: {Reason}", wanted, project.Slug, environment.Value, refused.Reason);
            if (test is not null)
                test.Reason = refused.Reason;
            throw new GearsException(error, refused.Told);
        }
        var settings = hook.Settings;
        // Everything that can be checked before the body is read (a signature is of it), so no one else can send a large one.
        if (!string.IsNullOrWhiteSpace(settings.AllowedOrigins) && !CheckOrigin(settings, call))
            Refuse(new Refusal($"The page calling it is of {Header(call, "Origin")}, which isn't in its Allowed origins.", NotAllowed), GearsError.Forbidden);
        if (!HookOptions.AllowsAddress(settings, call.Address))
            Refuse(new Refusal($"{call.Address?.ToString() ?? "An unknown address"} isn't in its IP allow list. If that's a proxy's address, add it to Gears:TrustedProxies.", NotAllowed), GearsError.Forbidden);
        if (settings.IgnoreBots && HookOptions.IsBot(Header(call, "User-Agent")))
            Refuse(new Refusal($"It ignores bots, and the caller says it's one ({Header(call, "User-Agent")}).", NotAllowed), GearsError.Forbidden);
        if (settings.Check != HookCheck.Signature && Refused(project, environment, settings, call, []) is { } refused)
            Refuse(refused);
        var takesFiles = !string.IsNullOrWhiteSpace(settings.FileField) && HookOptions.IsBinary(call.ContentType);
        var content = await ReadAsync(call.Body, takesFiles ? MaxFiles : MaxBody, token);
        if (settings.Check == HookCheck.Signature && Refused(project, environment, settings, call, content) is { } unsigned)
            Refuse(unsigned);

        var values = Values(call, settings, takesFiles ? null : content);
        if (test?.Take(values) == false)
            throw new GearsException(GearsError.NotFound, "Another call was taken first. Press Listen again for the next one.");
        if (takesFiles)
            await TakeFilesAsync(project, environment, hook.Workflow.Name, wanted, settings, call.ContentType!, Header(call, "Content-Disposition"), content, values, token);
        var names = Expressions.Expressions.NamesOf(values);
        var headers = HookOptions.Headers(settings, names, problem => log.LogWarning("The web hook {Path} in {Project} left a response header out: {Problem}", wanted, project.Slug, problem));
        if (headers.Count > 0 && Header(call, "Origin") is not null && !string.IsNullOrWhiteSpace(settings.AllowedOrigins))
            call.AllowBrowser?.Invoke("Access-Control-Expose-Headers", string.Join(", ", headers.Keys));
        test?.Listening.Starts(values);
        var trigger = test is null ? $"Web hook {wanted}" : $"Web hook {wanted} (test)";
        async Task<WorkflowRunInfo> RunAsync(WorkflowReply? reply, CancellationToken stop)
        {
            var run = await runner.RunAsync(project, environment, test?.Listening.User, hook.Workflow, values, trigger, hook.Node.Id, reply, stop);
            test?.Listening.Ran(run);
            return run;
        }
        switch (settings.Reply)
        {
            case HookReply.AtOnce:
            {
                HookAnswer answer;
                try
                {
                    answer = Answer(settings, names, values, new JsonObject { ["accepted"] = true }, headers);
                }
                catch (ExpressionException e)
                {
                    // The call is taken all the same: what's wrong is the answer's text.
                    log.LogWarning("The web hook {Path}'s response data in {Project} doesn't read: {Problem}", wanted, project.Slug, e.Message);
                    answer = new HookAnswer(202, new JsonObject { ["accepted"] = true }) { Headers = headers };
                }
                // Its own run, after the call is answered; its errors are in the run.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await RunAsync(null, CancellationToken.None);
                    }
                    catch (Exception e)
                    {
                        log.LogWarning(e, "The web hook {Path}'s run couldn't start.", wanted);
                        test?.Listening.Failed(e is GearsException ? e.Message : "The run couldn't start.");
                    }
                }, CancellationToken.None);
                return answer;
            }
            case HookReply.RespondNode:
            {
                var reply = new WorkflowReply();
                var run = await RunAsync(reply, token);
                if (reply.Status is { } status)
                    return new HookAnswer(status, reply.Body, reply.ContentType)
                    {
                        Location = reply.Location, AsText = reply.AsText, Headers = headers,
                        File = reply.File is { } file ? await OpenAsync(project, environment, file, token) : null
                    };
                return (Failure(run, hook.Workflow) ?? new HookAnswer(204, null)) with { Headers = headers };
            }
            default:
            {
                var run = await RunAsync(null, token);
                if (Failure(run, hook.Workflow) is { } failed)
                    return failed with { Headers = headers };
                var last = run.Trace?.LastOrDefault(t => t.Items.Count > 0)?.Items[0].State["values"] as JsonObject ?? [];
                try
                {
                    return Answer(settings, Expressions.Expressions.NamesOf(last), last, last, headers);
                }
                catch (ExpressionException e)
                {
                    return new HookAnswer(500, new JsonObject { ["error"] = $"The response data doesn't read: {e.Message}", ["runId"] = run.Id }) { Headers = headers };
                }
            }
        }
    }

    private static bool Takes(WebHookSettings settings, string method)
        => settings.Method == HookMethod.Any || string.Equals(settings.Method.ToString(), method, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the page calling may (a call that isn't a page's has no origin, and may), telling its
    /// browser so. The browser alone would stop a page only from reading the answer, not from calling.
    /// </summary>
    private static bool CheckOrigin(WebHookSettings settings, HookCall call)
    {
        if (Header(call, "Origin") is not { Length: > 0 } origin)
            return true;
        if (HookOptions.AllowOrigin(settings, origin) is not { } allowed)
            return string.Equals(origin, call.Origin, StringComparison.OrdinalIgnoreCase);
        call.AllowBrowser?.Invoke("Access-Control-Allow-Origin", allowed);
        call.AllowBrowser?.Invoke("Vary", "Origin");
        return true;
    }

    /// <summary>The answer to a call that went well, as the trigger's options say.</summary>
    /// <param name="settings">The trigger's.</param>
    /// <param name="names">What Response data reads.</param>
    /// <param name="item">What Response data field name reads.</param>
    /// <param name="otherwise">The answer when neither is set.</param>
    /// <param name="headers">The headers it adds.</param>
    /// <exception cref="ExpressionException">The response data doesn't read.</exception>
    private static HookAnswer Answer(WebHookSettings settings, Func<string, object?> names, JsonObject item, JsonObject otherwise, IReadOnlyDictionary<string, string> headers)
    {
        var atOnce = settings.Reply == HookReply.AtOnce;
        var status = settings.ResponseCode != HookStatus.Default ? (int)settings.ResponseCode : atOnce ? 202 : settings.NoBody ? 204 : 200;
        if (settings.NoBody)
            return new HookAnswer(status, null) { Headers = headers };
        var (body, json) = !string.IsNullOrWhiteSpace(settings.ResponseData) ? ReplyText.Read(settings.ResponseData, settings.ResponseDataFixed, names)
            : !atOnce && !string.IsNullOrWhiteSpace(settings.ResponseField) ? (ValuePaths.Get(item, settings.ResponseField.Trim())?.DeepClone(), true)
            : (otherwise.DeepClone(), true);
        // A Content-Type among its headers says what the data is.
        var type = headers.TryGetValue("Content-Type", out var given) && System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(given, out _) ? given : null;
        return new HookAnswer(status, body, type ?? (json ? "application/json" : "text/plain")) { AsText = !json, Headers = headers };
    }

    /// <summary>Opens the file a Respond node answers with.</summary>
    private async Task<HookFile> OpenAsync(GearsProject project, EnvironmentSlug environment, ReplyFile file, CancellationToken token)
    {
        var opened = await catalogs.OpenFileAsync(project, environment, null, file.Id, token: token);
        return new HookFile(opened.Content, file.Name, file.Type, file.Shown);
    }

    /// <summary>The body, up to <paramref name="most"/> bytes.</summary>
    /// <exception cref="GearsException">It's larger.</exception>
    private static async Task<byte[]> ReadAsync(Stream body, int most, CancellationToken token)
    {
        using var content = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, token)) > 0)
        {
            if (content.Length + read > most)
                throw new GearsException(GearsError.Validation, $"The body is over {(most >= 1024 * 1024 ? $"{most / 1024 / 1024} MB" : $"{most / 1024} KB")}.");
            content.Write(buffer, 0, read);
        }
        return content.ToArray();
    }

    /// <summary>
    /// Keeps the call's files in App files, each as an item's <c>file</c>: the body itself, or a
    /// form's. The first goes in the value the trigger names; a form's fields are the body, its
    /// files among them by their field's name.
    /// </summary>
    /// <exception cref="GearsException">The form doesn't read, has too many files, or they can't be kept.</exception>
    private async Task TakeFilesAsync(GearsProject project, EnvironmentSlug environment, string workflow, string path, WebHookSettings settings, string contentType,
        string? disposition, byte[] content, JsonObject values, CancellationToken token)
    {
        if (content.Length == 0)
            return;
        var form = HookForm.Read(contentType, disposition, path, content)
            ?? throw new GearsException(GearsError.Validation, "The form couldn't be read.");
        if (form.Count(p => p.Content is not null) > MostFiles)
            throw new GearsException(GearsError.Validation, $"A call may bring at most {MostFiles} files.");
        JsonObject? fields = null;
        JsonObject? first = null;
        FileCatalog? catalog = null;
        foreach (var part in form)
        {
            JsonNode? value = part.Text;
            if (part.Content is not null)
            {
                try
                {
                    catalog ??= (await catalogs.OpenAsync(project, environment, write: true, token)).Catalog;
                    var kept = await catalog.UploadAsync(new FileUpload
                    {
                        FileName = part.FileName!, Content = new MemoryStream(part.Content), Length = part.Content.Length, MimeType = part.Type, By = $"pipeline:{workflow}"
                    }, token);
                    value = FileItems.Write(kept, null);
                    first ??= (JsonObject)value;
                }
                catch (Exception e) when (e is GearsException or FileStorageException or FileRuleException or TernaryDataException or ArgumentException)
                {
                    log.LogWarning(e, "A file sent to the web hook {Path} in {Project} ({Environment}) couldn't be kept.", path, project.Slug, environment.Value);
                    throw new GearsException(GearsError.Unavailable, "The file couldn't be kept.");
                }
            }
            if (part.Name is null)
                continue;
            fields ??= [];
            // A field sent several times is a list.
            if (!fields.TryGetPropertyValue(part.Name, out var before))
                fields[part.Name] = value?.DeepClone();
            else if (before is JsonArray list)
                list.Add(value?.DeepClone());
            else
                fields[part.Name] = new JsonArray(before?.DeepClone(), value?.DeepClone());
        }
        values["body"] = fields;
        if (first is not null)
            ValuePaths.Set(values, settings.FileField!.Trim(), first.DeepClone());
    }

    /// <summary>
    /// The answer to a call whose run went wrong: the run failed, or a step of it did with nothing on
    /// its Failure to take it from there (the run itself carries on without that item, but the caller
    /// has to know). Null when all went well.
    /// </summary>
    private static HookAnswer? Failure(WorkflowRunInfo run, PipelineDefinition workflow)
    {
        var step = (run.Trace ?? []).SelectMany(t => t.Outcomes.Select(o => (t.Node, Outcome: o)))
            .FirstOrDefault(s => s.Outcome.Outcome == nameof(NodeOutcome.Failure) && !workflow.From(s.Node, s.Outcome.Output ?? nameof(NodeOutcome.Failure)).Any());
        return run.Status == "Failed" || step.Outcome is not null
            ? new HookAnswer(500, new JsonObject { ["error"] = run.Error ?? step.Outcome?.Message ?? "The run failed.", ["runId"] = run.Id })
            : null;
    }

    /// <summary>Why a call is refused: for the log, and what the caller is told (nothing of how the trigger or the Vault is set up).</summary>
    private sealed record Refusal(string Reason, string Told)
    {
        public Refusal(string reason) : this(reason, reason) { }
    }

    /// <summary>Why the call fails the trigger's check; null when it passes.</summary>
    private Refusal? Refused(GearsProject project, EnvironmentSlug environment, WebHookSettings settings, HookCall call, byte[] body)
    {
        switch (settings.Check)
        {
            case HookCheck.Secret:
            {
                var header = SecretHeader(settings);
                if (SecretOf(project, environment, settings, out var unset) is not { } expected)
                    return unset;
                return Header(call, header) is { } given && Same(given, expected) ? null : new Refusal($"The {header} header doesn't hold the secret.");
            }
            case HookCheck.Signature:
            {
                var stripe = settings.Signature == HookSignature.Stripe;
                var header = !string.IsNullOrWhiteSpace(settings.Header) ? settings.Header.Trim() : stripe ? "Stripe-Signature" : "X-Signature-256";
                if (SecretOf(project, environment, settings, out var unset) is not { } secret)
                    return unset;
                if (Header(call, header) is not { } given)
                    return new Refusal($"The call has no {header} header.");
                if (stripe)
                    return StripeProblem(given, secret, body, DateTimeOffset.UtcNow) is { } problem ? new Refusal($"The {header} signature {problem}.") : null;
                var hash = settings.Algorithm == HookAlgorithm.Sha1
                    ? HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), body)
                    : HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
                var signature = given.Contains('=') && given.IndexOf('=') < 8 ? given[(given.IndexOf('=') + 1)..] : given;
                return Same(signature.Trim().ToLowerInvariant(), Convert.ToHexStringLower(hash)) || Same(signature.Trim(), Convert.ToBase64String(hash))
                    ? null : new Refusal($"The {header} signature doesn't match the body.");
            }
            case HookCheck.ApiKey:
            {
                var authorization = Header(call, "Authorization") ?? "";
                var key = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? keys.Validate(authorization["Bearer ".Length..].Trim()) : null;
                return key is not null && key.ProjectId == project.Id && string.Equals(key.Environment, environment.Value, StringComparison.OrdinalIgnoreCase)
                    ? null : new Refusal("Send one of the project's Api Keys for this environment as Authorization: Bearer ….");
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// What's wrong with a signature in Stripe's format, <c>t={seconds},v1={hex}</c>: the HMAC-SHA256
    /// of <c>{t}.{body}</c>, with more than one <c>v1</c> while its secret is changed. Null when it's right.
    /// </summary>
    internal static string? StripeProblem(string header, string secret, byte[] body, DateTimeOffset now)
    {
        var parts = header.Split(',').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).Select(p => (Name: p[0].Trim(), Value: p[1].Trim())).ToList();
        var time = parts.FirstOrDefault(p => p.Name == "t").Value;
        var given = parts.Where(p => p.Name == "v1").Select(p => p.Value.ToLowerInvariant()).ToList();
        if (!long.TryParse(time, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) || given.Count == 0)
            return "isn't in Stripe's format (t=…,v1=…)";
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), (byte[])[.. Encoding.UTF8.GetBytes($"{time}."), .. body]));
        // Checked before its age, so only the sender learns the time is what's wrong.
        if (!given.Any(g => Same(g, expected)))
            return "doesn't match the body";
        return Math.Abs((double)now.ToUnixTimeSeconds() - seconds) > SignatureAge.TotalSeconds ? $"wasn't made in the last {SignatureAge.TotalMinutes:0} minutes" : null;
    }

    /// <summary>The header holding the secret, for a trigger that checks one.</summary>
    private static string SecretHeader(WebHookSettings settings)
        => string.IsNullOrWhiteSpace(settings.Header) ? "X-Gears-Secret" : settings.Header.Trim();

    /// <summary>The value of the trigger's Vault secret; null, and why, when the environment has none.</summary>
    private string? SecretOf(GearsProject project, EnvironmentSlug environment, WebHookSettings settings, out Refusal? unset)
    {
        unset = null;
        if (string.IsNullOrWhiteSpace(settings.Secret))
        {
            unset = new Refusal("The trigger names no secret.", NotAllowed);
            return null;
        }
        try
        {
            if (vault.Reveal(project, environment, settings.Secret.Trim()) is { Length: > 0 } value)
                return value;
            unset = new Refusal($"The trigger's secret ({settings.Secret}) has no value in this environment's Vault.", NotAllowed);
        }
        catch (GearsException e)
        {
            // No such secret, or one that can't be decrypted.
            unset = new Refusal(e.Message, NotAllowed);
        }
        return null;
    }

    private static bool Same(string given, string expected)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    private static string? Header(HookCall call, string name)
        => call.Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>
    /// The run's values: the call's body (its JSON, or its text; none for one that brings files), query, headers and method. Not the
    /// private headers, nor the one holding the trigger's secret: runs are kept with their values,
    /// for anyone on the project to read.
    /// </summary>
    private static JsonObject Values(HookCall call, WebHookSettings settings, byte[]? content)
    {
        var secret = settings.Check == HookCheck.Secret ? SecretHeader(settings) : null;
        var text = Encoding.UTF8.GetString(content ?? []);
        JsonNode? body = null;
        if (text.Length > 0)
        {
            try { body = settings.RawBody ? JsonValue.Create(text) : JsonNode.Parse(text); }
            catch (JsonException) { body = JsonValue.Create(text); }
        }
        return new JsonObject
        {
            ["body"] = body,
            ["query"] = new JsonObject([.. call.Query.Select(q => KeyValuePair.Create(q.Key, (JsonNode?)JsonValue.Create(q.Value)))]),
            ["headers"] = new JsonObject([.. call.Headers.Where(h => !Private.Contains(h.Key) && !string.Equals(h.Key, secret, StringComparison.OrdinalIgnoreCase))
                .Select(h => KeyValuePair.Create(h.Key.ToLowerInvariant(), (JsonNode?)JsonValue.Create(h.Value)))]),
            ["method"] = call.Method.ToUpperInvariant()
        };
    }

    private static string Trim(string path) => path.Trim().Trim('/');
}
