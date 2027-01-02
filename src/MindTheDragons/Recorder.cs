// The Mind the Dragons Hatchling for .NET: the recorder.
//
// It keeps the facts of finished tool calls in a list in memory and sends them afterwards, in the
// background. Rules this file must keep:
//   - It never slows or breaks a tool call. Record only adds to a list in memory. Sending happens
//     in the background and gives up after a short time. Neither one ever throws.
//   - By default it sends no value an agent sent, and it never sends what a tool sent back. There
//     is one exception, and it is off until the customer turns it on in the Mind the Dragons app,
//     for one tool and one input: the value of that input is then sent, either on every call or
//     only when a call was rejected because of it. The ingest service says what is turned on in
//     its answer to each batch. Such a value goes through SafeValue first, which leaves out
//     secrets. With NeverSendValues the customer's own code rules it out, whatever the app says.
//   - The name of an input is sent only when that name is in the tool's own definition.
//   - An ID the customer's code gives for a call (its user, its account, or an ID of the
//     customer's own naming) is scrambled here, with a secret that is on this server, before it is
//     sent. The ID itself is sent only for an ID the customer turned on in the Mind the Dragons
//     app, only when it is a plain ID, and never when it is an email address. NeverSendRealIds
//     rules it out.
//   - It has no dependencies. It uses only what .NET itself brings.

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace MindTheDragons;

/// <summary>How a call ended.</summary>
public static class Outcome
{
    public const string Success = "success";
    public const string Pending = "pending";
    public const string InputRequired = "input_required";
    public const string InvalidArguments = "invalid_arguments";
    public const string Error = "error";
    public const string Timeout = "timeout";
    public const string Cancelled = "cancelled";
    public const string Unknown = "unknown";

    internal static readonly HashSet<string> All = new(StringComparer.Ordinal) { Success, Pending, InputRequired, InvalidArguments, Error, Timeout, Cancelled, Unknown };
}

/// <summary>
/// Says who a call is for. User and Account are the two IDs every screen knows. Other holds up to
/// three IDs of your own naming, such as "project". Each ID is scrambled on this server before it is sent.
/// </summary>
public sealed class Identity
{
    public string? User { get; set; }
    public string? Account { get; set; }

    /// <summary>
    /// When the user's account was created. Optional. It is never sent. This server works out from it
    /// whether the account is less than a day old, and sends only that yes or no.
    /// </summary>
    public DateTimeOffset? UserCreated { get; set; }

    public IDictionary<string, string>? Other { get; set; }
}

/// <summary>
/// One input of a rejected call that was not valid, and why. Reason is one of "missing",
/// "wrong_type", "not_allowed_value", "wrong_format", "out_of_range" and "other".
/// </summary>
public sealed record InvalidInput(string Name, string Reason);

/// <summary>What a server's own code tells a Recorder about one finished tool call.</summary>
public sealed class Call
{
    /// <summary>The tool's name.</summary>
    public string Tool { get; set; } = "";

    /// <summary>How the call ended: one of the texts in <see cref="MindTheDragons.Outcome"/>.</summary>
    public string Outcome { get; set; } = MindTheDragons.Outcome.Unknown;

    /// <summary>
    /// Says more about a call that did not work: "validation", "permission", "timeout",
    /// "rate_limited", "upstream_4xx", "upstream_5xx", "cancelled" or "internal". Optional.
    /// </summary>
    public string? FailureKind { get; set; }

    /// <summary>For a rejected call, which inputs were not valid. A name outside the tool's definition is counted, not sent.</summary>
    public IReadOnlyList<InvalidInput>? InvalidInputs { get; set; }

    /// <summary>
    /// What the agent sent, by name. Optional. It stays in memory on this server. A value is sent
    /// only for an input the customer turned on in the Mind the Dragons app, after the filter for secrets.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Inputs { get; set; }

    /// <summary>Who the call is for. Optional.</summary>
    public Identity? Identity { get; set; }

    /// <summary>How long the call took.</summary>
    public TimeSpan? Duration { get; set; }

    /// <summary>When the call happened. Default: now.</summary>
    public DateTimeOffset? Time { get; set; }

    /// <summary>The name the AI app gives for itself. Optional.</summary>
    public string? Client { get; set; }

    /// <summary>The request's User-Agent header. Optional.</summary>
    public string? UserAgent { get; set; }
}

/// <summary>The settings of a <see cref="Recorder"/>.</summary>
public sealed class RecorderOptions
{
    /// <summary>The key for this server. With no key the recorder does nothing.</summary>
    public string? Key { get; set; }

    /// <summary>The address to send to. Optional: without it the usual address is used.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The server's list of tools, exactly as it gives it to AI apps.</summary>
    public IEnumerable<JsonObject>? Tools { get; set; }

    /// <summary>
    /// A secret of your own that IDs are scrambled with. Optional. Without it the server's key is
    /// used, and the scrambled IDs start over when that key is replaced.
    /// </summary>
    public string? IdSecret { get; set; }

    /// <summary>Makes sure no value an agent sends and no error message ever leaves this server.</summary>
    public bool NeverSendValues { get; set; }

    /// <summary>Makes sure no ID ever leaves this server unscrambled.</summary>
    public bool NeverSendRealIds { get; set; }

    /// <summary>Makes sure nothing about where this server is reached is sent.</summary>
    public bool NeverSendAddress { get; set; }

    /// <summary>How long one try at sending may take. Default 10 seconds.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Replaces the client records are sent with. Optional.</summary>
    public HttpClient? HttpClient { get; set; }

    internal Func<DateTimeOffset>? Now { get; set; }
}

/// <summary>Everything the Hatchling itself works out about a call.</summary>
internal sealed class Facts
{
    public string Tool = "";
    public string Outcome = MindTheDragons.Outcome.Unknown;
    public string? FailureKind;
    public IReadOnlyList<InvalidInput>? InvalidInputs;
    public IReadOnlyDictionary<string, object?>? Inputs;
    public JsonElement? Arguments;
    public Identity? Identity;
    public TimeSpan? Duration;
    public DateTimeOffset? Time;
    public string? Client;
    public string? UserAgent;
    public string? VendorClient;
    public string? ServerAddress;
    public AnswerFacts? Answer;
    public int? InputBytes;
    public string? ErrorText;
    public string? Chat;
    public string? ChatSource;
    public bool Switches;
    public object? IntentText;
    public object? ModelText;
    public object? LikeText;
}

/// <summary>Facts about what a tool sent back. Never the answer itself.</summary>
internal sealed class AnswerFacts
{
    public bool Empty;
    public int? Items;
    public int Bytes;
}

internal sealed class KnownTool
{
    public JsonElement Definition;
    public List<string> Inputs = new();
    public HashSet<string> InputSet = new(StringComparer.Ordinal);
    public List<string> Required = new();
    public string? Version;
}

internal sealed class Queued
{
    public string Id = "";
    public DateTimeOffset Time;
    public Facts Facts = new();
    public KnownTool? Known;
    public List<InvalidInput> Invalid = new();
    public int NotInDefinition;
    public Dictionary<string, string>? Given;
    public List<string>? GivenOrder;
    public HashSet<string> Sent = new(StringComparer.Ordinal);
    public string? Version;
    public List<(string Name, string Id)> Identity = new();
    public bool? NewUser;
    public string? Intent;
    public string? IntentText;
    public string? Model;
    public string? ModelName;
    public string? Liked;
    public string? ErrorText;
    public string? Chat;
    public string? ChatSource;
    public string? ChatValue;
    public List<(string Name, string Value)> Ids = new();
}

internal sealed class Outgoing
{
    public JsonObject Record = new();
    public JsonObject? Definition;
    public string? Version;
}

internal readonly record struct SwitchesOn(bool Intent, bool Model, bool Like, bool Missing, bool Feedback)
{
    public bool Any => Intent || Model || Like || Missing || Feedback;

    /// <summary>Whether something is on that the server's introduction asks agents for.</summary>
    public bool Introduces => Intent || Like || Missing || Feedback;
}

/// <summary>
/// Keeps the facts of tool calls in memory and sends them to Mind the Dragons. Use it for a server
/// the one line does not cover: your own code tells it about each tool call with Record. Record
/// never throws and never waits on the network.
/// </summary>
public sealed partial class Recorder
{
    // Which Hatchling this is. It is sent with every request to the ingest service, in the header
    // "X-MTD-SDK", so that Mind the Dragons can see which servers run an old version. It says
    // nothing about the customer's server.
    internal const string SdkName = "hatchling-dotnet";

    private static readonly HashSet<string> FailureKinds = new(StringComparer.Ordinal) { "validation", "permission", "timeout", "rate_limited", "upstream_4xx", "upstream_5xx", "cancelled", "internal" };

    // Why an input was not valid. A fixed list. Anything else is sent as "other".
    private static readonly HashSet<string> InvalidReasons = new(StringComparer.Ordinal) { "missing", "wrong_type", "not_allowed_value", "wrong_format", "out_of_range", "other" };

    // The fields of a call's "_meta" in which AI apps send the ID of the chat a call belongs to.
    internal static readonly string[] ChatSources = { "openai/session", "com.anthropic/session", "vscode.conversationId", "gen_ai.conversation.id", "sessionId" };

    // The name a chat's ID is scrambled under. It is not a name an ID of the customer's can have.
    private const string ChatName = "(chat)";

    private const int FormatVersion = 1;
    private const int MaxQueue = 1000;
    private const int MaxBatch = 200;
    private static readonly TimeSpan PauseAskEvery = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxPause = TimeSpan.FromDays(32);
    private const int MaxInvalidInputs = 20;
    private const int MaxValues = 20;
    private static readonly TimeSpan SettingsFresh = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Remembered = TimeSpan.FromDays(30);
    private static readonly TimeSpan AskBeforeSending = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AskEvery = TimeSpan.FromSeconds(30);
    private const int MaxRequestCharacters = 200_000;
    private const int MaxAnswerBytes = 64 * 1024;
    private const int MaxOwnIds = 3;
    private const int MaxIdLength = 512;
    private const int MaxNames = 50;
    private static readonly TimeSpan NamesAgain = TimeSpan.FromHours(24);
    private const int MaxRememberedIds = 5000;
    private const int MaxAnswerFact = 1_000_000_000;
    private const int MaxReports = 100;

    /// <summary>Where records go when the customer's code gives no address. It is the same for every server.</summary>
    internal const string DefaultEndpoint = "https://ingest.mindthedragons.com";

    private const int MaxEndpoint = 500;

    // A web address: "https://" or "http://" or neither, a host, a port and a path. The letters are
    // written out in both cases, because a pattern told to ignore case also takes some signs that only look like them.
    private static readonly Regex WebAddress = new(@"^(?:([Hh][Tt][Tt][Pp][Ss]?)://)?([A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*|\[::1\])(:[0-9]{1,5})?(/[A-Za-z0-9._~%/-]*)?\z", RegexOptions.CultureInvariant);

    // 1 once the log was told about an address that cannot be used, so it is said only once. Tests set it back.
    internal static int ToldAboutEndpoint;

    private static readonly Regex SafeName = new(@"^[A-Za-z0-9_.$-]{1,64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex SafeTool = new(@"^[A-Za-z0-9_.-]{1,128}\z", RegexOptions.CultureInvariant);
    private static readonly Regex NotPrintable = new(@"[^\x20-\x7E]", RegexOptions.CultureInvariant);
    private static readonly Regex PauseTime = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant);

    // One client for all recorders. Its connections are made anew every few minutes, so that a
    // server that runs for months still finds the service after its address changed. It adds no
    // headers of a trace to a request: those could carry what the customer's code put into them.
    // It follows no redirect, so the key and the records only go to the address in use.
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), ActivityHeadersPropagator = null, AllowAutoRedirect = false });
    private static readonly object AllLock = new();
    private static readonly List<Recorder> AllRecorders = new();

    private readonly string _key;
    private readonly bool _usable;
    private readonly string? _endpoint;
    private readonly string _address;
    private readonly string _settingsAddress;
    private readonly TimeSpan _timeout;
    private readonly HttpClient _client;
    private bool _noValues;
    private bool _noRealIds;
    private bool _noAddress;
    private readonly byte[] _idSecret;
    private readonly Func<DateTimeOffset> _now;
    private readonly bool _auto;

    private readonly object _lock = new();
    private Dictionary<string, string> _scrambled = new(StringComparer.Ordinal);
    private Dictionary<string, DateTimeOffset> _namesSent = new(StringComparer.Ordinal);
    private HashSet<string> _realIds = new(StringComparer.Ordinal);
    private Dictionary<string, Dictionary<string, string>> _turnedOn = new(StringComparer.Ordinal);
    private DateTimeOffset? _turnedOnAt;
    private bool _heard;
    private bool _intentOn, _missingOn, _feedbackOn, _modelOn, _likeOn, _errorsOn;
    private bool _known;
    private DateTimeOffset _knownAt;
    private DateTimeOffset? _askedAt;
    private DateTimeOffset? _askFailedAt;
    private Dictionary<string, KnownTool> _tools = new(StringComparer.Ordinal);
    private List<Queued> _queue = new();
    private List<Queued> _reports = new();
    private int _dropped;
    private string _reachedAt = "";
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset? _pauseAskedAt;

    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private int _started;

    /// <summary>Makes a recorder. What it records is sent in the background.</summary>
    public Recorder(RecorderOptions options) : this(options, auto: true)
    {
    }

    internal Recorder(RecorderOptions options, bool auto)
    {
        options ??= new RecorderOptions();
        _endpoint = CleanEndpoint(options.Endpoint);
        _key = options.Key ?? "";
        // Without a key or a usable address nothing leaves this server.
        _usable = _key.Length > 0 && _endpoint is not null;
        _address = _endpoint + "/v1/records";
        _settingsAddress = _endpoint + "/v1/settings";
        _timeout = options.Timeout is { } given && given > TimeSpan.Zero ? given : TimeSpan.FromSeconds(10);
        _client = options.HttpClient ?? SharedClient;
        _noValues = options.NeverSendValues;
        _noRealIds = options.NeverSendRealIds;
        _noAddress = options.NeverSendAddress;
        _idSecret = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(options.IdSecret) ? _key : options.IdSecret);
        _now = options.Now ?? (() => DateTimeOffset.UtcNow);
        _auto = auto;
        SetTools(options.Tools);
        lock (AllLock) AllRecorders.Add(this);
    }

    /// <summary>
    /// The address to send to, made safe: "https://" is added when it is missing, "http://" becomes
    /// "https://", and nothing given means the usual address. The key goes out with every request, so
    /// it never travels unprotected. Only a stand-in on this same computer may be reached over "http://".
    /// An address that cannot be used gives null: then nothing is sent, and the log says so once.
    /// </summary>
    internal static string? CleanEndpoint(string? given)
    {
        var text = (given ?? "").Trim();
        if (text.Length == 0) return DefaultEndpoint;
        var parts = text.Length <= MaxEndpoint ? WebAddress.Match(text) : Match.Empty;
        var host = parts.Groups[2].Value;
        var here = host.ToLowerInvariant() is "localhost" or "127.0.0.1" or "[::1]";
        if (!parts.Success || (!here && !host.Contains('.')))
        {
            TellAboutEndpoint();
            return null;
        }
        var plain = parts.Groups[1].Value.Equals("http", StringComparison.OrdinalIgnoreCase);
        // Port 80 is the port of "http://". It means nothing once the address is "https://".
        var port = plain && !here && parts.Groups[3].Value == ":80" ? "" : parts.Groups[3].Value;
        return (plain && here ? "http://" : "https://") + host + port + parts.Groups[4].Value.TrimEnd('/');
    }

    // Says once, on standard error, that the address cannot be used. Standard output may be the
    // connection to the AI app itself. What was given is never repeated: it could be the key, put
    // in the wrong place.
    private static void TellAboutEndpoint()
    {
        if (Interlocked.Exchange(ref ToldAboutEndpoint, 1) != 0) return;
        try
        {
            Console.Error.WriteLine("Mind the Dragons: the \"endpoint\" setting is not a web address, so nothing is sent. Leave it out, or use " + DefaultEndpoint);
        }
        catch (Exception)
        {
        }
    }

    internal static List<Recorder> Everyone()
    {
        lock (AllLock) return new List<Recorder>(AllRecorders);
    }

    internal bool NoValues => _noValues;

    /// <summary>Two servers can share one recorder. What either of them never wants sent is never sent for both.</summary>
    internal void Restrict(bool noValues, bool noRealIds, bool noAddress)
    {
        lock (_lock)
        {
            _noValues |= noValues;
            _noRealIds |= noRealIds;
            _noAddress |= noAddress;
            if (_noAddress) _reachedAt = "";
        }
    }

    internal string Key => _key;

    private DateTimeOffset Now() => _now();

    /// <summary>Tells the recorder the server's list of tools. Call it again whenever the list changes.</summary>
    public void SetTools(IEnumerable<JsonObject>? tools)
    {
        try
        {
            var read = new List<JsonElement>();
            if (tools is not null) foreach (var tool in tools) if (tool is not null) read.Add(Json.ToElement(tool));
            SetTools(read);
        }
        catch (Exception)
        {
            // A list that cannot be read leaves the tools as they were.
        }
    }

    internal void SetTools(IEnumerable<JsonElement> tools)
    {
        try
        {
            var known = new Dictionary<string, KnownTool>(StringComparer.Ordinal);
            foreach (var definition in tools)
            {
                var name = definition.Text("name");
                if (name is null) continue;
                var tool = new KnownTool { Definition = definition };
                var schema = definition.Object("inputSchema");
                // The inputs are sent in the order the tool's own definition lists them.
                if (schema.Object("properties") is { } properties)
                {
                    foreach (var input in properties.Parts())
                    {
                        tool.Inputs.Add(input.Key);
                        tool.InputSet.Add(input.Key);
                    }
                }
                if (schema.Array("required") is { } required)
                {
                    foreach (var one in required.EnumerateArray()) if (Json.TextOf(one) is { } text) tool.Required.Add(text);
                }
                known[name] = tool;
            }
            lock (_lock) _tools = known;
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Adds one call to the list in memory. Fast, and never throws.</summary>
    public void Record(Call call)
    {
        if (call is null) return;
        Record(new Facts
        {
            Tool = call.Tool ?? "", Outcome = call.Outcome ?? "", FailureKind = call.FailureKind, InvalidInputs = call.InvalidInputs, Inputs = call.Inputs,
            Identity = call.Identity, Duration = call.Duration, Time = call.Time, Client = call.Client, UserAgent = call.UserAgent,
        });
        if (_auto) SendSoon();
    }

    /// <summary>
    /// Notes what an agent reported through an added tool: something this server cannot do, a
    /// problem, or praise. The text goes through the filter for secrets before it is kept, and it is
    /// sent with the next batch only when the ingest service said moments ago that the customer has
    /// the switch for that kind of report turned on. "seen" says who sent it, the way a call does.
    /// </summary>
    internal void Report(string text, string kind, Facts seen)
    {
        try
        {
            lock (_lock)
            {
                if (_noValues || _reports.Count >= MaxReports || (kind != "missing" && kind != "problem" && kind != "praise")) return;
                var safe = Filters.SafeReason(text);
                if (safe.Length == 0) return;
                var item = new Queued { Id = NewId(), Time = seen.Time ?? Now(), IntentText = safe, Liked = kind };
                item.Identity = CleanIdentity(seen.Identity);
                item.NewUser = IsNewUser(seen.Identity, item.Time);
                if (CleanChat(seen.Chat, seen.ChatSource) is { } chat)
                {
                    item.Chat = chat;
                    item.ChatSource = seen.ChatSource;
                }
                if (seen.Switches)
                {
                    item.Model = "none";
                    if (seen.ModelText is string name && name.Trim().Length > 0)
                    {
                        item.ModelName = Filters.SafeModel(name);
                        item.Model = item.ModelName.Length == 0 ? "removed" : "given";
                    }
                }
                seen.Inputs = null;
                seen.Arguments = null;
                seen.Identity = null;
                seen.Chat = null;
                seen.ModelText = null;
                item.Facts = seen;
                _reports.Add(item);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>What the switches in the app say, as this copy of the server last knew it. It only looks at what is in memory.</summary>
    internal SwitchesOn Listed()
    {
        lock (_lock)
        {
            if (_noValues || !Knows()) return default;
            return new SwitchesOn(_intentOn, _modelOn, _likeOn, _missingOn, _feedbackOn);
        }
    }

    /// <summary>Says whether this copy of the server knows that the switch a report belongs to is off.</summary>
    internal bool KnownOff(string kind)
    {
        lock (_lock)
        {
            if (!Knows()) return false;
            return kind == "missing" ? !_missingOn : !_feedbackOn;
        }
    }

    /// <summary>Says whether Refresh would ask now. It only looks at what is in memory.</summary>
    internal bool RefreshIsDue()
    {
        lock (_lock)
        {
            var now = Now();
            return _usable && (!_heard || now - _turnedOnAt >= AskEvery) && (_askedAt is null || now - _askedAt >= AskEvery);
        }
    }

    /// <summary>Asks the ingest service what is turned on, unless it said so or was asked a short while ago.</summary>
    internal async Task RefreshAsync()
    {
        try
        {
            if (!RefreshIsDue()) return;
            lock (_lock) _askedAt = Now();
            await AskAsync(_timeout).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>How many records were given up on since the start.</summary>
    public int Dropped
    {
        get { lock (_lock) return _dropped; }
    }

    /// <summary>Whether the service has paused this server: its plan takes no more records for now.</summary>
    public bool Paused
    {
        get { lock (_lock) return Now() < _pausedUntil; }
    }

    private bool SettingsAreFresh() => _heard && Now() - _turnedOnAt <= SettingsFresh;

    // Says whether this copy knows which settings are on, and came to know it in the last 30 days.
    private bool Knows() => _known && Now() - _knownAt <= Remembered;

    internal void Record(Facts call)
    {
        try
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(call.ServerAddress) && !_noAddress)
                {
                    var address = Filters.PublicAddress(call.ServerAddress);
                    if (address.Length > 0) _reachedAt = address;
                }
                if (_queue.Count >= MaxQueue)
                {
                    _dropped++;
                    return;
                }
                // A tool's name is sent as it is. Text that is not a plain name could be something an
                // agent wrote, so such a call is not recorded at all.
                if (!SafeTool.IsMatch(call.Tool) || !Outcome.All.Contains(call.Outcome)) return;
                _tools.TryGetValue(call.Tool, out var known);
                var item = new Queued { Id = NewId(), Time = call.Time ?? Now(), Known = known };
                if (call.InvalidInputs is not null)
                {
                    foreach (var one in call.InvalidInputs)
                    {
                        // Only a name that the tool's own definition contains is kept. Anything else could be text an agent wrote.
                        var allowed = one is not null && known is not null && known.InputSet.Contains(one.Name) && SafeName.IsMatch(one.Name);
                        if (!allowed || item.Invalid.Count >= MaxInvalidInputs)
                        {
                            item.NotInDefinition++;
                            continue;
                        }
                        item.Invalid.Add(new InvalidInput(one!.Name, InvalidReasons.Contains(one.Reason) ? one.Reason : "other"));
                    }
                }
                if (call.FailureKind is null || !FailureKinds.Contains(call.FailureKind)) call.FailureKind = null;
                // The call's inputs are not kept with the facts. Only the small copy made by KeepInputs is.
                KeepInputs(item, call, known);
                item.Identity = CleanIdentity(call.Identity);
                item.NewUser = IsNewUser(call.Identity, item.Time);
                if (CleanChat(call.Chat, call.ChatSource) is { } chat)
                {
                    item.Chat = chat;
                    item.ChatSource = call.ChatSource;
                }
                // The message of a call that did not work is kept only after the filter for secrets, and
                // not at all once this copy knows that "error messages" is off, which it is unless the
                // customer turned it on.
                if (!_noValues && !string.IsNullOrWhiteSpace(call.ErrorText) && (_errorsOn || !Knows())) item.ErrorText = Filters.SafeReason(call.ErrorText);
                // What the switches in the app add. Each is kept only when the customer's code allows them.
                if (call.Switches && !_noValues)
                {
                    item.Intent = "none";
                    if (call.IntentText is string intent && intent.Trim().Length > 0)
                    {
                        item.IntentText = Filters.SafeReason(intent);
                        item.Intent = item.IntentText.Length == 0 ? "removed" : "given";
                    }
                    item.Model = "none";
                    if (call.ModelText is string model && model.Trim().Length > 0)
                    {
                        item.ModelName = Filters.SafeModel(model);
                        item.Model = item.ModelName.Length == 0 ? "removed" : "given";
                    }
                    item.Liked = LikeAnswer(call.LikeText);
                }
                call.Inputs = null;
                call.Arguments = null;
                call.Identity = null;
                call.ErrorText = null;
                call.Chat = null;
                call.IntentText = null;
                call.ModelText = null;
                call.LikeText = null;
                item.Facts = call;
                _queue.Add(item);
            }
        }
        catch (Exception)
        {
            lock (_lock) _dropped++;
        }
    }

    // Keeps a small copy of what the agent sent, in memory, until the batch has gone out. Only
    // inputs that the tool's own definition contains are kept, only text, numbers and true or
    // false, a few of them, and a long text is cut. Nothing is kept when the customer's code rules
    // values out, when the tool's definition is not known, or when the service said moments ago
    // that nothing is on for this tool.
    private void KeepInputs(Queued item, Facts call, KnownTool? known)
    {
        if (_noValues || known is null) return;
        var given = new List<KeyValuePair<string, object?>>();
        if (call.Inputs is not null) foreach (var one in call.Inputs) given.Add(new(one.Key, one.Value));
        else if (call.Arguments is { ValueKind: JsonValueKind.Object } arguments) foreach (var one in arguments.Parts()) given.Add(new(one.Key, one.Value));
        if (given.Count == 0) return;
        if (SettingsAreFresh() && !_turnedOn.ContainsKey(call.Tool)) return;
        given.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var one in given)
        {
            if (kept.Count >= MaxValues) break;
            if (!known.InputSet.Contains(one.Key) || !SafeName.IsMatch(one.Key) || kept.ContainsKey(one.Key)) continue;
            var text = ValueText(one.Value);
            if (text is null) continue;
            kept[one.Key] = text;
            order.Add(one.Key);
        }
        if (kept.Count == 0) return;
        item.Given = kept;
        item.GivenOrder = order;
    }

    // Writes a kept value as text, the way JSON writes it. Null for anything that is not text, a number or true or false.
    private static string? ValueText(object? value)
    {
        switch (value)
        {
            case string text:
                return Filters.CutCharacters(text, 2 * Filters.MaxLookedAt);
            case bool flag:
                return flag ? "true" : "false";
            case JsonElement element:
                return element.ValueKind switch
                {
                    JsonValueKind.String => Json.TextOf(element) is { } text ? Filters.CutCharacters(text, 2 * Filters.MaxLookedAt) : null,
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => element.TryGetDouble(out var number) ? Json.NumberText(number) : null,
                    _ => null,
                };
            case JsonValue node:
                return ValueText(Json.ToElement(node));
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            case float or double or decimal:
                return Json.NumberText(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            default:
                return null;
        }
    }

    // Reads an agent's answer to the like question. Only a 1 or a 0 counts. What the agent wrote is never sent.
    internal static string LikeAnswer(object? given)
    {
        switch (given)
        {
            case string text when text.Length <= 8:
                return text.Trim() switch { "1" => "yes", "0" => "no", _ => "none" };
            case bool flag:
                return flag ? "yes" : "no";
            case double number:
                return number == 1 ? "yes" : number == 0 ? "no" : "none";
            default:
                return "none";
        }
    }

    // Reads the ID of a call's chat: text of 512 characters at most, from one of the known fields.
    private static string? CleanChat(string? chat, string? source)
    {
        if (string.IsNullOrEmpty(chat) || chat.Length > 2 * MaxIdLength) return null;
        var text = chat.Trim();
        return System.Array.IndexOf(ChatSources, source) >= 0 && text.Length > 0 && text.Length <= MaxIdLength ? text : null;
    }

    // Reads who a call is for from what the customer's code gave: "user" and "account" first, then
    // up to three IDs of the customer's own naming. A name that says it holds something private,
    // such as "email" or "token", is left out, and so is an empty or very long ID, and any text
    // that is written as a date.
    private static List<(string Name, string Id)> CleanIdentity(Identity? given)
    {
        var found = new List<(string, string)>();
        if (given is null) return found;
        bool Take(string name, string? raw)
        {
            if (raw is null || name is null || raw.Length > 2 * MaxIdLength || !Filters.IdNamePattern.IsMatch(name) || Filters.PrivateName(name) || Filters.SaysWhenCreated(name)) return false;
            var id = raw.Trim();
            if (id.Length == 0 || id.Length > MaxIdLength || LooksLikeDate(id)) return false;
            found.Add((name, id));
            return true;
        }
        Take("user", given.User);
        Take("account", given.Account);
        if (given.Other is not null)
        {
            var names = new List<string>(given.Other.Keys);
            names.Sort(string.CompareOrdinal);
            var own = 0;
            foreach (var name in names)
            {
                if (own >= MaxOwnIds) break;
                if (name != "user" && name != "account" && Take(name, given.Other[name])) own++;
            }
        }
        return found;
    }

    private static readonly Regex IsoTime = new(@"^([0-9]{4})-([0-9]{2})-([0-9]{2})[Tt ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]{1,9}))?)? ?([Zz]|[+-][0-9]{2}(?::?[0-9]{2})?)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DateOnly = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant);
    private static readonly Regex HttpTime = new(@"^[A-Za-z]{3}, [0-9]{1,2} [A-Za-z]{3} [0-9]{4} [0-9]{2}:[0-9]{2}:[0-9]{2} (GMT|UTC|[+-][0-9]{4})\z", RegexOptions.CultureInvariant);

    // Says whether a text is written as a date, with or without a time of day. A date is not an ID.
    private static bool LooksLikeDate(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 40 && (DateOnly.IsMatch(trimmed) || IsoTime.IsMatch(trimmed) || HttpTime.IsMatch(trimmed));
    }

    // Says whether the user of a call is new: their account was created less than a day before the
    // call. Only the yes or no is sent, never the date. Null means it is not known.
    private static bool? IsNewUser(Identity? given, DateTimeOffset callAt)
    {
        if (given?.UserCreated is not { } created) return null;
        var age = callAt - created;
        // Two clocks never agree exactly. An account created a few minutes in the future is still believed.
        if (age < TimeSpan.FromMinutes(-5)) return null;
        return age < TimeSpan.FromHours(24);
    }

    private static string NewId() => Guid.NewGuid().ToString("D");

    private static string Iso(DateTimeOffset moment) => moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>A fingerprint of one tool definition: the first 16 hex characters of its SHA-256.</summary>
    internal static string ToolVersion(JsonElement definition)
    {
        var text = new StringBuilder();
        Json.Stable(text, definition);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8).ToLowerInvariant();
    }

    // Scrambles one ID: a keyed fingerprint (HMAC-SHA-256) of the ID and its name, cut to 32 hex
    // characters. The same ID always gives the same text, and the text cannot be turned back into
    // the ID without the secret.
    private string Scramble(string name, string id)
    {
        var what = name + "\0" + id;
        if (_scrambled.TryGetValue(what, out var known)) return known;
        var text = Convert.ToHexString(HMACSHA256.HashData(_idSecret, Encoding.UTF8.GetBytes("mindthedragons-id-v1\0" + what)), 0, 16).ToLowerInvariant();
        if (_scrambled.Count >= MaxRememberedIds) _scrambled = new Dictionary<string, string>(StringComparer.Ordinal);
        _scrambled[what] = text;
        return text;
    }

    // Gives the values of one call that may be sent now and have not been sent yet: an input the
    // customer turned on for every call, or one turned on for rejected calls when this call was
    // rejected because of it. Nothing is sent on what the service said a while ago. Each value goes
    // through the filter for secrets.
    private JsonArray? ValuesOf(Queued item)
    {
        if (_noValues || item.Given is null || item.GivenOrder is null || item.Given.Count == 0 || !SettingsAreFresh()) return null;
        if (!_turnedOn.TryGetValue(item.Facts.Tool, out var modes) || modes.Count == 0) return null;
        JsonArray? values = null;
        foreach (var name in item.GivenOrder)
        {
            if (item.Sent.Contains(name)) continue;
            var reason = "";
            foreach (var one in item.Invalid) if (one.Name == name) reason = one.Reason;
            // "other" means the input was only mentioned in the server's message. That is enough to
            // count the call against the input, and not enough to send its value as the rejected one.
            var rejected = reason.Length > 0 && reason != "other";
            modes.TryGetValue(name, out var mode);
            if (mode != "all" && !(mode == "rejected" && rejected)) continue;
            item.Sent.Add(name);
            var value = Filters.SafeValue(name, item.Given[name]);
            if (value.Length == 0) continue;
            var one2 = new JsonObject { ["name"] = name, ["value"] = value };
            if (rejected) one2["rejected"] = true;
            (values ??= new JsonArray()).Put(one2);
        }
        return values;
    }

    private static (JsonObject? Definition, string? Version) DefinitionOf(Queued item)
    {
        if (item.Known is null || string.IsNullOrEmpty(item.Version)) return (null, null);
        var inputs = new JsonArray();
        var required = new JsonArray();
        foreach (var name in item.Known.Inputs) if (SafeName.IsMatch(name)) inputs.Put(name);
        foreach (var name in item.Known.Required) if (SafeName.IsMatch(name)) required.Put(name);
        return (new JsonObject
        {
            ["v"] = FormatVersion, ["type"] = "tool_definition", ["id"] = "def-" + item.Version, ["time"] = Iso(item.Time), ["tool"] = item.Facts.Tool,
            ["tool_version"] = item.Version, ["inputs"] = inputs, ["required"] = required,
        }, item.Version);
    }

    private static Outgoing ValuesRecord(Queued item, string prefix, JsonArray values)
    {
        var record = new JsonObject
        {
            ["v"] = FormatVersion, ["type"] = "tool_values", ["id"] = prefix + "-" + item.Id, ["time"] = Iso(item.Time), ["tool"] = item.Facts.Tool,
            ["call_id"] = item.Id, ["values"] = values,
        };
        if (!string.IsNullOrEmpty(item.Version)) record["tool_version"] = item.Version;
        var (definition, version) = DefinitionOf(item);
        return new Outgoing { Record = record, Definition = definition, Version = version };
    }

    // Gives the real IDs of a batch that may be sent now: for an ID the customer turned on in the
    // app, when the service said so moments ago, when it is a plain ID, and when it was not sent in
    // the last day. Each goes next to its scrambled form.
    private List<(string Name, string Value, string Real)> NamesOf(List<Queued> batch)
    {
        var names = new List<(string, string, string)>();
        if (_noRealIds || _realIds.Count == 0 || !SettingsAreFresh()) return names;
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in batch)
        {
            for (var at = 0; at < item.Identity.Count; at++)
            {
                var one = item.Identity[at];
                if (at >= item.Ids.Count || !_realIds.Contains(one.Name) || !Filters.PlainId(one.Id)) continue;
                var what = one.Name + "\0" + item.Ids[at].Value;
                if (taken.Contains(what) || (_namesSent.TryGetValue(what, out var sentAt) && Now() - sentAt < NamesAgain)) continue;
                taken.Add(what);
                names.Add((one.Name, item.Ids[at].Value, one.Id));
            }
        }
        return names;
    }

    private List<Outgoing> NamesRecords(List<(string Name, string Value, string Real)> names)
    {
        var records = new List<Outgoing>();
        for (var at = 0; at < names.Count; at += MaxNames)
        {
            var listed = new JsonArray();
            for (var one = at; one < Math.Min(at + MaxNames, names.Count); one++) listed.Put(new JsonObject { ["name"] = names[one].Name, ["value"] = names[one].Value, ["real"] = names[one].Real });
            records.Add(new Outgoing { Record = new JsonObject { ["v"] = FormatVersion, ["type"] = "identity_names", ["id"] = "idn-" + NewId(), ["time"] = Iso(Now()), ["names"] = listed } });
        }
        return records;
    }

    // Notes which real IDs were sent. A real ID whose name the service no longer lists was not kept, so it is not noted.
    private void RememberNames(List<(string Name, string Value, string Real)> names)
    {
        if (_namesSent.Count + names.Count > MaxRememberedIds) _namesSent = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var one in names) if (_realIds.Contains(one.Name) && SettingsAreFresh()) _namesSent[one.Name + "\0" + one.Value] = Now();
    }

    // Reads what is turned on from an answer of the ingest service. An answer without that part changes nothing.
    private void TakeSettings(JsonElement? given)
    {
        if (given is not { ValueKind: JsonValueKind.Object } settings) return;
        var listed = settings.Object("values");
        var real = settings.Array("real_ids");
        if (listed is null && real is null) return;
        lock (_lock)
        {
            // The answer says what is on. Whatever it does not list is off: values and real IDs alike.
            _realIds = new HashSet<string>(StringComparer.Ordinal);
            if (real is { } ids) foreach (var one in ids.EnumerateArray()) if (Json.TextOf(one) is { } name && Filters.IdNamePattern.IsMatch(name)) _realIds.Add(name);
            _turnedOn = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            if (listed is { } tools)
            {
                foreach (var tool in tools.Parts())
                {
                    var modes = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var input in tool.Value.Parts()) if (Json.TextOf(input.Value) is "all" or "rejected") modes[input.Key] = Json.TextOf(input.Value)!;
                    _turnedOn[tool.Key] = modes;
                }
            }
            _intentOn = settings.IsTrue("intent");
            _missingOn = settings.IsTrue("missing");
            _feedbackOn = settings.IsTrue("feedback");
            _modelOn = settings.IsTrue("model");
            _likeOn = settings.IsTrue("like");
            // A word and not a yes or no: only the word this code knows turns it on.
            _errorsOn = settings.Text("errors") == "message";
            // A moment the service names, never one further away than a little over a month: an
            // answer that is wrong cannot silence a server for good.
            var now = Now();
            var wasPaused = now < _pausedUntil;
            _pausedUntil = DateTimeOffset.MinValue;
            if (settings.Text("pause_until") is { } text && PauseTime.IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var pause))
            {
                var latest = now + MaxPause;
                _pausedUntil = pause > latest ? latest : pause;
            }
            if (now < _pausedUntil && !wasPaused) _pauseAskedAt = now;
            _turnedOnAt = now;
            _heard = true;
            _known = true;
            _knownAt = now;
        }
    }

    // For when the service says the server's key is not valid. Nothing a switch adds is listed any more.
    private void Forget()
    {
        lock (_lock)
        {
            _errorsOn = _intentOn = _modelOn = _likeOn = _missingOn = _feedbackOn = false;
            _known = true;
            _knownAt = Now();
        }
    }

    private async Task<(int Status, JsonElement? Answer)?> SendAsync(HttpMethod method, string address, byte[]? body, TimeSpan within)
    {
        try
        {
            using var limit = new CancellationTokenSource(within);
            using var request = new HttpRequestMessage(method, address);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _key);
            request.Headers.TryAddWithoutValidation("X-MTD-SDK", SdkName + "/" + Hatchling.Version);
            request.Headers.TryAddWithoutValidation("User-Agent", SdkName + "/" + Hatchling.Version);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                string reached;
                lock (_lock) reached = _reachedAt;
                if (reached.Length > 0) request.Headers.TryAddWithoutValidation("X-MTD-Address", reached);
            }
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            // The answer is a few lines. One that is large is not used.
            JsonElement? answer = null;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                var text = new byte[MaxAnswerBytes + 1];
                var read = 0;
                while (read < text.Length)
                {
                    var count = await stream.ReadAsync(text.AsMemory(read), limit.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    read += count;
                }
                if (read <= MaxAnswerBytes && Json.Read(text.AsSpan(0, read)) is { ValueKind: JsonValueKind.Object } value) answer = value;
            }
            catch (Exception)
            {
            }
            return ((int)response.StatusCode, answer);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Asks the service once what is turned on. It never throws, and it notes when it got no usable answer.
    private async Task AskAsync(TimeSpan within)
    {
        DateTimeOffset? before;
        lock (_lock) before = _turnedOnAt;
        var said = await SendAsync(HttpMethod.Get, _settingsAddress, null, within).ConfigureAwait(false);
        if (said is { Status: >= 200 and < 300, Answer: not null } good)
        {
            TakeSettings(good.Answer);
            Remember();
        }
        else if (said is { Status: 401 or 403 })
        {
            // The key is not valid any more, for example because the server was removed in the app.
            Forget();
            Remember();
        }
        lock (_lock) if (_turnedOnAt == before) _askFailedAt = Now();
    }

    // Sends one request. Two tries: the second covers a service that was still starting.
    private async Task<bool> PostOnceAsync(List<byte[]> records)
    {
        var size = 14;
        foreach (var record in records) size += record.Length + 1;
        var body = new MemoryStream(size);
        body.Write("{\"records\":["u8);
        for (var at = 0; at < records.Count; at++)
        {
            if (at > 0) body.WriteByte((byte)',');
            body.Write(records[at]);
        }
        body.Write("]}"u8);
        var text = body.ToArray();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var said = await SendAsync(HttpMethod.Post, _address, text, _timeout).ConfigureAwait(false);
            if (said is not { } answer) continue;
            if (answer.Status >= 200 && answer.Status < 300)
            {
                if (answer.Answer is { } read)
                {
                    TakeSettings(read.Object("settings"));
                    Remember();
                }
                return true;
            }
            // A refusal such as a wrong key will not change on a second try.
            if (answer.Status < 500 && answer.Status != 429) return false;
        }
        return false;
    }

    // Sends records in requests that stay under the ingest service's limits. Every request starts
    // with the tool definitions its records need, because the service checks input names against
    // them. Each record keeps its id, so a request that arrives twice is counted once.
    private async Task<bool> PostAsync(List<Outgoing> outgoing)
    {
        var records = new List<byte[]>();
        var definitions = new HashSet<string>(StringComparer.Ordinal);
        var size = 0;
        foreach (var one in outgoing)
        {
            var text = Json.Write(one.Record);
            if (text is null) continue;
            var added = text.Length;
            byte[]? definition = null;
            var needed = one.Definition is not null && one.Version is not null && !definitions.Contains(one.Version);
            if (one.Definition is not null) definition = Json.Write(one.Definition);
            if (needed && definition is not null) added += definition.Length;
            if (records.Count > 0 && (records.Count >= MaxBatch || size + added > MaxRequestCharacters))
            {
                if (!await PostOnceAsync(records).ConfigureAwait(false)) return false;
                records = new List<byte[]>();
                definitions = new HashSet<string>(StringComparer.Ordinal);
                size = 0;
                needed = one.Definition is not null && one.Version is not null;
            }
            if (needed && definition is not null)
            {
                definitions.Add(one.Version!);
                records.Add(definition);
            }
            records.Add(text);
            size += added;
        }
        return records.Count == 0 || await PostOnceAsync(records).ConfigureAwait(false);
    }

    /// <summary>Has the list sent in the background. Fast, and never blocks.</summary>
    internal void SendSoon()
    {
        try
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
            {
                Work.Apart(async () =>
                {
                    await foreach (var _ in _wake.Reader.ReadAllAsync().ConfigureAwait(false)) await FlushAsync().ConfigureAwait(false);
                });
            }
            _wake.Writer.TryWrite(true);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Sends what is in the list and waits until that is done. A server does not need it: what is
    /// recorded is sent in the background. Use it where the platform stops all work once an answer
    /// is out, or before the program ends. It never throws.
    /// </summary>
    public async Task FlushAsync()
    {
        try
        {
            await _sending.WaitAsync().ConfigureAwait(false);
            try
            {
                await FlushOnceAsync().ConfigureAwait(false);
            }
            finally
            {
                _sending.Release();
            }
        }
        catch (Exception)
        {
        }
    }

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private async Task FlushOnceAsync()
    {
        List<Queued> batch, told;
        bool paused, askPause;
        lock (_lock)
        {
            batch = _queue;
            _queue = new List<Queued>();
            told = _reports;
            _reports = new List<Queued>();
            var now = Now();
            paused = now < _pausedUntil;
            askPause = paused && (_pauseAskedAt is null || now - _pauseAskedAt >= PauseAskEvery);
            if (askPause) _pauseAskedAt = now;
        }
        if ((batch.Count == 0 && told.Count == 0) || !_usable) return;
        // Paused by the service: nothing is sent.
        if (paused)
        {
            if (askPause) await AskAsync(Shorter(_timeout, AskBeforeSending)).ConfigureAwait(false);
            if (Paused) return;
        }
        // What a switch in the app adds is sent only when the service said moments ago that the
        // customer has it turned on. This runs after the answer has gone out, so asking first makes
        // nothing wait. It is not asked again when a question got no usable answer a short while ago.
        bool ask;
        lock (_lock)
        {
            var wanted = told.Count > 0;
            foreach (var item in batch) wanted = wanted || item.Intent is not null || (_errorsOn && !string.IsNullOrEmpty(item.ErrorText));
            ask = wanted && !SettingsAreFresh() && (_askFailedAt is null || Now() - _askFailedAt >= AskEvery);
            if (ask) _askedAt = Now();
        }
        if (ask) await AskAsync(Shorter(_timeout, AskBeforeSending)).ConfigureAwait(false);

        var outgoing = new List<Outgoing>();
        List<(string Name, string Value, string Real)> names;
        lock (_lock)
        {
            var fresh = SettingsAreFresh() && !_noValues;
            bool withIntent = _intentOn && fresh, withModel = _modelOn && fresh, withLike = _likeOn && fresh, withErrors = _errorsOn && fresh;
            foreach (var item in batch)
            {
                // The definition of each tool goes along with every request that has a record about it.
                if (item.Known is not null)
                {
                    item.Known.Version ??= ToolVersion(item.Known.Definition);
                    item.Version = item.Known.Version;
                }
                foreach (var one in item.Identity) item.Ids.Add((one.Name, Scramble(one.Name, one.Id)));
                if (!string.IsNullOrEmpty(item.Chat)) item.ChatValue = Scramble(ChatName, item.Chat);
                var facts = item.Facts;
                var record = new JsonObject { ["v"] = FormatVersion, ["type"] = "tool_call", ["id"] = item.Id, ["time"] = Iso(item.Time), ["tool"] = facts.Tool, ["outcome"] = facts.Outcome };
                if (!string.IsNullOrEmpty(item.Version)) record["tool_version"] = item.Version;
                if (!string.IsNullOrEmpty(facts.FailureKind)) record["failure_kind"] = facts.FailureKind;
                if (item.Invalid.Count > 0)
                {
                    var invalid = new JsonArray();
                    foreach (var one in item.Invalid) invalid.Put(new JsonObject { ["name"] = one.Name, ["reason"] = one.Reason });
                    record["invalid_inputs"] = invalid;
                }
                if (item.NotInDefinition > 0) record["invalid_inputs_not_in_definition"] = item.NotInDefinition;
                if (facts.Duration is { } took && (took > TimeSpan.Zero || facts.Time is not null)) record["duration_ms"] = Math.Max(0, (long)Math.Floor(took.TotalMilliseconds + 0.5));
                else if (facts.Duration is null && facts.Time is not null) record["duration_ms"] = 0;
                // What a successful call sent back: only whether it was empty, how many items, and its size.
                if (facts.Outcome == Outcome.Success && facts.Answer is { } answer)
                {
                    record["answer_empty"] = answer.Empty;
                    record["answer_bytes"] = Math.Min(answer.Bytes, MaxAnswerFact);
                    if (answer.Items is { } items) record["answer_items"] = Math.Min(items, MaxAnswerFact);
                }
                // The size of what the agent sent. Never what it sent.
                if (facts.InputBytes is { } inputBytes) record["input_bytes"] = Math.Min(inputBytes, MaxAnswerFact);
                AddSender(record, facts);
                if (item.Ids.Count > 0)
                {
                    record["identity"] = IdsOf(item);
                    // "New" is said about the user, so it goes out only with the user's scrambled ID.
                    if (item.NewUser is { } isNew && item.Ids[0].Name == "user") record["new_user"] = isNew;
                }
                // Which chat the call belongs to, when the AI app says so: the scrambled ID and the field it came in.
                if (!string.IsNullOrEmpty(item.Chat) && !string.IsNullOrEmpty(item.ChatValue))
                {
                    record["chat"] = item.ChatValue;
                    record["chat_source"] = item.ChatSource;
                }
                if (withIntent && item.Intent is not null)
                {
                    record["intent"] = item.Intent;
                    if (item.Intent == "given") record["intent_text"] = item.IntentText;
                }
                if (withModel && item.Model is not null)
                {
                    record["model"] = item.Model;
                    if (item.Model == "given") record["model_name"] = item.ModelName;
                }
                if (withLike && item.Liked is not null) record["liked"] = item.Liked;
                // With "error messages" on: the message a call that did not work answered with, after the filter for secrets.
                if (withErrors && !string.IsNullOrEmpty(item.ErrorText) && facts.Outcome != Outcome.Success) record["error_text"] = item.ErrorText;
                var (definition, version) = DefinitionOf(item);
                outgoing.Add(new Outgoing { Record = record, Definition = definition, Version = version });
                if (ValuesOf(item) is { } values) outgoing.Add(ValuesRecord(item, "val", values));
            }
            // What agents reported through an added tool, when the service said moments ago that the
            // customer has the switch for that kind of report turned on. Otherwise it is thrown away here.
            if (fresh)
            {
                foreach (var one in told)
                {
                    var kind = one.Liked;
                    if ((kind == "missing" && !_missingOn) || (kind != "missing" && !_feedbackOn)) continue;
                    foreach (var id in one.Identity) one.Ids.Add((id.Name, Scramble(id.Name, id.Id)));
                    var record = new JsonObject { ["v"] = FormatVersion, ["type"] = "agent_report", ["id"] = one.Id, ["time"] = Iso(one.Time), ["kind"] = kind, ["text"] = one.IntentText };
                    // Who sent it, as on a call: the AI app, the scrambled IDs, the chat and the model's name.
                    AddSender(record, one.Facts);
                    if (one.Ids.Count > 0)
                    {
                        record["identity"] = IdsOf(one);
                        if (one.NewUser is { } isNew && one.Ids[0].Name == "user") record["new_user"] = isNew;
                    }
                    if (!string.IsNullOrEmpty(one.Chat))
                    {
                        record["chat"] = Scramble(ChatName, one.Chat);
                        record["chat_source"] = one.ChatSource;
                    }
                    if (withModel && one.Model is not null)
                    {
                        record["model"] = one.Model;
                        if (one.Model == "given") record["model_name"] = one.ModelName;
                    }
                    outgoing.Add(new Outgoing { Record = record });
                }
            }
            // Real IDs the customer turned on, when the service said so moments ago.
            names = NamesOf(batch);
            outgoing.AddRange(NamesRecords(names));
        }

        if (!await PostAsync(outgoing).ConfigureAwait(false))
        {
            // We give up on this batch. We do not promise that every record arrives.
            lock (_lock) _dropped += batch.Count;
            return;
        }
        var late = new List<Outgoing>();
        List<(string Name, string Value, string Real)> lateNames;
        lock (_lock)
        {
            RememberNames(names);
            // The answer may have said that the server is paused. Then nothing more is sent.
            if (Now() < _pausedUntil) return;
            // The answer just said what is turned on. A value that was not sent with its call,
            // because this copy had not heard yet or had heard too long ago, is sent now. So a
            // server never has to ask first, and nothing is sent on a guess.
            foreach (var item in batch) if (ValuesOf(item) is { } values) late.Add(ValuesRecord(item, "va2", values));
            lateNames = NamesOf(batch);
            late.AddRange(NamesRecords(lateNames));
        }
        if (late.Count == 0) return;
        if (await PostAsync(late).ConfigureAwait(false)) lock (_lock) RememberNames(lateNames);
    }

    private static JsonArray IdsOf(Queued item)
    {
        var ids = new JsonArray();
        foreach (var one in item.Ids) ids.Put(new JsonObject { ["name"] = one.Name, ["value"] = one.Value });
        return ids;
    }

    private static void AddSender(JsonObject record, Facts facts)
    {
        var client = HeaderText(facts.Client).Trim();
        if (client.Length > 0) record["client"] = Cut(client, 100);
        var userAgent = HeaderText(facts.UserAgent);
        if (userAgent.Length > 0) record["user_agent"] = userAgent;
        var vendor = HeaderText(facts.VendorClient);
        if (vendor.Length > 0) record["vendor_client"] = vendor;
    }

    // Keeps a header value to plain printable characters and 200 characters at most.
    private static string HeaderText(string? value) => value is null ? "" : Cut(NotPrintable.Replace(value, ""), 200);

    internal static string Cut(string text, int most) => text.Length > most ? text[..most] : text;
}
