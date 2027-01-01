using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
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
        var (values, problem) = ItemInputs.From(context.State, Settings.From, "profile");
        if (values is null)
            return Task.FromResult(Failure(problem!));

        foreach (var (property, kind, key) in ValueProfiler.Profile(values, target, ProfileLimits.For(context.RunId, context.NodeId)))
            context.AddToProfile(property, kind, key);
        return Task.FromResult(Success());
    }
}
