// Works out the facts of one tool call from the request and the answer, as MCP writes them.
//
// Everything here runs after the answer has gone out, in the background. It reads inputs and
// outputs only in memory, on the customer's server, to work out facts: which tool, whether the
// call was rejected, and which input was not valid. Only those facts are handed on.

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MindTheDragons;

/// <summary>One "tools/call" and its answer, however they reached us.</summary>
internal sealed class CallSeen
{
    public JsonElement Params;
    public JsonElement? Result;
    public JsonElement? RpcError;
    public TimeSpan Duration;
    public DateTimeOffset CalledAt;
    public string? UserAgent;
    public string? VendorClient;
    public string? ServerAddress;
    public string? Client;
    public Identity? Identity;
    // With the switches allowed: what was taken out of the call, by "intent", "model" and "like".
    public bool Switches;
    public Dictionary<string, object?>? Taken;
}

/// <summary>The tool definitions a recorder knows, by tool name, as the server lists them.</summary>
internal sealed class KnownTools
{
    private readonly object _lock = new();
    private readonly Recorder _recorder;
    private readonly bool _fixed;
    private Dictionary<string, JsonElement> _byName = new(StringComparer.Ordinal);
    private List<string> _order = new();

    internal KnownTools(Recorder recorder, List<JsonElement>? given)
    {
        _recorder = recorder;
        _fixed = given is not null;
        if (given is null) return;
        foreach (var tool in given) if (tool.Text("name") is { } name) _byName[name] = tool;
        recorder.SetTools(given);
    }

    internal JsonElement? Get(string name)
    {
        lock (_lock) return _byName.TryGetValue(name, out var tool) ? tool : null;
    }

    /// <summary>Learns the tool definitions from the server's own answer to "tools/list".</summary>
    internal void Learn(JsonElement parameters, JsonElement result)
    {
        if (_fixed || result.Array("tools") is not { } listed) return;
        List<JsonElement> all;
        lock (_lock)
        {
            if (parameters.Get("cursor") is null or { ValueKind: JsonValueKind.Null })
            {
                _byName = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                _order = new List<string>();
            }
            foreach (var tool in listed.EnumerateArray())
            {
                if (tool.Text("name") is not { } name) continue;
                if (!_byName.ContainsKey(name)) _order.Add(name);
                _byName[name] = tool;
            }
            all = new List<JsonElement>(_order.Count);
            foreach (var name in _order) all.Add(_byName[name]);
        }
        _recorder.SetTools(all);
    }
}

internal static class Observe
{
    // An answer's text up to this size is read as JSON to count its items. A larger one is not.
    private const int MaxCountedText = 100 * 1024;
    // At most this many parts of an answer are looked at to work out its size. Past that, no facts are sent.
    private const int MaxPartsMeasured = 10_000;
    // The size of what an agent sent goes out rounded up to a whole number of these.
    private const int InputSizeStep = 16;
    // The most characters of a failed call's message that are handed to the recorder, which cuts and filters it.
    private const int MaxFailure = 1000;
    private const int MaxMessage = 4000;

    /// <summary>
    /// Gives the size of a value written as JSON, worked out without writing it. Null past 10,000
    /// parts. A list that is longer than the parts still allowed is not walked at all, so the work
    /// stays small however large the value is.
    /// </summary>
    internal static int? SizeOf(JsonElement value)
    {
        var parts = 0;
        return Measure(value, ref parts);
    }

    private static int? Measure(JsonElement item, ref int parts)
    {
        parts++;
        if (parts > MaxPartsMeasured) return null;
        switch (item.ValueKind)
        {
            case JsonValueKind.String:
                return (Json.TextOf(item)?.Length ?? 0) + 2;
            case JsonValueKind.True:
                return 4;
            case JsonValueKind.False:
                return 5;
            case JsonValueKind.Number:
                return item.TryGetDouble(out var number) ? Json.NumberText(number).Length : 4;
            case JsonValueKind.Array:
            {
                var length = item.GetArrayLength();
                if (length > MaxPartsMeasured - parts) return null;
                var total = 2 + Math.Max(0, length - 1);
                foreach (var one in item.EnumerateArray())
                {
                    if (Measure(one, ref parts) is not { } size) return null;
                    total += size;
                }
                return total;
            }
            case JsonValueKind.Object:
            {
                var total = 2;
                var keys = 0;
                foreach (var one in item.Parts())
                {
                    if (Measure(one.Value, ref parts) is not { } size) return null;
                    total += size + one.Key.Length + 3;
                    if (keys > 0) total++;
                    keys++;
                }
                return total;
            }
            default:
                return 4;
        }
    }

    // Says how many items a value holds: the length of a list, or of the only list in an object.
    private static int? ItemsIn(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.GetArrayLength();
        if (value.ValueKind != JsonValueKind.Object) return null;
        int count = 0, found = 0;
        foreach (var one in value.Parts())
        {
            if (one.Value.ValueKind != JsonValueKind.Array) continue;
            count = one.Value.GetArrayLength();
            found++;
        }
        return found == 1 ? count : null;
    }

    private static bool IsEmptyText(string text) => text.Trim() is "" or "[]" or "{}" or "null";

    /// <summary>
    /// Gives facts about what a successful call sent back: whether the answer was empty, how many
    /// items it held when that can be told, and its size. Only what MCP defines is looked at
    /// ("content" and "structuredContent"), never words a server uses.
    /// </summary>
    internal static AnswerFacts? AnswerFactsOf(JsonElement result)
    {
        if (SizeOf(result) is not { } size) return null;
        var content = result.Array("content");
        var structured = result.Object("structuredContent");
        var facts = new AnswerFacts { Bytes = size };
        if (structured is { } given) facts.Items = ItemsIn(given);
        var texts = new List<string>();
        var parts = 0;
        if (content is { } blocks)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                parts++;
                if (block.IsObject() && block.Text("type") == "text" && block.Text("text") is { } text) texts.Add(text);
            }
        }
        if (facts.Items is null && parts == 1 && texts.Count == 1 && Encoding.UTF8.GetByteCount(texts[0]) <= MaxCountedText)
        {
            if (Json.Read(Encoding.UTF8.GetBytes(texts[0])) is { } parsed) facts.Items = ItemsIn(parsed);
        }
        var nothingInContent = texts.Count == parts;
        foreach (var text in texts) nothingInContent = nothingInContent && text.Length <= 64 && IsEmptyText(text);
        var structuredParts = structured is { } any ? any.Parts().Count : 0;
        facts.Empty = facts.Items == 0 || (nothingInContent && structuredParts == 0);
        return facts;
    }

    /// <summary>
    /// Gives the size of what the agent sent as the tool's inputs. Only this number is handed on,
    /// never an input. It is rounded up, because an exact size can tell two short values apart.
    /// </summary>
    internal static int? InputSize(JsonElement? given)
    {
        if (given is not { } value || value.ValueKind == JsonValueKind.Null) return null;
        if (SizeOf(value) is not { } size) return null;
        return (int)Math.Ceiling(size / (double)InputSizeStep) * InputSizeStep;
    }

    /// <summary>
    /// Gives the message a call that did not work answered with: the text the agent received. The
    /// recorder filters it for secrets and sends it only while the customer has "error messages" on.
    /// </summary>
    internal static string FailureText(JsonElement? rpcError, JsonElement? result)
    {
        if (rpcError is not null) return Filters.CutCharacters(rpcError.Text("message") ?? "", MaxFailure);
        if (!result.IsTrue("isError") || result.Array("content") is not { } content) return "";
        var text = "";
        foreach (var block in content.EnumerateArray())
        {
            if (!block.IsObject() || block.Text("type") != "text" || block.Text("text") is not { } piece) continue;
            if (text.Length > 0) text += " ";
            text += Filters.CutCharacters(piece, MaxFailure);
            if (text.Length >= MaxFailure) break;
        }
        return Filters.CutCharacters(text, MaxFailure);
    }

    /// <summary>Reads what a call itself says about who sent it: the AI app's name, and the ID of the chat.</summary>
    internal static (string? Client, string? Chat, string? ChatSource) SentBy(JsonElement parameters, string? connected)
    {
        var client = connected;
        if (parameters.Object("_meta") is not { } meta) return (client, null, null);
        if (meta.Object("io.modelcontextprotocol/clientInfo").Text("name") is { } name) client = name;
        // The ID of the chat, from the first known field that holds one. The recorder scrambles it.
        foreach (var field in Recorder.ChatSources)
        {
            if (meta.Text(field) is { } value && Encoding.UTF8.GetByteCount(value) <= 1024 && value.Trim().Length > 0) return (client, value, field);
        }
        return (client, null, null);
    }

    /// <summary>
    /// The name of the model that made a call. An app that names its model on the call itself knows
    /// it for certain, so that name goes before the one the agent wrote. Only that name is read.
    /// </summary>
    internal static object? ModelSaid(JsonElement parameters, object? written) =>
        parameters.Object("_meta").Object("x-codex-turn-metadata").Text("model") is { Length: <= 1024 } named && named.Trim().Length > 0 ? named : written;

    // Reads MCP's own way for a server to say "this is a long job": the answer is a task, not the
    // tool's result. Null for any other answer.
    private static string? TaskOutcome(JsonElement result)
    {
        var task = result.Object("task");
        var hasTask = task is not null;
        var taskId = task.Text("taskId") ?? "";
        if (result.Text("resultType") != "task" && !(hasTask && taskId.Length > 0)) return null;
        var status = result.Text("status");
        if (hasTask && task.Get("status") is { ValueKind: not JsonValueKind.Null } own) status = Json.TextOf(own);
        return status switch
        {
            "completed" => Outcome.Success,
            "failed" => Outcome.Error,
            "cancelled" => Outcome.Cancelled,
            "input_required" => Outcome.InputRequired,
            _ => Outcome.Pending,
        };
    }

    // ---- Checking what an agent sent against the tool's own definition ----

    private static readonly Regex DateRule = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DateTimeRule = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?([Zz]|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant);
    private static readonly ConcurrentDictionary<string, Regex?> Patterns = new(StringComparer.Ordinal);

    // Prepares a pattern of a tool's definition once. It is run in a way whose time grows only with
    // the length of the text, so a pattern from a definition is safe to run on what an agent sent.
    // A pattern that cannot be run that way is skipped.
    private static Regex? Pattern(string source)
    {
        if (source.Length > 200) return null;
        if (Patterns.TryGetValue(source, out var known)) return known;
        Regex? made;
        try
        {
            made = new Regex(source, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        }
        catch (Exception)
        {
            made = null;
        }
        if (Patterns.Count < 1000) Patterns[source] = made;
        return made;
    }

    private static string TypeOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "null",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Number => value.TryGetDouble(out var number) && number == Math.Truncate(number) && !double.IsInfinity(number) ? "integer" : "number",
        JsonValueKind.String => "string",
        JsonValueKind.Array => "array",
        _ => "object",
    };

    // Says whether two plain values are the same value.
    private static bool Same(JsonElement option, JsonElement value) => option.ValueKind switch
    {
        JsonValueKind.Null => value.ValueKind == JsonValueKind.Null,
        JsonValueKind.True or JsonValueKind.False => value.ValueKind == option.ValueKind,
        JsonValueKind.Number => value.ValueKind == JsonValueKind.Number && option.TryGetDouble(out var a) && value.TryGetDouble(out var b) && a == b,
        JsonValueKind.String => value.ValueKind == JsonValueKind.String && Json.TextOf(option) == Json.TextOf(value),
        _ => false,
    };

    private static string? Breaks(JsonElement rule, JsonElement value)
    {
        var actual = TypeOf(value);
        List<string?>? allowed = null;
        if (rule.Get("type") is { } kind)
        {
            if (kind.ValueKind == JsonValueKind.String) allowed = new List<string?> { Json.TextOf(kind) };
            else if (kind.ValueKind == JsonValueKind.Array)
            {
                allowed = new List<string?>();
                foreach (var one in kind.EnumerateArray()) allowed.Add(Json.TextOf(one));
            }
        }
        if (allowed is not null)
        {
            var fits = false;
            foreach (var one in allowed) fits = fits || one == actual || (actual == "integer" && one == "number");
            if (!fits) return "wrong_type";
        }
        if (rule.Array("enum") is { } options)
        {
            var found = false;
            foreach (var option in options.EnumerateArray()) found = found || Same(option, value);
            if (!found) return "not_allowed_value";
        }
        if (rule.Get("const") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array) } constant && !Same(constant, value)) return "not_allowed_value";
        if (value.ValueKind == JsonValueKind.String && Json.TextOf(value) is { } text)
        {
            var format = rule.Text("format");
            if (format == "date" && !DateRule.IsMatch(text)) return "wrong_format";
            if (format == "date-time" && !DateTimeRule.IsMatch(text)) return "wrong_format";
            if (rule.Text("pattern") is { } source && Pattern(source) is { } pattern)
            {
                try
                {
                    if (!pattern.IsMatch(Filters.CutCharacters(text, 2000))) return "wrong_format";
                }
                catch (Exception)
                {
                    // A pattern that took too long says nothing.
                }
            }
            double length = text.Length;
            if (rule.Get("minLength").Number() is { } least && length < least) return "out_of_range";
            if (rule.Get("maxLength").Number() is { } most && length > most) return "out_of_range";
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var given))
        {
            if (rule.Get("minimum").Number() is { } least && given < least) return "out_of_range";
            if (rule.Get("maximum").Number() is { } most && given > most) return "out_of_range";
            if (rule.Get("exclusiveMinimum").Number() is { } above && given <= above) return "out_of_range";
            if (rule.Get("exclusiveMaximum").Number() is { } below && given >= below) return "out_of_range";
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            double count = value.GetArrayLength();
            if (rule.Get("minItems").Number() is { } least && count < least) return "out_of_range";
            if (rule.Get("maxItems").Number() is { } most && count > most) return "out_of_range";
        }
        return null;
    }

    private static List<KeyValuePair<string, JsonElement>> Sorted(JsonElement given)
    {
        var parts = given.Parts();
        parts.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return parts;
    }

    /// <summary>
    /// Checks arguments against a tool's input definition and lists the top-level inputs that break
    /// it. It covers the common rules: required, type, enum, const, format (date, date-time),
    /// pattern, and the limits on numbers, text length and list length. A rule it does not know is
    /// skipped, so it never reports a problem it is not sure about. It returns names and reasons,
    /// never values.
    /// </summary>
    internal static List<InvalidInput> CheckArguments(JsonElement? inputSchema, JsonElement? arguments)
    {
        var problems = new List<InvalidInput>();
        if (inputSchema is not { ValueKind: JsonValueKind.Object } schema) return problems;
        var given = arguments is { ValueKind: JsonValueKind.Object } sent ? sent : (JsonElement?)null;
        var properties = schema.Object("properties");
        if (schema.Array("required") is { } required)
        {
            foreach (var one in required.EnumerateArray()) if (Json.TextOf(one) is { } name && given.Get(name) is null) problems.Add(new InvalidInput(name, "missing"));
        }
        if (given is null) return problems;
        foreach (var one in Sorted(given.Value))
        {
            if (properties.Get(one.Key) is not { } rule)
            {
                // An input the tool does not have. Its name could be anything, so the recorder counts it and never sends it.
                if (schema.Get("additionalProperties") is { ValueKind: JsonValueKind.False }) problems.Add(new InvalidInput(one.Key, "other"));
                continue;
            }
            if (rule.IsObject() && Breaks(rule, one.Value) is { } reason) problems.Add(new InvalidInput(one.Key, reason));
        }
        return problems;
    }

    private static bool IsNamePart(char sign) => sign == '_' || sign == '$' || (sign >= '0' && sign <= '9') || (sign >= 'A' && sign <= 'Z') || (sign >= 'a' && sign <= 'z');

    // Says whether a text appears in the message on its own: "list" does not appear on its own in "list_briefs".
    private static bool StandsAlone(string message, string text)
    {
        if (text.Length == 0) return false;
        for (var from = 0; from <= message.Length;)
        {
            var at = message.IndexOf(text, from, StringComparison.Ordinal);
            if (at < 0) return false;
            var end = at + text.Length;
            var before = IsNamePart(text[0]) && at > 0 && IsNamePart(message[at - 1]);
            var after = IsNamePart(text[^1]) && end < message.Length && IsNamePart(message[end]);
            if (!before && !after) return true;
            from = at + 1;
        }
        return false;
    }

    /// <summary>
    /// Finds the input a server's rejection is about, from the server's own message. It is only used
    /// when the server itself said the inputs were not valid.
    ///   - When the message mentions the name of exactly one input, that is the input.
    ///   - When it mentions no input by name and quotes the value of exactly one, that is the input.
    ///   - In every other case it names nothing. It does not guess.
    /// The message and the values are read here, on the customer's server. Only names and reasons
    /// are returned, never a value or any of the message.
    /// </summary>
    internal static List<InvalidInput> NamedByServer(string? message, JsonElement? arguments)
    {
        var named = new List<InvalidInput>();
        if (arguments is not { ValueKind: JsonValueKind.Object } given || string.IsNullOrEmpty(message)) return named;
        message = Filters.CutCharacters(message, MaxMessage);
        // A short name or value such as "a" or "no" would be found in almost any sentence, so it proves nothing.
        var mentioned = new List<string>();
        var quoted = new List<string>();
        foreach (var one in Sorted(given))
        {
            if (one.Key.Length >= 3 && StandsAlone(message, one.Key)) mentioned.Add(one.Key);
            if (one.Value.ValueKind == JsonValueKind.String && Json.TextOf(one.Value) is { } value && value.Trim().Length >= 3 && value.Length <= 500 && StandsAlone(message, value.Trim())) quoted.Add(one.Key);
        }
        if (mentioned.Count == 1) named.Add(new InvalidInput(mentioned[0], quoted.Contains(mentioned[0]) ? "not_allowed_value" : "other"));
        else if (mentioned.Count == 0 && quoted.Count == 1) named.Add(new InvalidInput(quoted[0], "not_allowed_value"));
        return named;
    }

    // ---- One call ----

    /// <summary>Works out the facts of one tool call and hands them to the recorder. False when nothing was recorded.</summary>
    internal static bool RecordCall(Recorder recorder, KnownTools tools, HatchlingOptions options, CallSeen seen)
    {
        if (seen.Params.Text("name") is not { } name) return false;
        var tool = tools.Get(name);
        var known = tool is not null;
        var arguments = seen.Params.Get("arguments");
        // A failed call to a tool we do not know may be a call to a tool the server does not have. Its
        // name is then something an agent made up, and that must not be sent. So it is left out. A
        // failed call to a real tool is recorded once the server's tools are known.
        if (!known && (seen.RpcError is not null || seen.Result.IsTrue("isError"))) return false;
        var outcome = Outcome.Unknown;
        var invalid = new List<InvalidInput>();
        if (seen.RpcError is { } failed)
        {
            outcome = Outcome.Error;
            if (failed.Get("code").Number() == -32602)
            {
                outcome = Outcome.InvalidArguments;
                if (known) invalid = CheckArguments(tool.Get("inputSchema"), arguments);
                // The inputs fit the tool's definition, and the server still rejected them. The
                // server's own message usually says which input it was.
                if (invalid.Count == 0) invalid = NamedByServer(failed.Text("message"), arguments);
            }
        }
        else if (seen.Result is { } result)
        {
            outcome = Outcome.Success;
            if (result.IsTrue("isError"))
            {
                // The tool says it failed. It counts as rejected inputs only when the inputs break the tool's own definition.
                if (known) invalid = CheckArguments(tool.Get("inputSchema"), arguments);
                outcome = invalid.Count > 0 ? Outcome.InvalidArguments : Outcome.Error;
            }
            else if (TaskOutcome(result) is { } task) outcome = task;
            else if (SaysStillWorking(options, result, name)) outcome = Outcome.Pending;
        }
        var facts = new Facts
        {
            Tool = name, Outcome = outcome, Duration = seen.Duration, Time = seen.CalledAt, UserAgent = seen.UserAgent, Identity = seen.Identity,
            VendorClient = seen.VendorClient, ServerAddress = seen.ServerAddress, InputBytes = InputSize(arguments),
        };
        if (outcome == Outcome.InvalidArguments)
        {
            facts.FailureKind = "validation";
            facts.InvalidInputs = invalid;
        }
        if (!options.NeverSendValues)
        {
            // What the agent sent stays in the recorder's memory. A value goes out only for an input
            // the customer turned on in the app, after the filter for secrets.
            facts.Arguments = arguments;
            if (outcome is Outcome.Error or Outcome.InvalidArguments) facts.ErrorText = FailureText(seen.RpcError, seen.Result);
        }
        if (outcome == Outcome.Success && seen.Result is { } answer) facts.Answer = AnswerFactsOf(answer);
        (facts.Client, facts.Chat, facts.ChatSource) = SentBy(seen.Params, seen.Client);
        if (seen.Switches)
        {
            // With the switches allowed, the recorder marks the call and sends what the agent added,
            // but only what the service says the customer has turned on in the app.
            facts.Switches = true;
            if (seen.Taken is { } taken)
            {
                taken.TryGetValue("intent", out facts.IntentText);
                taken.TryGetValue("model", out facts.ModelText);
                taken.TryGetValue("like", out facts.LikeText);
            }
            facts.ModelText = ModelSaid(seen.Params, facts.ModelText);
        }
        recorder.Record(facts);
        return true;
    }

    // Asks the customer's own check, when there is one. A check that throws counts as "no".
    private static bool SaysStillWorking(HatchlingOptions options, JsonElement result, string tool)
    {
        if (options.StillWorking is null) return false;
        try
        {
            return options.StillWorking(result, tool);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---- Reading what went over the wire ----

    /// <summary>Reads JSON-RPC messages from a JSON text: one message or a list of them.</summary>
    internal static List<JsonElement> ReadMessages(ReadOnlySpan<byte> text)
    {
        var messages = new List<JsonElement>();
        if (Json.Read(text) is not { } value) return messages;
        if (value.ValueKind == JsonValueKind.Object) messages.Add(value);
        else if (value.ValueKind == JsonValueKind.Array) foreach (var one in value.EnumerateArray()) if (one.IsObject()) messages.Add(one);
        return messages;
    }

    private static readonly Regex EventEnd = new(@"\r?\n\r?\n", RegexOptions.CultureInvariant);

    /// <summary>Reads the JSON-RPC messages of the complete events of an event stream.</summary>
    internal static List<JsonElement> ReadEvents(string text)
    {
        var messages = new List<JsonElement>();
        var events = EventEnd.Split(text);
        // What comes after the last empty line is an event that has not all arrived.
        for (var at = 0; at < events.Length - 1; at++)
        {
            var data = new List<string>();
            foreach (var line in events[at].Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var rest = line[5..];
                data.Add(rest.StartsWith(' ') ? rest[1..] : rest);
            }
            if (data.Count > 0) messages.AddRange(ReadMessages(Encoding.UTF8.GetBytes(string.Join("\n", data))));
        }
        return messages;
    }

    internal static bool HasAnswer(JsonElement message) => message.Get("result") is not null || message.Get("error") is not null;

    /// <summary>Writes the id of a message so that the id of a request and of its answer compare as equal.</summary>
    internal static string IdKey(JsonElement? id) => id switch
    {
        { ValueKind: JsonValueKind.Number } number => number.TryGetDouble(out var value) ? "n:" + Json.NumberText(value) : "",
        { ValueKind: JsonValueKind.String } text => "s:" + Json.TextOf(text),
        _ => "",
    };
}
