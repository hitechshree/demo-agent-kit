using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Endpoints;

namespace DemoAgent.UnitTests.Api;

/// <summary>Task 2.3: validation of the worker's participant report (ADR 0038).</summary>
public sealed class WorkerMeetingEndpointTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    private static WorkerParticipant Row(string id = "1", string name = "Priya", string? email = null, int talk = 0) =>
        new(id, name, email, false, T0, talk);

    [Fact]
    public void Valid_rows_are_trimmed_and_bad_emails_dropped()
    {
        var rows = WorkerMeetingEndpoints.Validate(new WorkerParticipantsUpdate([
            Row(name: " Priya "), Row("2", email: " tom@acme.com "), Row("3", email: "nope")]));
        Assert.Equal("Priya", rows[0].DisplayName);
        Assert.Equal("tom@acme.com", rows[1].Email);
        Assert.Null(rows[2].Email);
    }

    [Theory]
    [InlineData(null, "participants")]
    [InlineData("", "participants.provider_participant_id")]
    [InlineData("name", "participants.display_name")]
    [InlineData("talk", "participants.talk_time_s")]
    [InlineData("dup", "participants.provider_participant_id")]
    [InlineData("many", "participants")]
    public void Invalid_reports_name_the_field(string? kind, string field)
    {
        WorkerParticipantsUpdate? body = kind switch
        {
            null => new WorkerParticipantsUpdate(null),
            "" => new WorkerParticipantsUpdate([Row(id: " ")]),
            "name" => new WorkerParticipantsUpdate([Row(name: new string('x', 201))]),
            "talk" => new WorkerParticipantsUpdate([Row(talk: 90_000)]),
            "dup" => new WorkerParticipantsUpdate([Row(), Row()]),
            _ => new WorkerParticipantsUpdate([.. Enumerable.Range(0, WorkerMeetingEndpoints.MaxParticipants + 1)
                .Select(i => Row(i.ToString(System.Globalization.CultureInfo.InvariantCulture)))]),
        };
        var ex = Assert.Throws<ApiException>(() => WorkerMeetingEndpoints.Validate(body));
        Assert.NotNull(ex.Errors);
        Assert.True(ex.Errors.ContainsKey(field));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("a@b.co", "a@b.co")]
    [InlineData("Name <a@b.co>", null)]
    public void CleanEmail_accepts_plain_addresses_only(string? input, string? expected) =>
        Assert.Equal(expected, WorkerMeetingEndpoints.CleanEmail(input));
}
