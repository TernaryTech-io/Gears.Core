using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Gears.ApiBuilder;
using Gears.Pipelines;
using Gears.Pipelines.Standard;
using Gears.Records;
using Gears.Vault;
using Gears.Workspaces;

namespace Gears.Automation;

/// <summary>A call to a web hook: its method, headers, query and body.</summary>
public sealed record HookCall(string Method, IReadOnlyDictionary<string, string> Headers, IReadOnlyDictionary<string, string> Query, byte[] Body,
    string? ContentType);

/// <summary>What a web hook answers: a status, and a body (JSON unless the content type says otherwise).</summary>
public sealed record HookAnswer(int Status, JsonNode? Body, string ContentType = "application/json")
{
    /// <summary>For a redirect: where the caller is sent.</summary>
    public string? Location { get; init; }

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
/// answered when it's done, at once, or by a Respond node, as the trigger says.
/// </summary>
public sealed class WebHooks(WorkflowService workflows, WorkflowRunner runner, ProjectVault vault, ApiKeyService keys, EnvironmentService environments,
    ILogger<WebHooks> log)
{
    /// <summary>The largest body taken.</summary>
    public const int MaxBody = 1024 * 1024;

    /// <summary>How old (or how far ahead) a signature that holds its time may be.</summary>
    public static readonly TimeSpan SignatureAge = TimeSpan.FromMinutes(5);

    /// <summary>What the caller is told when what's wrong is ours, not its call's.</summary>
    private const string NotAllowed = "The call isn't allowed.";

    // Not passed on to the run (nor is the header holding the trigger's secret).
    private static readonly HashSet<string> Private = new(StringComparer.OrdinalIgnoreCase) { "Authorization", "Cookie", "Proxy-Authorization" };

    /// <summary>Answers a call to <paramref name="path"/> in <paramref name="environment"/>.</summary>
    /// <exception cref="GearsException">No workflow listens there (404), the call fails its check (401), or too many runs are going (429).</exception>
    public async Task<HookAnswer> CallAsync(GearsProject project, EnvironmentSlug environment, string path, HookCall call, CancellationToken token = default)
    {
        var wanted = Trim(path);
        var (_, definitions) = await workflows.DefinitionsAsync(project, environment, token);
        var found = definitions
            .SelectMany(w => w.Nodes.Where(n => string.Equals(n.Type, "WebHookTrigger", StringComparison.OrdinalIgnoreCase)).Select(n => (Workflow: w, Node: n)))
            .Select(x => (x.Workflow, x.Node, Settings: (WebHookSettings)NodeTypeRegistry.ReadSettings(NodeHost.Standard.Find("WebHookTrigger")!, x.Node.Settings)))
            .Where(x => string.Equals(Trim(x.Settings.Path ?? ""), wanted, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var hook = found.FirstOrDefault(x => x.Settings.Method == HookMethod.Any || string.Equals(x.Settings.Method.ToString(), call.Method, StringComparison.OrdinalIgnoreCase));
        if (hook.Workflow is null)
            throw found.Count > 0
                ? new GearsException(GearsError.NotFound, $"The web hook {wanted} takes {string.Join(", ", found.Select(f => f.Settings.Method.ToString().ToUpperInvariant()))}.")
                : new GearsException(GearsError.NotFound, $"No workflow in {environments.Info(project, environment).Name} has the web hook {wanted}.");

        if (Refused(project, environment, hook.Settings, call) is { } refused)
        {
            log.LogWarning("A call to the web hook {Path} in {Project} ({Environment}) was refused: {Reason}", wanted, project.Slug, environment.Value, refused.Reason);
            throw new GearsException(GearsError.Unauthorized, refused.Told);
        }

        var values = Values(call, hook.Settings);
        var trigger = $"Web hook {wanted}";
        switch (hook.Settings.Reply)
        {
            case HookReply.AtOnce:
                // Its own run, after the call is answered; its errors are in the run.
                _ = Task.Run(async () =>
                {
                    try { await runner.RunAsync(project, environment, null, hook.Workflow, values, trigger, hook.Node.Id, null, CancellationToken.None); }
                    catch (Exception e) { log.LogWarning(e, "The web hook {Path}'s run couldn't start.", wanted); }
                }, CancellationToken.None);
                return new HookAnswer(202, new JsonObject { ["accepted"] = true });
            case HookReply.RespondNode:
            {
                var reply = new WorkflowReply();
                var run = await runner.RunAsync(project, environment, null, hook.Workflow, values, trigger, hook.Node.Id, reply, token);
                if (reply.Status is { } status)
                    return new HookAnswer(status, reply.Body, reply.ContentType) { Location = reply.Location, AsText = reply.AsText };
                return run.Status == "Failed" ? Failed(run) : new HookAnswer(204, null);
            }
            default:
            {
                var run = await runner.RunAsync(project, environment, null, hook.Workflow, values, trigger, hook.Node.Id, null, token);
                if (run.Status == "Failed")
                    return Failed(run);
                var last = run.Trace?.LastOrDefault(t => t.Items.Count > 0)?.Items[0].State["values"];
                return new HookAnswer(200, last?.DeepClone() ?? new JsonObject());
            }
        }
    }

    private static HookAnswer Failed(WorkflowRunInfo run) => new(500, new JsonObject { ["error"] = run.Error ?? "The run failed.", ["runId"] = run.Id });

    /// <summary>Why a call is refused: for the log, and what the caller is told (nothing of how the trigger or the Vault is set up).</summary>
    private sealed record Refusal(string Reason, string Told)
    {
        public Refusal(string reason) : this(reason, reason) { }
    }

    /// <summary>Why the call fails the trigger's check; null when it passes.</summary>
    private Refusal? Refused(GearsProject project, EnvironmentSlug environment, WebHookSettings settings, HookCall call)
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
                    return StripeProblem(given, secret, call.Body, DateTimeOffset.UtcNow) is { } problem ? new Refusal($"The {header} signature {problem}.") : null;
                var hash = settings.Algorithm == HookAlgorithm.Sha1
                    ? HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), call.Body)
                    : HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), call.Body);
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
    /// The run's values: the call's body (its JSON, or its text), query, headers and method. Not the
    /// private headers, nor the one holding the trigger's secret: runs are kept with their values,
    /// for anyone on the project to read.
    /// </summary>
    private static JsonObject Values(HookCall call, WebHookSettings settings)
    {
        var secret = settings.Check == HookCheck.Secret ? SecretHeader(settings) : null;
        var text = Encoding.UTF8.GetString(call.Body);
        JsonNode? body = null;
        if (text.Length > 0)
        {
            try { body = JsonNode.Parse(text); }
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
