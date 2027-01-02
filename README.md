# Mind the Dragons Hatchling for .NET

[Mind the Dragons](https://mindthedragons.com) shows the owner of an MCP server how AI apps use its tools: which tools are called, how often a call is rejected or fails, which input was not valid, and which AI apps the calls come from.

The Hatchling is the part that runs on your server. It is one line in your code and has no dependencies.

- **It never slows or breaks a tool call.** It looks at each call after the answer has gone out, in the background.
- **It sends no input values and nothing a tool sent back**, unless you turn that on yourself.
- **With no key it does nothing.**

It is written in C# and works with every .NET language.

## Install

There are two packages on NuGet. [`MindTheDragons.AspNetCore`](https://www.nuget.org/packages/MindTheDragons.AspNetCore) is for a server on ASP.NET Core. [`MindTheDragons`](https://www.nuget.org/packages/MindTheDragons) is for every other server, and is all a server over standard input and output needs.

```sh
dotnet add package MindTheDragons.AspNetCore
```

For a server that is not on ASP.NET Core:

```sh
dotnet add package MindTheDragons
```

Your server's key comes from Mind the Dragons when you add your server. That is all the Hatchling needs: it knows the address to send to. Keep the key in a secret named `MINDTHEDRAGONS_KEY`. Never write it into your code.

## The one line

**A server on ASP.NET Core.** `UseMindTheDragons` works with any MCP server that ASP.NET Core serves, whichever package it is made with. Your server's own code does not change.

With the official MCP package (`ModelContextProtocol.AspNetCore`):

```csharp
using MindTheDragons;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddMcpServer().WithHttpTransport().WithToolsFromAssembly();
var app = builder.Build();

app.UseMindTheDragons(new MindTheDragonsOptions
{
    Key = Environment.GetEnvironmentVariable("MINDTHEDRAGONS_KEY"),
});

app.MapMcp("/mcp");
app.Run();
```

Put the line last, right before the line that maps your MCP server: after your sign-in, and after response compression if you use it. Use it once, never twice: otherwise every call is recorded twice.

**A server you wrote yourself** on ASP.NET Core: the same line, before the line that maps your endpoint.

**A server that is not reached over the web**, such as one that runs over standard input and output. `Hatchling.TrackStdio` wraps the two streams and hands back a pair that behaves exactly like them:

```csharp
using MindTheDragons;

var builder = Host.CreateApplicationBuilder(args);

var (input, output) = Hatchling.TrackStdio(Console.OpenStandardInput(), Console.OpenStandardOutput(), new HatchlingOptions
{
    Key = Environment.GetEnvironmentVariable("MINDTHEDRAGONS_KEY"),
});

// The official MCP package: give it the pair in the place of standard input and output.
builder.Services.AddMcpServer().WithStreamServerTransport(input, output).WithToolsFromAssembly();
await builder.Build().RunAsync();

// Before the program ends, send what still waits in memory.
await Hatchling.FlushAsync();
```

**Anything else:** see [The plain function](#the-plain-function).

## What it works out by itself

From each request and answer as they pass through:

1. Which tool was called, how long it took and how it ended.
2. The tool definitions, from your server's own answer to `tools/list`. You can also pass them in with `Tools`.
3. For a rejected call, which input was not valid and why. Only the name of the input is sent, never its value or the server's message.
4. Whether a call started a long job and answered "still working". See [Long jobs](#long-jobs).
5. Which AI app made the call, when the app says so.

## How it adds no waiting

1. While your server reads the request and writes its answer, the Hatchling only keeps a copy of what goes by. The answer is passed on first.
2. Everything else happens afterwards, in the background: reading the request and the answer, working out the facts, and sending them.
3. Sending is tried twice, with 10 seconds for each try, and then given up. A batch that cannot be sent is dropped. A problem in the Hatchling never reaches your server, and an exception of your server passes through untouched.
4. On a platform that stops all work once an answer is out, call `await Hatchling.FlushAsync()` before your function returns. It waits until everything is sent, or until the cancellation token you give it says to stop.

## What it sends

1. **Tool call:** the time, the tool's name, a fingerprint of the tool's definition, how long the call took and how it ended. For a rejected call, the names of the inputs that were not valid with a reason for each. The reason comes from a fixed list: missing, wrong type, not an allowed value, wrong format, out of range, other.
2. **Sizes, not contents:** the size in bytes of what the agent sent and of what the tool sent back, whether the answer was empty, and how many items it held when that can be told.
3. **Which AI app:** the app's name when it says one, and two request headers, `User-Agent` and `X-Anthropic-Client`. No other header is ever sent.
4. **The chat a call belongs to**, when the AI app sends an ID for it. The ID is scrambled on your server first.
5. **Tool definition:** the tool's name, the fingerprint, and the names of its inputs and which are required. No descriptions.
6. **Your server's public name**, such as `https://mcp.acme.com/`, so that the server is known in the app. Never the path. It is only known when the request reached your server over https. `NeverSendAddress` rules it out.
7. **Who a call is for**, only when your code says it, scrambled. See below.

The name of an input is sent only when your tool's own definition contains that name.

## Who a call is for

Optional, and recommended. With it you can see the numbers for one user, one account, or an ID of your own naming, such as a project. MCP has no user ID and every server keeps it somewhere else, so one setting says where yours is:

```csharp
app.UseMindTheDragons(new MindTheDragonsOptions
{
    Key = Environment.GetEnvironmentVariable("MINDTHEDRAGONS_KEY"),
    Identify = context => new Identity
    {
        User = context.User.FindFirst("sub")?.Value, // where your sign-in keeps the user
        Account = context.User.FindFirst("org")?.Value,
    },
});
```

1. `Identify` runs once the answer has gone out, so it adds no waiting. It is given the request (`HttpContext`) after your sign-in has looked at it, and only for a request that calls a tool. Keep it to reading what is already on the request. If it throws, the call is recorded without IDs. On a server over standard input and output there is no request: `Identify` takes nothing there, and a setting that takes longer than two seconds is not waited for.
2. `User` and `Account` are the two names every screen knows. `Other` holds up to three more of your own naming, for example `"project"`. Use your own ID for a user, not an email address. Never give a key, a token or a session ID as an ID.
3. **Every ID is scrambled on your server before it is sent** (HMAC-SHA-256, cut to 32 hex characters). The secret is your server's key, or `IdSecret` if you set one. Mind the Dragons cannot turn a scrambled ID back.
4. Real IDs are off by default. You can turn them on in the app for one name, such as "user". Only a plain ID is then sent as it is, never an email address. `NeverSendRealIds` rules it out, whatever is turned on in the app.
5. To tell new users from existing ones, set `UserCreated` to when the user's account was created. The date never leaves your server. Only "new: yes or no" does.
6. A tool's own code can also say it at the moment it knows:

```csharp
Hatchling.Identify(new Identity { Other = new Dictionary<string, string> { ["project"] = project.Id } });
```

It adds to what the `Identify` setting says. It works on a server on ASP.NET Core, where the tool runs as part of the request, as it does with the official MCP package. On a server over standard input and output it does nothing: use the `Identify` setting there.

## Long jobs

Some tools start a job that takes minutes and answer "still working". That answer is not a success and not a failure.

1. A server that uses MCP's own tasks needs no setting.
2. A server with its own "still working" answer adds one setting:

```csharp
StillWorking = (answer, tool) =>
    answer.TryGetProperty("structuredContent", out var structured) &&
    structured.TryGetProperty("status", out var status) &&
    status.GetString() == "running",
```

It is given the tool's answer as MCP writes it, as a `JsonElement`. It runs after the answer has gone out. Only the yes or no is used. Nothing from the answer is sent.

## Switches in the app

Some things are turned on in the Mind the Dragons app, with no change to your code. Each is off until you turn it on.

**Values agents send.** On the page of a tool you choose, input by input: don't collect values (the default), collect values of rejected calls, or collect values of every call. A value goes through a filter for secrets on your server before it leaves: an input whose name says it is private is never sent, a value that looks like a key, a token or a sign-in is not sent, email addresses and long numbers inside a text are replaced by a marker, and the text is cut to 200 characters. A filter cannot recognise every secret. `NeverSendValues` rules all of this out.

**Error messages.** The message a failed call answered with, after the same filter. `NeverSendValues` rules it out too.

**Real IDs.** See [Who a call is for](#who-a-call-is-for).

**What agents see.** "Likes", "Reasons for calls", "What is missing", "Feedback" and "AI model name" add an optional input or a tool to your server, so your code has to allow them first, once, with `AllowAppSwitches = true`. Without it nothing in the Hatchling ever touches a request or an answer. With it:

1. While a switch is on in the app, your server's list of tools goes out with what the switch adds. While "Likes", "Reasons for calls", "What is missing" or "Feedback" is on, your server's introduction (`instructions`) also has a short text that asks agents for it, after your own opening lines. Your own text is not changed.
2. What a switch adds to a call is taken out before your server sees the call. A request with nothing of ours in it reaches your server byte for byte.
3. A call to an added tool goes to your server first, so your own sign-in still decides who gets an answer. Your server has no such tool and says so, and only then does the agent get the added tool's answer. An answer in which your server refuses the request for another reason goes out as it is.
4. It never waits on the network. Everything it adds has a name that starts with `mindthedragons_`. A tool that has an input of the same name itself is left alone.
5. So that a server that has just started knows which switches are on, the Hatchling keeps that in a small file in the cache folder of the computer it runs on (`mindthedragons/switches-….json`). The file holds six yes-or-no values and a time, and nothing else.

## The plain function

For a server the one line does not cover, your code tells a recorder about each tool call:

```csharp
var recorder = new Recorder(new RecorderOptions
{
    Key = Environment.GetEnvironmentVariable("MINDTHEDRAGONS_KEY"),
    Tools = tools,
});

// after a tool call has answered:
recorder.Record(new Call
{
    Tool = "list_sightings",
    Outcome = Outcome.InvalidArguments,
    InvalidInputs = new[] { new InvalidInput("start_date", "wrong_format") },
    Duration = took,
});
```

`Record` only adds to a list in memory and never throws. Sending happens in the background. `Tools` is your server's list of tools as it gives it to AI apps, as JSON objects (`JsonObject`). Who the call is for goes in `Identity`.

## Settings

| Setting | What it does |
|---|---|
| `Key` | The key for this server. With no key the Hatchling does nothing. |
| `Endpoint` | Optional. The address records are sent to. Without it that is `https://ingest.mindthedragons.com`. Records always go out over `https://`, also when the address is given without it or with `http://`. Only a stand-in on the same computer (`localhost`) is reached over `http://`. An address that cannot be used is mentioned once in the server's log, and nothing is sent. |
| `Tools` | Your server's tool definitions, as it lists them. Optional: without it they are read from the server's own answers to `tools/list`. |
| `Path` | On ASP.NET Core: only requests to this path are looked at. Default: paths that end in `/mcp`, and requests that an AI app marks as MCP in their headers. |
| `Identify` | Says who a call is for. |
| `IdSecret` | A secret of your own that IDs are scrambled with. Without it the server's key is used, and scrambled IDs start over when the key is replaced. |
| `StillWorking` | For a server with long jobs that has its own way of answering "still working". |
| `AllowAppSwitches` | Allows the switches in the app that add an input or a tool. |
| `NeverSendValues` | Makes sure no value an agent sends and no error message ever leaves your server. It also rules out the switches that add an input or a tool. |
| `NeverSendRealIds` | Makes sure no ID ever leaves your server unscrambled. |
| `NeverSendAddress` | Makes sure nothing about where your server is reached is sent. |
| `Timeout` | How long one try at sending may take. Default 10 seconds. |
| `HttpClient` | The client records are sent with. Optional. |

## What it runs on

.NET 8 or later. It is tested with the official MCP package, `ModelContextProtocol` 1.4.2 on .NET 8 and 2.5.0 on .NET 10, over the web and over standard input and output, with AI apps that speak MCP 2025-11-25 and MCP 2026-07-28.

## Known limits

1. A call to a tool name your server does not have is not recorded.
2. A failed call is recorded only once your server's tools are known, from its answer to `tools/list` or from `Tools`.
3. A request of more than 256 KB is not recorded. An answer is read up to 2 MB.
4. An AI app that speaks MCP 2025-11-25 or older says its name once, when it connects. On a server that keeps no sessions, its calls arrive without the app's name. The `User-Agent` header is still sent.
5. With the switches allowed, an answer is only changed when your server sends it as plain JSON or as an event stream, not packed, and a request of more than 1 MB is handed on as it arrived.
6. A request, a list of tools or an introduction that is changed is written out again as JSON. Its numbers and the order of its names stay as they were written.
7. It does not promise that every record arrives. Call `await Hatchling.FlushAsync()` before your program ends to send what still waits in memory.

## Working on the Hatchling

```sh
dotnet test
```

Security reports: security@mindthedragons.com.

## Licence

Apache-2.0. See `LICENSE`.
