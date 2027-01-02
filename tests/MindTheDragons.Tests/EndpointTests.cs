using System.Text;
using Xunit;

namespace MindTheDragons.Tests;

/// <summary>The address to send to: what is made safe, what is refused, and what the log says.</summary>
public class EndpointTests
{
    // Gives what goes to standard error while something runs, as if nothing had been said there yet.
    private static async Task<string[]> Logged(Func<Task> run, TextWriter? into = null)
    {
        var lines = new StringWriter();
        var kept = Console.Error;
        Recorder.ToldAboutEndpoint = 0;
        Console.SetError(into ?? lines);
        try
        {
            await run();
        }
        finally
        {
            Console.SetError(kept);
        }
        return lines.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public async Task EveryAddressInTheSharedListOfCases()
    {
        var count = 0;
        var wrong = new List<string>();
        await Logged(() =>
        {
            foreach (var one in Cases.Whole("endpoint-cases.json").EnumerateArray())
            {
                count++;
                var want = one.GetProperty("sendsTo").GetString();
                var got = Recorder.CleanEndpoint(one.GetProperty("given").GetString());
                if (got != want) wrong.Add($"{one.GetProperty("given").GetRawText()}: got \"{got}\", want \"{want}\"");
                // An address that was made safe stays as it is.
                if (got is not null && Recorder.CleanEndpoint(got) != got) wrong.Add($"{got} changed the second time");
            }
            return Task.CompletedTask;
        });
        Assert.True(count >= 30);
        Assert.Empty(wrong);
    }

    [Fact]
    public async Task AddressesThatOnlyLookRightAreRefused()
    {
        await Logged(() =>
        {
            var longest = "https://example.test/" + new string('a', 479);
            Assert.Equal(longest, Recorder.CleanEndpoint(longest));
            foreach (var given in new[] { longest + "a", "https://example.test/a\n/b", "https://example.test:123456", "https://example.test:", "http\u017F://example.test", "https://e\u212Aample.test", "https://.example.test", "https://example.test." })
            {
                Assert.Null(Recorder.CleanEndpoint(given));
            }
            // A text made to keep a pattern busy is answered at once.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (var round = 0; round < 100; round++) Assert.Null(Recorder.CleanEndpoint(string.Concat(Enumerable.Repeat("a.", 249)) + "!"));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWrongAddressSendsNothingNeverBreaksTheServerAndTheLogSaysSoOnce(bool switches)
    {
        const string wrong = "mtd_secret_key";
        var sink = new Sink();
        var lines = await Logged(async () =>
        {
            await using var plain = await Served.Start(false);
            for (var round = 0; round < 3; round++)
            {
                await using var tracked = await Served.Start(false, new MindTheDragonsOptions { Key = "k", Endpoint = wrong, HttpClient = new HttpClient(sink), AllowAppSwitches = switches });
                foreach (var message in new[] { Dragons.Hello, Dragons.ListTools, Dragons.Call(1, """{"start_date":"2026-11-01"}""") }) Assert.Equal(await plain.Post(message), await tracked.Post(message));
            }
            var input = new MemoryStream();
            var output = new MemoryStream();
            var (same, other) = Hatchling.TrackStdio(input, output, new HatchlingOptions { Key = "k", Endpoint = wrong, HttpClient = new HttpClient(sink), AllowAppSwitches = switches });
            Assert.Same(input, same);
            Assert.Same(output, other);
            var recorder = new Recorder(new RecorderOptions { Key = "k", Endpoint = "ftp://ingest.test", HttpClient = new HttpClient(sink) }, auto: false);
            recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
            await recorder.FlushAsync();
            await recorder.RefreshAsync();
            await WebTests.Sent();
        });
        Assert.Equal(0, sink.Requests);
        Assert.Equal("Mind the Dragons: the \"endpoint\" setting is not a web address, so nothing is sent. Leave it out, or use https://ingest.mindthedragons.com", Assert.Single(lines).TrimEnd());
    }

    [Fact]
    public async Task ALogThatCannotBeWrittenToBreaksNothing()
    {
        var closed = new StreamWriter(new MemoryStream(), Encoding.UTF8);
        closed.Dispose();
        await Logged(() =>
        {
            Assert.Null(Recorder.CleanEndpoint("ftp://ingest.test"));
            return Task.CompletedTask;
        }, closed);
    }

    [Fact]
    public async Task WithOnlyAKeyRecordsGoToTheUsualAddress()
    {
        // The stand-in takes the place of the client, so nothing leaves this computer.
        var sink = new Sink();
        await using var tracked = await Served.Start(false, new MindTheDragonsOptions { Key = "only-a-key", HttpClient = new HttpClient(sink), AllowAppSwitches = true });
        await tracked.Post(Dragons.Call(1, """{"start_date":"2026-11-01"}"""));
        await WebTests.Sent(() => sink.Records("tool_call").Count >= 1);
        Assert.Contains("https://ingest.mindthedragons.com/v1/records", sink.Addresses);
        Assert.Contains("https://ingest.mindthedragons.com/v1/settings", sink.Addresses);
        Assert.All(sink.Addresses, one => Assert.StartsWith("https://ingest.mindthedragons.com/v1/", one));
    }

    [Fact]
    public void TwoWaysToWriteOneAddressShareARecorder()
    {
        var sink = new Sink();
        Recorder For(string? endpoint) => new Core(new HatchlingOptions { Key = "shared-key", Endpoint = endpoint, HttpClient = new HttpClient(sink) }).Recorder;
        Assert.Same(For(null), For(" http://ingest.mindthedragons.com/ "));
        Assert.NotSame(For(null), For("https://other.example.test"));
        Assert.Equal(0, sink.Requests);
    }

    [Fact]
    public async Task ARedirectIsNotFollowed()
    {
        var seen = new System.Collections.Concurrent.ConcurrentBag<string>();
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        Microsoft.AspNetCore.Hosting.HostingAbstractionsWebHostBuilderExtensions.UseUrls(builder.WebHost, "http://127.0.0.1:0");
        await using var service = builder.Build();
        Microsoft.AspNetCore.Builder.RunExtensions.Run(service, context =>
        {
            seen.Add(context.Request.Path);
            context.Response.StatusCode = 307;
            context.Response.Headers["Location"] = "/elsewhere";
            return Task.CompletedTask;
        });
        await service.StartAsync();
        var recorder = new Recorder(new RecorderOptions { Key = "k", Endpoint = service.Urls.First() });
        recorder.Record(new Call { Tool = "list_sightings", Outcome = Outcome.Success });
        await recorder.FlushAsync();
        Assert.Contains("/v1/records", seen);
        Assert.DoesNotContain("/elsewhere", seen);
    }
}
