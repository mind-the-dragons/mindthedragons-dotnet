using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace MindTheDragons.Tests;

public class RecorderTests
{
    [Fact]
    public async Task TheSameRecordsAsTheHatchlingForJavaScript()
    {
        var sink = new Sink();
        Assert.Equal("fb460d2fd4c1fcd7", Recorder.ToolVersion(Json.ToElement(Cases.Tool())));
        var recorder = sink.Recorder(new RecorderOptions { Tools = new[] { Cases.Tool() } });
        recorder.Record(new Facts
        {
            Tool = "list_sightings", Outcome = Outcome.InvalidArguments, FailureKind = "validation",
            InvalidInputs = new[] { new InvalidInput("limit", "out_of_range"), new InvalidInput("made_up", "x") },
            Identity = new Identity { User = "user-4711", Account = "42", Other = new Dictionary<string, string> { ["project"] = "p-1", ["email"] = "a@b.co" } },
            Duration = TimeSpan.FromMilliseconds(12.5), Client = "Dragon Desktop", UserAgent = "node",
            Time = new DateTimeOffset(2026, 12, 27, 8, 23, 17, 387, TimeSpan.Zero), InputBytes = 48, Chat = "chat-123", ChatSource = "openai/session",
        });
        await recorder.FlushAsync();
        var records = sink.Records();
        Assert.Equal(2, records.Count);
        var call = records[1];
        call["id"] = "ID";
        var want = JsonNode.Parse("""{"v":1,"type":"tool_call","id":"ID","time":"2026-12-27T08:23:17.387Z","tool":"list_sightings","tool_version":"fb460d2fd4c1fcd7","outcome":"invalid_arguments","failure_kind":"validation","invalid_inputs":[{"name":"limit","reason":"out_of_range"}],"invalid_inputs_not_in_definition":1,"duration_ms":13,"input_bytes":48,"client":"Dragon Desktop","user_agent":"node","identity":[{"name":"user","value":"6a75e0ab25fb428569c601b230f8a6bb"},{"name":"account","value":"c984e3e559a935e403bf3fb1a9100829"},{"name":"project","value":"39f954a1d2afb2728a404ada762763b9"}],"chat":"6da0461ceb36b10a7b89d4f869bbdb3f","chat_source":"openai/session"}""")!;
        var stable = new System.Text.StringBuilder();
        Json.Stable(stable, Json.ToElement(call));
        var wanted = new System.Text.StringBuilder();
        Json.Stable(wanted, Json.ToElement(want));
        Assert.Equal(wanted.ToString(), stable.ToString());
        var definition = records[0];
        Assert.Equal("def-fb460d2fd4c1fcd7", (string?)definition["id"]);
        // The inputs go out in the order the tool's own definition lists them.
        Assert.Equal("""["start_date","limit"]""", definition["inputs"]!.ToJsonString());
        Assert.Equal("""["start_date"]""", definition["required"]!.ToJsonString());
        Assert.Equal("hatchling-dotnet/" + Hatchling.Version, sink.Headers[0]["X-MTD-SDK"]);
        Assert.Equal("Bearer test-key-not-real", sink.Headers[0]["Authorization"]);
        Cases.MustNotHold(sink.Text, "user-4711", "p-1", "chat-123", "a@b.co", "made_up");
    }

    [Fact]
    public async Task NoValueLeavesByDefault()
    {
        var sink = new Sink();
        var recorder = sink.Recorder(new RecorderOptions { Tools = new[] { Cases.Tool() } });
        recorder.Record(new Facts
        {
            Tool = "list_sightings", Outcome = Outcome.Success, Inputs = new Dictionary<string, object?> { ["start_date"] = "2026-11-01 SECRET-VALUE" },
            Answer = new AnswerFacts { Items = 3, Bytes = 120 }, ErrorText = "boom SECRET-MESSAGE",
        });
        recorder.Record(new Call { Tool = "please email bob@example.com the Q3 numbers", Outcome = Outcome.Error });
        recorder.Record(new Call { Tool = "list_sightings", Outcome = "nonsense" });
        await recorder.FlushAsync();
        var calls = sink.Records("tool_call");
        Assert.Single(calls);
        Assert.False((bool)calls[0]["answer_empty"]!);
        Assert.Equal(3, (int)calls[0]["answer_items"]!);
        Assert.Equal(120, (int)calls[0]["answer_bytes"]!);
        Cases.MustNotHold(sink.Text, "SECRET-VALUE", "SECRET-MESSAGE", "bob@example.com", "2026-11-01");
    }

    [Fact]
    public async Task AValueGoesOutOnlyForAnInputThatIsTurnedOn()
    {
        var sink = new Sink { Answer = """{"settings":{"values":{"list_sightings":{"start_date":"all","limit":"rejected"}},"real_ids":[]}}""" };
        var recorder = sink.Recorder(new RecorderOptions { Tools = new[] { Cases.Tool() } });
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Inputs = new Dictionary<string, object?> { ["start_date"] = "write to dana@example.com", ["limit"] = 500.0, ["other"] = "x" } });
        await recorder.FlushAsync();
        // The call went out first. The answer said what is on, and the value followed in a second request.
        var values = sink.Records("tool_values");
        Assert.Single(values);
        Assert.StartsWith("va2-", (string?)values[0]["id"]);
        Assert.Equal("""[{"name":"start_date","value":"write to [email]"}]""", values[0]["values"]!.ToJsonString());
        // From then on the value goes in the same request as its call. A rejected input's value is marked.
        recorder.Record(new Call
        {
            Tool = "list_sightings", Outcome = Outcome.InvalidArguments, InvalidInputs = new[] { new InvalidInput("limit", "out_of_range") },
            Inputs = new Dictionary<string, object?> { ["start_date"] = "2026-11-01", ["limit"] = 500 },
        });
        await recorder.FlushAsync();
        values = sink.Records("tool_values");
        Assert.Equal(2, values.Count);
        Assert.StartsWith("val-", (string?)values[1]["id"]);
        Assert.Equal("""[{"name":"limit","value":"500","rejected":true},{"name":"start_date","value":"2026-11-01"}]""", values[1]["values"]!.ToJsonString());
        // What the service said is trusted for one minute only.
        sink.Clock += TimeSpan.FromSeconds(61);
        sink.Answer = "{}";
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Inputs = new Dictionary<string, object?> { ["start_date"] = "2026-12-01" } });
        await recorder.FlushAsync();
        Assert.Equal(2, sink.Records("tool_values").Count);
        // And never with NeverSendValues.
        var other = new Sink { Answer = """{"settings":{"values":{"list_sightings":{"start_date":"all"}},"real_ids":[],"errors":"message"}}""" };
        var strict = other.Recorder(new RecorderOptions { Tools = new[] { Cases.Tool() }, NeverSendValues = true });
        for (var round = 0; round < 2; round++)
        {
            strict.Record(new Facts { Tool = "list_sightings", Outcome = Outcome.Error, Inputs = new Dictionary<string, object?> { ["start_date"] = "2026-11-01" }, ErrorText = "The archive is closed" });
            await strict.FlushAsync();
        }
        Assert.Empty(other.Records("tool_values"));
        Cases.MustNotHold(other.Text, "archive", "2026-11-01");
    }

    [Fact]
    public async Task AnErrorMessageGoesOutOnlyWhileThatSwitchIsOn()
    {
        var sink = new Sink { Answer = """{"settings":{"values":{},"real_ids":[],"errors":"message"}}""" };
        var recorder = sink.Recorder(new RecorderOptions { Tools = new[] { Cases.Tool() } });
        for (var round = 0; round < 2; round++)
        {
            recorder.Record(new Facts { Tool = "list_sightings", Outcome = Outcome.Error, ErrorText = "No account for dana@example.com." });
            await recorder.FlushAsync();
        }
        var calls = sink.Records("tool_call");
        // This copy had not heard yet, so the first message was kept back.
        Assert.False(calls[0].ContainsKey("error_text"));
        Assert.Equal("No account for [email]", (string?)calls[1]["error_text"]);
    }

    [Fact]
    public async Task ARealIdGoesOutOnlyWhenTurnedOnAndOnlyWhenItIsPlain()
    {
        var sink = new Sink { Answer = """{"settings":{"values":{},"real_ids":["user"]}}""" };
        var recorder = sink.Recorder(new RecorderOptions { Tools = new[] { Cases.Tool() } });
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Identity = new Identity { User = "user-4711", Account = "acct-9" } });
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Identity = new Identity { User = "dana@example.com" } });
        await recorder.FlushAsync();
        var names = sink.Records("identity_names");
        Assert.Single(names);
        Assert.Equal("""[{"name":"user","value":"6a75e0ab25fb428569c601b230f8a6bb","real":"user-4711"}]""", names[0]["names"]!.ToJsonString());
        Cases.MustNotHold(sink.Text, "acct-9", "dana@example.com");
        // The same ID is not sent again within a day.
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Identity = new Identity { User = "user-4711" } });
        await recorder.FlushAsync();
        Assert.Single(sink.Records("identity_names"));
        var other = new Sink { Answer = """{"settings":{"values":{},"real_ids":["user"]}}""" };
        var strict = other.Recorder(new RecorderOptions { NeverSendRealIds = true });
        strict.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Identity = new Identity { User = "user-4711" } });
        await strict.FlushAsync();
        Cases.MustNotHold(other.Text, "user-4711");
    }

    [Fact]
    public async Task NewUsers()
    {
        var sink = new Sink();
        var recorder = sink.Recorder();
        var when = new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Time = when, Identity = new Identity { User = "u1", UserCreated = when.AddHours(-3), Other = new Dictionary<string, string> { ["signup"] = "2026-12-27T05:00:00Z" } } });
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Time = when, Identity = new Identity { User = "u2", UserCreated = when.AddHours(-72) } });
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success, Time = when, Identity = new Identity { Account = "a1", UserCreated = when.AddHours(-3) } });
        await recorder.FlushAsync();
        var calls = sink.Records("tool_call");
        Assert.True((bool)calls[0]["new_user"]!);
        Assert.False((bool)calls[1]["new_user"]!);
        Assert.False(calls[2].ContainsKey("new_user"));
        Assert.Single(calls[0]["identity"]!.AsArray());
        Cases.MustNotHold(sink.Text, "2026-12-27T05");
    }

    [Fact]
    public async Task APausedServerSendsNothingAndAsksOnceAnHour()
    {
        var sink = new Sink { Answer = """{"settings":{"values":{},"real_ids":[],"pause_until":"2999-01-01T00:00:00Z"}}""" };
        var recorder = sink.Recorder();
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
        await recorder.FlushAsync();
        Assert.True(recorder.Paused);
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
        await recorder.FlushAsync();
        Assert.Equal(1, sink.Requests);
        sink.Clock += TimeSpan.FromMinutes(61);
        sink.Settings = """{"values":{},"real_ids":[]}""";
        sink.Answer = "{}";
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
        await recorder.FlushAsync();
        Assert.False(recorder.Paused);
        Assert.Equal(new[] { "POST", "GET", "POST" }, sink.Methods);
    }

    [Fact]
    public async Task ItNeverThrowsAndGivesUpOnABatchItCannotSend()
    {
        var gone = new Recorder(new RecorderOptions { Key = "k", Endpoint = "http://127.0.0.1:1", Timeout = TimeSpan.FromMilliseconds(300) }, auto: false);
        gone.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
        await gone.FlushAsync();
        Assert.Equal(1, gone.Dropped);
        var refusing = new Sink { Status = 401 };
        var other = refusing.Recorder();
        other.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
        await other.FlushAsync();
        Assert.Equal(1, refusing.Requests);
        Assert.Equal(1, other.Dropped);
        // Without a key, or with an address that is not a web address, nothing is sent at all.
        foreach (var options in new[] { new RecorderOptions { Endpoint = "https://ingest.test" }, new RecorderOptions { Key = "k", Endpoint = "file:///etc/passwd" }, new RecorderOptions { Key = "k" } })
        {
            var silent = new Recorder(options, auto: false);
            silent.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
            silent.Record((Call)null!);
            await silent.FlushAsync();
        }
    }

    [Fact]
    public async Task LargeBatchesGoOutInSeveralRequests()
    {
        var sink = new Sink();
        var recorder = sink.Recorder(new RecorderOptions { Tools = new[] { Cases.Tool() } });
        for (var at = 0; at < 450; at++) recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
        await recorder.FlushAsync();
        Assert.Equal(450, sink.Records("tool_call").Count);
        Assert.Equal(3, sink.Requests);
    }

    [Fact]
    public async Task NothingOfTheRequestUnderWayGoesAlong()
    {
        // The service, with a real connection, because the client adds the headers of a trace itself.
        var headers = "";
        await using var service = await Served.Start(context =>
        {
            headers = string.Join("\n", context.Request.Headers.Select(one => one.Key + ": " + one.Value));
            return Task.CompletedTask;
        });
        using (var activity = new System.Diagnostics.Activity("a tool"))
        {
            activity.SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C);
            activity.AddBaggage("user.email", "bram@dragons.test");
            activity.Start();
            var recorder = new Recorder(new RecorderOptions { Key = "test-key-not-real", Endpoint = service.Address + "/mcp" }, auto: false);
            recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
            await recorder.FlushAsync();
        }
        Assert.Contains("X-MTD-SDK", headers);
        Cases.MustNotHold(headers.ToLowerInvariant(), "traceparent", "baggage", "correlation-context", "bram");

        var local = new AsyncLocal<string?> { Value = "of the request" };
        var seen = new TaskCompletionSource<string?>();
        Work.Apart(() =>
        {
            seen.SetResult(local.Value);
            return Task.CompletedTask;
        });
        Assert.Null(await seen.Task);
    }

    [Fact]
    public async Task WorkThatHoldsTooManyBytesIsDropped()
    {
        await Hatchling.FlushAsync();
        var go = new TaskCompletionSource();
        var ran = 0;
        const long part = Work.MaxWaitingBytes / 2;
        Assert.True(Work.Later(part, async () => await go.Task));
        Assert.True(Work.Later(part, () => ran++));
        Assert.False(Work.Later(1, () => ran += 100));
        go.SetResult();
        await Hatchling.FlushAsync();
        Assert.Equal(1, ran);
        Assert.True(Work.Later(part, () => ran++));
        await Hatchling.FlushAsync();
        Assert.Equal(2, ran);
    }

    [Fact]
    public async Task WhatOneOfTwoServersNeverWantsSentIsNeverSent()
    {
        var sink = new Sink { Answer = """{"settings":{"values":{"list_sightings":{"limit":"all"}},"real_ids":["user"],"errors":"message"}}""" };
        HatchlingOptions Options() => new() { Key = "test-key-not-real", Endpoint = sink.Endpoint, HttpClient = new HttpClient(sink) };
        var recorder = new Core(Options()).Recorder;
        recorder.SetTools(new[] { Cases.Tool() });
        void Record() => recorder.Record(new Facts
        {
            Tool = "list_sightings", Outcome = Outcome.Error, ErrorText = "The archive is closed", ServerAddress = "https://mcp.dragons.com/mcp",
            Inputs = new Dictionary<string, object?> { ["limit"] = 7 }, Identity = new Identity { User = "user-4711" },
        });
        Record();
        await recorder.FlushAsync();
        Assert.Contains("\"value\":\"7\"", sink.Text);
        Assert.Contains("user-4711", sink.Text);
        sink.Bodies.Clear();
        sink.Headers.Clear();
        // One call waits while the second server starts, with stricter settings.
        Record();
        var strict = Options();
        strict.NeverSendValues = strict.NeverSendRealIds = strict.NeverSendAddress = true;
        Assert.Same(recorder, new Core(strict).Recorder);
        Record();
        await recorder.FlushAsync();
        Assert.Equal(2, sink.Records("tool_call").Count);
        Assert.Empty(sink.Records("tool_values"));
        Cases.MustNotHold(sink.Text, "archive", "user-4711");
        Assert.All(sink.Headers, one => Assert.False(one.ContainsKey("X-MTD-Address")));
    }
}
