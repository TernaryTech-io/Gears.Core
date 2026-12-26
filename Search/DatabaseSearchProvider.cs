using Gears.Data;
using Gears.Data.Query;
using Gears.Pages;
using Gears.Querying;

namespace Gears.Search;

/// <summary>
/// The database search (Search-Plan SR1): a search run as the Project Database's queries (or an
/// External Data Source's), through the page data's reads, so model access, the File Category
/// grants and a dataset's values work as they do for a page's table. The text becomes
/// <c>contains</c> on the target's text fields: each word in one of them. It has no ranking,
/// typo tolerance or facet counts.
/// </summary>
public sealed class DatabaseSearchProvider(PageDataService data, QueryService queries) : ISearchProvider
{
    /// <summary>The most words of the text matched.</summary>
    public const int MaxWords = 8;

    /// <inheritdoc/>
    public string Name => "Database";

    /// <inheritdoc/>
    public SearchCapabilities Capabilities => SearchCapabilities.None;

    /// <inheritdoc/>
    public async Task<SearchGroup> SearchAsync(SearchScope scope, SearchPlan plan, string? text, int skip, int take, CancellationToken token = default)
    {
        var target = plan.Target;
        var files = plan.Kind == SearchKinds.Files;
        List<FilterNode> all = [];
        List<FileCriteria.Refinement> refinements = [];
        if (target.Filter is { Children.Count: > 0 } filter)
        {
            if (files)
            {
                var (rewritten, refine) = FileCriteria.Rewrite(filter);
                all.Add(rewritten!);
                refinements = refine;
            }
            else
                all.Add(filter);
        }
        if (Words(text) is { Count: > 0 } words)
        {
            // Text and nothing to match it in: nothing found.
            if (plan.TextFields.Count == 0)
                return Empty(plan);
            all.Add(new FilterGroup
            {
                Logic = FilterLogic.And,
                Children = [.. words.Select(w => (FilterNode)new FilterGroup
                {
                    Logic = FilterLogic.Or,
                    Children = [.. plan.TextFields.Select(f => (FilterNode)new FilterCondition { Field = f, Operator = FilterOperator.Contains, Value = w })]
                })]
            });
        }
        var truncated = false;
        if (files)
        {
            // Deleted files are on the Files page's Deleted tab, not found by a search.
            all.Add(new FilterCondition { Field = nameof(FileRecord.DeletedAt), Operator = FilterOperator.IsEmpty });
            foreach (var link in target.Linked ?? [])
            {
                var (ids, more) = await LinkedFilesAsync(scope, link, token);
                if (ids.Count == 0)
                    return Empty(plan);
                truncated |= more;
                all.Add(new FilterCondition { Field = "Id", Operator = FilterOperator.In, Values = ids });
            }
        }

        // A criterion checked in memory reads the first rows that might meet it, then pages them here.
        var inMemory = refinements.Count > 0;
        var item = new DataItem { Id = "search", Name = "search", Kind = DataItemKinds.Model, Model = target.Model, Source = plan.Source };
        var request = new PageDataRequest(null, null, null, null, all.Count > 0 ? new FilterGroup { Logic = FilterLogic.And, Children = all } : null,
            target.Sort, inMemory ? 0 : skip, inMemory ? QueryRunner.MaxRows : take);
        var result = await data.QueryAsync(scope.Project, scope.Environment, item, request, token, scope.MayRead, scope.LimitFiles);
        var names = result.Columns.Select(c => c.Name).ToList();
        IReadOnlyList<object?[]> rows = result.Rows;
        var total = result.Total ?? rows.Count;
        if (inMemory)
        {
            var metadata = names.IndexOf(FileCriteria.Metadata);
            var kept = rows.Where(r => metadata >= 0 && refinements.All(f => f.Matches(r[metadata]))).ToList();
            truncated |= (result.Total ?? 0) > result.Rows.Count;
            total = kept.Count;
            rows = [.. kept.Skip(skip).Take(take)];
        }
        var id = names.IndexOf("Id");
        var title = names.IndexOf(plan.TitleField);
        return new SearchGroup(target.Model, plan.Kind, plan.Source, plan.TitleField, total, truncated, [.. rows.Select(r =>
        {
            Dictionary<string, object?> values = new(StringComparer.Ordinal);
            for (var i = 0; i < names.Count; i++)
                values[names[i]] = files && names[i] is FileCriteria.Tags or FileCriteria.Metadata ? FileCriteria.Shown(names[i], r[i]) : r[i];
            return new SearchHit(id >= 0 ? r[id]?.ToString() : null, title >= 0 ? r[title]?.ToString() : null, values);
        })]);
    }

    /// <summary>The text's words, each once (case aside), at most <see cref="MaxWords"/>.</summary>
    public static List<string> Words(string? text)
        => string.IsNullOrWhiteSpace(text) ? []
            : [.. text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxWords)];

    /// <summary>
    /// The files linked to records of the link's model that meet its criteria, by id: the model
    /// joined to its <c>Files</c>, read as the caller may (searching the model, seeing the files).
    /// Whether there may be more than were read.
    /// </summary>
    internal async Task<(List<string> Ids, bool More)> LinkedFilesAsync(SearchScope scope, SearchLink link, CancellationToken token)
    {
        var query = new QueryModel
        {
            Source = link.Model,
            Joins = [new QueryJoin { Name = QuerySchema.FilesSource, Relation = QuerySchema.FilesSource }],
            Columns = [$"{QuerySchema.FilesSource}.Id"],
            Filter = link.Filter is { Children.Count: > 0 } filter ? filter : null,
            Take = QueryRunner.MaxRows
        };
        var (_, result) = await queries.RunAsync(scope.Project, query, scope.Environment, token, async expanded =>
        {
            await scope.MayRead([expanded.Source, .. expanded.Joins.Select(j => j.Source)]);
            await scope.LimitFiles(expanded);
        });
        var ids = result.Rows.Select(r => r[0]?.ToString()).OfType<string>().Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (ids, result.Truncated || (result.Total ?? 0) > result.Rows.Count);
    }

    private static SearchGroup Empty(SearchPlan plan) => new(plan.Target.Model, plan.Kind, plan.Source, plan.TitleField, 0, false, []);
}
