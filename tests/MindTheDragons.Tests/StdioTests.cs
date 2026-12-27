using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MindTheDragons.Tests;

public class StdioTests
{
    [Fact]
    public async Task AServerOverStandardInputAndOutput()
    {
        var sink = new Sink { Settings = Dragons.AllOn, Answer = "{\"settings\":" + Dragons.AllOn + "}" };
        var options = new HatchlingOptions
        {
            Key = "test-key-not-real", Endpoint = sink.Endpoint, HttpClient = new HttpClient(sink), AllowAppSwitches = true,
            Identify = () => new Identity { User = "user-4711" },
        };
        // A hand-written server that reads a line, answers a line.
        var toServer = new Pipe();
        var toApp = new Pipe();
        var (input, output) = Hatchling.TrackStdio(toServer.Reader.AsStream(), toApp.Writer.AsStream(), options);
        await WebTests.Sent(() => sink.Requests >= 1);
        var server = Task.Run(async () =>
        {
            using var reader = new StreamReader(input, Encoding.UTF8);
            while (await reader.ReadLineAsync() is { } line)
            {
                if (Dragons.AnswerFor(JsonNode.Parse(line)) is not { } answer) continue;
                var text = Encoding.UTF8.GetBytes(answer.ToJsonString());
                // The answer is written in two pieces, as it can be.
                await output.WriteAsync(text.AsMemory(0, 10));
                await output.WriteAsync(text.AsMemory(10));
                await output.WriteAsync("\n"u8.ToArray());
                await output.FlushAsync();
            }
            await output.DisposeAsync();
        });
        var app = toServer.Writer.AsStream();
        foreach (var message in new[]
        {
            Dragons.Hello, Dragons.ListTools,
            Dragons.Call(1, """{"start_date":"2026-11-01","mindthedragons_like":1}"""),
            Dragons.Call(2, """{"start_date":"11/01/2026","limit":500}"""),
            Dragons.Call(3, """{"needed":"A map of the sightings."}""", Switches.MissingTool),
        })
        {
            await app.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"));
        }
        await app.DisposeAsync();
        using var answers = new StreamReader(toApp.Reader.AsStream(), Encoding.UTF8);
        var got = (await answers.ReadToEndAsync()).Trim().Split('\n');
        await server;
        Assert.Equal(5, got.Length);
        var tools = JsonNode.Parse(got[1])!["result"]!["tools"]!.AsArray();
        Assert.Equal(3, tools.Count);
        Assert.True(tools[0]!["inputSchema"]!["properties"]!.AsObject().ContainsKey(Filters.LikeInput));
        Assert.Contains("[1, 2, 3]", got[2]);
        Assert.Contains("-32602", got[3]);
        Assert.Contains(Switches.MissingAnswer, got[4]);
        await WebTests.Sent(() => sink.Records("tool_call").Count >= 2 && sink.Records("agent_report").Count >= 1);
        var calls = sink.Records("tool_call");
        Assert.Equal(2, calls.Count);
        Assert.Equal("success|yes|Dragon Desktop", $"{calls[0]["outcome"]}|{calls[0]["liked"]}|{calls[0]["client"]}");
        Assert.Equal("invalid_arguments", (string?)calls[1]["outcome"]);
        Assert.Equal("""[{"name":"user","value":"6a75e0ab25fb428569c601b230f8a6bb"}]""", calls[0]["identity"]!.ToJsonString());
        var reports = sink.Records("agent_report");
        Assert.Single(reports);
        Assert.Equal("A map of the sightings.", (string?)reports[0]["text"]);
        Cases.MustNotHold(sink.Text, "user-4711", "2026-11-01", "11/01/2026");
    }

    [Fact]
    public async Task WithoutTheSwitchesEveryLineGoesByAsItIs()
    {
        var sink = new Sink();
        var toServer = new MemoryStream(Encoding.UTF8.GetBytes(Dragons.Hello + "\r\n" + Dragons.ListTools + "\n" + Dragons.Call(1, """{ "start_date" : "2026-11-01" , "n":1.0000000000000000001}""") + "\nno line end"));
        var toApp = new MemoryStream();
        var (input, output) = Hatchling.TrackStdio(toServer, toApp, new HatchlingOptions { Key = "test-key-not-real", Endpoint = sink.Endpoint, HttpClient = new HttpClient(sink) });
        var read = new MemoryStream();
        await input.CopyToAsync(read);
        Assert.Equal(toServer.ToArray(), read.ToArray());
        var answers = Dragons.AnswerFor(JsonNode.Parse(Dragons.ListTools))!.ToJsonString() + "\n" + Dragons.AnswerFor(JsonNode.Parse(Dragons.Call(1, """{"start_date":"2026-11-01"}""")))!.ToJsonString() + "\r\n";
        output.Write(Encoding.UTF8.GetBytes(answers));
        Assert.Equal(answers, Encoding.UTF8.GetString(toApp.ToArray()));
        await WebTests.Sent(() => sink.Records("tool_call").Count >= 1);
        Assert.Equal("Dragon Desktop", (string?)sink.Records("tool_call")[0]["client"]);
        // With no key it hands back what it was given.
        var (same, other) = Hatchling.TrackStdio(toServer, toApp, new HatchlingOptions { Endpoint = sink.Endpoint });
        Assert.Same(toServer, same);
        Assert.Same(toApp, other);
    }

    [Fact]
    public async Task ACallIsRecordedWhenItsResultArrivesNotWhenTheStreamCloses()
    {
        var sink = new Sink();
        var hold = new TaskCompletionSource();
        await using var tracked = await Served.Start(async context =>
        {
            await Dragons.Handle(context, true);
            if (context.Request.Headers.ContainsKey("X-Hold")) await hold.Task;
        }, new MindTheDragonsOptions { Key = "test-key-not-real", Endpoint = sink.Endpoint, HttpClient = new HttpClient(sink), Identify = _ => new Identity { User = "user-4711" } });
        await tracked.Post(Dragons.ListTools);
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, tracked.Address + "/mcp") { Content = new StringContent(Dragons.Call(1, """{"start_date":"2026-11-01"}"""), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hold", "1");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await WebTests.Sent(() => sink.Records("tool_call").Count >= 1);
        var calls = sink.Records("tool_call");
        hold.SetResult();
        Assert.Single(calls);
        Assert.Equal("6a75e0ab25fb428569c601b230f8a6bb", (string?)calls[0]["identity"]![0]!["value"]);
        await response.Content.ReadAsStringAsync();
        await WebTests.Sent();
        Assert.Single(sink.Records("tool_call"));
    }
}
