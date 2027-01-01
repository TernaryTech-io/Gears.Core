using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gears.Data.Query;
using Gears.Expressions;
using Gears.Pipelines.Data;

namespace Gears.Pipelines.Standard;

/// <summary>What nodes' settings take from the item: its values to work on (From), and a filter's values.</summary>
internal static class ItemInputs
{
    /// <summary>
    /// The values a From setting gives: the item's own when it's empty, what an expression gives
    /// (<c>{{ order.customer }}</c>), or what's at a path (<c>order.customer</c>, as flows saved
    /// before expressions have it); or why there are none.
    /// </summary>
    /// <param name="state">The item.</param>
    /// <param name="from">The setting.</param>
    /// <param name="to">What's done with them, as problems say it: <c>profile</c>, <c>add</c>.</param>
    public static (JsonObject? Values, string? Problem) From(WorkState state, string? from, string to)
    {
        if (string.IsNullOrWhiteSpace(from))
            return (state.Values, null);
        from = from.Trim();
        if (!Expressions.Expressions.Has(from))
            return ValuePaths.Get(state.Values, from) is JsonObject at ? (at, null) : (null, $"The item has no values in {from} to {to}.");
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
            null when missing.Count > 0 => (null, Correction.Missing(missing, [.. state.Values.Select(v => v.Key)], $"there's nothing to {to}")),
            null => (null, $"From gives nothing to {to}: {from} is empty."),
            JsonArray => (null, $"From gives a list, and it takes one object to {to}: {from}."),
            _ => (null, $"From gives a single value, not an object with values to {to}: {from}.")
        };
    }

    /// <summary>
    /// A copy of a filter with the <c>{{ }}</c> in its values worked out on the item; null when it has no
    /// conditions. One with nothing to compare with is a problem rather than left out: leaving it out reads
    /// more than was asked for.
    /// </summary>
    public static (FilterGroup? Filter, string? Problem) Filter(WorkState state, FilterGroup? filter)
    {
        if (filter is null)
            return (null, null);
        try
        {
            var worked = Worked(state, filter);
            return (worked.Children.Count > 0 ? worked : null, null);
        }
        catch (FilterValueException e)
        {
            return (null, e.Message);
        }
    }

    private static FilterGroup Worked(WorkState state, FilterGroup group)
    {
        var copy = new FilterGroup { Logic = group.Logic };
        foreach (var child in group.Children)
            if (child is FilterGroup inner)
            {
                if (Worked(state, inner) is { Children.Count: > 0 } nested)
                    copy.Children.Add(nested);
            }
            else if (child is FilterCondition condition)
                copy.Children.Add(Worked(state, condition));
        return copy;
    }

    private static FilterCondition Worked(WorkState state, FilterCondition condition)
    {
        var copy = new FilterCondition { Field = condition.Field, Operator = condition.Operator };
        switch (condition.Operator)
        {
            case FilterOperator.IsEmpty or FilterOperator.IsNotEmpty:
                break;
            case FilterOperator.In or FilterOperator.NotIn:
                copy.Values = [.. (condition.Values ?? []).SelectMany(v => Values(state, condition.Field, v))];
                if (copy.Values.Count == 0)
                    throw Blank(condition.Field);
                break;
            case FilterOperator.Between:
                copy.Values = condition.Values is { Count: 2 } both ? [.. both.Select(v => One(state, condition.Field, v))] : throw Blank(condition.Field);
                break;
            default:
                copy.Value = One(state, condition.Field, condition.Value);
                break;
        }
        return copy;
    }

    private static string One(WorkState state, string field, string? text)
        => Values(state, field, text) is [var one] ? one : throw new FilterValueException($"The filter on {field} is given a list: compare it with is any of.");

    /// <summary>A value as the filter takes it: text as it's typed, or what its expression gives, a list's each.</summary>
    private static List<string> Values(WorkState state, string field, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw Blank(field);
        if (!Expressions.Expressions.Has(text))
            return [text];
        List<string> missing = [];
        object? found;
        try
        {
            found = Expressions.Expressions.Evaluate(text, Correction.NamesOf(state, missing));
        }
        catch (ExpressionException e)
        {
            throw new FilterValueException($"The filter on {field} doesn't read: {e.Message}");
        }
        List<string> values = [.. (found is List<object?> list ? list : [found]).Select(v => v switch
        {
            null => string.Empty,
            double d => d.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            _ => Expressions.Expressions.Display(v).Trim()
        })];
        if (values.Count > 0 && values.All(v => v.Length > 0))
            return values;
        throw missing.Count > 0
            ? new FilterValueException(Correction.Missing(missing, [.. state.Values.Select(v => v.Key)], $"the filter on {field} has nothing to compare with"))
            : Blank(field);
    }

    private static FilterValueException Blank(string field) => new($"The filter on {field} has nothing to compare with, so nothing was read. Give it a value, or remove it.");

    private sealed class FilterValueException(string message) : Exception(message);
}
