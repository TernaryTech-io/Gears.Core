using Gears.Data.Query;
using Gears.Pages;
using Gears.Querying;

namespace Gears.Search;

/// <summary>Rows the database search read: their columns, a page of them, and how many match.</summary>
internal sealed record SearchRows(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, long? Total);

/// <summary>
/// Where the database search reads: the server's own services (<see cref="ServerSearchReads"/>), or a
/// Worker's database (<see cref="Pipelines.Data.WorkerFileSearch"/>). What a search means is the same in both.
/// </summary>
internal interface ISearchReads
{
    /// <summary>A page of the plan's target that meets the filter.</summary>
    Task<SearchRows> QueryAsync(SearchScope scope, SearchPlan plan, FilterGroup? filter, int skip, int take, CancellationToken token);

    /// <summary>The files linked to records of the link's model that meet its criteria, by id, and whether there may be more than were read.</summary>
    Task<(List<string> Ids, bool More)> LinkedFilesAsync(SearchScope scope, SearchLink link, CancellationToken token);
}

/// <summary>The server's reads: through the page data, so model access, the File Category grants and a dataset's values work as they do for a page's table.</summary>
internal sealed class ServerSearchReads(PageDataService data, QueryService queries) : ISearchReads
{
    public async Task<SearchRows> QueryAsync(SearchScope scope, SearchPlan plan, FilterGroup? filter, int skip, int take, CancellationToken token)
    {
        var item = new DataItem { Id = "search", Name = "search", Kind = DataItemKinds.Model, Model = plan.Target.Model, Source = plan.Source };
        var result = await data.QueryAsync(scope.Project, scope.Environment, item, new PageDataRequest(null, null, null, null, filter, plan.Target.Sort, skip, take), token,
            scope.MayRead, scope.LimitFiles);
        return new SearchRows([.. result.Columns.Select(c => c.Name)], result.Rows, result.Total);
    }

    /// <summary>The model joined to its <c>Files</c>, read as the caller may (searching the model, seeing the files).</summary>
    public async Task<(List<string> Ids, bool More)> LinkedFilesAsync(SearchScope scope, SearchLink link, CancellationToken token)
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
}
