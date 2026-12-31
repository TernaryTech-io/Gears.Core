using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gears.Data;
using Gears.Pipelines;
using Gears.Pipelines.Standard;
using Gears.Records;

namespace Gears.Automation;

/// <summary>How a wait for a test call goes.</summary>
public enum HookListenState
{
    /// <summary>No call yet (or only refused ones).</summary>
    Listening,
    /// <summary>A call came, and its run is going.</summary>
    Running,
    /// <summary>The call was answered and its run is over.</summary>
    Done,
    /// <summary>No call came in time.</summary>
    Expired
}

/// <summary>A call to a test address that didn't start the workflow, and why (told to the Builder, not the caller).</summary>
public sealed record HookRefusedCall(DateTime At, string Reason);

/// <summary>A wait for a test call as the Studio shows it.</summary>
/// <param name="Token">What its address starts with, after <c>/hooks-test/</c>: known only to who listens.</param>
/// <param name="Path">The trigger's path, the rest of the address.</param>
/// <param name="Expires">When it stops waiting (UTC).</param>
/// <param name="Refused">The last calls that were refused; it goes on listening after them.</param>
/// <param name="Status">What the caller was answered.</param>
/// <param name="Values">What the call sent, as the trigger's item: its starting values.</param>
/// <param name="Run">The call's run, with its trace.</param>
/// <param name="Error">Why there's no run, or why the answer isn't what the trigger says.</param>
public sealed record HookListenInfo(string Token, string Path, HookListenState State, DateTime Expires, IReadOnlyList<HookRefusedCall> Refused,
    int? Status, JsonObject? Values, WorkflowRunInfo? Run, string? Error);

/// <summary>A Web hook trigger waiting for one test call: the workflow as it was drawn, and what came of it.</summary>
public sealed class HookListening
{
    /// <summary>The refused calls kept.</summary>
    private const int KeptRefusals = 5;

    private readonly Lock _lock = new();
    private readonly List<HookRefusedCall> _refused = [];
    private readonly TimeProvider _clock;
    private bool _taken;
    private bool _failed;
    private int? _status;
    private JsonObject? _values;
    private WorkflowRunInfo? _run;
    private string? _error;

    internal HookListening(GearsProject project, GearsUser user, PipelineDefinition workflow, NodeDefinition node, WebHookSettings settings, TimeProvider clock)
    {
        (Project, User, Workflow, Node, Settings, _clock) = (project, user, workflow, node, settings, clock);
        Path = (settings.Path ?? "").Trim().Trim('/');
        Expires = clock.GetUtcNow().UtcDateTime + HookListeners.Wait;
    }

    /// <summary>Its address's own part, which can't be guessed.</summary>
    public string Token { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    public GearsProject Project { get; }

    /// <summary>Who listens.</summary>
    public GearsUser User { get; }

    public PipelineDefinition Workflow { get; }
    public NodeDefinition Node { get; }
    public WebHookSettings Settings { get; }
    public string Path { get; }
    public DateTime Expires { get; }

    /// <summary>Whether a call may still be taken.</summary>
    internal bool Waiting
    {
        get { lock (_lock) return !_taken && _clock.GetUtcNow().UtcDateTime < Expires; }
    }

    /// <summary>When it can be forgotten: a while after it stopped waiting, so the Studio has read how it went.</summary>
    internal bool Over => _clock.GetUtcNow().UtcDateTime > Expires + HookListeners.Wait;

    /// <summary>Takes the one call; false when another was, or it's too late.</summary>
    internal bool Take(JsonObject values)
    {
        lock (_lock)
        {
            if (_taken || _clock.GetUtcNow().UtcDateTime >= Expires)
                return false;
            _taken = true;
            _values = (JsonObject)values.DeepClone();
            return true;
        }
    }

    /// <summary>What the run starts with, once the call's files are kept.</summary>
    internal void Starts(JsonObject values)
    {
        lock (_lock)
            _values = (JsonObject)values.DeepClone();
    }

    internal void Ran(WorkflowRunInfo run)
    {
        lock (_lock)
            _run = run;
    }

    /// <summary>What the caller was answered.</summary>
    internal void Answered(HookAnswer answer)
    {
        lock (_lock)
        {
            _status = answer.Status;
            // What an answer of ours, which names its run, says went wrong: a Respond node's own 500 is as it was drawn.
            if (answer.Status == 500 && _run is not null && answer.Body is JsonObject body && body["runId"]?.ToString() == _run.Id && body["error"] is JsonValue error)
                _error = error.ToString();
        }
    }

    /// <summary>The call taken couldn't be run, or answered.</summary>
    internal void Failed(string reason)
    {
        lock (_lock)
            (_failed, _error) = (true, reason);
    }

    /// <summary>A call wasn't taken; it goes on listening.</summary>
    internal void Refused(string reason)
    {
        lock (_lock)
        {
            _refused.Add(new HookRefusedCall(_clock.GetUtcNow().UtcDateTime, reason));
            if (_refused.Count > KeptRefusals)
                _refused.RemoveAt(0);
        }
    }

    /// <summary>How it goes now.</summary>
    public HookListenInfo Info()
    {
        lock (_lock)
        {
            var state = !_taken ? _clock.GetUtcNow().UtcDateTime < Expires ? HookListenState.Listening : HookListenState.Expired
                // Answered at once, the run goes on; answered when it's done, the run is over first.
                : _failed || _run is not null && _status is not null ? HookListenState.Done : HookListenState.Running;
            return new HookListenInfo(Token, Path, state, Expires, [.. _refused], _status, (JsonObject?)_values?.DeepClone(), _run, _error);
        }
    }
}

/// <summary>
/// The Web hook triggers waiting for a test call (Workflow-Builder-Plan W2b): a Builder listens, and
/// the next call to <c>/hooks-test/{token}/{path}</c> that passes the trigger's checks runs the
/// workflow as it was drawn, saved or not, on Development. Each has an address of its own, so
/// listening takes none of the real address's calls. They're kept in memory: a restart ends them.
/// </summary>
public sealed class HookListeners(TimeProvider? clock = null)
{
    /// <summary>How long one waits for its call.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(5);

    /// <summary>The most a project has at once.</summary>
    public const int MostOfProject = 20;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, HookListening> _all = new(StringComparer.Ordinal);

    /// <summary>
    /// Listens for a call to the workflow's trigger <paramref name="nodeId"/>. Listening to it again
    /// ends the user's wait before it.
    /// </summary>
    /// <exception cref="GearsException">It isn't a Web hook trigger, or the project has too many waiting.</exception>
    internal HookListenInfo Listen(GearsProject project, GearsUser user, PipelineDefinition workflow, string nodeId)
    {
        if (workflow.Node(nodeId) is not { } node || !string.Equals(node.Type, "WebHookTrigger", StringComparison.OrdinalIgnoreCase))
            throw new GearsException(GearsError.Validation, "Choose the workflow's Web hook trigger to listen on.");
        var settings = (WebHookSettings)NodeTypeRegistry.ReadSettings(NodeHost.Standard.Find("WebHookTrigger")!, node.Settings)!;
        if (string.IsNullOrWhiteSpace(settings.Path?.Trim().Trim('/')))
            throw new GearsException(GearsError.Validation, "Give the web hook a path first: it's the end of the address to call.");
        Forget();
        foreach (var (token, one) in _all)
            if (one.Project.Id == project.Id && one.User.Id == user.Id && one.Node.Id == node.Id
                && string.Equals(one.Workflow.Name, workflow.Name, StringComparison.OrdinalIgnoreCase))
                _all.TryRemove(token, out _);
        if (_all.Values.Count(o => o.Project.Id == project.Id && o.Waiting) >= MostOfProject)
            throw new GearsException(GearsError.Busy, $"{project.Name} is listening for {MostOfProject} calls already. Try again in a few minutes.");
        var listening = new HookListening(project, user, workflow, node, settings, _clock);
        _all[listening.Token] = listening;
        return listening.Info();
    }

    /// <summary>How the user's wait goes: no one else's, since it holds what the call sent.</summary>
    /// <exception cref="GearsException">There's none: it was stopped, is long over, or the server was restarted.</exception>
    public HookListenInfo Get(GearsProject project, GearsUser user, string token)
        => _all.TryGetValue(token, out var one) && one.Project.Id == project.Id && one.User.Id == user.Id ? one.Info()
            : throw new GearsException(GearsError.NotFound, "It isn't listening any more.");

    /// <summary>Stops waiting. A call it took is still answered.</summary>
    public void Stop(GearsProject project, GearsUser user, string token)
    {
        Forget();
        if (_all.TryGetValue(token, out var one) && one.Project.Id == project.Id && one.User.Id == user.Id)
            _all.TryRemove(token, out _);
    }

    /// <summary>Lets go of the ones long over, with what their calls sent.</summary>
    private void Forget()
    {
        foreach (var (token, one) in _all)
            if (one.Over)
                _all.TryRemove(token, out _);
    }

    /// <summary>The one waiting at an address; null when none is.</summary>
    internal HookListening? Find(string token) => _all.TryGetValue(token, out var one) && one.Waiting ? one : null;
}
