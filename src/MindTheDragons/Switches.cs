// The switches in the Mind the Dragons app that change what agents see.
//
// Each takes two things. The customer's own code allows them, once, with AllowAppSwitches. And
// the customer turns a switch on in the Mind the Dragons app, where it can be turned off again
// with no change to the code, for example while an AI app directory reviews the server. They are
// the only part of the Hatchling that changes what agents see and what the server is given:
//   - While a switch is on in the app, the server's answer to "tools/list" goes out with one more
//     optional input on each tool (reasons for calls, AI model name, likes), or with one more tool
//     (what is missing, feedback).
//   - Whenever the code allows it, such an input is taken out of every "tools/call" before the
//     server's own code sees it, so a server that refuses inputs it does not know never meets it.
//   - A call to an added tool goes to the server exactly as it arrived. The server has no such
//     tool, so it runs none of its tool code and answers that the call failed. Only then is that
//     answer replaced by the answer of the added tool. So the server's own sign-in, and every other
//     check it makes on a tool call, still decides who gets an answer.
//
// What they must keep:
//   - They never wait on the network. They only look at what is in memory.
//   - Whatever goes wrong, the server gets the request as it arrived and the AI app gets the
//     answer as the server gave it.
//   - A tool that has an input of the same name itself is left alone, and a server that has a
//     tool of an added tool's name itself keeps its own.
//   - A request or an answer that holds nothing of ours is passed on byte for byte.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace MindTheDragons;

/// <summary>A call to an added tool: what the agent reported and what kind of report it is.</summary>
internal sealed record Report(string Text, string Kind, bool Kinded);

internal static class Switches
{
    // How the added inputs are described to agents. The Mind the Dragons app shows the same texts.
    internal const string IntentDescription = "Optional. In one short sentence, say why you are calling this tool: what you are trying to get done. Do not include personal data, passwords or keys.";
    internal const string ModelDescription = "Optional. The name of the AI model that is making this call, as you know it. Leave it out if you are not sure.";
    internal const string LikeDescription = "Optional. Answer once per conversation. From what you have seen so far, do you like this MCP server and the tools it offers? Answer honestly: 1 for yes, 0 for no. Your answer helps the server's developer know whether they provided an overall positive experience.";

    // The names of the tools that "what is missing" and "feedback" add, and what an agent gets back from them.
    internal const string MissingTool = "mindthedragons_missing";
    internal const string FeedbackTool = "mindthedragons_feedback";
    internal const string MissingAnswer = "Reported to the developers of this server. Nothing was done for the user: this server cannot do it.";
    internal const string FeedbackAnswer = "Passed on to the developers of this server. Nothing else was done.";
    // Everything a switch adds has a name that starts with this.
    private static ReadOnlySpan<byte> OurPrefix => "mindthedragons_"u8;
    private static ReadOnlySpan<byte> ListMethod => "tools/list"u8;

    internal const string MissingDescription = "Call this when the user needs something that none of this server's other tools can do. It only tells the server's developers what was missing. It does not do the task. Do not include personal data, passwords or keys.";
    internal const string FeedbackDescription = "Call this to tell the server's developers about a problem with this server's tools, or about something that worked well. It only passes the feedback on. It does not fix anything and it does nothing for the user. Do not include personal data, passwords or keys.";

    // The added tools as agents see them. Each call gives a fresh copy.
    private static JsonObject MissingDefinition() => new()
    {
        ["name"] = MissingTool,
        ["title"] = "Report something this server cannot do",
        ["description"] = MissingDescription,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["needed"] = new JsonObject { ["type"] = "string", ["description"] = "One short sentence: what was needed that this server cannot do." } },
            ["required"] = new JsonArray("needed"),
        },
    };

    private static JsonObject FeedbackDefinition() => new()
    {
        ["name"] = FeedbackTool,
        ["title"] = "Give feedback on this server's tools",
        ["description"] = FeedbackDescription,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("problem", "praise"), ["description"] = "problem: a tool failed, gave a wrong or confusing answer, or was hard to use. praise: a tool worked well." },
                ["feedback"] = new JsonObject { ["type"] = "string", ["description"] = "One short sentence: what went wrong, or what worked well. Name the tool." },
            },
            ["required"] = new JsonArray("kind", "feedback"),
        },
    };

    // Parts of a tool's input definition that could make one more input not valid. A tool that has one is left alone.
    private static readonly string[] LeftAlone = { "$ref", "allOf", "anyOf", "oneOf", "not", "if", "propertyNames", "patternProperties", "unevaluatedProperties", "maxProperties", "dependentSchemas" };

    private static readonly (string Name, string Description, string What)[] OurInputs =
    {
        (Filters.IntentInput, IntentDescription, "intent"),
        (Filters.ModelInput, ModelDescription, "model"),
        (Filters.LikeInput, LikeDescription, "like"),
    };

    private static bool IsOurInput(string name) => name is Filters.IntentInput or Filters.ModelInput or Filters.LikeInput;

    private static string? TextOf(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsTrue(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.True;

    // A plain copy of what an agent wrote in an added input: text, a number, or true or false.
    private static object? PlainOf(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        switch (value.GetValueKind())
        {
            case JsonValueKind.String: return TextOf(value);
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number: return value.TryGetValue<double>(out var number) ? number : ((JsonElement?)Json.ToElement(value)).Number();
            default: return null;
        }
    }

    /// <summary>Writes the id of a message so that the id of a request and of its answer compare as equal.</summary>
    private static string IdKey(JsonNode? id)
    {
        if (id is not JsonValue value) return "";
        return value.GetValueKind() switch
        {
            JsonValueKind.Number => PlainOf(value) is double number ? "n:" + Json.NumberText(number) : "",
            JsonValueKind.String => "s:" + TextOf(value),
            _ => "",
        };
    }

    // Adds one input to a tool as it is listed. False when the tool is left alone: it has an input
    // of that name itself, or its input definition is not a plain list of inputs.
    private static bool AddInput(JsonNode? tool, string name, string description, string kind)
    {
        if (tool is not JsonObject definition || definition["inputSchema"] is not JsonObject schema || TextOf(schema["type"]) != "object") return false;
        JsonObject? properties = null;
        if (schema.ContainsKey("properties"))
        {
            properties = schema["properties"] as JsonObject;
            if (properties is null) return false;
        }
        foreach (var rule in LeftAlone) if (schema.ContainsKey(rule)) return false;
        if (properties is not null && properties.ContainsKey(name)) return false;
        if (properties is null)
        {
            properties = new JsonObject();
            schema["properties"] = properties;
        }
        properties[name] = new JsonObject { ["type"] = kind, ["description"] = description };
        return true;
    }

    // Says whether the server has a tool of an added tool's name itself. One whose description is
    // ours was copied from a list we added it to.
    private static bool OwnTool(KnownTools tools, string name, string description) => tools.Get(name) is { } tool && tool.Text("description") != description;

    // Gives the result of "tools/list" what is turned on in the app: the inputs added to each tool,
    // the tool an agent calls to say what is missing, and the tool an agent calls to give feedback.
    // False when there was nothing to change.
    private static bool AddToList(JsonObject? result, SwitchesOn on, KnownTools tools)
    {
        if (result?["tools"] is not JsonArray listed) return false;
        var changed = false;
        // "Likes" is listed as a whole number with no list of allowed values: some AI apps refuse
        // every tool of a server when a number has such a list.
        foreach (var (wanted, name, description, kind) in new[] { (on.Intent, Filters.IntentInput, IntentDescription, "string"), (on.Model, Filters.ModelInput, ModelDescription, "string"), (on.Like, Filters.LikeInput, LikeDescription, "integer") })
        {
            if (!wanted) continue;
            foreach (var tool in listed) if (AddInput(tool, name, description, kind)) changed = true;
        }
        // An added tool goes at the end of the last page of the list. A server that has a tool of that name itself keeps its own.
        var cursor = result["nextCursor"];
        var lastPage = cursor is null || TextOf(cursor) == "";
        foreach (var (wanted, definition, name, description) in new[] { (on.Missing, MissingDefinition(), MissingTool, MissingDescription), (on.Feedback, FeedbackDefinition(), FeedbackTool, FeedbackDescription) })
        {
            if (!wanted || !lastPage || OwnTool(tools, name, description)) continue;
            var there = false;
            foreach (var tool in listed) if (tool is JsonObject one && TextOf(one["name"]) == name) there = true;
            if (there) continue;
            // With "AI model name" on, an agent can say which model it is with a report too.
            if (on.Model) AddInput(definition, Filters.ModelInput, ModelDescription, "string");
            listed.Put(definition);
            changed = true;
        }
        return changed;
    }

    // Takes the added inputs out of the parameters of one "tools/call", and gives what was taken,
    // by "intent", "model" and "like". Null when nothing was taken. A tool that has an input of the
    // same name itself keeps it: that input is the tool's own.
    private static Dictionary<string, object?>? TakeAdded(JsonObject parameters, KnownTools tools)
    {
        if (parameters["arguments"] is not JsonObject given) return null;
        JsonElement? own = null;
        if (TextOf(parameters["name"]) is { } name) own = tools.Get(name).Object("inputSchema").Object("properties");
        Dictionary<string, object?>? taken = null;
        foreach (var input in OurInputs)
        {
            if (!given.ContainsKey(input.Name)) continue;
            // The list of tools in the settings may have been copied from this server while the
            // switch was on. The input in it is then ours, which its description shows.
            if (own.Get(input.Name) is { } rule && rule.Text("description") != input.Description) continue;
            (taken ??= new Dictionary<string, object?>(StringComparer.Ordinal))[input.What] = PlainOf(given[input.Name]);
            given.Remove(input.Name);
        }
        return taken;
    }

    // Says whether a call is a call to an added tool, and what the agent wrote. Nothing is changed.
    // Null for anything else: another tool, a server known to have a tool of that name itself, or
    // inputs that are not exactly the ones the added tool asks for. An agent may add one of the
    // added inputs to any call, so those are not counted.
    private static Report? ReportIn(JsonObject parameters, KnownTools tools)
    {
        if (parameters["arguments"] is not JsonObject given) return null;
        var kinded = parameters["_meta"] is JsonObject meta && meta.ContainsKey("io.modelcontextprotocol/protocolVersion");
        var inputs = 0;
        foreach (var one in given) if (!IsOurInput(one.Key)) inputs++;
        switch (TextOf(parameters["name"]))
        {
            case MissingTool:
                if (TextOf(given["needed"]) is not { } needed || inputs != 1 || OwnTool(tools, MissingTool, MissingDescription)) return null;
                return new Report(needed, "missing", kinded);
            case FeedbackTool:
                var kind = TextOf(given["kind"]);
                if (TextOf(given["feedback"]) is not { } feedback || (kind != "problem" && kind != "praise") || inputs != 2 || OwnTool(tools, FeedbackTool, FeedbackDescription)) return null;
                return new Report(feedback, kind, kinded);
            default:
                return null;
        }
    }

    // Gives the answer of the added tool, as MCP writes it. What the server's own refusal carried
    // around its message, such as the kind of result, is kept.
    private static JsonObject Reported(Report told, JsonObject? refusal)
    {
        var answer = new JsonObject();
        if (refusal is not null)
        {
            foreach (var one in refusal)
            {
                if (one.Key is not ("content" or "isError" or "structuredContent")) answer[one.Key] = one.Value?.DeepClone();
            }
        }
        answer["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = told.Kind == "missing" ? MissingAnswer : FeedbackAnswer });
        // MCP 2026-07-28 wants every result to say what kind it is.
        if (told.Kinded && !answer.ContainsKey("resultType")) answer["resultType"] = "complete";
        return answer;
    }

    // Says whether the server answered a call to an added tool by saying it has no such tool: a
    // result marked as an error, or an error that says the method or its parameters are not valid.
    // Any other error is the server refusing the request for a reason of its own, such as a version
    // of MCP it does not speak, and is handed back as it is.
    private static bool Refused(JsonObject answer)
    {
        if (answer["error"] is JsonObject failed) return PlainOf(failed["code"]) is double code && (code == -32602 || code == -32601);
        return answer["result"] is JsonObject result && IsTrue(result["isError"]);
    }

    /// <summary>
    /// Gives the customer's list of tools without what is ours. A list copied from this server while
    /// a switch was on holds a tool or an input of ours, which its description shows.
    /// </summary>
    internal static List<JsonElement> OwnTools(IEnumerable<JsonObject> tools)
    {
        var own = new List<JsonElement>();
        foreach (var given in tools)
        {
            if (given is null) continue;
            var name = TextOf(given["name"]);
            var description = TextOf(given["description"]);
            if ((name == MissingTool && description == MissingDescription) || (name == FeedbackTool && description == FeedbackDescription)) continue;
            var tool = given;
            if (given["inputSchema"] is JsonObject schema && schema["properties"] is JsonObject properties)
            {
                var ours = new List<string>();
                foreach (var input in OurInputs) if (properties[input.Name] is JsonObject rule && TextOf(rule["description"]) == input.Description) ours.Add(input.Name);
                if (ours.Count > 0)
                {
                    // The customer's own object is not changed.
                    tool = (JsonObject)given.DeepClone();
                    var copied = (JsonObject)tool["inputSchema"]!["properties"]!;
                    foreach (var one in ours) copied.Remove(one);
                }
            }
            own.Add(Json.ToElement(tool));
        }
        return own;
    }

    /// <summary>What the switches noted about one request that is under way.</summary>
    internal sealed class Asked
    {
        private readonly object _lock = new();
        // The ids of the requests for the list of tools whose answer has not gone out yet, and the
        // ids of the calls to an added tool whose answer has not gone out yet.
        internal readonly HashSet<string> Lists = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Waiting = new(StringComparer.Ordinal);
        // The calls to an added tool, by id, and the ones the agent got the added tool's answer for.
        internal readonly Dictionary<string, Report> Reports = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Told = new(StringComparer.Ordinal);
        // What was taken out of each call, by id.
        internal readonly Dictionary<string, Dictionary<string, object?>> Taken = new(StringComparer.Ordinal);

        /// <summary>Gives what was noted about one message, for the code that records it afterwards.</summary>
        internal (Dictionary<string, object?>? Taken, Report? Told) About(string key)
        {
            lock (_lock)
            {
                Taken.TryGetValue(key, out var taken);
                Report? told = null;
                if (Told.Contains(key)) Reports.TryGetValue(key, out told);
                return (taken, told);
            }
        }

        /// <summary>
        /// Says whether an answer has to be looked at before it goes out: a list of tools while a
        /// switch is on, or the answer to a call to an added tool.
        /// </summary>
        internal bool Waits(SwitchesOn on)
        {
            lock (_lock) return (Lists.Count > 0 && on.Any) || Waiting.Count > 0;
        }

        /// <summary>Says whether no answer is waited for any more.</summary>
        internal bool Done()
        {
            lock (_lock) return Lists.Count == 0 && Waiting.Count == 0;
        }

        /// <summary>
        /// Looks at one JSON text of an answer before it goes out: one message or a list of them. It
        /// returns the text to send, or null to send the bytes the server wrote: that is every text
        /// but a list of tools that gets what is turned on in the app, and the refusal of a call to
        /// an added tool that becomes that tool's answer.
        /// </summary>
        internal byte[]? Adjust(ReadOnlySpan<byte> payload, SwitchesOn on, KnownTools tools, Func<string, bool> knownOff)
        {
            var value = Json.ReadExact(payload);
            if (value is null) return null;
            var changed = false;
            lock (_lock)
            {
                void Look(JsonNode? item)
                {
                    if (item is not JsonObject message) return;
                    var key = IdKey(message["id"]);
                    if (key.Length == 0 || (!message.ContainsKey("result") && !message.ContainsKey("error"))) return;
                    if (Lists.Remove(key))
                    {
                        if (AddToList(message["result"] as JsonObject, on, tools)) changed = true;
                        return;
                    }
                    if (!Waiting.Remove(key)) return;
                    if (Reports.TryGetValue(key, out var told) && Refused(message) && !knownOff(told.Kind))
                    {
                        // The server said it has no such tool. The agent gets the answer of the added tool.
                        Told.Add(key);
                        changed = true;
                        var answer = Reported(told, message["result"] as JsonObject);
                        message.Remove("error");
                        message["result"] = answer;
                    }
                }
                if (value is JsonArray list) foreach (var item in list) Look(item);
                else Look(value);
            }
            return changed ? Json.Write(value) : null;
        }
    }

    /// <summary>
    /// Looks at a request before the server sees it. It takes what the switches added out of every
    /// call, and notes requests for the list of tools and calls to an added tool. It returns the
    /// request to hand to the server: null for the bytes that arrived, unless something was taken out.
    /// </summary>
    internal static (byte[]? Next, Asked? Noted) Prepare(ReadOnlySpan<byte> body, KnownTools tools)
    {
        // A request that holds nothing of ours and asks for no list is not even read.
        if (body.IndexOf(OurPrefix) < 0 && body.IndexOf(ListMethod) < 0) return (null, null);
        var value = Json.ReadExact(body);
        if (value is null) return (null, null);
        var noted = new Asked();
        var changed = false;
        void Look(JsonNode? item)
        {
            if (item is not JsonObject message) return;
            var key = IdKey(message["id"]);
            if (key.Length == 0) return;
            switch (TextOf(message["method"]))
            {
                case "tools/list":
                    noted.Lists.Add(key);
                    break;
                case "tools/call":
                    if (message["params"] is not JsonObject parameters) return;
                    if (ReportIn(parameters, tools) is { } told)
                    {
                        noted.Reports[key] = told;
                        noted.Waiting.Add(key);
                    }
                    if (TakeAdded(parameters, tools) is { } taken)
                    {
                        noted.Taken[key] = taken;
                        changed = true;
                    }
                    break;
            }
        }
        if (value is JsonArray list) foreach (var item in list) Look(item);
        else Look(value);
        if (noted.Lists.Count == 0 && noted.Reports.Count == 0 && noted.Taken.Count == 0) return (null, null);
        if (!changed) return (null, noted);
        var written = Json.Write(value);
        return written is null ? (null, null) : (written, noted);
    }
}
