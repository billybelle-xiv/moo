using Brio.Resources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Brio.Services;

/// <summary>
/// BillyBrio: sends problem reports and suggestions to a Google Form, so nobody needs an account for it.
/// The form is the pre-filled link in Resources/Embedded/BillyBrio/reportform.txt, with each question
/// answered by the word that says what it's for: kind, wrong, before, idea, name, log.
/// Nothing is sent unless someone presses Send.
/// </summary>
public static class ProblemReport
{
    public const int LogLimit = 34000; // characters

    private static readonly HttpClient s_web = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly Lazy<(string Url, Dictionary<string, string> Entries)> s_form = new(ReadForm);

    /// <summary>Is there a form to send to?</summary>
    public static bool Ready => s_form.Value.Url.Length > 0;

    private static (string, Dictionary<string, string>) ReadForm()
    {
        var none = (string.Empty, new Dictionary<string, string>());
        try
        {
            using var stream = ResourceProvider.Instance.GetRawResourceStream("BillyBrio.reportform.txt");
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            return ParseForm(reader.ReadToEnd()) ?? none;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Report] Couldn't read the form's link.");
            return none;
        }
    }

    /// <summary>The address to send to, and which question is which.</summary>
    public static (string Url, Dictionary<string, string> Entries)? ParseForm(string text)
    {
        var link = Regex.Match(text, @"https://docs\.google\.com/forms/d/e/[\w-]+/viewform\?\S+");
        if(!link.Success)
            return null;
        var parts = link.Value.Split('?', 2);
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach(Match m in Regex.Matches(parts[1], @"(entry\.\d+)=([^&\s]*)"))
            entries[Uri.UnescapeDataString(m.Groups[2].Value.Replace('+', ' ')).Trim()] = m.Groups[1].Value;
        foreach(var needed in (string[])["kind", "wrong", "before", "idea", "name", "log"])
            if(!entries.ContainsKey(needed))
                return null;
        return (parts[0][..^"viewform".Length] + "formResponse", entries);
    }

    /// <summary>Sends it. False = it didn't arrive.</summary>
    public static async Task<bool> Send(Dictionary<string, string> answers)
    {
        var (url, entries) = s_form.Value;
        if(url.Length == 0)
            return false;
        try
        {
            var fields = new List<KeyValuePair<string, string>>();
            foreach(var (what, answer) in answers)
                if(answer.Length > 0 && entries.TryGetValue(what, out var entry))
                    fields.Add(new(entry, answer));
            using var body = new FormUrlEncodedContent(fields);
            using var reply = await s_web.PostAsync(url, body).ConfigureAwait(false);
            // A closed form, or one that wants a sign-in, answers from another address.
            bool arrived = reply.IsSuccessStatusCode && reply.RequestMessage?.RequestUri?.AbsolutePath.EndsWith("/formResponse", StringComparison.Ordinal) == true;
            if(!arrived)
                Brio.Log.Warning($"[Report] The form didn't take it ({(int)reply.StatusCode}).");
            return arrived;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Report] Sending failed.");
            return false;
        }
    }

    // ---------- The log ----------

    /// <summary>What BillyBrio wrote to Dalamud's log lately: every kind of error, and the last things it did.</summary>
    public static string ReadLog(string path)
    {
        try
        {
            // The game still has it open for writing.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(-Math.Min(file.Length, 6L * 1024 * 1024), SeekOrigin.End);
            using var reader = new StreamReader(file, Encoding.UTF8);
            return Pick(reader.ReadToEnd());
        }
        catch(Exception ex)
        {
            return $"(Couldn't read the log: {ex.Message})";
        }
    }

    private static readonly Regex s_start = new(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\S* \S+ \[(\w{3})\]", RegexOptions.Compiled);

    public static string Pick(string log)
    {
        // One entry can have many lines: an error comes with where it happened.
        var entries = new List<(string Level, string Text)>();
        string level = "";
        var now = new StringBuilder();
        int lines = 0;
        void Close()
        {
            if(level.Length > 0 && now.Length > 0)
            {
                var text = now.ToString().TrimEnd();
                if(text.Contains("[BillyBrio]", StringComparison.Ordinal) || (level is "ERR" or "FTL" && text.Contains("Brio.", StringComparison.Ordinal)))
                    entries.Add((level, text));
            }
            now.Clear();
            lines = 0;
        }
        foreach(var raw in log.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if(s_start.Match(line) is { Success: true } m)
            {
                Close();
                level = m.Groups[1].Value;
            }
            if(lines++ < 30)
                now.Append(line.Length > 600 ? line[..600] + "..." : line).Append('\n');
        }
        Close();

        // Newest first until it's full. Errors have most of the room, and the same one counts twice at most.
        int errors = LogLimit * 2 / 3, rest = LogLimit / 3;
        var seen = new Dictionary<string, int>();
        var picked = new List<string>();
        for(int i = entries.Count - 1; i >= 0; i--)
        {
            var (kind, text) = entries[i];
            bool bad = kind is "WRN" or "ERR" or "FTL";
            if(bad)
            {
                int close = text.IndexOf(']');
                var same = close > 0 ? text[close..] : text;
                int times = seen.GetValueOrDefault(same);
                seen[same] = times + 1;
                if(times >= 2)
                    continue;
            }
            ref int room = ref bad ? ref errors : ref rest;
            if(text.Length + 1 > room)
                continue;
            room -= text.Length + 1;
            picked.Add(text);
        }
        picked.Reverse();
        return picked.Count == 0 ? "(Nothing from BillyBrio in the log.)" : string.Join('\n', picked);
    }

    /// <summary>How somebody is called in the log: "B.B." for Billy Belle. The log can be sent along with a report, so no real names go in it.</summary>
    public static string Who(string? name)
    {
        if(string.IsNullOrWhiteSpace(name))
            return "someone";
        if(name.StartsWith("Brio ", StringComparison.Ordinal))
            return name; // "Brio One" and so on: BillyBrio named them itself
        return string.Concat(System.Linq.Enumerable.Select(name.Split(' ', StringSplitOptions.RemoveEmptyEntries), part => char.ToUpperInvariant(part[0]) + "."));
    }

    /// <summary>Takes out the Windows user name and the names of characters.</summary>
    public static string Clean(string text, IEnumerable<string> names, string windowsName)
    {
        text = Regex.Replace(text, @"(?i)([a-z]:[\\/]+users[\\/]+)[^\\/\r\n""'<>|:*?]+", "$1(user)");
        text = Regex.Replace(text, @"(?i)(/(?:home|Users)/)[^/\s""']+", "$1(user)");
        if(windowsName.Length >= 3)
            text = Regex.Replace(text, $@"(?i)(?<!\w){Regex.Escape(windowsName)}(?!\w)", "(user)");
        // Files are often named after a character.
        text = Regex.Replace(text, @"(?i)[^\\/\r\n""'<>|:*?]+\.(mcdf|pose|cmp|chara|brioscn|brioproj)(?!\w)", "(file).$1");
        // Older versions wrote names in the log, also of people who have left since.
        text = Regex.Replace(text, @"(?m)((?:for|to) actor: )(?!\w\.)[^\r\n]+", "$1(character)");
        text = Regex.Replace(text, @"(?m)(\[Nearby\] (?:Spawned a copy of |Couldn't spawn a copy of |Copied how )?)(?!\w\.|Couldn't|Copied|Spawned)[A-Z][\w'-]+ [A-Z][\w'-]+", "$1(character)");
        text = Regex.Replace(text, @"(?m)(\[Face\] )[^\r\n]+? and [^\r\n]+?( now look at each other)", "$1(characters)$2");
        foreach(var name in names)
            if(name.Trim().Length >= 3)
                text = Regex.Replace(text, $@"(?i)(?<!\w){Regex.Escape(name.Trim())}(?!\w)", "(character)");
        return text;
    }
}
