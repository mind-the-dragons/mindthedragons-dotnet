// The one line for a server that is not reached over the web: one that talks over standard input
// and output, or over any other pair of streams.
//
// MCP writes one message on each line there. The streams that TrackStdio hands back pass every
// line on as it is, and keep a copy of what went by. With the switches allowed, a line that holds
// something of ours is written out again without it.

using System.Text.Json;

namespace MindTheDragons;

internal sealed class StdioSession
{
    // A line longer than this is passed on and not looked at.
    internal const int MaxLine = 1024 * 1024;

    private sealed class Waiting
    {
        public string Method = "";
        public JsonElement Params;
        public DateTimeOffset Started;
        public Switches.Asked? Noted;
    }

    private readonly Core _core;
    private readonly object _lock = new();
    // The name the AI app gave when it connected, and the requests that wait for their answer, by
    // id. Both are only touched in the Hatchling's own line of work.
    private string? _client;
    private Dictionary<string, Waiting> _waiting = new(StringComparer.Ordinal);
    // What the switches noted about requests whose answer has to be looked at before it goes out.
    private List<Switches.Asked> _held = new();

    internal StdioSession(Core core) => _core = core;

    private static int WithoutEnding(ReadOnlySpan<byte> line)
    {
        var length = line.Length;
        while (length > 0 && (line[length - 1] == '\n' || line[length - 1] == '\r')) length--;
        return length;
    }

    private static byte[] Joined(byte[] text, ReadOnlySpan<byte> ending)
    {
        var joined = new byte[text.Length + ending.Length];
        text.CopyTo(joined, 0);
        ending.CopyTo(joined.AsSpan(text.Length));
        return joined;
    }

    /// <summary>Looks at one line the server is about to read, and gives the line to hand to the server.</summary>
    internal byte[] Took(byte[] line)
    {
        // Whatever goes wrong here, the server gets the line as it arrived.
        try
        {
            if (line.Length > MaxLine) return line;
            var started = DateTimeOffset.UtcNow;
            var length = WithoutEnding(line);
            var text = line.AsSpan(0, length).ToArray();
            var handed = line;
            Switches.Asked? noted = null;
            if (_core.Switches)
            {
                _core.Hear();
                var (next, about) = Switches.Prepare(text, _core.Tools);
                noted = about;
                if (next is not null)
                {
                    handed = Joined(next, line.AsSpan(length));
                    text = next;
                }
                if (noted is not null && noted.Waits(_core.Recorder.Listed())) lock (_lock) _held.Add(noted);
            }
            Work.Later(text.Length, () => SawRequest(text, noted, started));
            return handed;
        }
        catch (Exception)
        {
            return line;
        }
    }

    // Runs in the Hatchling's own line of work.
    private void SawRequest(byte[] text, Switches.Asked? noted, DateTimeOffset started)
    {
        foreach (var message in Observe.ReadMessages(text))
        {
            var parameters = message.Object("params") ?? EmptyObject;
            var method = message.Text("method");
            if (method == "initialize")
            {
                // The AI app says its name once, when it connects.
                if (parameters.Object("clientInfo").Text("name") is { } name) _client = name;
                continue;
            }
            var key = Observe.IdKey(message.Get("id"));
            if (key.Length == 0 || (method != "tools/call" && method != "tools/list")) continue;
            // Past that many calls without an answer, the calls that wait are forgotten.
            if (_waiting.Count >= 1000) _waiting = new Dictionary<string, Waiting>(StringComparer.Ordinal);
            _waiting[key] = new Waiting { Method = method, Params = parameters, Started = started, Noted = noted };
        }
    }

    internal static readonly JsonElement EmptyObject = Json.Read("{}"u8) ?? default;

    /// <summary>Looks at one line the server wrote, and gives the line to send.</summary>
    internal byte[] Gave(byte[] line)
    {
        // Whatever goes wrong here, the AI app gets the line as the server wrote it.
        try
        {
            var finished = DateTimeOffset.UtcNow;
            var length = WithoutEnding(line);
            if (length == 0 || line.Length > MaxLine) return line;
            // The line as the server wrote it is what is looked at afterwards.
            var kept = line.AsSpan(0, length).ToArray();
            var text = kept;
            var handed = line;
            List<Switches.Asked> held;
            lock (_lock) held = _held;
            if (held.Count > 0)
            {
                var still = new List<Switches.Asked>();
                foreach (var noted in held)
                {
                    if (noted.Adjust(text, _core.Recorder.Listed(), _core.Tools, _core.Recorder.KnownOff) is { } next)
                    {
                        text = next;
                        handed = Joined(next, line.AsSpan(length));
                    }
                    if (!noted.Done()) still.Add(noted);
                }
                lock (_lock)
                {
                    // Requests that arrived in the meantime are kept.
                    for (var at = held.Count; at < _held.Count; at++) still.Add(_held[at]);
                    _held = still;
                }
            }
            Work.Later(kept.Length, () => SawAnswer(kept, finished));
            return handed;
        }
        catch (Exception)
        {
            return line;
        }
    }

    // Runs in the Hatchling's own line of work.
    private void SawAnswer(byte[] text, DateTimeOffset finished)
    {
        var recorded = false;
        foreach (var answer in Observe.ReadMessages(text))
        {
            var key = Observe.IdKey(answer.Get("id"));
            if (key.Length == 0 || !Observe.HasAnswer(answer) || !_waiting.Remove(key, out var request)) continue;
            var result = answer.Object("result");
            if (request.Method == "tools/list")
            {
                if (result is { } listed) _core.Tools.Learn(request.Params, listed);
                continue;
            }
            Dictionary<string, object?>? taken = null;
            Report? told = null;
            if (request.Noted is not null) (taken, told) = request.Noted.About(key);
            var seen = new CallSeen
            {
                Params = request.Params, Result = result, RpcError = answer.Object("error"), Duration = finished - request.Started, CalledAt = request.Started,
                Client = _client, Identity = Core.WhoIs(_core.Options.Identify),
            };
            if (_core.Finish(seen, taken, told)) recorded = true;
        }
        if (recorded) _core.Recorder.SendSoon();
    }
}

/// <summary>The stream a server reads its messages from. It hands on one line at a time.</summary>
internal sealed class StdioInput : Stream
{
    private readonly StdioSession _session;
    private readonly Stream _from;
    private readonly byte[] _chunk = new byte[64 * 1024];
    private int _chunkAt, _chunkEnd;
    private readonly MemoryStream _line = new();
    private bool _skipping;
    private byte[] _ready = System.Array.Empty<byte>();
    private int _readyAt;

    internal StdioInput(StdioSession session, Stream from)
    {
        _session = session;
        _from = from;
    }

    // Gives the next bytes to hand to the server: one line, looked at. Empty at the end.
    private async ValueTask<byte[]> NextAsync(bool wait, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_chunkAt == _chunkEnd)
            {
                var count = wait ? _from.Read(_chunk, 0, _chunk.Length) : await _from.ReadAsync(_chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (count <= 0)
                {
                    if (_line.Length == 0) return System.Array.Empty<byte>();
                    // A last line with no line end.
                    var rest = _line.ToArray();
                    _line.SetLength(0);
                    return _skipping ? rest : _session.Took(rest);
                }
                _chunkAt = 0;
                _chunkEnd = count;
            }
            var end = System.Array.IndexOf(_chunk, (byte)'\n', _chunkAt, _chunkEnd - _chunkAt);
            if (end < 0)
            {
                _line.Write(_chunk, _chunkAt, _chunkEnd - _chunkAt);
                _chunkAt = _chunkEnd;
                if (_line.Length > StdioSession.MaxLine)
                {
                    // A line this long is not looked at. What has arrived of it is handed on, and so is the rest.
                    var raw = _line.ToArray();
                    _line.SetLength(0);
                    _skipping = true;
                    return raw;
                }
                continue;
            }
            _line.Write(_chunk, _chunkAt, end + 1 - _chunkAt);
            _chunkAt = end + 1;
            var line = _line.ToArray();
            _line.SetLength(0);
            if (_skipping)
            {
                _skipping = false;
                return line;
            }
            return _session.Took(line);
        }
    }

    private int Hand(Span<byte> buffer)
    {
        var count = Math.Min(buffer.Length, _ready.Length - _readyAt);
        _ready.AsSpan(_readyAt, count).CopyTo(buffer);
        _readyAt += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        if (_readyAt == _ready.Length)
        {
            _ready = NextAsync(wait: true, CancellationToken.None).GetAwaiter().GetResult();
            _readyAt = 0;
        }
        return Hand(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        if (_readyAt == _ready.Length)
        {
            _ready = await NextAsync(wait: false, cancellationToken).ConfigureAwait(false);
            _readyAt = 0;
        }
        return Hand(buffer.Span);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _from.Dispose();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync() => _from.DisposeAsync();
}

/// <summary>The stream a server writes its answers to. It sends on one line at a time.</summary>
internal sealed class StdioOutput : Stream
{
    private readonly StdioSession _session;
    private readonly Stream _to;
    private readonly SemaphoreSlim _one = new(1, 1);
    private MemoryStream _partial = new();

    internal StdioOutput(StdioSession session, Stream to)
    {
        _session = session;
        _to = to;
    }

    // Takes what the server wrote and gives the lines that are complete now, as they go out.
    private List<byte[]> Lines(ReadOnlySpan<byte> piece)
    {
        var lines = new List<byte[]>();
        while (piece.Length > 0)
        {
            var end = piece.IndexOf((byte)'\n');
            if (end < 0)
            {
                _partial.Write(piece);
                break;
            }
            _partial.Write(piece[..(end + 1)]);
            piece = piece[(end + 1)..];
            var line = _partial.ToArray();
            _partial = new MemoryStream();
            lines.Add(_session.Gave(line));
        }
        if (_partial.Length > StdioSession.MaxLine)
        {
            // A line this long is not looked at. What has arrived of it goes out, and so does the rest.
            lines.Add(_partial.ToArray());
            _partial = new MemoryStream();
        }
        return lines;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _one.Wait();
        try
        {
            foreach (var line in Lines(buffer)) _to.Write(line, 0, line.Length);
        }
        finally
        {
            _one.Release();
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var line in Lines(buffer.Span)) await _to.WriteAsync(line, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    public override void Flush() => _to.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _to.FlushAsync(cancellationToken);

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private byte[] Rest()
    {
        var rest = _partial.ToArray();
        _partial = new MemoryStream();
        return rest;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                var rest = Rest();
                if (rest.Length > 0) _to.Write(rest, 0, rest.Length);
            }
            catch (Exception)
            {
            }
            _to.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            var rest = Rest();
            if (rest.Length > 0) await _to.WriteAsync(rest).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        await _to.DisposeAsync().ConfigureAwait(false);
    }
}
