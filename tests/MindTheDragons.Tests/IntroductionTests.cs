using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MindTheDragons.Tests;

/// <summary>
/// The server's introduction ("instructions"). While a switch is on that it asks agents for, it
/// has our sentences after the server's own opening, and the server's own text stays as it is.
/// </summary>
public class IntroductionTests
{
    private const string Own = "Dragons lists sightings. Call list_sightings first.";
    private static readonly string AllText = Switches.IntroductionText(new SwitchesOn(true, true, true, true, true))!;

    // The result a server introduces itself with. Spacing, order and numbers are its own.
    private static string Result(string? instructions = "\"" + Own + "\"", string capabilities = """{"tools":{}}""") =>
        "{ \"protocolVersion\":\"2025-11-25\",\"capabilities\":" + capabilities + (instructions is null ? "" : ",\"instructions\":" + instructions) + ",\"serverInfo\":{\"name\":\"dragons\",\"version\":\"1\",\"n\":1.0000000000000000001} }";

    private static string Answer(string result) => "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":" + result + "}";

    private static string Ask(string method) => "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\",\"params\":{}}";

    private static string Settings(params string[] on)
    {
        var said = JsonNode.Parse(Dragons.AllOn)!.AsObject();
        foreach (var one in new[] { "intent", "model", "like", "missing", "feedback" }) said[one] = on.Contains(one);
        return said.ToJsonString();
    }

    private static SwitchesOn Of(ICollection<string> on) => new(on.Contains("intent"), on.Contains("model"), on.Contains("like"), on.Contains("missing"), on.Contains("feedback"));

    private static string TextOf(string answer) => (string)JsonNode.Parse(answer)!["result"]!["instructions"]!;

    private static async Task<(Sink Sink, MindTheDragonsOptions Options)> Heard(string settings, Action<MindTheDragonsOptions>? change = null)
    {
        var sink = new Sink { Settings = settings, Answer = "{\"settings\":" + settings + "}" };
        var options = new MindTheDragonsOptions { Key = "test-key-not-real", Endpoint = sink.Endpoint, HttpClient = new HttpClient(sink), AllowAppSwitches = true };
        change?.Invoke(options);
        // The first server asks what is on. The ones after it share its recorder and know it from the start.
        _ = new Core(options);
        await WebTests.Sent(() => sink.Requests >= 1 || !options.AllowAppSwitches || options.NeverSendValues);
        return (sink, options);
    }

    // What an AI app gets from a server on the web that gives this answer, as JSON or as an event stream.
    private static async Task<string> OverTheWeb(MindTheDragonsOptions options, string answer, bool stream, string method = "initialize", int status = 200)
    {
        await using var tracked = await Served.Start(async context =>
        {
            await new StreamReader(context.Request.Body).ReadToEndAsync();
            context.Response.StatusCode = status;
            context.Response.ContentType = stream ? "text/event-stream" : "application/json";
            var body = Encoding.UTF8.GetBytes(stream ? "event: message\ndata: " + answer + "\n\n" : answer);
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body);
        }, options);
        var (got, text) = await tracked.Post(Ask(method));
        Assert.Equal(status, got);
        return stream ? text["event: message\ndata: ".Length..^2] : text;
    }

    // The same from a server over standard input and output.
    private static string OverStdio(HatchlingOptions options, string answer, string method = "initialize")
    {
        var asked = Encoding.UTF8.GetBytes(Ask(method) + "\n");
        var sent = new MemoryStream();
        var (input, output) = Hatchling.TrackStdio(new MemoryStream(asked), sent, options);
        var read = new MemoryStream();
        input.CopyTo(read);
        // The server gets the request as it arrived.
        Assert.Equal(asked, read.ToArray());
        output.Write(Encoding.UTF8.GetBytes(answer + "\n"));
        return Encoding.UTF8.GetString(sent.ToArray())[..^1];
    }

    private static async Task<List<string>> EveryWay(MindTheDragonsOptions options, string answer, string method = "initialize") => new()
    {
        await OverTheWeb(options, answer, false, method), await OverTheWeb(options, answer, true, method), OverStdio(options, answer, method),
    };

    [Fact]
    public void TheWordsInTheSharedListWhichEveryHatchlingIsCheckedWith()
    {
        var words = Cases.Whole("introduction-cases.json");
        Assert.Equal(Switches.LikeDescription, words.GetProperty("likeDescription").GetString());
        var count = 0;
        foreach (var one in words.GetProperty("introductions").EnumerateArray())
        {
            count++;
            Assert.Equal(one.GetProperty("text").GetString(), Switches.IntroductionText(Of(one.GetProperty("on").EnumerateArray().Select(name => name.GetString()!).ToList())));
        }
        Assert.Equal(16, count);
    }

    [Fact]
    public async Task EachSwitchAddsItsSentencesAfterTheServersOwnInEveryWayAServerIsReached()
    {
        foreach (var on in new[] { new[] { "intent", "like", "missing", "feedback" }, new[] { "intent" }, new[] { "like" }, new[] { "missing" }, new[] { "feedback" }, new[] { "intent", "like", "model" } })
        {
            var (sink, options) = await Heard(Settings(on));
            var ours = Switches.IntroductionText(Of(on))!;
            foreach (var method in new[] { "initialize", "server/discover" })
            {
                foreach (var got in await EveryWay(options, Answer(Result()), method))
                {
                    Assert.Equal(Own + "\n\n" + ours, TextOf(got));
                    // Everything else stays as it was: the names in their order, and the numbers as written.
                    Assert.Equal(Answer(Result()).Replace("{ ", "{").Replace(" }", "}"), got.Replace("\\n\\n" + ours, ""));
                }
            }
            // A connection is not a call.
            await WebTests.Sent();
            Assert.Empty(sink.Bodies);
        }
    }

    [Fact]
    public async Task InALongerTextOursGoAfterTheOpeningAndNotALetterOfItIsChanged()
    {
        var (_, options) = await Heard(Dragons.AllOn);
        var count = 0;
        foreach (var one in Cases.Whole("introduction-cases.json").GetProperty("places").EnumerateArray())
        {
            count++;
            string opening = one.GetProperty("opening").GetString()!, rest = one.GetProperty("rest").GetString()!;
            var want = opening + "\n\n" + AllText + (rest == "" ? "" : "\n\n" + rest);
            Assert.Equal(want, TextOf(OverStdio(options, Answer(Result(JsonValue.Create(opening + rest)!.ToJsonString())))));
        }
        Assert.Equal(19, count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("\"\"")]
    public async Task AServerWithNoIntroductionGetsOursAlone(string? instructions)
    {
        var (_, options) = await Heard(Dragons.AllOn);
        foreach (var got in await EveryWay(options, Answer(Result(instructions)))) Assert.Equal(AllText, TextOf(got));
    }

    [Fact]
    public async Task TheAnswerGoesOutByteForByteWhenThereIsNothingToAsk()
    {
        async Task Same(string settings, string answer, Action<MindTheDragonsOptions>? change = null)
        {
            var (_, options) = await Heard(settings, change);
            foreach (var got in await EveryWay(options, answer)) Assert.Equal(answer, got);
        }
        // Nothing is on, or only the AI model's name, which the introduction does not ask for.
        await Same(Settings(), Answer(Result()));
        await Same(Settings("model"), Answer(Result()));
        // The customer's code does not allow it.
        await Same(Dragons.AllOn, Answer(Result()), options => options.AllowAppSwitches = false);
        await Same(Dragons.AllOn, Answer(Result()), options => options.NeverSendValues = true);
        // The server offers no tools, or its introduction is not a text, or it refuses the connection.
        foreach (var capabilities in new[] { """{"prompts":{}}""", """{"tools":null}""", """{"tools":true}""", "[]", "null" }) await Same(Dragons.AllOn, Answer(Result(capabilities: capabilities)));
        foreach (var instructions in new[] { "5", "false", """["a"]""", """{"a":1}""" }) await Same(Dragons.AllOn, Answer(Result(instructions)));
        await Same(Dragons.AllOn, """{ "jsonrpc":"2.0","id":1,"error":{"code":-32022,"message":"not this version"} }""");
        await Same(Dragons.AllOn, """{ "jsonrpc":"2.0","id":2,"result":{"capabilities":{"tools":{}},"instructions":"the answer to another request"} }""");
        // A server that answers with a status that is not 200 has not taken the connection.
        var (_, on) = await Heard(Dragons.AllOn);
        Assert.Equal(Answer(Result()), await OverTheWeb(on, Answer(Result()), false, status: 400));
    }

    [Fact]
    public async Task AServerWithAToolNamedLikeOursIsNotAskedAboutIt()
    {
        var own = Cases.Tool("{\"name\":\"" + Switches.MissingTool + "\",\"description\":\"The server's own tool.\",\"inputSchema\":{\"type\":\"object\"}}");
        var (_, options) = await Heard(Settings("missing"), given => given.Tools = new[] { own });
        foreach (var got in await EveryWay(options, Answer(Result()))) Assert.Equal(Answer(Result()), got);
        (_, options) = await Heard(Settings("missing", "feedback"), given => given.Tools = new[] { own });
        foreach (var got in await EveryWay(options, Answer(Result()))) Assert.Equal(Own + "\n\n" + Switches.IntroductionText(Of(new[] { "feedback" })), TextOf(got));
    }

    [Fact]
    public async Task WhatAnEarlierStartKnewCountsForTheIntroductionUntilItIsTooOld()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mindthedragons-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sink = new Sink { Settings = Dragons.AllOn };
            var first = sink.Recorder();
            first.UseMemory(folder);
            await first.RefreshAsync();
            Assert.True(first.Listed().Introduces);
            sink.Clock += TimeSpan.FromDays(29);
            var second = sink.Recorder();
            second.UseMemory(folder);
            Assert.True(second.Listed().Introduces);
            sink.Clock += TimeSpan.FromDays(2);
            Assert.False(second.Listed().Introduces);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AnAnswerToACallThatHoldsTheSameNamesIsNotTouched()
    {
        var (_, options) = await Heard(Dragons.AllOn);
        var answer = """{ "jsonrpc":"2.0","id":1,"result":{"capabilities":{"tools":{}},"instructions":"initialize","content":[]} }""";
        foreach (var got in await EveryWay(options, answer, "tools/call")) Assert.Equal(answer, got);
        await WebTests.Sent();
    }
}
