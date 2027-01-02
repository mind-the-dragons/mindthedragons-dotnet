// The Mind the Dragons Hatchling for .NET. It shows the owner of an MCP server how AI apps use
// its tools.
//
// Rules this package keeps:
//   - It adds no waiting to the server's answer. While a call is under way it only keeps a copy
//     of what goes by. Everything else happens afterwards, in the background: reading the request
//     and the answer, working out the facts, and sending them.
//   - It never changes the request, the answer, or an exception of the server. The one exception
//     is what the switches in the Mind the Dragons app add, which the customer's own code has to
//     allow first with AllowAppSwitches (see Switches.cs). Without it, nothing in this package
//     touches a request or an answer.
//   - It reads inputs and outputs only in memory, on the customer's server, to work out facts:
//     which tool, whether the call was rejected, and which input was not valid. Only those facts
//     are sent. By default no value is sent. What a tool sends back is never sent.
//   - Who a call is for is optional. The customer's code says it. Each ID is scrambled on the
//     customer's server before it is sent.
//   - A problem in this package must never reach the customer's server. Every step is guarded.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace MindTheDragons;

/// <summary>The settings of the one line. They are the same for every kind of server.</summary>
public class HatchlingOptions
{
    /// <summary>The key for this server. With no key the Hatchling does nothing.</summary>
    public string? Key { get; set; }

    /// <summary>The address to send to. Leave it out: the usual address is then used.</summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// The server's list of tools, as it gives it to AI apps. Optional: without it the tools are
    /// read from the server's own answers to "tools/list".
    /// </summary>
    public IEnumerable<JsonObject>? Tools { get; set; }

    /// <summary>
    /// Says who the calls are for, on a server that is not reached over the web. Optional. It runs
    /// after the answer has gone out, so it adds no waiting. Each ID is scrambled on this server
    /// before it is sent. If it throws, or takes longer than two seconds, the call is recorded without IDs.
    /// </summary>
    public Func<Identity?>? Identify { get; set; }

    /// <summary>
    /// A secret of your own that IDs are scrambled with. Optional. Without it the server's key is
    /// used, and the scrambled IDs start over when that key is replaced.
    /// </summary>
    public string? IdSecret { get; set; }

    /// <summary>
    /// For a server with long jobs that has its own way of answering "still working". It is given a
    /// tool's answer as MCP writes it and the tool's name, and says whether the job is not finished
    /// yet. Not needed for servers that use MCP's own tasks.
    /// </summary>
    public Func<JsonElement, string, bool>? StillWorking { get; set; }

    /// <summary>
    /// Allows the switches in the Mind the Dragons app that add an input or a tool to this server:
    /// likes, reasons for calls, AI model name, what is missing and feedback. Each is turned on and
    /// off in the app. Without it nothing ever touches a request or an answer. While likes, reasons
    /// for calls, what is missing or feedback is on, the introduction this server sends to an AI app
    /// that connects ("instructions") also has a few sentences that ask agents for them. They come
    /// after your own opening lines. Your own text is not changed.
    /// </summary>
    public bool AllowAppSwitches { get; set; }

    /// <summary>
    /// Makes sure no value an agent sends and no error message ever leaves this server, whatever is
    /// turned on in the Mind the Dragons app. It also rules out the switches that add an input or a tool.
    /// </summary>
    public bool NeverSendValues { get; set; }

    /// <summary>Makes sure no ID ever leaves this server unscrambled.</summary>
    public bool NeverSendRealIds { get; set; }

    /// <summary>Makes sure nothing about where this server is reached is sent.</summary>
    public bool NeverSendAddress { get; set; }

    /// <summary>How long one try at sending may take. Default 10 seconds. Sending happens after the answer has gone out.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Replaces the client records are sent with. Optional.</summary>
    public HttpClient? HttpClient { get; set; }
}

/// <summary>The Mind the Dragons Hatchling.</summary>
public static class Hatchling
{
    /// <summary>The version of this Hatchling.</summary>
    public const string Version = "0.2.1";

    /// <summary>
    /// Wraps the stream a server gets its messages from and the stream it answers on, for a server
    /// that is not reached over the web, such as one over standard input and output. It hands back a
    /// pair that behaves exactly like them: give the pair to your MCP package in their place.
    /// With no key, or with an endpoint that is not a web address, it hands back what it was given.
    /// </summary>
    public static (Stream Input, Stream Output) TrackStdio(Stream input, Stream output, HatchlingOptions options)
    {
        try
        {
            if (input is null || output is null || options is null || !Core.CanSend(options)) return (input!, output!);
            var session = new StdioSession(new Core(options));
            return (new StdioInput(session, input), new StdioOutput(session, output));
        }
        catch (Exception)
        {
            return (input, output);
        }
    }

    /// <summary>
    /// Says who the call under way is for, from inside a tool. It only notes the IDs in memory. It
    /// adds no waiting and never throws. It adds to what the Identify setting says, and wins where
    /// both name the same ID. It works on a server that is reached over the web, where your MCP
    /// package runs a tool as part of the request. Where it does not, it does nothing.
    /// </summary>
    public static void Identify(Identity identity)
    {
        try
        {
            var noted = Note.Current.Value;
            if (noted is null || identity is null) return;
            lock (noted) noted.Identity = Note.Merged(noted.Identity, identity);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Sends what every recorder and every tracked server has noted, and waits until that is done
    /// or the time is up. A server does not need it. Use it where the platform stops all work once
    /// an answer is out, or before the program ends.
    /// </summary>
    public static async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var all = Task.Run(async () =>
            {
                await Work.DrainAsync().ConfigureAwait(false);
                foreach (var recorder in Recorder.Everyone()) await recorder.FlushAsync().ConfigureAwait(false);
            }, CancellationToken.None);
            await all.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>What a server's own code noted with Identify for the request that is under way.</summary>
internal sealed class Note
{
    internal static readonly AsyncLocal<Note?> Current = new();

    internal Identity? Identity;

    /// <summary>Adds what "more" says to what "first" says. "more" wins where both name the same ID.</summary>
    internal static Identity? Merged(Identity? first, Identity? more)
    {
        if (more is null) return first;
        var all = new Identity { Other = new Dictionary<string, string>(StringComparer.Ordinal) };
        foreach (var one in new[] { first, more })
        {
            if (one is null) continue;
            if (!string.IsNullOrEmpty(one.User)) all.User = one.User;
            if (!string.IsNullOrEmpty(one.Account)) all.Account = one.Account;
            if (one.UserCreated is not null) all.UserCreated = one.UserCreated;
            if (one.Other is not null) foreach (var id in one.Other) all.Other[id.Key] = id.Value;
        }
        return all;
    }
}

/// <summary>The Hatchling's own line of work. One piece runs after the other, away from the server's own work.</summary>
internal static class Work
{
    // At most this many pieces of work wait, and at most this many bytes of requests and answers
    // with them. Past that, new ones are dropped.
    private const int MaxWaiting = 2000;
    internal const long MaxWaitingBytes = 32 * 1024 * 1024;

    private static readonly Channel<(Func<Task> Job, long Size)> Waiting = Channel.CreateBounded<(Func<Task>, long)>(new BoundedChannelOptions(MaxWaiting) { SingleReader = true });
    private static int _started;
    private static long _waitingBytes;

    /// <summary>
    /// Runs our own work away from the request that is under way. Nothing that travels with that
    /// request comes along, such as its trace, its user or what its code noted.
    /// </summary>
    internal static void Apart(Func<Task> work) => ThreadPool.UnsafeQueueUserWorkItem(static given => _ = ((Func<Task>)given!)(), work);

    /// <summary>
    /// Hands a piece of work over. Fast, and never blocks. "size" is how many bytes the work holds
    /// on to. When too much waits, the work is dropped, and it returns false.
    /// </summary>
    internal static bool Later(long size, Func<Task> job)
    {
        try
        {
            if (Interlocked.Exchange(ref _started, 1) == 0) Apart(RunAsync);
            if (Interlocked.Add(ref _waitingBytes, size) <= MaxWaitingBytes && Waiting.Writer.TryWrite((job, size))) return true;
            Interlocked.Add(ref _waitingBytes, -size);
        }
        catch (Exception)
        {
        }
        return false;
    }

    internal static bool Later(long size, Action job) => Later(size, () =>
    {
        job();
        return Task.CompletedTask;
    });

    private static async Task RunAsync()
    {
        await foreach (var (job, size) in Waiting.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // A problem in our code must never reach the customer's server.
            try
            {
                await job().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            Interlocked.Add(ref _waitingBytes, -size);
        }
    }

    /// <summary>Waits until the work that waits now is done.</summary>
    internal static async Task DrainAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var round = 0; round < 100 && !Later(0, () => done.TrySetResult()); round++) await Task.Delay(50).ConfigureAwait(false);
        await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
    }
}

/// <summary>What the one line needs for one server, however that server is reached.</summary>
internal sealed class Core
{
    // The customer's Identify may take this long. After that the call is recorded without IDs.
    private static readonly TimeSpan IdentifyWithin = TimeSpan.FromSeconds(2);

    private static readonly object TrackedLock = new();
    private static readonly Dictionary<string, Recorder> Tracked = new(StringComparer.Ordinal);

    // The folder the switches are remembered in. Tests put it elsewhere.
    internal static Func<string?> MemoryFolderFor = Recorder.MemoryFolder;

    // For tests: a server that starts again knows nothing of the one before.
    internal static void StartOver()
    {
        lock (TrackedLock) Tracked.Clear();
    }

    internal readonly HatchlingOptions Options;
    internal readonly Recorder Recorder;
    internal readonly KnownTools Tools;
    // Whether the customer's code allows the switches that change what agents see.
    internal readonly bool Switches;

    internal Core(HatchlingOptions options)
    {
        Options = options;
        Recorder = RecorderFor(options);
        Switches = options.AllowAppSwitches && !options.NeverSendValues;
        List<JsonElement>? given = null;
        if (options.Tools is not null)
        {
            if (Switches) given = MindTheDragons.Switches.OwnTools(options.Tools);
            else
            {
                given = new List<JsonElement>();
                foreach (var tool in options.Tools) if (tool is not null) given.Add(Json.ToElement(tool));
            }
        }
        Tools = new KnownTools(Recorder, given);
        // What an earlier start of this server knew about the switches is read at once.
        if (Switches) Recorder.UseMemory(MemoryFolderFor());
        // A server that allows the switches asks at once what is turned on, in the background, so
        // that it knows before an AI app asks for the list of tools.
        Hear();
    }

    /// <summary>Whether records can be sent with these settings: there is a key, and the address is not a wrong one.</summary>
    internal static bool CanSend(HatchlingOptions options) => !string.IsNullOrEmpty(options.Key) && Recorder.CleanEndpoint(options.Endpoint) is not null;

    private static Recorder RecorderFor(HatchlingOptions options)
    {
        var endpoint = Recorder.CleanEndpoint(options.Endpoint);
        lock (TrackedLock)
        {
            var id = endpoint + "\n" + options.Key;
            if (Tracked.TryGetValue(id, out var known))
            {
                known.Restrict(options.NeverSendValues, options.NeverSendRealIds, options.NeverSendAddress);
                return known;
            }
            var recorder = new Recorder(new RecorderOptions
            {
                Key = options.Key, Endpoint = options.Endpoint, IdSecret = options.IdSecret, NeverSendValues = options.NeverSendValues,
                NeverSendRealIds = options.NeverSendRealIds, NeverSendAddress = options.NeverSendAddress, Timeout = options.Timeout, HttpClient = options.HttpClient,
            }, auto: false);
            Tracked[id] = recorder;
            return recorder;
        }
    }

    /// <summary>
    /// Has the ingest service asked, in the background, what is turned on in the app. The recorder
    /// asks only when it has not heard or asked for a while. Nothing waits for it.
    /// </summary>
    internal void Hear()
    {
        try
        {
            if (Switches && Recorder.RefreshIsDue()) Work.Later(0, Recorder.RefreshAsync);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Records one call or one report, in the background. Returns whether anything was noted.</summary>
    internal bool Finish(CallSeen seen, Dictionary<string, object?>? taken, Report? told)
    {
        if (told is not null)
        {
            // The agent got the answer of an added tool. What it reported says who sent it, the way a call does.
            var facts = new Facts { Time = seen.CalledAt, UserAgent = seen.UserAgent, Identity = seen.Identity, VendorClient = seen.VendorClient, Switches = true };
            (facts.Client, facts.Chat, facts.ChatSource) = Observe.SentBy(seen.Params, seen.Client);
            if (taken is not null) taken.TryGetValue("model", out facts.ModelText);
            facts.ModelText = Observe.ModelSaid(seen.Params, facts.ModelText);
            Recorder.Report(told.Text, told.Kind, facts);
            return true;
        }
        seen.Switches = Switches;
        seen.Taken = taken;
        return Observe.RecordCall(Recorder, Tools, Options, seen);
    }

    /// <summary>
    /// Asks the customer's Identify who a call is for. It runs after the answer has gone out. A
    /// setting that throws, or takes too long, says nothing.
    /// </summary>
    internal static Identity? WhoIs(Func<Identity?>? identify)
    {
        if (identify is null) return null;
        try
        {
            var said = Task.Run(() =>
            {
                try
                {
                    return identify();
                }
                catch (Exception)
                {
                    return null;
                }
            });
            return said.Wait(IdentifyWithin) ? said.Result : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
