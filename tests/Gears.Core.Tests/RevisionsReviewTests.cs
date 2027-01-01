using System.Text.Json;
using System.Text.Json.Nodes;
using Gears.Automation;
using Gears.Hosting;
using Gears.Pages;
using Gears.Views;

namespace Gears.Core.Tests;

/// <summary>Revisions Review 1: what file triggers say they send, the inspector's pickers, and breadcrumbs.</summary>
public class RevisionsReviewTests
{
    private static IEnumerable<string> Paths(JsonNode? node, string path = "")
        => node is JsonObject o ? o.SelectMany(p => Paths(p.Value, path.Length == 0 ? p.Key : $"{path}.{p.Key}")) : [path];

    [Theory]
    [InlineData("FileArrivedTrigger", "uploaded")]
    [InlineData("FileChangedTrigger", "replaced")]
    [InlineData("FileMissingTrigger", "missing")]
    public void A_file_trigger_says_what_it_sends_in_the_shape_its_events_have(string trigger, string action)
    {
        var type = NodeHost.Standard.Find(trigger)!;
        var sends = type.Sends;

        Assert.NotNull(sends);
        var item = AutomationEvents.ItemOf(new FileEventInfo(FileEventKind.Arrived, action, "f1", "a.pdf", 10, null, "/a.pdf", null, "Pat", DateTime.UtcNow));
        Assert.Equal(Paths(item).Order(), Paths(sends).Order());
        Assert.Equal(action, sends!["file"]!["event"]!.GetValue<string>());
        // The palette carries it, Worker-built catalogs too (a copy, so changing one changes nothing else).
        var info = NodeTypeInfo.From(type, standard: true);
        Assert.True(JsonNode.DeepEquals(sends, info.Sends));
        Assert.Contains("\"sends\":", JsonSerializer.Serialize(info, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public void A_web_hook_says_it_sends_a_calls_body_query_headers_and_method()
        => Assert.Equal(["body", "query", "headers", "method"], NodeHost.Standard.Find("WebHookTrigger")!.Sends!.Select(p => p.Key));

    [Fact]
    public void Triggers_the_server_fires_only_for_workflows_and_Respond_are_for_workflows_only()
    {
        string[] Of(string usage) => [.. NodeCatalogs.Standard.Where(t => t.Usage == usage).Select(t => t.Key).Order(StringComparer.Ordinal)];

        Assert.Equal(["FileArrivedTrigger", "FileChangedTrigger", "FileMissingTrigger", "RecordChangedTrigger", "Respond", "WebHookTrigger"], Of("Workflow"));
        Assert.Equal(["Analyze", "Code", "DataSource", "ExternalApi", "ExternalDatabase", "ExtractTable", "FinishSearchRebuild", "IndexForSearch", "ReadFilesForSearch", "ReadRecordsForSearch", "SearchChangesTrigger", "TakeSearchChanges"], Of("Pipeline"));
        // The Extract nodes are for pipelines only, and Execute step runs them: they don't need the Worker.
        Assert.All(NodeCatalogs.Standard, t => Assert.Equal(t.Usage == "Pipeline" && t.Category != "Extract", t.WorkerOnly));
        // What starts pipelines too.
        Assert.All(new[] { "ManualTrigger", "ScheduleTrigger", "PageActionTrigger", "ExplorerActionTrigger" }, k => Assert.Contains(k, Of("Any")));
    }

    [Fact]
    public void A_signature_in_Stripes_format_is_of_the_time_and_the_body()
    {
        var now = DateTimeOffset.UtcNow;
        var body = System.Text.Encoding.UTF8.GetBytes("{\"type\":\"charge.succeeded\"}");
        string Sign(DateTimeOffset at, string secret = "whsec_test") => Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(secret), (byte[])[.. System.Text.Encoding.UTF8.GetBytes($"{at.ToUnixTimeSeconds()}."), .. body]));
        string? Problem(string header, byte[]? sent = null) => Gears.Automation.WebHooks.StripeProblem(header, "whsec_test", sent ?? body, now);

        Assert.Null(Problem($"t={now.ToUnixTimeSeconds()},v1={Sign(now)}"));
        // Its secret is being changed: signed with both, beside the test mode's v0.
        Assert.Null(Problem($"t={now.ToUnixTimeSeconds()}, v1={Sign(now, "old")}, v1={Sign(now)}, v0=abc"));
        Assert.Equal("doesn't match the body", Problem($"t={now.ToUnixTimeSeconds()},v1={Sign(now, "old")}"));
        Assert.Equal("doesn't match the body", Problem($"t={now.ToUnixTimeSeconds()},v1={Sign(now)}", [1]));
        // An old call sent again, with its own time or a new one put on it.
        var old = now.AddMinutes(-6);
        Assert.Equal("wasn't made in the last 5 minutes", Problem($"t={old.ToUnixTimeSeconds()},v1={Sign(old)}"));
        Assert.Equal("doesn't match the body", Problem($"t={now.ToUnixTimeSeconds()},v1={Sign(old)}"));
        foreach (var header in new[] { "", "sha256=abc", $"t={now.ToUnixTimeSeconds()}", $"t=soon,v1={Sign(now)}" })
            Assert.Equal("isn't in Stripe's format (t=…,v1=…)", Problem(header));
    }

    [Fact]
    public void A_web_hook_shows_only_the_settings_its_authentication_uses()
    {
        var settings = NodeCatalogs.Standard.Single(t => t.Key == "WebHookTrigger").Settings.ToDictionary(s => s.Name);
        Assert.Equal(("Authentication", "secret"), (settings["check"].Label, settings["secret"].Picks));
        Assert.Equal(["secret", "signature"], settings["secret"].When!.Values);
        Assert.Equal(["secret", "signature"], settings["header"].When!.Values);
        Assert.Equal(["signature"], settings["signature"].When!.Values);
        // The algorithm goes with the standard format, which goes with Signature.
        Assert.Equal(("signature", "standard"), (settings["algorithm"].When!.Setting, Assert.Single(settings["algorithm"].When!.Values)));
    }

    [Theory]
    [InlineData("true", "Pipeline")]
    [InlineData("false", "Any")]
    public void A_node_type_from_a_Worker_built_before_usage_says_it_by_worker_only(string workerOnly, string usage)
    {
        var json = $$"""{ "key": "Stamp", "name": "Stamp", "gather": "Item", "outputs": [], "settings": [], "workerOnly": {{workerOnly}} }""";
        Assert.Equal(usage, JsonSerializer.Deserialize<NodeTypeInfo>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Usage);
    }

    [Fact]
    public void WorkerOnly_in_a_developers_node_still_means_pipelines_only()
    {
#pragma warning disable CS0618 // The old way to say it, which packages already built use.
        var attribute = new Gears.Pipelines.NodeTypeAttribute("Old") { WorkerOnly = true };
#pragma warning restore CS0618
        Assert.Equal(Gears.Pipelines.NodeUsage.Pipeline, attribute.Usage);
    }

    [Fact]
    public void A_node_type_that_doesnt_say_sends_nothing()
        => Assert.Null(NodeHost.Standard.Find("ManualTrigger")!.Sends);

    [Theory]
    [InlineData("fileInput")]
    [InlineData("recordFiles")]
    public void Storage_and_file_types_are_picked_and_stay_text(string component)
    {
        var properties = ComponentCatalog.Find(component)!.Properties.ToDictionary(p => p.Key);

        Assert.Equal(PropertyPickers.Storage, properties["storage"].Picker);
        Assert.Equal(PropertyPickers.FileType, properties["fileType"].Picker);
        Assert.Equal(PropertyPickers.FileTypes, properties["fileTypes"].Picker);
        Assert.All(new[] { "storage", "fileType", "fileTypes" }, k => Assert.Equal(PropertyKind.Text, properties[k].Kind));
        // Several file types are still kept as names separated by commas.
        Assert.Null(PageRules.CheckValue(properties["fileTypes"], JsonValue.Create("Contract, Invoice")));
    }

    [Fact]
    public void Breadcrumbs_are_off_until_turned_on_and_saved_in_the_menu()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.False(JsonSerializer.Deserialize<AppNavigation>("""{ "menu": [] }""", options)!.Breadcrumbs);
        var on = JsonSerializer.Deserialize<AppNavigation>("""{ "menu": [], "breadcrumbs": true }""", options)!;
        Assert.True(on.Breadcrumbs);
        Assert.Empty(AppBuilderRules.Validate(on, []));
    }
}
