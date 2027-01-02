// One request to a server on the web and its answer, as they went by.
//
// This file knows nothing about the web server the customer uses. The package for ASP.NET Core
// hands it the bytes of the request as the server reads them and the bytes of the answer as the
// server writes them. Everything is passed on at once, and a copy is kept. With the switches
// allowed, an answer is held back only when it is a list of tools, the server's introduction or
// the answer to a call to an added tool.

using System.Text;
using System.Text.Json;

namespace MindTheDragons;

/// <summary>Where the answer goes out: the customer's web server.</summary>
internal interface IAnswerSink
{
    ValueTask WriteAsync(ReadOnlyMemory<byte> piece, CancellationToken cancellationToken);
    int Status { get; set; }
    string? ContentType { get; }
    string? ContentEncoding { get; }
    string? SessionId { get; }
    bool HasLength { get; }
    // Null for an answer whose length is not said.
    void SetLength(long? length);
}

/// <summary>What is kept of the request itself: a few plain texts, read before the server runs.</summary>
internal sealed class RequestSeen
{
    public string? UserAgent;
    public string? VendorClient;
    public string? SessionId;
    public string? Address;
}

internal sealed class WebExchange
{
    // A request larger than this is not recorded. An answer is read up to this size.
    internal const int MaxRequestBytes = 256 * 1024;
    internal const int MaxWatchedAnswer = 2 * 1024 * 1024;
    // With the switches allowed, a request up to this size is read before the server runs. A larger one is passed on as it arrived.
    internal const int MaxSwitchRequest = 1024 * 1024;
    // How many connections' AI app names are remembered.
    private const int MaxRememberedApps = 2000;

    private readonly Core _core;
    private readonly RequestSeen _request;
    private readonly IAnswerSink _sink;
    private readonly Func<Identity?>? _whoIs;
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;

    internal readonly Note Note = new();

    private readonly object _lock = new();
    private readonly MemoryStream _asked = new();
    private bool _tooLarge;
    private int _status;
    private bool _stream;
    // The server packed the answer (gzip, for example). Its bytes are passed on and not looked at.
    private bool _packed;
    private string _session = "";
    private readonly MemoryStream _answered = new();
    private bool _answeredFull;
    private bool _recorded;
    private bool _asksForCall;
    private bool _identified;
    private Identity? _identity;

    // What the switches noted about the request, and the answer while it is held back to be looked at.
    private Switches.Asked? _switched;
    private bool _holding;
    private bool _begun;
    private MemoryStream _held = new();
    // How much of what is held was already searched for the end of an event.
    private int _searched;

    internal WebExchange(Core core, RequestSeen request, IAnswerSink sink, Func<Identity?>? whoIs)
    {
        _core = core;
        _request = request;
        _sink = sink;
        _whoIs = whoIs;
    }

    /// <summary>Whether the first line of the answer waits, because the answer is looked at before it goes out and is not a stream.</summary>
    internal bool HoldsStart => _holding && !_stream;

    // ---- The request ----

    /// <summary>
    /// Looks at the whole request before the server runs, with the switches allowed, so that what a
    /// switch added to a call can be taken out of it. It returns the request to hand to the server:
    /// null for the bytes that arrived.
    /// </summary>
    internal byte[]? Prepare(byte[] body)
    {
        byte[]? next = null;
        Switches.Asked? noted = null;
        try
        {
            (next, noted) = Switches.Prepare(body, _core.Tools);
        }
        catch (Exception)
        {
            next = null;
            noted = null;
        }
        _switched = noted;
        var handed = next ?? body;
        if (handed.Length > MaxRequestBytes) _tooLarge = true;
        else _asked.Write(handed);
        try
        {
            _holding = noted is not null && noted.Waits(_core.Recorder.Listed());
        }
        catch (Exception)
        {
            _holding = false;
        }
        return next;
    }

    /// <summary>The request is too large to look at. It is handed on as it arrived and not recorded.</summary>
    internal void TooLarge()
    {
        lock (_lock) _tooLarge = true;
    }

    /// <summary>Keeps a copy of a piece of the request that the server just read.</summary>
    internal void Took(ReadOnlySpan<byte> piece)
    {
        try
        {
            lock (_lock)
            {
                if (_tooLarge) return;
                if (_asked.Length + piece.Length > MaxRequestBytes)
                {
                    _tooLarge = true;
                    _asked.SetLength(0);
                    return;
                }
                _asked.Write(piece);
            }
        }
        catch (Exception)
        {
        }
    }

    // ---- The answer ----

    /// <summary>Notes how the answer starts, the first time the server writes or starts it.</summary>
    internal void Begin()
    {
        if (_begun) return;
        _begun = true;
        var status = 200;
        try
        {
            status = _sink.Status;
            var encoding = (_sink.ContentEncoding ?? "").Trim();
            _packed = encoding.Length > 0 && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase);
            lock (_lock)
            {
                _status = status;
                _stream = (_sink.ContentType ?? "").Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
                _session = Recorder.Cut(_sink.SessionId ?? "", 200);
            }
        }
        catch (Exception)
        {
        }
        // An answer is only ever changed when the server sent it as plain JSON or as a stream, not
        // packed, and with a status that says the request itself was taken: 200, or the 400 or 404
        // some servers give a call to a tool they do not have. Anything else goes out as it is.
        if (!_holding) return;
        try
        {
            if (_packed || !(status == 200 || (!_stream && (status == 400 || status == 404)))) _holding = false;
            // An event can go out longer or shorter than the server wrote it.
            else if (_stream && _sink.HasLength) _sink.SetLength(null);
        }
        catch (Exception)
        {
            _holding = false;
        }
    }

    /// <summary>Takes a piece of the answer the server wrote, and passes it on.</summary>
    internal async ValueTask WriteAsync(ReadOnlyMemory<byte> piece, CancellationToken cancellationToken)
    {
        Begin();
        if (!_holding)
        {
            // The answer goes out first.
            await _sink.WriteAsync(piece, cancellationToken).ConfigureAwait(false);
            Gave(piece.Span);
            return;
        }
        // The answer is looked at first, and only then noted, so that what was done with it is
        // known when it is read afterwards.
        try
        {
            await HoldAsync(piece, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gave(piece.Span);
        }
    }

    // Keeps a piece of an answer that is looked at before it goes out. A stream goes out event by
    // event, each one as soon as it is complete. Anything else goes out whole at the end.
    private async ValueTask HoldAsync(ReadOnlyMemory<byte> piece, CancellationToken cancellationToken)
    {
        _held.Write(piece.Span);
        if (_held.Length > MaxWatchedAnswer)
        {
            await ReleaseAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!_stream) return;
        while (_holding)
        {
            byte[]? first;
            bool finished;
            try
            {
                first = FirstEvent();
                if (first is null) return;
                finished = _switched is null || _switched.Done();
            }
            catch (Exception)
            {
                first = null;
                finished = true;
            }
            if (first is not null) await _sink.WriteAsync(first, cancellationToken).ConfigureAwait(false);
            if (finished) await ReleaseAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Takes the first complete event out of what is held, as it goes out. Null when none has all arrived.
    private byte[]? FirstEvent()
    {
        var all = _held.GetBuffer().AsSpan(0, (int)_held.Length);
        var end = EventEndIn(all, _searched);
        // What was searched is not searched again. The end of an event has four signs at most.
        _searched = end < 0 ? Math.Max(0, all.Length - 3) : 0;
        if (end < 0) return null;
        var first = AdjustEvent(all[..end].ToArray());
        var rest = all[end..].ToArray();
        _held = new MemoryStream();
        _held.Write(rest);
        return first;
    }

    /// <summary>Sends what is held as the server wrote it, and stops holding.</summary>
    internal async ValueTask ReleaseAsync(CancellationToken cancellationToken)
    {
        if (!_holding) return;
        _holding = false;
        if (_held.Length == 0) return;
        var body = _held.ToArray();
        _held = new MemoryStream();
        await _sink.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    // Gives one event of a stream as it goes out: byte for byte as the server wrote it, unless it
    // is the answer to a request for the list of tools or the introduction, or to a call to an added tool.
    private byte[] AdjustEvent(byte[] one)
    {
        try
        {
            var text = Encoding.UTF8.GetString(one);
            var ending = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : text.Contains('\r') ? "\r" : "\n";
            var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            var data = new List<string>();
            foreach (var line in lines)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var rest = line[5..];
                data.Add(rest.StartsWith(' ') ? rest[1..] : rest);
            }
            if (data.Count == 0 || _switched is null) return one;
            var next = _switched.Adjust(Encoding.UTF8.GetBytes(string.Join("\n", data)), _core.Recorder.Listed(), _core.Tools, _core.Recorder.KnownOff);
            if (next is null) return one;
            var written = new List<string>();
            var placed = false;
            foreach (var line in lines)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) written.Add(line);
                else if (!placed)
                {
                    written.Add("data: " + Encoding.UTF8.GetString(next));
                    placed = true;
                }
            }
            return Encoding.UTF8.GetBytes(string.Join(ending, written));
        }
        catch (Exception)
        {
            return one;
        }
    }

    /// <summary>Says where the first event of an event stream ends: just after its empty line. -1 when it has not all arrived. It looks from "start" on.</summary>
    internal static int EventEndIn(ReadOnlySpan<byte> text, int start = 0)
    {
        for (var at = start; at < text.Length; at++)
        {
            var sign = text[at];
            if (sign != '\n' && sign != '\r') continue;
            // The end of a line: a line feed, a carriage return, or the two together.
            var next = at + 1;
            if (sign == '\r')
            {
                if (next >= text.Length) return -1;
                if (text[next] == '\n') next++;
            }
            if (next >= text.Length) return -1;
            if (text[next] == '\n') return next + 1;
            if (text[next] == '\r')
            {
                if (next + 1 >= text.Length) return -1;
                return text[next + 1] == '\n' ? next + 2 : next + 1;
            }
            at = next - 1;
        }
        return -1;
    }

    /// <summary>
    /// Sends an answer that was held back whole, once the server has finished: as the server wrote
    /// it, unless it holds the answer to a request for the list of tools or the introduction, or to
    /// a call to an added tool.
    /// </summary>
    internal async ValueTask SendAsync(CancellationToken cancellationToken)
    {
        if (!_holding) return;
        _holding = false;
        var body = _held.ToArray();
        _held = new MemoryStream();
        if (_stream)
        {
            // What is left of a stream is an event that never ended. It goes out as it is.
            if (body.Length > 0) await _sink.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            return;
        }
        body = Whole(body);
        if (body.Length > 0) await _sink.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    // Gives an answer that was held back whole as it goes out.
    private byte[] Whole(byte[] body)
    {
        try
        {
            var status = _sink.Status;
            var text = body.AsSpan().Trim(" \t\r\n"u8);
            if (!(_sink.ContentType ?? "").Contains("json", StringComparison.OrdinalIgnoreCase) || text.Length == 0 || _switched is null) return body;
            // A server that refused the request lists nothing and introduces nothing. Only the refusal of a call to an added tool is looked at.
            var on = status == 200 ? _core.Recorder.Listed() : default;
            if (_switched.Adjust(text, on, _core.Tools, _core.Recorder.KnownOff) is not { } next) return body;
            if (_sink.HasLength) _sink.SetLength(next.Length);
            // The agent gets the answer of the added tool, so the request counts as taken.
            if (status != 200) _sink.Status = 200;
            return next;
        }
        catch (Exception)
        {
            return body;
        }
    }

    // Notes a piece of the answer that the server wrote.
    private void Gave(ReadOnlySpan<byte> piece)
    {
        try
        {
            bool look;
            lock (_lock)
            {
                if (_recorded || _tooLarge || _packed) return;
                if (!_answeredFull)
                {
                    if (_answered.Length + piece.Length > MaxWatchedAnswer) _answeredFull = true;
                    else _answered.Write(piece);
                }
                // A server may keep a streamed answer open after the result has been sent. The call is
                // over when the result arrives, so a piece of the stream that can hold a result is
                // looked at then.
                look = _stream && (piece.IndexOf("\"result\""u8) >= 0 || piece.IndexOf("\"error\""u8) >= 0);
            }
            if (!look) return;
            var finished = DateTimeOffset.UtcNow;
            AskWhoIs();
            Work.Later(Size(), () => Look(finished, last: false));
        }
        catch (Exception)
        {
        }
    }

    // How many bytes are kept of the request and the answer.
    private long Size()
    {
        lock (_lock) return _asked.Length + _answered.Length;
    }

    // Asks the customer's Identify who the call is for, once, while the request is still there. It
    // is asked only for a request that calls a tool, and only after the answer has gone out.
    private void AskWhoIs()
    {
        lock (_lock)
        {
            if (_identified) return;
            _identified = true;
            if (_whoIs is null || _tooLarge) return;
            _asksForCall = _asked.GetBuffer().AsSpan(0, (int)_asked.Length).IndexOf("tools/call"u8) >= 0;
            if (!_asksForCall) return;
        }
        Identity? said = null;
        try
        {
            said = _whoIs();
        }
        catch (Exception)
        {
        }
        lock (_lock) _identity = said;
    }

    /// <summary>The server has finished with the request. What went by is looked at in the background.</summary>
    internal void Done()
    {
        try
        {
            var finished = DateTimeOffset.UtcNow;
            AskWhoIs();
            Work.Later(Size(), () => Look(finished, last: true));
        }
        catch (Exception)
        {
        }
    }

    // Runs in the Hatchling's own line of work.
    private void Look(DateTimeOffset finished, bool last)
    {
        // Only a copy of what went by is taken while the server may still be writing.
        byte[] askedBytes, answeredBytes;
        int status;
        bool stream;
        string session;
        Identity? identity;
        lock (_lock)
        {
            if (_recorded || _tooLarge) return;
            askedBytes = _asked.ToArray();
            answeredBytes = _answered.ToArray();
            status = _status;
            stream = _stream;
            session = _session;
            identity = _identity;
        }
        // Marks the exchange as dealt with. False when another look got there first.
        bool Settle()
        {
            lock (_lock)
            {
                if (_recorded) return false;
                _recorded = true;
                return true;
            }
        }

        var asked = Observe.ReadMessages(askedBytes);
        RememberApp(asked, session);
        var sent = new List<JsonElement>();
        foreach (var message in asked)
        {
            var method = message.Text("method");
            if ((method == "tools/call" || method == "tools/list") && message.Get("id") is { ValueKind: not JsonValueKind.Null }) sent.Add(message);
        }
        if (status == 0) status = 200;
        // Not a request we record, or the server refused it before any tool ran (for example, no sign-in).
        if (sent.Count == 0 || status == 401 || status == 403)
        {
            Settle();
            return;
        }
        var answers = new List<JsonElement>();
        if (stream) answers = Observe.ReadEvents(Encoding.UTF8.GetString(answeredBytes) + (last ? "\n\n" : ""));
        else if (last) answers = Observe.ReadMessages(answeredBytes);
        JsonElement? AnswerTo(JsonElement message)
        {
            var key = Observe.IdKey(message.Get("id"));
            if (key.Length == 0) return null;
            foreach (var answer in answers) if (Observe.HasAnswer(answer) && Observe.IdKey(answer.Get("id")) == key) return answer;
            return null;
        }
        if (!last)
        {
            foreach (var message in sent) if (AnswerTo(message) is null) return;
        }
        if (!Settle()) return;
        // The server refused the request itself, with an HTTP status from 400 to 499. Then no tool
        // ran. Only a message that still got an answer with its own id counts.
        var calls = sent;
        if (status >= 400 && status < 500)
        {
            calls = new List<JsonElement>();
            foreach (var message in sent) if (AnswerTo(message) is not null) calls.Add(message);
        }
        if (calls.Count == 0) return;
        var client = RememberedApp(_request.SessionId);
        // What the setting says, then what the tool's own code noted. The note wins.
        Identity? noted;
        lock (Note) noted = Note.Identity;
        identity = Note.Merged(identity, noted);
        var recorded = false;
        foreach (var message in calls)
        {
            var answer = AnswerTo(message);
            var parameters = message.Object("params") ?? StdioSession.EmptyObject;
            var result = answer.Object("result");
            if (message.Text("method") == "tools/list")
            {
                if (result is { } listed) _core.Tools.Learn(parameters, listed);
                continue;
            }
            Dictionary<string, object?>? taken = null;
            Report? told = null;
            if (_switched is not null) (taken, told) = _switched.About(Observe.IdKey(message.Get("id")));
            var seen = new CallSeen
            {
                Params = parameters, Result = result, RpcError = answer.Object("error"), Duration = finished - _started, CalledAt = _started,
                UserAgent = _request.UserAgent, VendorClient = _request.VendorClient, ServerAddress = _request.Address, Client = client, Identity = identity,
            };
            if (_core.Finish(seen, taken, told)) recorded = true;
        }
        if (recorded) _core.Recorder.SendSoon();
    }

    // ---- The AI app's name ----
    //
    // An AI app that speaks MCP 2025-11-25 says its name once, when it connects. It is kept under
    // the ID the server gave the connection, so that it is known for the calls on that connection.

    private static readonly object AppsLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Session, string Name)>> Apps = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Session, string Name)> AppsOrder = new();

    private static void RememberApp(List<JsonElement> asked, string session)
    {
        if (session.Length == 0) return;
        foreach (var message in asked)
        {
            if (message.Text("method") != "initialize" || message.Object("params").Object("clientInfo").Text("name") is not { } name) continue;
            lock (AppsLock)
            {
                if (Apps.TryGetValue(session, out var known)) AppsOrder.Remove(known);
                Apps[session] = AppsOrder.AddLast((session, Recorder.Cut(name, 200)));
                while (AppsOrder.Count > MaxRememberedApps)
                {
                    var oldest = AppsOrder.First!;
                    Apps.Remove(oldest.Value.Session);
                    AppsOrder.RemoveFirst();
                }
            }
        }
    }

    private static string? RememberedApp(string? session)
    {
        if (string.IsNullOrEmpty(session)) return null;
        lock (AppsLock) return Apps.TryGetValue(Recorder.Cut(session, 200), out var known) ? known.Value.Name : null;
    }
}
