using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Gears.Expressions;
using Gears.Pipelines.Data;

namespace Gears.Pipelines.Standard;

/// <summary>The Analyze node's settings.</summary>
public sealed class AnalyzeSettings
{
    [Picks(SettingPicks.ModelOrShape)]
    [Display(Name = "Target", Description = "The shape or model the values must end up fitting. Each property's values that won't fit it are counted: too long, the wrong type, missing where required. Empty profiles the values only.")]
    public string? Target { get; set; }

    [Picks(SettingPicks.Template)]
    [Display(Name = "From", Description = "What to profile: an expression giving an object, such as {{ record }} or {{ order.customer }}. Empty for the item's own values.")]
    public string? From { get; set; }
}

/// <summary>
/// Extract &amp; Analyze: profiles each item's values as it passes (decision 38), per property:
/// how often it's there, empty or null; its common values and formats; its range and lengths;
/// and, with a target, the values that won't fit it (decision 39). The workers add the counts to
/// the run's profile; the item goes on unchanged.
/// </summary>
[NodeType("Analyze", Key = "Analyze", Category = "Extract", Kind = NodeKind.Core, Usage = NodeUsage.Pipeline, ExecuteStep = true,
    Description = "Profiles the values that pass, per property, and counts those that won't fit the target.")]
public sealed class AnalyzeNode(GearsModels models) : Node<AnalyzeSettings>
{
    public override Task<NodeResult> RunAsync(NodeContext context)
    {
        ProfileTarget? target = null;
        if (!string.IsNullOrWhiteSpace(Settings.Target))
        {
            if (models.Find(Settings.Target) is not { } model)
                return Task.FromResult(Failure($"There's no shape or model {Settings.Target} in this build."));
            target = model.ProfileTarget();
        }
        var (values, problem) = From(context.State);
        if (values is null)
            return Task.FromResult(Failure(problem!));

        foreach (var (property, kind, key) in ValueProfiler.Profile(values, target, ProfileLimits.For(context.RunId, context.NodeId)))
            context.AddToProfile(property, kind, key);
        return Task.FromResult(Success());
    }

    /// <summary>The values to profile: the item's own, what an expression gives, or what's at a path (<c>order.customer</c>, as pipelines saved before expressions have it).</summary>
    private (JsonObject? Values, string? Problem) From(WorkState state)
    {
        if (string.IsNullOrWhiteSpace(Settings.From))
            return (state.Values, null);
        var from = Settings.From.Trim();
        if (!Expressions.Expressions.Has(from))
            return ValuePaths.Get(state.Values, from) is JsonObject at ? (at, null) : (null, $"The item has no values in {from} to profile.");
        List<string> missing = [];
        JsonNode? found;
        try
        {
            found = ValuePaths.Evaluate(from, Correction.NamesOf(state, missing));
        }
        catch (ExpressionException e)
        {
            return (null, $"From doesn't read: {e.Message}");
        }
        return found switch
        {
            JsonObject values => (values, null),
            null when missing.Count > 0 => (null, Correction.Missing(missing, [.. state.Values.Select(v => v.Key)], "there's nothing to profile")),
            null => (null, $"From gives nothing to profile: {from} is empty."),
            JsonArray => (null, $"From gives a list, and Analyze profiles one object an item: {from}."),
            _ => (null, $"From gives a single value, not an object with values to profile: {from}.")
        };
    }
}
