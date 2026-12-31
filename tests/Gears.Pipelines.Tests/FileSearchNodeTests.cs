using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Gears.Data.Query;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;
using Gears.Search;

namespace Gears.Pipelines.Tests;

/// <summary>
/// Workflow-Builder-Plan F1: the File search node. The form's values are worked out on the item, a
/// blank one fails rather than finding everything, and the files found are one list.
/// </summary>
public class FileSearchNodeTests
{
    /// <summary>A search that has some files, and keeps what it was asked.</summary>
    private sealed class Files(int count) : IGearsFileSearch
    {
        public List<SearchRequest> Asked { get; } = [];

        public string Provider { get; init; } = "Database";

        public string? Notice { get; init; }

        public bool Truncated { get; init; }

        public Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken token = default)
        {
            Asked.Add(request);
            List<SearchHit> hits = [.. Enumerable.Range(0, Math.Min(count, request.Take)).Select(i => new SearchHit($"id-{i}", $"file-{i}.pdf", new Dictionary<string, object?>
            {
                ["FileName"] = $"file-{i}.pdf", ["Size"] = 10L + i, ["Storage"] = i == 0 ? "" : "Share", ["MimeType"] = i == 1 ? null : "application/pdf", ["Hash"] = "abc"
            }))];
            return Task.FromResult(new SearchResult([new SearchGroup("Files", SearchKinds.Files, null, "FileName", count, Truncated, hits)], Provider, SearchCapabilities.None, Notice));
        }
    }

    private static async Task<(NodeResult Result, JsonObject Values)> RunAsync(IGearsFileSearch files, string settings, string item = "{}")
    {
        var node = new FileSearchNode(files);
        ((INodeWithSettings)node).Use(JsonSerializer.Deserialize<FileSearchSettings>(settings, PipelineJson.Options)!);
        var state = WorkState.Of((JsonObject)JsonNode.Parse(item)!);
        var context = new NodeContext(new WorkItem { Pipeline = "find", NodeId = "find" }, state, new InMemoryWorkStore(), new ServiceCollection().BuildServiceProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TestContext.Current.CancellationToken);
        return (await node.RunAsync(context), state.Values);
    }

    [Fact]
    public async Task The_files_found_are_one_list_of_their_details()
    {
        var (result, values) = await RunAsync(new Files(2), """{ "search": { "text": "lease" } }""", """{ "body": { "a": 1 } }""");
        Assert.Equal("2 files found by the database search.", result.Message);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            { "count": 2, "results": [
              { "id": "id-0", "name": "file-0.pdf", "size": 10, "storage": "App files", "mimeType": "application/pdf" },
              { "id": "id-1", "name": "file-1.pdf", "size": 11, "storage": "Share", "mimeType": null } ] }
            """), values), values.ToJsonString());

        (_, values) = await RunAsync(new Files(0), """{ "search": { "text": "lease" }, "keepOthers": true }""", """{ "body": { "a": 1 } }""");
        Assert.Equal("""{"body":{"a":1},"count":0,"results":[]}""", values.ToJsonString());
    }

    [Fact]
    public async Task Values_are_worked_out_on_the_item_as_the_search_takes_them()
    {
        var files = new Files(1);
        await RunAsync(files, """
            { "search": {
                "text": "{{ body.words }}",
                "criteria": [
                  { "field": "FileName", "operator": "Contains", "value": "INV-{{ body.number }}" },
                  { "field": "Tags", "operator": "In", "values": ["{{ body.tags }}", "paid"] },
                  { "field": "Size", "operator": "Between", "values": ["{{ body.number }}", "5000"] },
                  { "field": "Metadata", "property": "author", "operator": "Equals", "value": "{{ body.words }}" },
                  { "field": "FileType", "operator": "IsEmpty", "value": "" } ],
                "linked": [{ "model": "Customer", "criteria": [{ "field": "Name", "operator": "equals", "value": "{{ body.customer }}" }] }, { "model": "Order" }],
                "sort": { "field": "UploadedAt", "descending": true } } }
            """, """{ "body": { "words": " a \" or 1=1 ", "number": 7, "tags": ["x", 2], "customer": "Acme" } }""");

        var request = Assert.Single(files.Asked);
        Assert.Equal("a \" or 1=1", request.Text);
        var target = Assert.Single(request.Targets!);
        Assert.Equal([("FileName", FilterOperator.Contains, "INV-7"), ("Tags", FilterOperator.In, "x|2|paid"), ("Size", FilterOperator.Between, "7|5000"),
                ("Metadata.author", FilterOperator.Equals, "a \" or 1=1"), ("FileType", FilterOperator.IsEmpty, "")],
            target.Filter!.Children.Cast<FilterCondition>().Select(c => (c.Field, c.Operator, c.Value ?? string.Join('|', c.Values ?? []))));
        Assert.Equal(["Customer", "Order"], target.Linked!.Select(l => l.Model));
        Assert.Equal("Acme", Assert.IsType<FilterCondition>(Assert.Single(target.Linked![0].Filter!.Children)).Value);
        Assert.Null(target.Linked[1].Filter);
        Assert.Equal(new QuerySort("UploadedAt", true), Assert.Single(target.Sort!));
    }

    [Theory]
    [InlineData("""{ "criteria": [{ "field": "FileName", "operator": "Contains", "value": "{{ body.number }}" }] }""", "Name has no value to search by")]
    [InlineData("""{ "criteria": [{ "field": "MimeType", "operator": "Equals" }] }""", "Content type has no value to search by")]
    [InlineData("""{ "criteria": [{ "field": "Tags", "operator": "In", "values": ["paid", "{{ body.number }}"] }] }""", "Tags has no value to search by")]
    [InlineData("""{ "criteria": [{ "field": "Tags", "operator": "In", "values": ["{{ body.none }}"] }] }""", "Tags has no value to search by")]
    [InlineData("""{ "criteria": [{ "field": "Size", "operator": "Between", "values": ["1", " "] }] }""", "Size has no value to search by")]
    [InlineData("""{ "text": "lease", "linked": [{ "model": "Customer", "criteria": [{ "field": "Name", "operator": "Equals", "value": "{{ body.number }}" }] }] }""", "Customer's Name has no value to search by")]
    [InlineData("""{ "text": "{{ body.number }}", "criteria": [{ "field": "FileName", "operator": "Contains", "value": "a" }] }""", "Any text has no value to search by")]
    [InlineData("""{ "criteria": [{ "field": "Metadata", "operator": "Equals", "value": "a" }] }""", "names no property")]
    [InlineData("""{ "criteria": [{ "field": "FileName", "operator": "Equals", "value": "{{ body.list }}" }] }""", "Name's value is a list")]
    [InlineData("""{ "criteria": [{ "field": "FileName", "operator": "Equals", "value": "{{ body }}" }] }""", "Name's value is an object")]
    [InlineData("""{ "criteria": [{ "field": "FileName", "operator": "Equals", "value": "{{ body. }}" }] }""", "Name's value doesn't read")]
    [InlineData("{}", "nothing to search for")]
    [InlineData("""{ "text": "  " }""", "nothing to search for")]
    public async Task A_blank_value_fails_and_nothing_is_searched(string search, string problem)
    {
        var files = new Files(5);
        var (result, values) = await RunAsync(files, $$"""{ "search": {{search}} }""", """{ "body": { "number": " ", "none": [], "list": ["a", "b"] } }""");
        Assert.Equal("Failure", result.Output);
        Assert.Contains(problem, result.Message);
        Assert.Empty(files.Asked);
        Assert.False(values.ContainsKey("results"));
    }

    [Fact]
    public async Task The_step_says_what_answered_and_whether_there_are_more()
    {
        var files = new Files(1250);
        var (result, values) = await RunAsync(files, """{ "search": { "text": "a" } }""");
        Assert.Equal((100, "100 files found by the database search. 1,250 match: Most files is 100."), ((int)values["count"]!, result.Message));
        Assert.Equal((0, 100), (files.Asked[0].Skip, files.Asked[0].Take));

        (result, _) = await RunAsync(new Files(1) { Provider = "OpenSearch" }, """{ "search": { "text": "a" }, "limit": 1000 }""");
        Assert.Equal("1 file found by OpenSearch.", result.Message);
        (result, _) = await RunAsync(new Files(0) { Truncated = true, Notice = SearchService.EngineDownNotice }, """{ "search": { "text": "a" } }""");
        Assert.Equal("0 files found by the database search. There may be more: only the first 1,000 files that might match were checked. " + SearchService.EngineDownNotice, result.Message);
    }

    [Fact]
    public async Task The_limit_is_1_to_1000_and_it_says_when_there_is_no_search()
    {
        Assert.Equal("Most files is 1 to 1,000.", (await RunAsync(new Files(1), """{ "search": { "text": "a" }, "limit": 1001 }""")).Result.Message);
        Assert.Equal("The files can't be searched from here.", (await RunAsync(null!, """{ "search": { "text": "a" } }""")).Result.Message);
    }
}
