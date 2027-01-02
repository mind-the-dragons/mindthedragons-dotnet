// What the tests share: a stand-in for the ingest service, and the lists of cases.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MindTheDragons.Tests;

/// <summary>Stands in for the ingest service. It keeps every request and answers what a test tells it to.</summary>
internal sealed class Sink : HttpMessageHandler
{
    private static int _count;
    private readonly object _lock = new();
    public readonly List<string> Methods = new();
    public readonly List<string> Addresses = new();
    public readonly List<Dictionary<string, string>> Headers = new();
    public readonly List<string> Bodies = new();
    public string Answer = "{}";
    public string Settings = "{}";
    public int Status = 200;
    public DateTimeOffset Clock = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);
    public readonly string Endpoint = "http://ingest-" + Interlocked.Increment(ref _count) + ".test";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock)
        {
            Methods.Add(request.Method.Method);
            Addresses.Add(request.RequestUri!.ToString());
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var one in request.Headers) headers[one.Key] = string.Join(",", one.Value);
            Headers.Add(headers);
            if (request.Method == HttpMethod.Post) Bodies.Add(body);
            return new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent(request.Method == HttpMethod.Get ? Settings : Answer, Encoding.UTF8, "application/json") };
        }
    }

    public int Requests
    {
        get { lock (_lock) return Methods.Count; }
    }

    public string Text
    {
        get { lock (_lock) return string.Join("\n", Bodies); }
    }

    public List<JsonObject> Records(string? kind = null)
    {
        var records = new List<JsonObject>();
        lock (_lock)
        {
            foreach (var body in Bodies)
            {
                foreach (var record in JsonNode.Parse(body)!["records"]!.AsArray())
                {
                    if (kind is null || (string?)record!["type"] == kind) records.Add(record!.AsObject());
                }
            }
        }
        return records;
    }

    public Recorder Recorder(RecorderOptions? options = null)
    {
        options ??= new RecorderOptions();
        options.Key = "test-key-not-real";
        options.Endpoint = Endpoint;
        options.HttpClient = new HttpClient(this);
        options.Now = () => Clock;
        return new Recorder(options, auto: false);
    }
}

internal static class Cases
{
    public const string Sightings = """{"name":"list_sightings","description":"List dragon sightings — from a start date on.","inputSchema":{"type":"object","properties":{"start_date":{"type":"string"},"limit":{"type":"integer","minimum":1,"maximum":50.5,"default":10}},"required":["start_date"]}}""";

    public static JsonObject Tool(string text = Sightings) => JsonNode.Parse(text)!.AsObject();

    /// <summary>Reads one of the lists of cases that every Hatchling and the ingest service share.</summary>
    public static JsonElement.ArrayEnumerator Read(string name) => Whole(name).GetProperty("cases").EnumerateArray();

    /// <summary>Reads one of the shared files as it is.</summary>
    public static JsonElement Whole(string name)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            foreach (var path in new[] { Path.Combine(folder.FullName, "tests", "cases", name), Path.Combine(folder.FullName, name) })
            {
                if (File.Exists(path)) return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
            }
        }
        throw new FileNotFoundException("the list of cases " + name + " was not found");
    }

    public static string Joined(JsonElement one)
    {
        var text = new StringBuilder();
        foreach (var part in one.GetProperty("parts").EnumerateArray()) text.Append(part.GetString());
        return text.ToString();
    }

    public static string Want(JsonElement one) => one.GetProperty("want").ValueKind == JsonValueKind.Null ? "" : one.GetProperty("want").GetString()!;

    public static void MustNotHold(string text, params string[] never)
    {
        foreach (var one in never) Assert.DoesNotContain(one, text);
    }
}
