// What a server remembers about the switches between one start and the next.
//
// A server that has just started does not know which switches are on in the Mind the Dragons
// app until the ingest service has answered once. A server that is started for each chat, as one
// over standard input and output is, would then never list what a switch adds. So a server that
// allows the switches keeps which of them are on in a small file in the cache folder of the
// computer it runs on, and a server that starts reads it at once. The file holds six yes-or-no
// values and a time, and nothing else. What it says counts for 30 days at most, and what the
// service says replaces it.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MindTheDragons;

public sealed partial class Recorder
{
    // What is remembered is written again when it changed, and otherwise this often.
    private static readonly TimeSpan RememberAgain = TimeSpan.FromHours(1);

    // What is remembered is a few words. A longer file is not ours and is not read.
    private const int MaxRemembered = 1000;

    // Where the switches are remembered between one start and the next, and what was last written there.
    private string? _memoryFile;
    private (bool Intent, bool Model, bool Like, bool Missing, bool Feedback, bool Errors)? _rememberedWhat;
    private DateTimeOffset _rememberedAt;

    /// <summary>The folder the file is kept in. Null when the computer has no cache folder.</summary>
    internal static string? MemoryFolder()
    {
        try
        {
            string? folder;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) folder = Environment.GetEnvironmentVariable("LocalAppData");
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var home = Environment.GetEnvironmentVariable("HOME");
                folder = string.IsNullOrEmpty(home) ? null : Path.Combine(home, "Library", "Caches");
            }
            else
            {
                folder = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                if (string.IsNullOrEmpty(folder) || !Path.IsPathRooted(folder))
                {
                    var home = Environment.GetEnvironmentVariable("HOME");
                    folder = string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".cache");
                }
            }
            return string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, "mindthedragons");
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Tells the recorder where to remember the switches, and reads what an earlier start knew. It
    /// is called once, when the server is given to the one line, never during a call.
    /// </summary>
    internal void UseMemory(string? folder, string endpoint)
    {
        try
        {
            if (string.IsNullOrEmpty(folder) || _noValues) return;
            // The name holds a fingerprint of the server's key, so that it cannot be guessed and holds nothing of the key.
            var sum = SHA256.HashData(Encoding.UTF8.GetBytes("mindthedragons-settings-v1\n" + endpoint + "\n" + _key));
            lock (_lock)
            {
                _memoryFile = Path.Combine(folder, "switches-" + Convert.ToHexString(sum, 0, 16).ToLowerInvariant() + ".json");
                if (_known) return;
                var file = new FileInfo(_memoryFile);
                if (!file.Exists || file.Length > MaxRemembered) return;
                if (Json.Read(File.ReadAllBytes(_memoryFile)) is not { ValueKind: JsonValueKind.Object } said) return;
                if (said.Get("at").Number() is not { } written || written <= 0 || written > 9e15) return;
                // What is remembered is not used when it is too old or says it is from the future.
                var at = DateTimeOffset.FromUnixTimeMilliseconds((long)written);
                var age = Now() - at;
                if (age < TimeSpan.FromMinutes(-5) || age > Remembered) return;
                _intentOn = said.IsTrue("intent");
                _modelOn = said.IsTrue("model");
                _likeOn = said.IsTrue("like");
                _missingOn = said.IsTrue("missing");
                _feedbackOn = said.IsTrue("feedback");
                _errorsOn = said.IsTrue("errors");
                _known = true;
                _knownAt = at;
            }
        }
        catch (Exception)
        {
        }
    }

    // Writes which switches are on to the file. It is called after the service said so, in the
    // background. It writes when something changed, and otherwise once an hour. It never throws.
    private void Remember()
    {
        try
        {
            string? file;
            (bool Intent, bool Model, bool Like, bool Missing, bool Feedback, bool Errors) said;
            DateTimeOffset now;
            lock (_lock)
            {
                file = _memoryFile;
                said = (_intentOn, _modelOn, _likeOn, _missingOn, _feedbackOn, _errorsOn);
                now = Now();
                if (file is null || (_rememberedWhat == said && now - _rememberedAt < RememberAgain)) return;
            }
            var text = Json.Write(new JsonObject
            {
                ["intent"] = said.Intent, ["model"] = said.Model, ["like"] = said.Like, ["missing"] = said.Missing, ["feedback"] = said.Feedback, ["errors"] = said.Errors,
                ["at"] = now.ToUnixTimeMilliseconds(),
            });
            if (text is null) return;
            var folder = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(folder))
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Directory.CreateDirectory(folder);
                else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            // Written under another name first, so that a server that starts never reads half a file.
            var draft = file + ".tmp";
            try
            {
                File.WriteAllBytes(draft, text);
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) File.SetUnixFileMode(draft, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(draft, file, overwrite: true);
            }
            catch (Exception)
            {
                try { File.Delete(draft); } catch (Exception) { }
                return;
            }
            // Noted only once it is written, so that a write that failed is tried again.
            lock (_lock)
            {
                _rememberedWhat = said;
                _rememberedAt = now;
            }
        }
        catch (Exception)
        {
        }
    }
}
