using System.Text.Json.Nodes;
using Gears.Automation;
using Gears.Data;
using Gears.Pipelines;
using Gears.Records;

namespace Gears.Core.Tests;

/// <summary>
/// Workflow-Builder-Plan phase 6: a Web hook trigger waiting for a test call. It takes one, stops
/// waiting after a few minutes, and is only whose it is.
/// </summary>
public class HookListenerTests
{
    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 31, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly MovableClock _clock = new();
    private readonly HookListeners _listeners;
    private readonly GearsProject _project = new() { Id = Key.NewKey(), Name = "Shop" };
    private readonly GearsUser _user = new() { Id = Key.NewKey() };

    public HookListenerTests() => _listeners = new HookListeners(_clock);

    private static PipelineDefinition Workflow(string name = "orders") => new()
    {
        Name = name,
        Nodes =
        [
            new NodeDefinition { Id = "hook", Type = "WebHookTrigger", Settings = new JsonObject { ["path"] = "/orders/new/" } },
            new NodeDefinition { Id = "start", Type = "ManualTrigger" }
        ]
    };

    private static JsonObject Call(string number) => new() { ["body"] = new JsonObject { ["number"] = number } };

    [Fact]
    public void It_takes_one_call_and_says_what_it_sent()
    {
        var info = _listeners.Listen(_project, _user, Workflow(), "hook");
        Assert.Equal(("orders/new", HookListenState.Listening, _clock.Now.UtcDateTime + HookListeners.Wait), (info.Path, info.State, info.Expires));
        Assert.Equal(48, info.Token.Length);

        var waiting = _listeners.Find(info.Token)!;
        waiting.Refused("Send the secret.");
        Assert.Equal("Send the secret.", Assert.Single(_listeners.Get(_project, _user, info.Token).Refused).Reason);

        var sent = Call("N-1");
        Assert.True(waiting.Take(sent));
        Assert.False(waiting.Take(Call("N-2")));
        Assert.Null(_listeners.Find(info.Token));
        // What the run does to its item isn't what the call sent.
        sent["body"]!["number"] = "changed";
        var taken = _listeners.Get(_project, _user, info.Token);
        Assert.Equal((HookListenState.Running, "N-1"), (taken.State, (string?)taken.Values!["body"]!["number"]));

        waiting.Failed("The form couldn't be read.");
        var done = _listeners.Get(_project, _user, info.Token);
        Assert.Equal((HookListenState.Done, "The form couldn't be read."), (done.State, done.Error));
    }

    [Fact]
    public void It_stops_waiting_after_a_few_minutes_and_is_let_go_of_later()
    {
        var info = _listeners.Listen(_project, _user, Workflow(), "hook");
        var waiting = _listeners.Find(info.Token)!;
        _clock.Now += HookListeners.Wait;
        Assert.Null(_listeners.Find(info.Token));
        // A call being checked as the time ran out comes too late.
        Assert.False(waiting.Take(Call("N-1")));
        Assert.Equal(HookListenState.Expired, _listeners.Get(_project, _user, info.Token).State);

        _clock.Now += HookListeners.Wait + TimeSpan.FromSeconds(1);
        _listeners.Listen(_project, _user, Workflow("returns"), "hook");
        Assert.Equal(GearsError.NotFound, Assert.Throws<GearsException>(() => _listeners.Get(_project, _user, info.Token)).Error);
    }

    [Fact]
    public void Its_only_whose_it_is_and_one_for_each_trigger()
    {
        var info = _listeners.Listen(_project, _user, Workflow(), "hook");
        var other = new GearsUser { Id = Key.NewKey() };
        var elsewhere = new GearsProject { Id = Key.NewKey(), Name = "Other" };
        Assert.Throws<GearsException>(() => _listeners.Get(_project, other, info.Token));
        Assert.Throws<GearsException>(() => _listeners.Get(elsewhere, _user, info.Token));
        _listeners.Stop(_project, other, info.Token);
        Assert.NotNull(_listeners.Find(info.Token));

        // Someone else's, and listening again, which ends the one before it.
        var theirs = _listeners.Listen(_project, other, Workflow(), "hook");
        var again = _listeners.Listen(_project, _user, Workflow(), "hook");
        Assert.Null(_listeners.Find(info.Token));
        Assert.NotNull(_listeners.Find(theirs.Token));
        _listeners.Stop(_project, _user, again.Token);
        Assert.Null(_listeners.Find(again.Token));

        Assert.Equal(GearsError.Validation, Assert.Throws<GearsException>(() => _listeners.Listen(_project, _user, Workflow(), "start")).Error);
        Assert.Equal(GearsError.Validation, Assert.Throws<GearsException>(() => _listeners.Listen(_project, _user, Workflow(), "gone")).Error);
        var pathless = Workflow();
        pathless.Nodes[0].Settings!["path"] = " / ";
        Assert.Contains("path", Assert.Throws<GearsException>(() => _listeners.Listen(_project, _user, pathless, "hook")).Message);
    }

    [Fact]
    public void A_project_has_only_so_many_waiting()
    {
        for (var i = 0; i < HookListeners.MostOfProject; i++)
            _listeners.Listen(_project, _user, Workflow($"orders-{i}"), "hook");
        Assert.Equal(GearsError.Busy, Assert.Throws<GearsException>(() => _listeners.Listen(_project, _user, Workflow("one-more"), "hook")).Error);
        _clock.Now += HookListeners.Wait;
        _listeners.Listen(_project, _user, Workflow("one-more"), "hook");
    }
}
