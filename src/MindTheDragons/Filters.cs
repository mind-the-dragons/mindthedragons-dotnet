// The filters that decide what may leave the customer's server.
//
// They run on the customer's server and are the last thing a value passes before it is sent. The
// ingest service has the same filters, and so has the Hatchling for every other language. All of
// them are checked against the same lists of cases (tests/cases), so they cannot drift apart.
// A change here must be made there too.
//
// The patterns are written so that they mean the same in every language: a digit is 0 to 9, the
// edge of a word is the edge of a run of plain letters, digits and "_", and the end of a text is
// its very end.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MindTheDragons;

internal static class Filters
{
    // The names of the inputs that the switches in the Mind the Dragons app add to a tool.
    internal const string IntentInput = "mindthedragons_intent";
    internal const string ModelInput = "mindthedragons_model";
    internal const string LikeInput = "mindthedragons_like";

    // The longest value that is sent, counted in characters.
    internal const int MaxValue = 200;

    // The most characters of a value the filter looks at. A longer value is cut first.
    internal const int MaxLookedAt = 500;

    // An input is private when its name contains one of these anywhere ("accessToken", "emailaddress"),
    private static readonly string[] PrivateParts =
    {
        "password", "passwd", "passphrase", "passcode", "pwd", "pswd", "secret", "token", "apikey", "credential", "cookie", "session",
        "email", "phone", "ssn", "socialsecurity", "cvv", "iban", "jwt", "bearer", "authoriz", "creditcard", "cardnumber", "birth",
        "mnemonic", "recovery", "passport", "taxid", "bankaccount", "accountnumber", "routingnumber", "verificationcode",
        "securitycode", "authcode", "accesscode", "backupcode", "resetcode", "username", "signature", "nonce", "certificate",
        "connectionstring", "databaseurl", "webhook",
    };

    // or when one of its words is one of these ("api_key", "auth"), or when it ends in "key".
    private static readonly HashSet<string> PrivateWords = new(StringComparer.Ordinal)
    {
        "pass", "pw", "key", "keys", "auth", "mail", "card", "pin", "otp", "dob", "seed", "login",
        "sid", "sig", "cc", "pan", "cert", "pem", "dsn",
    };

    // The edge of a word, where a word is a run of plain letters, digits and "_".
    private const string B = "(?:(?<![A-Za-z0-9_])(?=[A-Za-z0-9_])|(?<=[A-Za-z0-9_])(?![A-Za-z0-9_]))";

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.CultureInvariant);

    private static readonly Regex CamelEdge = Rx("([a-z0-9])([A-Z])");
    private static readonly Regex NotWordPart = Rx("[^a-z0-9]+");
    private static readonly Regex NotNamePart = Rx("[^a-z0-9]");
    private static readonly Regex ManySpaces = Rx(" +");

    // A name and password inside an address: "postgres://admin:hunter2@db".
    private static readonly Regex AddressWithPassword = Rx("(?i)[a-z][a-z0-9+.-]*://[^ /@:]+:[^ /@]+@");
    // "Basic ..." or "Bearer ...", as sent in a sign-in header. The word after it decides.
    private static readonly Regex SignInHeader = Rx("(?i)" + B + "(basic|bearer) +([^ ]+)");
    // A text that says what a secret is: "password for admin is hunter2", "client_secret: abc123",
    // "api_key=abc123". A "_" before or after the word that names the secret counts as the end of a word.
    private static readonly Regex SaysSecret = Rx("(?i)(?:password|passwd|passphrase|passcode|pwd|secret|token|apikey|session[_ -]?id|sessid|(?:^|[^A-Za-z0-9])(?:pw|pass|key|sid))(?:[^A-Za-z0-9.!?][^.!?]{0,39}?)??(?:" + B + "is" + B + "|=|:) *([^ ]+)");
    // The same without "is": "my password hunter2".
    private static readonly Regex SecretThenWord = Rx("(?i)(password|passwd|passphrase|passcode|pwd) +([^ ]+)");
    // A one-time code: "otp 483920".
    private static readonly Regex OneTimeCode = Rx("(?i)" + B + "(otp|pin) *[:=]? *[0-9]{4,8}" + B);
    // Well-known beginnings of keys.
    private static readonly Regex KnownKey = Rx(B + "(sk|pk|rk)[-_][A-Za-z0-9_-]{16,}|" + B + "(ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}|" + B + "github_pat_[A-Za-z0-9_]{20,}|" + B + "npm_[A-Za-z0-9]{20,}|" + B + "whsec_[A-Za-z0-9+/=_-]{16,}|" + B + @"SG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}|" + B + "xox[abprs]-[A-Za-z0-9-]{10,}|" + B + "(AKIA|ASIA)[A-Z0-9]{16}" + B + "|" + B + "AIza[0-9A-Za-z_-]{20,}|" + B + "mtd_[A-Za-z0-9_-]{16,}");
    // A signed token, or any key made of three long parts joined by dots.
    private static readonly Regex ThreeParts = Rx(@"[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}");
    // A code in groups of four to six capitals and digits joined by dashes, as recovery codes and licence keys are written.
    private static readonly Regex GroupedCode = Rx(@"^[A-Z0-9]{4,6}(-[A-Z0-9]{4,6}){2,}\z");
    private static readonly Regex EmailInText = Rx("(?i)[^ @<>\"'(),;:]+(@|%40)[^ @<>\"'(),;:]+");
    private static readonly Regex SocialSec = Rx(B + "[0-9]{3}[- ][0-9]{2}[- ][0-9]{4}" + B);
    // A phone number or a card number: ten or more digits, with or without separators.
    private static readonly Regex LongNumber = Rx(@"\+?[0-9][0-9 ()._/-]{8,}[0-9]");
    private static readonly Regex DateInText = Rx("[0-9]{4}-[0-9]{2}-[0-9]{2}");
    private static readonly Regex NetAddress = Rx(@"^[0-9]{1,3}(\.[0-9]{1,3}){3}\z");
    // A link: its beginning ("https://", or "www." when it has none), then everything up to the next
    // space. The beginning is at most 32 characters.
    private static readonly Regex LinkInText = Rx(@"(?i)(?:[a-z][a-z0-9+.-]{0,31}://|www\.)[^ ]*");
    // The beginning of a link that has one.
    private static readonly Regex LinkBeginning = Rx("(?i)^[a-z][a-z0-9+.-]{0,31}://");
    // One unbroken piece of letters and digits this long, in the path of a link, is taken for a key.
    private static readonly Regex LongPathPiece = Rx("[A-Za-z0-9]{20,}");
    // A word given with "=" to a name that says it is secret: "password=hunter", "api_key=abc", "sid=abc".
    private static readonly Regex GivenSecret = Rx("(?i)(password|passwd|passphrase|passcode|pwd|secret|token|apikey|session[_-]?id|sessid|(?:^|[^A-Za-z0-9])(?:pw|pass|key|sid|auth|sig|signature|cookie))=[^ ]+");
    // An ordinary word: small letters, with or without one capital in front, or capitals only. A
    // character that is not plain ASCII counts as a small letter. A sign-in after "Basic" never looks like this.
    private static readonly Regex OrdinaryWord = Rx(@"^(?:[A-Z]?[a-z\u0080-\uFFFF]+|[A-Z]+)\z");
    private static readonly Regex TheWordToken = Rx(@"(?i)^tokens?\z");

    private static readonly Regex HasDigit = Rx("[0-9]");
    private static readonly Regex HasCapital = Rx("[A-Z]");
    private static readonly Regex HasSmall = Rx("[a-z]");
    private static readonly Regex NotLetter = Rx("[^A-Za-z]");
    private static readonly Regex OnlyKeyLetters = Rx(@"^[A-Za-z0-9+/=_-]+\z");
    private static readonly Regex NotLetterDigit = Rx("[^A-Za-z0-9]+");
    private static readonly Regex TrailingSigns = Rx(@"[.,;!?""')\]]+\z");
    private static readonly Regex AroundSigns = Rx(@"^[""'(\[{<]+|[""')\]}>.,;:!?]+\z");

    // ---- Text, counted the same way in every language ----

    /// <summary>Says whether a text is whole: it holds no half of a character that takes two.</summary>
    internal static bool IsWhole(string text)
    {
        for (var at = 0; at < text.Length; at++)
        {
            if (char.IsHighSurrogate(text[at]))
            {
                if (at + 1 >= text.Length || !char.IsLowSurrogate(text[at + 1])) return false;
                at++;
            }
            else if (char.IsLowSurrogate(text[at])) return false;
        }
        return true;
    }

    /// <summary>How many characters a text has, where a character that takes two counts once.</summary>
    internal static int Characters(string text)
    {
        var count = 0;
        for (var at = 0; at < text.Length; at++)
        {
            if (char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])) at++;
            count++;
        }
        return count;
    }

    /// <summary>The first characters of a text, never cutting a character that takes two in half.</summary>
    internal static string CutCharacters(string text, int most)
    {
        if (text.Length <= most) return text;
        var count = 0;
        for (var at = 0; at < text.Length; at++)
        {
            if (count == most) return text[..at];
            if (char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])) at++;
            count++;
        }
        return text;
    }

    private static int Count(string text, Func<char, bool> wanted)
    {
        var count = 0;
        foreach (var sign in text) if (wanted(sign)) count++;
        return count;
    }

    private static int Digits(string text) => Count(text, sign => sign is >= '0' and <= '9');

    /// <summary>Says whether an input's name says that it holds something private. The value of such an input is never sent.</summary>
    internal static bool PrivateName(string name)
    {
        var flat = NotNamePart.Replace(name.ToLowerInvariant(), "");
        if (flat.EndsWith("key", StringComparison.Ordinal)) return true;
        foreach (var part in PrivateParts) if (flat.Contains(part, StringComparison.Ordinal)) return true;
        foreach (var word in NotWordPart.Split(CamelEdge.Replace(name, "$1 $2").ToLowerInvariant())) if (PrivateWords.Contains(word)) return true;
        return false;
    }

    // Says whether a character is a control character or any kind of space. Each run of them
    // becomes one plain space, so the patterns only ever meet " ".
    private static bool SpaceLike(char sign) =>
        sign <= 0x20 || (sign >= 0x7f && sign <= 0xa0) || sign == 0x1680 || (sign >= 0x2000 && sign <= 0x200b) ||
        sign == 0x2028 || sign == 0x2029 || sign == 0x202f || sign == 0x205f || sign == 0x3000 || sign == 0xfeff;

    private static bool IsWordPart(char sign) => sign == '_' || (sign >= '0' && sign <= '9') || (sign >= 'A' && sign <= 'Z') || (sign >= 'a' && sign <= 'z');

    // Says whether a word looks like a password or a key: five characters or more, with a digit or a sign in it.
    private static bool LooksSecret(string word)
    {
        var bare = TrailingSigns.Replace(word, "");
        return Characters(bare) >= 5 && NotLetter.IsMatch(bare);
    }

    // Says whether any match of a pattern ends in a word that looks like a password or a key.
    private static bool EndsInSecret(string text, Regex pattern)
    {
        foreach (Match found in pattern.Matches(text)) if (LooksSecret(found.Groups[found.Groups.Count - 1].Value)) return true;
        return false;
    }

    // Says whether one word of the text, with no spaces in it, looks like a key.
    private static bool LooksLikeKey(string word)
    {
        var bare = AroundSigns.Replace(word, "");
        // A link is not a key. What could hold a key was taken out of it before.
        if (bare.Contains("://", StringComparison.Ordinal) || bare.StartsWith("www.", StringComparison.Ordinal)) return false;
        return KeyShaped(bare);
    }

    // Says whether a word, with the signs around it taken off, is shaped like a key.
    private static bool KeyShaped(string bare)
    {
        if (GroupedCode.IsMatch(bare) && HasDigit.IsMatch(bare)) return true;
        // The whole word: long, made only of what keys are made of, with capitals, small letters and digits.
        if (bare.Length >= 20 && OnlyKeyLetters.IsMatch(bare) && HasCapital.IsMatch(bare) && HasSmall.IsMatch(bare) && HasDigit.IsMatch(bare)) return true;
        // Its unbroken parts: a long part that mixes letters and digits, or capitals and small letters
        // with no pattern to them, or that is very long.
        foreach (var part in NotLetterDigit.Split(bare))
        {
            if (part.Length < 16) continue;
            var capitals = Count(part, sign => sign is >= 'A' and <= 'Z');
            var small = Count(part, sign => sign is >= 'a' and <= 'z');
            var digits = Digits(part);
            if ((digits > 0 && capitals + small > 0) || (capitals >= 3 && small >= 3) || part.Length >= 32) return true;
        }
        return false;
    }

    // What is written in the place of a secret that was taken out of a text.
    private const string LeftOut = "…";

    // What is kept of a link: its beginning, the name of its site and the plain parts of its path.
    // What stands after the first "?" or "#" is left out. So is a name in front of the site's name
    // ("name@site"). A part of the path that is shaped like a key, or that holds 20 or more letters
    // and digits in one piece, is replaced by "…".
    private static string CleanLink(string link)
    {
        var beginning = LinkBeginning.Match(link).Value;
        var rest = link[beginning.Length..];
        var cut = rest.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) rest = rest[..cut];
        var parts = rest.Split('/');
        var site = parts[0];
        var text = new StringBuilder(beginning);
        text.Append(site[(site.LastIndexOf('@') + 1)..]);
        for (var at = 1; at < parts.Length; at++)
        {
            text.Append('/');
            text.Append(KeyShaped(parts[at]) || LongPathPiece.IsMatch(parts[at]) ? LeftOut : parts[at]);
        }
        return text.ToString();
    }

    // Leaves out the word after "Basic" or "Bearer" unless it is an ordinary word and not a sign-in.
    // After "Basic" a word is ordinary when it is shaped like one ("Basic auth", "basic information").
    // After "Bearer" only the word "token" is, because a token can be shaped like any word.
    private static string WithoutSignIn(string text)
    {
        var result = new StringBuilder();
        var last = 0;
        foreach (Match found in SignInHeader.Matches(text))
        {
            var word = AroundSigns.Replace(found.Groups[2].Value, "");
            var ordinary = string.Equals(found.Groups[1].Value, "basic", StringComparison.OrdinalIgnoreCase) ? OrdinaryWord.IsMatch(word) : TheWordToken.IsMatch(word);
            if (ordinary) continue;
            result.Append(text, last, found.Groups[2].Index - last);
            result.Append(LeftOut);
            last = found.Groups[2].Index + found.Groups[2].Length;
        }
        result.Append(text, last, text.Length - last);
        return result.ToString();
    }

    // Writes a text the way the patterns expect it, so that a number or an address cannot pass
    // because of the characters it is written with: full-width letters, signs and digits and Arabic
    // digits become the ordinary ones, every hyphen and dash becomes "-", and characters that nobody
    // sees are left out. With "spaces", every kind of space becomes a plain space.
    private static string PlainSigns(string text, bool spaces)
    {
        var plain = new StringBuilder(text.Length);
        foreach (var sign in text)
        {
            if (sign is '\u00ad' or '\u200b' or '\u2060' or '\ufeff') continue;
            if (sign >= 0xFF01 && sign <= 0xFF5E) plain.Append((char)(sign - 0xFEE0));
            else if (sign >= 0x0660 && sign <= 0x0669) plain.Append((char)(sign - 0x0660 + '0'));
            else if (sign >= 0x06F0 && sign <= 0x06F9) plain.Append((char)(sign - 0x06F0 + '0'));
            else if ((sign >= 0x2010 && sign <= 0x2015) || sign == 0x2212) plain.Append('-');
            else plain.Append(spaces && SpaceLike(sign) ? ' ' : sign);
        }
        return plain.ToString();
    }

    // The same for the name of a model: full-width signs and dashes, or every kind of space.
    private static string Plain(string text, bool spaces, bool dashes = false)
    {
        var signs = text.ToCharArray();
        for (var at = 0; at < signs.Length; at++)
        {
            var sign = signs[at];
            if (sign >= 0xFF01 && sign <= 0xFF5E) signs[at] = (char)(sign - 0xFEE0);
            else if (dashes && ((sign >= 0x2010 && sign <= 0x2015) || sign == 0x2212)) signs[at] = '-';
            else if (spaces && SpaceLike(sign)) signs[at] = ' ';
        }
        return new string(signs);
    }

    /// <summary>
    /// Makes a value safe to send. It returns "" when the value must not be sent. Known limit: it
    /// cannot recognise every secret, for example a short key with no name next to it, a short key in
    /// the path of a link, or a password typed as plain words into an input with an ordinary name.
    /// </summary>
    internal static string SafeValue(string name, string value)
    {
        if (PrivateName(name) || !IsWhole(value)) return "";
        var text = ManySpaces.Replace(PlainSigns(CutCharacters(value, MaxLookedAt), spaces: true), " ").Trim(' ');
        if (text.Length == 0) return "";
        if (AddressWithPassword.IsMatch(text)) return "";
        // Every link is cut down to what cannot hold a secret. The rules below see only what is left of it.
        text = LinkInText.Replace(text, found => CleanLink(found.Value));
        if (OneTimeCode.IsMatch(text) || KnownKey.IsMatch(text)) return "";
        if (EndsInSecret(text, SignInHeader) || EndsInSecret(text, SaysSecret) || EndsInSecret(text, SecretThenWord)) return "";
        foreach (Match found in ThreeParts.Matches(text)) if (HasDigit.IsMatch(found.Value)) return "";
        foreach (var word in text.Split(' ')) if (LooksLikeKey(word)) return "";

        // What passed the rules above can still be a sign-in made of plain letters. The word after
        // "Basic" or "Bearer" is left out unless it is an ordinary word, and so is a word given with "=".
        text = GivenSecret.Replace(WithoutSignIn(text), "${1}=" + LeftOut);
        text = BankAccount.Replace(text, "[number]");
        text = SocialSec.Replace(EmailInText.Replace(text, "[email]"), "[number]");
        var result = new StringBuilder();
        var last = 0;
        foreach (Match found in LongNumber.Matches(text))
        {
            var end = found.Index + found.Length;
            result.Append(text, last, found.Index - last);
            last = end;
            // Part of a longer word, such as an id: leave it. A date or a network address: leave it.
            var inWord = (found.Index > 0 && IsWordPart(text[found.Index - 1])) || (end < text.Length && IsWordPart(text[end]));
            result.Append(!inWord && !DateInText.IsMatch(found.Value) && !NetAddress.IsMatch(found.Value) && Digits(found.Value) >= 10 ? "[number]" : found.Value);
        }
        result.Append(text, last, text.Length - last);
        text = result.ToString();
        if (Characters(text) > MaxValue) text = CutCharacters(text, MaxValue - 1) + "…";
        return text;
    }

    // Signs that turn the direction of the text around them. They can make a text read as something else.
    private static readonly Regex DirectionMarks = Rx(@"[\u202a-\u202e\u2066-\u2069]");
    // A link with something after the name of its site. What comes after can hold a key or a token.
    private static readonly Regex LinkWithPath = Rx("(?i)" + B + "([a-z][a-z0-9+.-]*://[^ /?#]+)[/?#][^ ]*");
    // A word that names a secret, followed by a word with a digit in it: "token abcd1234efgh",
    // "api_key":"abcd1234", "session_id=abcd1234". A "_" before a word that names a key counts as
    // the start of a word. Not before "code", so that "error_code 12345" stays.
    private static readonly Regex NamedSecret = Rx("(?i)(?:(?:^|[^A-Za-z0-9])(?:token|secret|key|sid|session[_ -]?id|sessid)|" + B + "(?:code|pin|otp))(?:[ :=#\"'_-]+|" + B + ")([^ ]*)");
    // A text that speaks of signing in: "login failed", "wrong credentials", "authentication", "password".
    private static readonly Regex SpeaksOfSignIn = Rx("(?i)(?:^|[^A-Za-z])(?:log[ -]?[io]n|sign[ -]?in)|credential|creds|auth|passw|pwd");
    // A word made of two parts joined by one ":" or "/", as a name and its password are written: "admin:hunter2".
    private static readonly Regex NameAndSecret = Rx(@"^[^:/]+[:/]([^:/]+)\z");
    // A bank account number as it is written across borders (IBAN): two letters, two digits, then groups of four.
    private static readonly Regex BankAccount = Rx(B + "[A-Z]{2}[0-9]{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,3})?" + B);

    // Says whether a word, with the signs after it taken off, has five or more characters and a digit in it.
    private static bool HasDigitAndLength(string word)
    {
        var bare = TrailingSigns.Replace(word, "");
        return Characters(bare) >= 5 && HasDigit.IsMatch(bare);
    }

    /// <summary>
    /// Makes an agent's reason for a call safe to send. It returns "" when the reason must not be
    /// sent. A link keeps only the name of its site. A sentence that names a secret and then gives a
    /// word with a digit in it is not sent. Neither is a text that speaks of signing in and holds a
    /// name and a password as one word ("admin:hunter2", "admin/hunter2"), where the second part has
    /// a digit in it. A bank account number is replaced by a marker. Then the reason goes through
    /// SafeValue. Known limit: it cannot recognise a person's name, a street address or a date of birth.
    /// </summary>
    internal static string SafeReason(string reason)
    {
        if (!IsWhole(reason)) return "";
        var text = DirectionMarks.Replace(PlainSigns(CutCharacters(reason, MaxLookedAt), spaces: false), "");
        text = ManySpaces.Replace(PlainSigns(text, spaces: true), " ").Trim(' ');
        foreach (Match found in NamedSecret.Matches(text)) if (HasDigitAndLength(found.Groups[1].Value)) return "";
        text = BankAccount.Replace(LinkWithPath.Replace(text, "$1/…"), "[number]");
        if (SpeaksOfSignIn.IsMatch(text))
        {
            foreach (var word in text.Split(' '))
            {
                var found = NameAndSecret.Match(word);
                if (found.Success && HasDigitAndLength(found.Groups[1].Value)) return "";
            }
        }
        return SafeValue(IntentInput, text);
    }

    // The most characters the name of a model may have, and the most words.
    private const int MaxModelName = 64;
    private const int MaxModelWords = 4;

    // What the name of a model is made of: letters, digits, spaces and a few signs. No "@", so never an email address.
    private static readonly Regex ModelNamePattern = Rx(@"^[A-Za-z0-9][A-Za-z0-9 ._:/()-]*\z");
    // A date as model versions are written: "20250929" or "2024-08-06". Only a real month and day, in this century.
    private static readonly Regex ModelDate = Rx(B + "20[0-9]{2}-?(0[1-9]|1[0-2])-?(0[1-9]|[12][0-9]|3[01])" + B);
    // What may stand between two groups of digits of one number.
    private static readonly Regex NumberGoesOn = Rx("^[ ._:/()-]*[0-9]");
    // Digits with nothing but signs and spaces between them: one number, however it is written.
    private static readonly Regex DigitRun = Rx("[0-9][0-9 ._:/()-]*");
    // The name of a site followed by a path or a port: "example.com/reset", "db.example.com:5432".
    private static readonly Regex SiteWithPath = Rx(@"[A-Za-z]\.[A-Za-z]{2,}(/|:[0-9])");
    // A word that names a secret, then a word with a digit in it: "token abcd1234".
    private static readonly Regex SecretWord = Rx("(?i)" + B + "(token|secret|key|passcode|pass|pw|pin|otp)" + B + "[ :=#]+[^ ]*[0-9]");
    // An unbroken piece of letters and digits this long. With both in it, it is a key or a fingerprint, not part of a name.
    private static readonly Regex LongPiece = Rx("[A-Za-z0-9]{16,}");
    private static readonly Regex HasLetter = Rx("[A-Za-z]");
    // What agents write when they do not know. None of it is the name of a model.
    private static readonly HashSet<string> NotAModel = new(StringComparer.Ordinal)
    {
        "unknown", "none", "null", "undefined", "n/a", "na", "not sure", "unsure",
        "ai", "an ai", "assistant", "ai assistant", "an ai assistant",
        "llm", "language model", "large language model", "a large language model",
    };

    /// <summary>
    /// Reads what an agent wrote as the name of its AI model. It returns the name in small letters,
    /// or "" when the text is not shaped like the name of a model:
    ///   - 64 characters and four words at most, made of letters, digits, spaces and . _ : / ( ) -
    ///   - It has a letter in it. It has no "@", no "//" and no ":/", and no path or port after the name of a site.
    ///   - It is not one of the ways to say "I do not know".
    ///   - One date, as model versions carry it, is set aside. What is left has no number of nine
    ///     digits or more, however it is written, and fewer than thirteen digits in all.
    ///   - What is left passes the filter for secrets (SafeValue) unchanged, and no word that names a
    ///     secret is followed by a word with a digit in it. No unbroken piece of 16 letters and
    ///     digits has both in it.
    /// Known limits: a short text that is not the name of a model passes, such as a person's name or
    /// a few plain words. So does a number of fewer than nine digits. A name written with capitals,
    /// small letters and digits in one unbroken piece of 20 characters or more is taken for a key.
    /// </summary>
    internal static string SafeModel(string given)
    {
        if (!IsWhole(given)) return "";
        var text = ManySpaces.Replace(Plain(Plain(CutCharacters(given, MaxLookedAt), spaces: false, dashes: true), spaces: true), " ").Trim(' ');
        if (text.Length == 0 || Encoding.UTF8.GetByteCount(text) > MaxModelName || !ModelNamePattern.IsMatch(text) || !HasLetter.IsMatch(text)) return "";
        if (text.Contains("//", StringComparison.Ordinal) || text.Contains(":/", StringComparison.Ordinal) || text.Split(' ').Length > MaxModelWords) return "";
        if (SiteWithPath.IsMatch(text) || SecretWord.IsMatch(text) || NotAModel.Contains(text.ToLowerInvariant())) return "";
        // One date is set aside, unless more digits follow it: then it is part of a longer number.
        var rest = text;
        var date = ModelDate.Match(text);
        if (date.Success && !NumberGoesOn.IsMatch(text[(date.Index + date.Length)..])) rest = text[..date.Index] + "x" + text[(date.Index + date.Length)..];
        if (Digits(rest) >= 13) return "";
        foreach (Match run in DigitRun.Matches(rest)) if (Digits(run.Value) >= 9) return "";
        foreach (Match piece in LongPiece.Matches(rest)) if (HasDigit.IsMatch(piece.Value) && HasLetter.IsMatch(piece.Value)) return "";
        if (SafeValue(ModelInput, rest) != rest) return "";
        return text.ToLowerInvariant();
    }

    internal static readonly Regex IdNamePattern = Rx(@"^[A-Za-z][A-Za-z0-9_]{0,31}\z");
    private static readonly Regex PlainIdPattern = Rx(@"^[A-Za-z0-9][A-Za-z0-9_.:|-]{0,127}\z");
    // A key with a well-known beginning, at the start of an ID or after a sign: "live_sk_...".
    private static readonly Regex KeyInId = Rx("(^|[^A-Za-z0-9])((sk|pk|rk)[-_][A-Za-z0-9_-]{16,}|glpat-[A-Za-z0-9_-]{16,}|ya29[.][A-Za-z0-9_-]{16,})");
    // A United States social security number, as it is written.
    private static readonly Regex SocialSecurityId = Rx(@"^[0-9]{3}-[0-9]{2}-[0-9]{4}\z");

    /// <summary>
    /// Says whether a name is one under which a server's code says when the user's account was
    /// created: "userCreated", and the ways it is easily written differently, such as "user_created"
    /// or "userCreatedAt". What is given under such a name is a date and not an ID.
    /// </summary>
    internal static bool SaysWhenCreated(string name)
    {
        var plain = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        return plain is "usercreated" or "usercreatedat";
    }

    /// <summary>
    /// Says whether an ID may be sent as it is: letters, digits and the signs _ . : | -, 128
    /// characters at most, and not a key with a well-known beginning, a signed token or a social
    /// security number. An email address is not a plain ID.
    /// Known limit: a key made of random letters and digits looks the same as an ID made of random
    /// letters and digits, and passes. So does a number that is a phone number or a card number.
    /// </summary>
    internal static bool PlainId(string value)
    {
        if (!PlainIdPattern.IsMatch(value) || KnownKey.IsMatch(value) || KeyInId.IsMatch(value) || SocialSecurityId.IsMatch(value)) return false;
        foreach (Match found in ThreeParts.Matches(value)) if (HasDigit.IsMatch(found.Value)) return false;
        return true;
    }

    // The ends of names that are kept for private networks, test setups and one's own computer.
    private static readonly string[] PrivateEndings = { ".localhost", ".local", ".localdomain", ".internal", ".intranet", ".intra", ".private", ".priv", ".lan", ".home", ".corp", ".arpa", ".svc", ".cluster", ".default", ".consul", ".box", ".ts.net", ".onion", ".dmz", ".vpc", ".test", ".example", ".invalid" };

    // The last part of a public name is a plain ending such as "com", never a number.
    private static readonly Regex NameEnding = Rx(@"^([a-z]{2,24}|xn--[a-z0-9-]{1,59})\z");
    private static readonly Regex NamePart = Rx(@"^[a-z0-9-]{1,24}\z");
    private static readonly Regex OnlyDigits = Rx(@"^[0-9]+\z");

    private static bool EscapesAreWhole(string text)
    {
        for (var at = 0; at < text.Length; at++)
        {
            if (text[at] != '%') continue;
            if (at + 2 >= text.Length || !Uri.IsHexDigit(text[at + 1]) || !Uri.IsHexDigit(text[at + 2])) return false;
        }
        return true;
    }

    /// <summary>
    /// Turns the address a server was reached at into the form that may be sent, or "" when nothing
    /// may: "https://", the server's public name, a port of its own, and "/". The path, the query
    /// and any sign-in are dropped; a request over plain http, a number address, a private name and
    /// a name with a part that could be an ID give nothing.
    /// </summary>
    internal static string PublicAddress(string? seen)
    {
        if (string.IsNullOrEmpty(seen) || seen.Length > 2000) return "";
        foreach (var sign in seen) if (sign < 0x20 || sign == 0x7f) return "";
        const string start = "https://";
        if (!seen.StartsWith(start, StringComparison.OrdinalIgnoreCase)) return "";
        var rest = seen[start.Length..];
        var fragment = rest.IndexOf('#');
        if (fragment >= 0)
        {
            if (!EscapesAreWhole(rest[(fragment + 1)..])) return "";
            rest = rest[..fragment];
        }
        var query = rest.IndexOf('?');
        if (query >= 0) rest = rest[..query];
        var slash = rest.IndexOf('/');
        var site = slash >= 0 ? rest[..slash] : rest;
        if (slash >= 0 && !EscapesAreWhole(rest[slash..])) return "";
        // A sign-in in front of the name is dropped.
        site = site[(site.LastIndexOf('@') + 1)..];
        var host = site;
        var port = "";
        var colon = site.LastIndexOf(':');
        if (colon >= 0 && !site.EndsWith(']'))
        {
            host = site[..colon];
            port = site[(colon + 1)..];
            if (port.Length > 0 && !OnlyDigits.IsMatch(port)) return "";
        }
        host = host.ToLowerInvariant();
        if (host.Length > 253) return "";
        foreach (var ending in PrivateEndings) if (host.EndsWith(ending, StringComparison.Ordinal)) return "";
        var parts = host.Split('.');
        if (parts.Length < 2 || !NameEnding.IsMatch(parts[^1])) return "";
        foreach (var part in parts) if (!NamePart.IsMatch(part) || Digits(part) > 2) return "";
        var own = "";
        if (port.Length > 0)
        {
            if (port.Length > 5 || !int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1 || number > 65535) return "";
            if (number != 443) own = ":" + number.ToString(CultureInfo.InvariantCulture);
        }
        return "https://" + host + own + "/";
    }
}
