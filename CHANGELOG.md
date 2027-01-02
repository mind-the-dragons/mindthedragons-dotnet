# Changes

## 0.2.1

- Agents answer more reliably, in more AI apps.

## 0.2.0

- The Hatchling knows the address to send to, so `Endpoint` can be left out.
- Records always go out over `https://`: it is added when the address you give has none, and `http://` becomes `https://`. Only a stand-in on the same computer (`localhost`) is still reached over `http://`.
- An address that cannot be used is mentioned once in the server's log. What you gave is never repeated there.
- With `AllowAppSwitches`, while "Likes", "Reasons for calls", "What is missing" or "Feedback" is on in the app, your server's introduction (`instructions`) also has a short text that asks agents for it, after your own opening lines. Many AI apps load a tool only when they need it, and their agents then left these inputs empty. Your own text is not changed.
- The question whether an agent likes your server has new words: a first impression is enough, and the last answer counts.
- The key is never sent along to another address, also when a redirect asks for it.

## 0.1.1

- Requests to our service no longer carry the trace headers of the request your server was working on. Those could hold what your own code had put into the trace.
- What your server writes to the answer's writer and to its stream keeps its order.
- A request body that was kept so that it can be read again still can be.
- With the switches allowed, a streamed answer for which your server gave a length goes out whole.
- An answer that your server packs itself (gzip, for example) always goes out exactly as your server wrote it. How such a call ended is recorded as unknown.
- A large streamed answer that your server writes in many small pieces no longer takes extra time.
- What waits to be looked at now also has a limit in size (32 MB), so a rush of large answers cannot fill your server's memory. Calls past that are not recorded.
- An email address, a phone number or a card number is now also recognised when it is written with full-width letters, Arabic digits, other kinds of dashes or characters nobody sees. Bank account numbers are left out too.
- Two servers in one program that use the same key follow the strictest settings of the two: what one of them never sends (`NeverSendValues`, `NeverSendRealIds`, `NeverSendAddress`) is not sent for the other either.

## 0.1.0

The first version.

- The one line for a server on ASP.NET Core, `app.UseMindTheDragons(...)`, in the package `MindTheDragons.AspNetCore`: the official MCP package, or a server you wrote yourself.
- `Hatchling.TrackStdio`, for a server that is not reached over the web, such as one over standard input and output.
- The plain function, `Recorder`, for every other server.
- `Identify`, to say who a call is for, as a setting and from inside a tool. IDs are scrambled on the server before they are sent.
- `AllowAppSwitches` allows the switches in the app that add an input or a tool: likes, reasons for calls, AI model name, what is missing and feedback.
- By default no input value and nothing a tool sent back leaves the server.
