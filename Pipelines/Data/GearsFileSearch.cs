using Gears.Search;

namespace Gears.Pipelines.Data;

/// <summary>
/// The environment's file search, as the File search node runs it: a search engine answers when
/// there's one, and the database otherwise. On the server it's the server's own search
/// (<see cref="SearchService"/>); in a Worker, <see cref="WorkerFileSearch"/>.
/// </summary>
public interface IGearsFileSearch
{
    /// <summary>Runs a search of the files, limited by no one's File Category grants, for up to <see cref="Querying.QueryRunner.MaxRows"/> at once.</summary>
    /// <exception cref="GearsException">The search can't take its criteria.</exception>
    Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken token = default);
}
