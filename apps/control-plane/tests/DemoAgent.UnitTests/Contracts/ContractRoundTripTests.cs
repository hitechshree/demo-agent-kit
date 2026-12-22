using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Shared.Contracts;

namespace DemoAgent.UnitTests.Contracts;

public sealed class ContractRoundTripTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static TheoryData<string, Type> Examples => new()
    {
        { "tool_result", typeof(ToolResult) },
        { "observation", typeof(Observation) },
        { "assign_session", typeof(AssignSession) },
        { "worker_heartbeat", typeof(WorkerHeartbeat) },
        { "session_event", typeof(SessionEvent) },
        { "session_event_batch", typeof(SessionEventBatch) },
        { "session_completed", typeof(SessionCompleted) },
        { "brief_ready", typeof(BriefReady) },
        { "ingest_knowledge_source", typeof(IngestKnowledgeSource) },
        { "brief", typeof(Brief) },
        { "meeting_bot_state_changed", typeof(MeetingBotStateChanged) },
        { "meeting_command", typeof(MeetingCommand) },
        { "assign_explore", typeof(AssignExplore) },
        { "explore_job_update", typeof(ExploreJobUpdate) },
    };

    [Theory]
    [MemberData(nameof(Examples))]
    public void Example_RoundTrips_WithoutLosingFields(string name, Type type)
    {
        var original = JsonNode.Parse(File.ReadAllText(ExamplePath(name)));

        var model = JsonSerializer.Deserialize(original, type, Options);
        Assert.NotNull(model);
        var roundTripped = JsonSerializer.SerializeToNode(model, type, Options);

        AssertSemanticallyEqual(original, roundTripped, name);
    }

    [Fact]
    public void EveryExampleFile_HasATypeMapping()
    {
        var files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "examples"), "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Order(StringComparer.Ordinal);
        var mapped = Examples.Select(row => (string)row[0]).Order(StringComparer.Ordinal);
        Assert.Equal(mapped, files);
    }

    [Fact]
    public void ToolResult_ErrorCode_SerializesAsContractString()
    {
        var result = new ToolResult(data: null, durationMs: 12, errorCode: ErrorCode.FORBIDDEN,
            message: "This action is not allowed in demos.", newUrl: null, ok: false, pageChanged: false);

        var node = JsonSerializer.SerializeToNode(result, Options);

        Assert.Equal("FORBIDDEN", node?["error_code"]?.GetValue<string>());
    }

    private static string ExamplePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "examples", $"{name}.json");

    // Missing == null, and date-time strings compare by instant (formatting may differ between languages).
    private static void AssertSemanticallyEqual(JsonNode? expected, JsonNode? actual, string path)
    {
        if (expected is null || actual is null)
        {
            Assert.True(IsNullish(expected) && IsNullish(actual), $"{path}: expected {expected?.ToJsonString()} got {actual?.ToJsonString()}");
            return;
        }

        switch (expected)
        {
            case JsonObject obj:
                var actualObj = Assert.IsType<JsonObject>(actual);
                foreach (var key in obj.Select(p => p.Key).Union(actualObj.Select(p => p.Key)))
                {
                    AssertSemanticallyEqual(obj[key], actualObj[key], $"{path}.{key}");
                }

                break;
            case JsonArray arr:
                var actualArr = Assert.IsType<JsonArray>(actual);
                Assert.Equal(arr.Count, actualArr.Count);
                for (var i = 0; i < arr.Count; i++)
                {
                    AssertSemanticallyEqual(arr[i], actualArr[i], $"{path}[{i}]");
                }

                break;
            default:
                AssertValueEqual(expected.AsValue(), actual.AsValue(), path);
                break;
        }
    }

    private static void AssertValueEqual(JsonValue expected, JsonValue actual, string path)
    {
        if (expected.TryGetValue<string>(out var e) && actual.TryGetValue<string>(out var a)
            && DateTimeOffset.TryParse(e, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ed)
            && DateTimeOffset.TryParse(a, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ad))
        {
            Assert.Equal(ed, ad);
            return;
        }

        if (expected.GetValueKind() == JsonValueKind.Number && actual.GetValueKind() == JsonValueKind.Number)
        {
            Assert.Equal(expected.GetValue<decimal>(), actual.GetValue<decimal>());
            return;
        }

        Assert.True(JsonNode.DeepEquals(expected, actual), $"{path}: expected {expected.ToJsonString()} got {actual.ToJsonString()}");
    }

    private static bool IsNullish(JsonNode? node) => node is null || node.GetValueKind() == JsonValueKind.Null;
}
