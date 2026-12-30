// The one line for an MCP server on ASP.NET Core:
//
//     app.UseMindTheDragons(new MindTheDragonsOptions { Key = ..., Endpoint = "..." });
//
// It works with any MCP server that ASP.NET Core serves, whichever package it is made with. It
// passes every request and every answer on as it is and keeps a copy of what went by. Reading
// that copy, working out the facts and sending them all happen after the answer has gone out.

using System.IO.Pipelines;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace MindTheDragons;

/// <summary>The settings of the one line for a server on ASP.NET Core.</summary>
public class MindTheDragonsOptions : HatchlingOptions
{
    /// <summary>
    /// Says which requests are looked at: only those to this path. Default: paths that end in
    /// "/mcp", and requests that an AI app marks as MCP in their headers.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Says who a call is for. Optional, and recommended. It is given the request, after your
    /// sign-in has looked at it, and runs once the answer has gone out, so it adds no waiting. Each
    /// ID is scrambled on this server before it is sent. If it throws, the call is recorded without IDs.
    /// </summary>
    public new Func<HttpContext, Identity?>? Identify { get; set; }
}

/// <summary>The one line for a server on ASP.NET Core.</summary>
public static class MindTheDragonsExtensions
{
    /// <summary>
    /// Has Mind the Dragons look at the MCP requests of this app. Put it before the line that maps
    /// your MCP server, and after your sign-in. With no key or no endpoint it does nothing.
    /// </summary>
    public static IApplicationBuilder UseMindTheDragons(this IApplicationBuilder app, MindTheDragonsOptions options)
    {
        try
        {
            if (app is null || options is null || string.IsNullOrEmpty(options.Key) || string.IsNullOrEmpty(options.Endpoint)) return app!;
            var tracker = new Tracker(new Core(options), options);
            return app.Use(next => context => tracker.InvokeAsync(context, next));
        }
        catch (Exception)
        {
            return app;
        }
    }
}

internal sealed class Tracker
{
    private readonly Core _core;
    private readonly MindTheDragonsOptions _options;

    internal Tracker(Core core, MindTheDragonsOptions options)
    {
        _core = core;
        _options = options;
    }

    private bool Watched(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method) || request.ContentType is not { } type || !type.Contains("application/json", StringComparison.OrdinalIgnoreCase)) return false;
        var path = request.Path.Value ?? "";
        if (!string.IsNullOrEmpty(_options.Path)) return path == _options.Path;
        return path.TrimEnd('/').EndsWith("/mcp", StringComparison.Ordinal) || request.Headers.ContainsKey("Mcp-Method") || request.Headers.ContainsKey("Mcp-Protocol-Version") ||
            request.Headers.ContainsKey("Mcp-Session-Id") || request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private Identity? WhoIs(HttpContext context)
    {
        if (_options.Identify is { } identify) return identify(context);
        return ((HatchlingOptions)_options).Identify?.Invoke();
    }

    internal async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        TrackedAnswer? answer = null;
        WebExchange? exchange = null;
        IHttpResponseBodyFeature? prior = null;
        var listening = false;
        // Whatever goes wrong here, the server gets the request as it arrived.
        try
        {
            if (Watched(context.Request))
            {
                var request = context.Request;
                var seen = new RequestSeen
                {
                    UserAgent = request.Headers.UserAgent.ToString(),
                    VendorClient = request.Headers["X-Anthropic-Client"].ToString(),
                    SessionId = request.Headers["Mcp-Session-Id"].ToString(),
                    Address = request.Host.HasValue ? request.Scheme + "://" + request.Host.Value + request.PathBase.Value + request.Path.Value : null,
                };
                prior = context.Features.Get<IHttpResponseBodyFeature>();
                if (prior is not null)
                {
                    answer = new TrackedAnswer(context, prior);
                    exchange = new WebExchange(_core, seen, answer, () => WhoIs(context));
                    answer.Exchange = exchange;
                    if (_core.Switches)
                    {
                        _core.Hear();
                        await ReadFirstAsync(request, exchange).ConfigureAwait(false);
                    }
                    else request.Body = new KeptStream(request.Body, exchange);
                    context.Features.Set<IHttpResponseBodyFeature>(answer);
                    var noted = exchange;
                    // Once the answer has gone out, and while the request is still there.
                    context.Response.OnCompleted(() =>
                    {
                        noted.Done();
                        return Task.CompletedTask;
                    });
                    listening = true;
                }
            }
        }
        catch (Exception)
        {
            if (answer is not null && prior is not null && ReferenceEquals(context.Features.Get<IHttpResponseBodyFeature>(), answer)) context.Features.Set(prior);
            if (!listening) answer = null;
        }
        if (answer is null || exchange is null || prior is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        // The server runs exactly as it would without us. If it throws, the exception passes through untouched.
        var before = Note.Current.Value;
        Note.Current.Value = exchange.Note;
        var completed = false;
        try
        {
            await next(context).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            Note.Current.Value = before;
            try
            {
                await answer.FinishAsync(completed).ConfigureAwait(false);
            }
            finally
            {
                if (ReferenceEquals(context.Features.Get<IHttpResponseBodyFeature>(), answer)) context.Features.Set(prior);
            }
        }
    }

    // Reads the request before the server runs, with the switches allowed. The server reads the
    // request too, so this adds no waiting. A request that is too large is handed on as it arrived.
    // A body that can be read again, because it is kept in memory or in a file, stays in its place
    // unless a switch changed it.
    private static async Task ReadFirstAsync(HttpRequest request, WebExchange exchange)
    {
        var from = request.Body;
        var start = from.CanSeek ? from.Position : -1;
        void HandOn(byte[] first)
        {
            if (start >= 0) from.Position = start;
            else request.Body = new JoinedStream(first, from);
        }
        var read = new MemoryStream();
        var chunk = new byte[16 * 1024];
        try
        {
            while (read.Length <= WebExchange.MaxSwitchRequest)
            {
                var count = await from.ReadAsync(chunk).ConfigureAwait(false);
                if (count <= 0)
                {
                    var body = read.ToArray();
                    var next = exchange.Prepare(body);
                    if (next is not null && request.ContentLength is not null) request.ContentLength = next.Length;
                    if (next is null && start >= 0) from.Position = start;
                    else request.Body = new MemoryStream(next ?? body, writable: false);
                    return;
                }
                read.Write(chunk, 0, count);
            }
        }
        catch (Exception)
        {
            exchange.TooLarge();
            HandOn(read.ToArray());
            throw;
        }
        exchange.TooLarge();
        HandOn(read.ToArray());
    }
}

/// <summary>
/// The answer of one request, as the server writes it. Everything is passed on at once and a copy
/// is kept, unless the answer is one the switches look at before it goes out.
/// </summary>
internal sealed class TrackedAnswer : Stream, IHttpResponseBodyFeature, IAnswerSink
{
    private readonly HttpContext _context;
    private readonly IHttpResponseBodyFeature _prior;
    private PipeWriter? _writer;
    private bool _finished;

    internal WebExchange Exchange = null!;

    internal TrackedAnswer(HttpContext context, IHttpResponseBodyFeature prior)
    {
        _context = context;
        _prior = prior;
    }

    // ---- Where the answer goes out ----

    ValueTask IAnswerSink.WriteAsync(ReadOnlyMemory<byte> piece, CancellationToken cancellationToken) => _prior.Stream.WriteAsync(piece, cancellationToken);

    int IAnswerSink.Status
    {
        get => _context.Response.StatusCode;
        set => _context.Response.StatusCode = value;
    }

    string? IAnswerSink.ContentType => _context.Response.ContentType;

    string? IAnswerSink.ContentEncoding => _context.Response.Headers.ContentEncoding.ToString();

    string? IAnswerSink.SessionId => _context.Response.Headers["Mcp-Session-Id"].ToString();

    bool IAnswerSink.HasLength => _context.Response.ContentLength is not null;

    void IAnswerSink.SetLength(long? length) => _context.Response.ContentLength = length;

    // ---- What the server writes to ----

    public Stream Stream => this;

    public PipeWriter Writer => _writer ??= PipeWriter.Create(new WriterStream(this), new StreamPipeWriterOptions(leaveOpen: true));

    // What the server wrote to the writer goes out before what it writes to the stream after it.
    private ValueTask WriterFirstAsync(CancellationToken cancellationToken) =>
        _writer is { UnflushedBytes: > 0 } writer ? new ValueTask(writer.FlushAsync(cancellationToken).AsTask()) : default;

    public void DisableBuffering() => _prior.DisableBuffering();

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        Exchange.Begin();
        // An answer that is looked at before it goes out, and is not a stream, is sent whole at the
        // end, so its first line waits until then.
        return Exchange.HoldsStart ? Task.CompletedTask : _prior.StartAsync(cancellationToken);
    }

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        await WriterFirstAsync(cancellationToken).ConfigureAwait(false);
        Exchange.Begin();
        await Exchange.ReleaseAsync(cancellationToken).ConfigureAwait(false);
        await _prior.SendFileAsync(path, offset, count, cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteAsync()
    {
        await FinishAsync(completed: true).ConfigureAwait(false);
        await _prior.CompleteAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The server has finished. What it wrote and is still held goes out now. When it threw instead,
    /// nothing more goes out: what answers the exception starts with a clean answer.
    /// </summary>
    internal async Task FinishAsync(bool completed)
    {
        if (_finished) return;
        _finished = true;
        if (!completed) return;
        await WriterFirstAsync(CancellationToken.None).ConfigureAwait(false);
        await Exchange.SendAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override void Write(ReadOnlySpan<byte> buffer) => WriteAsync(buffer.ToArray(), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await WriterFirstAsync(cancellationToken).ConfigureAwait(false);
        await Exchange.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override void Flush()
    {
        WriterFirstAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Exchange.Begin();
        if (!Exchange.HoldsStart) _prior.Stream.Flush();
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await WriterFirstAsync(cancellationToken).ConfigureAwait(false);
        await PassFlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task PassFlushAsync(CancellationToken cancellationToken)
    {
        Exchange.Begin();
        return Exchange.HoldsStart ? Task.CompletedTask : _prior.Stream.FlushAsync(cancellationToken);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Where the answer's writer sends what the server wrote to it.</summary>
internal sealed class WriterStream : Stream
{
    private readonly TrackedAnswer _answer;

    internal WriterStream(TrackedAnswer answer) => _answer = answer;

    public override void Write(byte[] buffer, int offset, int count) => _answer.Exchange.WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _answer.Exchange.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _answer.Exchange.WriteAsync(buffer, cancellationToken);

    public override void Flush() => _answer.PassFlushAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override Task FlushAsync(CancellationToken cancellationToken) => _answer.PassFlushAsync(cancellationToken);

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Passes the request's body on as the server reads it, and keeps a copy of what went by.</summary>
internal sealed class KeptStream : Stream
{
    private readonly Stream _from;
    private readonly WebExchange _exchange;
    // How much of the body was copied. A body that can be read again is copied once.
    private long _copied;

    internal KeptStream(Stream from, WebExchange exchange)
    {
        _from = from;
        _exchange = exchange;
    }

    private long At() => _from.CanSeek ? _from.Position : _copied;

    private void Keep(long at, ReadOnlySpan<byte> piece)
    {
        if (at > _copied || at + piece.Length <= _copied) return;
        _exchange.Took(piece[(int)(_copied - at)..]);
        _copied = at + piece.Length;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var at = At();
        var read = _from.Read(buffer, offset, count);
        Keep(at, buffer.AsSpan(offset, read));
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var at = At();
        var read = await _from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Keep(at, buffer.Span[..read]);
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => _from.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _from.Length;
    public override long Position { get => _from.Position; set => _from.Position = value; }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => _from.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A request body that is read from memory first, and then from where the rest still waits.</summary>
internal sealed class JoinedStream : Stream
{
    private readonly byte[] _first;
    private readonly Stream _rest;

    private int _at;

    internal JoinedStream(byte[] first, Stream rest)
    {
        _first = first;
        _rest = rest;
    }

    private int Hand(Span<byte> buffer)
    {
        var count = Math.Min(buffer.Length, _first.Length - _at);
        _first.AsSpan(_at, count).CopyTo(buffer);
        _at += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_at < _first.Length) return Hand(buffer.AsSpan(offset, count));
        return _rest.Read(buffer, offset, count);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_at < _first.Length) return new ValueTask<int>(Hand(buffer.Span));
        return _rest.ReadAsync(buffer, cancellationToken);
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
}
