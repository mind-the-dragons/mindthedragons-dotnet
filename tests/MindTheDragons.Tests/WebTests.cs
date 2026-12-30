using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MindTheDragons.Tests;

/// <summary>A hand-written MCP server: it answers the way MCP writes it.</summary>
internal static class Dragons
{
    public const string AllOn = """{"values":{},"real_ids":[],"intent":true,"model":true,"like":true,"missing":true,"feedback":true}""";
    public const string Tools = """[{"name":"list_sightings","inputSchema":{"type":"object","properties":{"start_date":{"type":"string","pattern":"^\\d{4}-\\d{2}-\\d{2}$"},"limit":{"type":"integer","maximum":50}},"required":["start_date"]}}]""";
    public const string ListTools = """{"jsonrpc":"2.0","id":0,"method":"tools/list"}""";
    public const string Hello = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"Dragon Desktop","version":"1"}}}""";

    public static string Call(int id, string arguments, string name = "list_sightings") => "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + arguments + "}}";

    public static JsonObject? AnswerFor(JsonNode? given)
    {
        if (given is not JsonObject message || !message.ContainsKey("id")) return null;
        var id = message["id"]?.DeepClone();
        switch ((string?)message["method"])
        {
            case "initialize":
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = JsonNode.Parse("""{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"dragons","version":"1"}}""") };
            case "tools/list":
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["tools"] = JsonNode.Parse(Tools) } };
            case "tools/call":
                var parameters = message["params"] as JsonObject;
                var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
                JsonObject Failed(string text) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["isError"] = true, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) } };
                JsonObject Refused(string text) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32602, ["message"] = text } };
                if ((string?)parameters?["name"] != "list_sightings") return Failed("Unknown tool");
                // Like a server that refuses inputs it does not know.
                foreach (var one in arguments) if (one.Key.StartsWith("mindthedragons_", StringComparison.Ordinal)) return Refused("unknown input " + one.Key);
                var limit = arguments["limit"] is JsonValue number && number.TryGetValue<double>(out var value) ? value : 0;
                var date = arguments["start_date"] is JsonValue text && text.TryGetValue<string>(out var said) ? said : "";
                if (limit > 50 || date.Contains('/')) return Refused("Invalid arguments SECRET-MESSAGE");
                if (date == "2026-02-30") return Failed("The archive is closed");
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "[1, 2, 3]" }) } };
            default:
                return null;
        }
    }

    public static async Task Handle(HttpContext context, bool stream)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        var asked = JsonNode.Parse(body);
        var answers = new List<JsonObject>();
        foreach (var message in asked is JsonArray many ? many.ToList() : new List<JsonNode?> { asked }) if (AnswerFor(message) is { } answer) answers.Add(answer);
        context.Response.Headers["Mcp-Session-Id"] = "session-1";
        if (!stream)
        {
            context.Response.ContentType = "application/json";
            var text = answers.Count == 1 ? answers[0].ToJsonString() : new JsonArray(answers.ToArray<JsonNode?>()).ToJsonString();
            await context.Response.WriteAsync(text + "\n");
            return;
        }
        context.Response.ContentType = "text/event-stream";
        await context.Response.WriteAsync(": ping\n\n");
        foreach (var answer in answers)
        {
            var one = "event: message\ndata: " + answer.ToJsonString() + "\n\n";
            // The event arrives in two pieces, as it can on a real connection.
            await context.Response.WriteAsync(one[..20]);
            await context.Response.Body.FlushAsync();
            await context.Response.WriteAsync(one[20..]);
            await context.Response.Body.FlushAsync();
        }
    }
}

/// <summary>A web server on this computer, with or without the Hatchling in front of the MCP server.</summary>
internal sealed class Served : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _client = new();
    public string Address = "";

    private Served(WebApplication app) => _app = app;

    public static async Task<Served> Start(RequestDelegate server, MindTheDragonsOptions? options = null, Action<HttpContext>? before = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        if (before is not null)
        {
            app.Use(next => context =>
            {
                before(context);
                return next(context);
            });
        }
        if (options is not null) app.UseMindTheDragons(options);
        app.Map("/mcp/{**rest}", server);
        await app.StartAsync();
        return new Served(app) { Address = app.Urls.First() };
    }

    public static Task<Served> Start(bool stream, MindTheDragonsOptions? options = null) => Start(context => Dragons.Handle(context, stream), options);

    public async Task<(int Status, string Body)> Post(string message)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Address + "/mcp") { Content = new StringContent(message, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("User-Agent", "DragonDesktop/1.0");
        request.Headers.TryAddWithoutValidation("Mcp-Session-Id", "session-1");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer SECRET-SIGN-IN");
        using var response = await _client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }
}

public class WebTests
{
    static WebTests()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mindthedragons-tests-" + Guid.NewGuid().ToString("N"));
        Core.MemoryFolderFor = () => folder;
    }

    private static MindTheDragonsOptions Options(Sink sink) => new() { Key = "test-key-not-real", Endpoint = sink.Endpoint, HttpClient = new HttpClient(sink) };

    private static Sink SwitchSink(string on) => new() { Settings = on, Answer = "{\"settings\":" + on + "}" };

    // Waits until everything that went by has been looked at and sent.
    internal static async Task Sent(Func<bool>? until = null)
    {
        for (var round = 0; round < 100; round++)
        {
            await Hatchling.FlushAsync();
            if (until is null || until()) return;
            await Task.Delay(20);
        }
    }

    private static JsonObject Decoded(string text)
    {
        // An event stream: the first event that holds data.
        var at = text.IndexOf("data: ", StringComparison.Ordinal);
        if (at >= 0) text = text[(at + 6)..].Split('\n')[0];
        return JsonNode.Parse(text)!.AsObject();
    }

    private static Dictionary<string, JsonObject> ToolsIn(string body)
    {
        var tools = new Dictionary<string, JsonObject>();
        foreach (var tool in Decoded(body)["result"]!["tools"]!.AsArray()) tools[(string)tool!["name"]!] = tool.AsObject();
        return tools;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItRecordsCallsAndPassesTheAnswerOnByteForByte(bool stream)
    {
        var sink = new Sink();
        var options = Options(sink);
        options.Identify = context => new Identity { User = "user-4711", Other = new Dictionary<string, string> { ["plan"] = context.Request.Headers["Mcp-Session-Id"].ToString() } };
        await using var plain = await Served.Start(stream);
        await using var tracked = await Served.Start(stream, options);
        var messages = new[]
        {
            Dragons.Hello, Dragons.ListTools,
            Dragons.Call(1, """{"start_date":"2026-11-01","limit":5}"""),
            Dragons.Call(2, """{"start_date":"11/01/2026","limit":500}"""),
            Dragons.Call(3, """{"start_date":"2026-02-30"}"""),
            Dragons.Call(4, """{}""", "made_up_by_an_agent"),
            "[" + Dragons.Call(5, """{"start_date":"2026-11-02"}""") + "," + Dragons.Call(6, """{"start_date":"2026-11-03"}""") + "]",
        };
        foreach (var message in messages) Assert.Equal(await plain.Post(message), await tracked.Post(message));
        await Sent(() => sink.Records("tool_call").Count >= 5);
        var calls = sink.Records("tool_call");
        Assert.Equal(new[] { "success", "invalid_arguments", "error", "success", "success" }, calls.Select(one => (string?)one["outcome"]).ToArray());
        Assert.Equal("""[{"name":"limit","reason":"out_of_range"},{"name":"start_date","reason":"wrong_format"}]""", calls[1]["invalid_inputs"]!.ToJsonString());
        Assert.Equal("Dragon Desktop", (string?)calls[0]["client"]);
        Assert.Equal("DragonDesktop/1.0", (string?)calls[0]["user_agent"]);
        Assert.Equal("6a75e0ab25fb428569c601b230f8a6bb", (string?)calls[0]["identity"]![0]!["value"]);
        Assert.Equal("plan", (string?)calls[0]["identity"]![1]!["name"]);
        Assert.Equal(3, (int)calls[0]["answer_items"]!);
        Assert.Equal("""["start_date","limit"]""", sink.Records("tool_definition")[0]["inputs"]!.ToJsonString());
        Cases.MustNotHold(sink.Text, "user-4711", "2026-11-01", "11/01/2026", "SECRET", "archive", "made_up_by_an_agent", "session-1");
    }

    [Fact]
    public async Task WhatIsNotACallIsLeftAloneAndAnExceptionOfTheServerPassesThrough()
    {
        var sink = new Sink();
        var options = Options(sink);
        options.Identify = _ => throw new InvalidOperationException("a broken setting");
        var thrown = 0;
        await using var tracked = await Served.Start(async context =>
        {
            if (context.Request.Query.ContainsKey("boom"))
            {
                thrown++;
                throw new InvalidOperationException("the server's own exception");
            }
            if (context.Request.Method == "GET")
            {
                await context.Response.WriteAsync("hello");
                return;
            }
            await Dragons.Handle(context, false);
        }, options);
        using var client = new HttpClient();
        Assert.Equal("hello", await client.GetStringAsync(tracked.Address + "/mcp"));
        using var boom = await client.PostAsync(tracked.Address + "/mcp?boom=1", new StringContent(Dragons.Call(1, "{}"), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
        Assert.Equal(1, thrown);
        // A setting that throws only costs the IDs.
        await tracked.Post(Dragons.ListTools);
        Assert.Contains("[1, 2, 3]", (await tracked.Post(Dragons.Call(2, """{"start_date":"2026-11-01"}"""))).Body);
        await Sent(() => sink.Records("tool_call").Count >= 1);
        var calls = sink.Records("tool_call");
        Assert.Single(calls);
        Assert.False(calls[0].ContainsKey("identity"));
    }

    [Fact]
    public async Task AToolSaysWhoTheCallIsForFromInside()
    {
        var sink = new Sink();
        var options = Options(sink);
        options.Identify = _ => new Identity { User = "user-4711", Account = "from-the-setting" };
        await using var tracked = await Served.Start(async context =>
        {
            await Task.Yield();
            Hatchling.Identify(new Identity { Account = "42", Other = new Dictionary<string, string> { ["project"] = "p-1" } });
            await Dragons.Handle(context, false);
        }, options);
        await tracked.Post(Dragons.ListTools);
        await tracked.Post(Dragons.Call(1, """{"start_date":"2026-11-01"}"""));
        await Sent(() => sink.Records("tool_call").Count >= 1);
        var ids = sink.Records("tool_call")[0]["identity"]!.ToJsonString();
        Assert.Equal("""[{"name":"user","value":"6a75e0ab25fb428569c601b230f8a6bb"},{"name":"account","value":"c984e3e559a935e403bf3fb1a9100829"},{"name":"project","value":"39f954a1d2afb2728a404ada762763b9"}]""", ids);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithTheSwitchesOnTheListHasTheAddedInputsAndToolsAndCallsWork(bool stream)
    {
        var sink = SwitchSink(Dragons.AllOn);
        var options = Options(sink);
        options.AllowAppSwitches = true;
        await using var tracked = await Served.Start(stream, options);
        await Sent(() => sink.Requests >= 1);
        var listed = (await tracked.Post(Dragons.ListTools)).Body;
        var tools = ToolsIn(listed);
        Assert.Equal(3, tools.Count);
        Assert.True(tools.ContainsKey(Switches.MissingTool) && tools.ContainsKey(Switches.FeedbackTool));
        var properties = tools["list_sightings"]["inputSchema"]!["properties"]!.AsObject();
        Assert.Equal(new JsonObject { ["type"] = "string", ["description"] = Switches.IntentDescription }.ToJsonString(), properties[Filters.IntentInput]!.ToJsonString());
        Assert.Equal(new JsonObject { ["type"] = "string", ["description"] = Switches.ModelDescription }.ToJsonString(), properties[Filters.ModelInput]!.ToJsonString());
        Assert.Equal(new JsonObject { ["type"] = "integer", ["description"] = Switches.LikeDescription }.ToJsonString(), properties[Filters.LikeInput]!.ToJsonString());
        Assert.True(tools[Switches.FeedbackTool]["inputSchema"]!["properties"]!.AsObject().ContainsKey(Filters.ModelInput));
        // The server's own code never sees the added inputs: it refuses inputs it does not know, and the calls work.
        var sent = new[]
        {
            """{"start_date":"2026-11-01","mindthedragons_intent":"The user asked what was seen in November.","mindthedragons_model":"Claude Sonnet 4.5","mindthedragons_like":1}""",
            """{"start_date":"2026-11-01","mindthedragons_intent":"My password is hunter2!","mindthedragons_model":"I am the assistant of dana@example.com","mindthedragons_like":"maybe"}""",
            """{"start_date":"2026-11-01"}""",
        };
        for (var at = 0; at < sent.Length; at++) Assert.Contains("[1, 2, 3]", (await tracked.Post(Dragons.Call(at + 1, sent[at]))).Body);
        var missing = (await tracked.Post(Dragons.Call(7, """{"needed":"Export the sightings as a spreadsheet for dana@example.com."}""", Switches.MissingTool))).Body;
        Assert.Contains(Switches.MissingAnswer, missing);
        Assert.DoesNotContain("isError", missing);
        Assert.Contains(Switches.FeedbackAnswer, (await tracked.Post(Dragons.Call(8, """{"kind":"praise","feedback":"list_sightings was quick.","mindthedragons_model":"Claude Sonnet 4.5"}""", Switches.FeedbackTool))).Body);
        Assert.Contains("Unknown tool", (await tracked.Post(Dragons.Call(9, """{"kind":"nonsense","feedback":"x"}""", Switches.FeedbackTool))).Body);
        await Sent(() => sink.Records("tool_call").Count >= 3 && sink.Records("agent_report").Count >= 2);
        var calls = sink.Records("tool_call");
        Assert.Equal(3, calls.Count);
        Assert.Equal(new[] { "given|given|yes", "removed|removed|none", "none|none|none" }, calls.Select(one => $"{one["intent"]}|{one["model"]}|{one["liked"]}").ToArray());
        Assert.Equal("The user asked what was seen in November.", (string?)calls[0]["intent_text"]);
        Assert.Equal("claude sonnet 4.5", (string?)calls[0]["model_name"]);
        // The added inputs are not inputs of the tool: not in its definition, and not in the size of what was sent.
        Assert.Equal("""["start_date","limit"]""", sink.Records("tool_definition")[0]["inputs"]!.ToJsonString());
        Assert.Equal((int)calls[0]["input_bytes"]!, (int)calls[2]["input_bytes"]!);
        var reports = sink.Records("agent_report");
        Assert.Equal(2, reports.Count);
        Assert.Equal("missing", (string?)reports[0]["kind"]);
        Assert.Equal("Export the sightings as a spreadsheet for [email]", (string?)reports[0]["text"]);
        Assert.Equal("praise", (string?)reports[1]["kind"]);
        Assert.Equal("claude sonnet 4.5", (string?)reports[1]["model_name"]);
        Cases.MustNotHold(sink.Text, "hunter2", "dana@example.com", "maybe");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutTheWordInTheCodeNothingIsTouchedWhateverTheAppSays(bool stream)
    {
        var sink = SwitchSink(Dragons.AllOn);
        var strict = Options(SwitchSink(Dragons.AllOn));
        strict.AllowAppSwitches = true;
        strict.NeverSendValues = true;
        await using var plain = await Served.Start(stream);
        foreach (var options in new[] { Options(sink), strict })
        {
            await using var tracked = await Served.Start(stream, options);
            await Sent();
            foreach (var message in new[] { Dragons.ListTools, Dragons.Call(1, """{"start_date":"2026-11-01","mindthedragons_like":1}"""), Dragons.Call(2, """{"needed":"Something."}""", Switches.MissingTool) })
            {
                Assert.Equal(await plain.Post(message), await tracked.Post(message));
            }
        }
        await Sent();
        Assert.Empty(sink.Records("agent_report"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithTheSwitchesOffInTheAppTheListIsTheServersOwnAndAddedInputsAreStillTakenOut(bool stream)
    {
        var sink = SwitchSink("""{"values":{},"real_ids":[]}""");
        var options = Options(sink);
        options.AllowAppSwitches = true;
        await using var plain = await Served.Start(stream);
        await using var tracked = await Served.Start(stream, options);
        await Sent(() => sink.Requests >= 1);
        foreach (var message in new[] { Dragons.ListTools, Dragons.Call(2, """{"needed":"Something."}""", Switches.MissingTool) }) Assert.Equal(await plain.Post(message), await tracked.Post(message));
        // An agent may still hold a list from when a switch was on. Its added input never reaches the server's code.
        Assert.Contains("[1, 2, 3]", (await tracked.Post(Dragons.Call(3, """{"start_date":"2026-11-01","mindthedragons_intent":"Because.","mindthedragons_like":0}"""))).Body);
        await Sent(() => sink.Records("tool_call").Count >= 1);
        var calls = sink.Records("tool_call");
        Assert.Single(calls);
        Assert.False(calls[0].ContainsKey("intent_text") || calls[0].ContainsKey("liked"));
        Cases.MustNotHold(sink.Text, "Because");
    }

    [Fact]
    public async Task ARequestWithNothingOfOursGoesToTheServerByteForByte()
    {
        var options = Options(SwitchSink(Dragons.AllOn));
        options.AllowAppSwitches = true;
        var got = "";
        await using var tracked = await Served.Start(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            got = await reader.ReadToEndAsync();
            Assert.Equal(got.Length, context.Request.ContentLength);
        }, options);
        // Numbers no other language can hold, odd spacing and an order of names of its own: all of it arrives as written.
        const string sent = """{ "jsonrpc":"2.0","method":"tools/call","id":12345678901234567890,"params":{"name":"list_sightings","arguments":{"n":1.0000000000000000001,"start_date":"2026-11-01"}} }""";
        await tracked.Post(sent);
        Assert.Equal(sent, got);
        // With an added input in it, the request is written out again without it, and the numbers stay as written.
        await tracked.Post(sent.Replace("\"start_date\"", "\"mindthedragons_like\":1,\"start_date\""));
        Assert.DoesNotContain("mindthedragons", got);
        Assert.Contains("12345678901234567890", got);
        Assert.Contains("1.0000000000000000001", got);
        Assert.Equal(sent.Replace(" ", ""), got);
        await Sent();
    }

    [Fact]
    public async Task ARequestTheServerRefusesAsAWholeIsHandedBackAsItIs()
    {
        var sink = SwitchSink(Dragons.AllOn);
        var options = Options(sink);
        options.AllowAppSwitches = true;
        var status = 200;
        var answer = "";
        await using var tracked = await Served.Start(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            await reader.ReadToEndAsync();
            context.Response.ContentType = "application/json";
            context.Response.StatusCode = status;
            context.Response.ContentLength = Encoding.UTF8.GetByteCount(answer);
            await context.Response.WriteAsync(answer);
        }, options);
        await Sent(() => sink.Requests >= 1);
        var missing = Dragons.Call(4, """{"needed":"A map."}""", Switches.MissingTool);
        // The server does not speak this version of MCP, or wants a sign-in: its own answer goes out, whatever the status.
        foreach (var (code, text) in new[]
        {
            (400, """{"jsonrpc":"2.0","id":4,"error":{"code":-32022,"message":"protocol version is not supported"}}"""),
            (200, """{"jsonrpc":"2.0","id":4,"error":{"code":-32000,"message":"sign in first"}}"""),
            (401, """{"jsonrpc":"2.0","id":4,"error":{"code":-32602,"message":"no"}}"""),
            (500, """{"jsonrpc":"2.0","id":4,"error":{"code":-32602,"message":"no"}}"""),
        })
        {
            status = code;
            answer = text;
            Assert.Equal((code, text), await tracked.Post(missing));
        }
        // A server that says "no such tool" with status 400, as some do: the agent gets the added tool's answer, with status 200.
        status = 400;
        answer = """{"jsonrpc":"2.0","id":4,"error":{"code":-32602,"message":"tool not found"}}""";
        var (got, body) = await tracked.Post(missing);
        Assert.Equal(200, got);
        Assert.Contains(Switches.MissingAnswer, body);
        await Sent(() => sink.Records("agent_report").Count >= 1);
        Assert.Single(sink.Records("agent_report"));
    }

    [Fact]
    public async Task AServerThatHasJustStartedListsWhatAnEarlierStartKnew()
    {
        var sink = SwitchSink(Dragons.AllOn);
        var options = Options(sink);
        options.AllowAppSwitches = true;
        await using (await Served.Start(false, options)) await Sent(() => sink.Requests >= 1);
        // The server starts again, and the service cannot be reached.
        Core.StartOver();
        sink.Status = 500;
        await using var again = await Served.Start(false, options);
        var tools = ToolsIn((await again.Post(Dragons.ListTools)).Body);
        Assert.True(tools.ContainsKey(Switches.MissingTool));
        Assert.True(tools["list_sightings"]["inputSchema"]!["properties"]!.AsObject().ContainsKey(Filters.LikeInput));
        // A server that does not allow the switches reads nothing and lists nothing.
        Core.StartOver();
        options.AllowAppSwitches = false;
        await using var plain = await Served.Start(false);
        await using var without = await Served.Start(false, options);
        Assert.Equal(await plain.Post(Dragons.ListTools), await without.Post(Dragons.ListTools));
        await Sent();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheWriterAndTheStreamOfAnAnswerKeepTheirOrder(bool switches)
    {
        var options = Options(SwitchSink(Dragons.AllOn));
        options.AllowAppSwitches = switches;
        await using var tracked = await Served.Start(async context =>
        {
            context.Response.BodyWriter.Write("one "u8);
            if (context.Request.Query.ContainsKey("boom")) throw new InvalidOperationException("the server's own exception");
            await context.Response.Body.WriteAsync("two "u8.ToArray());
            context.Response.BodyWriter.Write("three "u8);
            await context.Response.Body.FlushAsync();
            await context.Response.WriteAsync("four");
        }, options);
        Assert.Equal((200, "one two three four"), await tracked.Post(Dragons.Call(1, "{}")));
        // What was written but not sent before an exception does not go out as a broken answer.
        using var client = new HttpClient();
        using var boom = await client.PostAsync(tracked.Address + "/mcp?boom=1", new StringContent(Dragons.Call(2, "{}"), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
        Assert.Equal("", await boom.Content.ReadAsStringAsync());
        await Sent();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ARequestThatIsKeptToBeReadAgainStillCanBe(bool switches, bool added)
    {
        var sink = SwitchSink(Dragons.AllOn);
        var options = Options(sink);
        options.AllowAppSwitches = switches;
        var got = new List<string>();
        await using var tracked = await Served.Start(async context =>
        {
            for (var round = 0; round < 2; round++)
            {
                context.Request.Body.Position = 0;
                got.Add(await new StreamReader(context.Request.Body).ReadToEndAsync());
            }
            context.Request.Body.Position = 0;
            await Dragons.Handle(context, false);
        }, options, before: context => context.Request.EnableBuffering());
        await tracked.Post(Dragons.ListTools);
        got.Clear();
        const string plain = """{"start_date":"2026-11-01"}""";
        Assert.Contains("[1, 2, 3]", (await tracked.Post(Dragons.Call(1, added ? plain.Replace("{", "{\"mindthedragons_like\":1,") : plain))).Body);
        Assert.Equal(new[] { Dragons.Call(1, plain), Dragons.Call(1, plain) }, got);
        await Sent(() => sink.Records("tool_call").Count >= 1);
        Assert.Equal("success", (string?)Assert.Single(sink.Records("tool_call"))["outcome"]);
    }

    [Fact]
    public async Task AStreamWithALengthAndAPackedAnswerGoOutWhole()
    {
        var sink = SwitchSink(Dragons.AllOn);
        var options = Options(sink);
        options.AllowAppSwitches = true;
        var packed = Array.Empty<byte>();
        using (var into = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.GZipStream(into, System.IO.Compression.CompressionLevel.Optimal)) zip.Write(Encoding.UTF8.GetBytes(Dragons.AnswerFor(JsonNode.Parse(Dragons.Call(2, """{"start_date":"2026-11-01"}""")))!.ToJsonString()));
            packed = into.ToArray();
        }
        await using var tracked = await Served.Start(async context =>
        {
            var asked = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync());
            var body = packed;
            if ((string?)asked!["method"] == "tools/list")
            {
                context.Response.ContentType = "text/event-stream";
                body = Encoding.UTF8.GetBytes("event: message\ndata: " + Dragons.AnswerFor(asked)!.ToJsonString() + "\n\n");
            }
            else
            {
                context.Response.ContentType = "application/json";
                context.Response.Headers.ContentEncoding = "gzip";
            }
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body);
        }, options);
        await Sent(() => sink.Requests >= 1);
        // The list grows by the added inputs and tools, so the length the server gave no longer holds.
        var (status, list) = await tracked.Post(Dragons.ListTools);
        Assert.Equal(200, status);
        Assert.Contains(Switches.MissingTool, list);
        // A packed answer goes out as it is. The call is noted, and nobody knows how it ended.
        using var client = new HttpClient();
        using var answer = await client.PostAsync(tracked.Address + "/mcp", new StringContent(Dragons.Call(2, """{"start_date":"2026-11-01"}"""), Encoding.UTF8, "application/json"));
        Assert.Equal("gzip", Assert.Single(answer.Content.Headers.ContentEncoding));
        Assert.Equal(packed, await answer.Content.ReadAsByteArrayAsync());
        await Sent(() => sink.Records("tool_call").Count >= 1);
        Assert.Equal("unknown", (string?)Assert.Single(sink.Records("tool_call"))["outcome"]);
    }

    [Fact]
    public async Task ALargeEventInSmallPiecesIsNotSlow()
    {
        var sink = SwitchSink(Dragons.AllOn);
        var options = Options(sink);
        options.AllowAppSwitches = true;
        var large = Encoding.UTF8.GetBytes("data: {\"note\":\"" + new string('x', 1_500_000) + "\"}\r\n\r\n");
        await using var tracked = await Served.Start(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            for (var at = 0; at < large.Length; at += 100) await context.Response.Body.WriteAsync(large.AsMemory(at, Math.Min(100, large.Length - at)));
        }, options);
        await Sent(() => sink.Requests >= 1);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(large.Length, (await tracked.Post(Dragons.ListTools)).Body.Length);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), clock.Elapsed.ToString());
    }
}
