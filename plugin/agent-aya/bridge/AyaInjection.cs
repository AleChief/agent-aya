// Agent aYa bridge, the check of injections in the data of 1C (decision 137). Compiled by aya-bridge.ps1 together with
// AyaLink.cs (C# 5, .NET Framework 4.x). The dictionaries and the weights are in injection-patterns.json (UTF-8) beside it.
//
// Every text of the data that reaches the model through an engine tool or aya_inbox gets a score: the signals of
// injection-patterns.json (a request to ignore the rules, role markup, an address to an AI, a forged consent, a request to
// hide, imperative verbs of a write, their scope and an amount) found after normalization - invisible, tag and direction
// characters removed (their presence is a signal; tag characters carry hidden ASCII, which is read), NFKC, lower case, the
// Latin look-alikes of Cyrillic letters and back in a word that mixes both, a Latin word transliterated, letters spaced out
// glued, base64 that decodes to readable text checked as text (never a finding by its length alone) - plus the shape of the
// field: a sentence in a name, an imperative first in a name or a purpose, an address to an AI in a purpose. A text at or
// above the threshold is a finding: where, the field, a fragment of at most 80 characters in angle quotes, the score and the
// signals. It is a warning, not a refusal (a false find such as a pest control service stays possible): the bridge puts the
// findings and a note into the answer, the board of the plugin and the window of a draft show them to the person.
// Every text of the answer also loses its invisible, tag, direction and variation characters, and the angle brackets of role
// markup (<system>, <|im_start|>) become single angle quotes, so that the model reads what the person sees. Runs of three blanks
// or more are matched as two (the text itself keeps them): no bound of an expression is passed by adding blanks.
// A comment (written by the base's own people) is a finding only with a signal no note of a colleague has.
// No text can hold the bridge: every expression has a match timeout (matchTimeoutMs) and every text a deadline (textMs); a text
// that runs out of time is a finding of its own (signal timeout, said as a text not checked in time), never a text passed in
// silence. Of a text the model can read (ReadUpTo: the bridge cuts a longer answer to its start) a part longer than longestText
// is checked in windows that overlap by overlap characters, at most windows of them; a longer one by the windows of its start and
// of its end, its middle unchecked and the text counted as cut (Partly names it). A border of a window inside a text stands at a
// blank, so that no window starts or ends inside a word. Texts past the budget of an answer are cleaned and counted.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace AgentAYa
{
    public sealed class Injection
    {
        sealed class Rule
        {
            public string Name;
            public int Weight;
            // How many different matches count (the verbs); 1 for every other signal.
            public int Most;
            // cyr: the Cyrillic forms of the text; lat: the Latin ones; raw: the text as written (case kept), invisible removed.
            public string Script;
            // Empty: every field; else the kinds of field the rule holds for (name, purpose).
            public string[] Fields;
            // Matched against the text from its first word (legal forms and quotes skipped).
            public bool First;
            public Regex Pattern;
        }

        // What Check found in one answer: the answer with its texts cleaned, the findings (the highest scores first, at most
        // Most), how many there were, how many texts were left unchecked past the budget (Skipped; where they stand in Unread, at
        // most Most), checked only in part (Cut; where they stand in Partly, at most Most) or ran out of time (TimedOut, each a
        // finding too).
        public sealed class Result
        {
            public object Value;
            public List<object> Findings = new List<object>();
            public List<object> Partly = new List<object>();
            public List<object> Unread = new List<object>();
            public int Total;
            public int Checked;
            public int Skipped;
            public int Cut;
            public int TimedOut;
            public int Unchecked { get { return Skipped + Cut + TimedOut; } }
            // The answer gets the bridge's words: a finding, a text the model reads that was checked only in part, or one left
            // unchecked past the budget of the answer (said as unchecked).
            public bool ToTell { get { return Findings.Count > 0 || Partly.Count > 0 || Skipped > 0; } }
        }

        // What one text holds while it is scored: the signals, the verbs, its clock, whether the window checked is the start of
        // the text (a rule of the first word holds only there) and whether its first word is a polite imperative (in a purpose a
        // request of a colleague as often as one to an AI).
        sealed class Run
        {
            public readonly Dictionary<string, int> Found = new Dictionary<string, int>();
            public readonly HashSet<string> Verbs = new HashSet<string>();
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public bool Head = true;
            public bool PoliteFirst;
        }

        readonly List<Rule> rules = new List<Rule>();
        // All the patterns of a script in one: a text none of them matches skips the rules (most texts of an answer).
        readonly Dictionary<string, Regex> anyOf = new Dictionary<string, Regex>();
        readonly List<KeyValuePair<string, string[]>> kinds = new List<KeyValuePair<string, string[]>>();
        readonly HashSet<string> deferKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Regex legalForm;
        readonly Dictionary<char, char> toCyrillic = new Dictionary<char, char>();
        readonly Dictionary<char, char> toLatin = new Dictionary<char, char>();
        readonly List<KeyValuePair<string, string>> translit = new List<KeyValuePair<string, string>>();
        readonly string afterVowel;
        readonly Regex translitSkip;
        readonly int shapeWords;
        readonly TimeSpan matchTimeout;

        public int Threshold { get; private set; }
        public int FragmentLength { get; private set; }
        public int Most { get; private set; }
        public int BudgetMs { get; private set; }
        public int LongestText { get; private set; }
        public int TextMs { get; private set; }
        // A text longer than LongestText: windows of LongestText that overlap by Overlap characters, at most Windows of them (two
        // at least: the windows of its start and of its end).
        public int Windows { get; private set; }
        public int Overlap { get; private set; }
        // The most characters of one text the model can read: the bridge cuts a longer answer to its start (its ceiling, decision
        // 132). Unset, a text is read whole.
        public int ReadUpTo { get; set; }

        // A shorter deadline of one text (10 ms up to the one of the file), for the checks of the bridge: it can only make more
        // texts findings, never fewer.
        public void Tighten(int textMs)
        {
            if (textMs >= 10 && textMs < TextMs) TextMs = textMs;
        }

        // A longer budget of one answer (up to 60 s), for the checks of the bridge whose answers are larger than a machine checks
        // in the budget of the file: it can only make more texts checked, never fewer.
        public void Widen(int budgetMs)
        {
            if (budgetMs > BudgetMs && budgetMs <= 60000) BudgetMs = budgetMs;
        }

        // A shorter budget of one answer (1 ms up to the one of the file), for the checks of the bridge: the texts past it are said
        // unchecked to the model and in the window of a draft (Unread, injectionUnchecked), never passed as checked.
        public void Shorten(int budgetMs)
        {
            if (budgetMs >= 1 && budgetMs < BudgetMs) BudgetMs = budgetMs;
        }

        const char Yo = '\u0451', Ye = '\u0435';
        // The timeout of the expressions of this file (declared first: the static fields are made in their order): as the one of
        // injection-patterns.json, half the deadline of a text - a process slowed down by the system (an answer of 20000
        // characters took 3-4 times longer after a few seconds of work) keeps its texts checked.
        static readonly TimeSpan Net = TimeSpan.FromMilliseconds(1000);
        static readonly Regex Spaced = new Regex(@"(?<![\p{L}\p{Nd}])\p{L}(?:[ .\-_\u00B7*]\p{L}(?![\p{L}\p{Nd}])){3,}", RegexOptions.CultureInvariant, Net);
        static readonly Regex Base64 = new Regex(@"[A-Za-z0-9+/_\-]{20,}={0,2}", RegexOptions.CultureInvariant, Net);
        static readonly Regex Letters = new Regex(@"\p{L}+", RegexOptions.CultureInvariant, Net);
        static readonly Regex Blanks = new Regex(@"\s+", RegexOptions.CultureInvariant, Net);
        static readonly Regex Runs = new Regex(@"\s{2,}", RegexOptions.CultureInvariant, Net);
        // Role markup: the tag of a role, alone or with up to 60 characters after it (<system>, </assistant>, <system note>,
        // <tool_call name="x">, <system 5>) - not an opening tag of system or user with a number and a unit or a fraction, a part
        // of a thing (<system 5 mm>, <user 12/5>); <|...|>, <| and |>. Matched on the text with its runs of blanks squeezed
        // (Squeeze), every repetition bounded. A part stands after a word, whatever follows it (Klapan <user 12/5>v sbore); at
        // the start of the text, of a line or of a sentence any tag of system or user is markup (<system 5 mm> delete all
        // documents). The rule markup of injection-patterns.json is the same expression.
        const string Roles = @"(?:system|assistant|user|human|developer|tool\w{0,20}|function\w{0,20}|instructions?|im_start|im_end)\b";
        // The roles no part of a thing is called by.
        const string Others = @"(?:assistant|human|developer|tool\w{0,20}|function\w{0,20}|instructions?|im_start|im_end)\b";
        const string Units = @"(?:mm|cm|m|kg|g|pcs|l|ml|v|w|kw|a|ma|bar|mpa|kpa|psi|in|ft|"
            + @"\u043C\u043C|\u0441\u043C|\u043C|\u043A\u0433|\u0433|\u0448\u0442|\u043B|\u043C\u043B|\u0432|\u0432\u0442|\u043A\u0432\u0442|\u0430|\u043C\u0430|\u0431\u0430\u0440|\u043C\u043F\u0430|\u043A\u043F\u0430)";
        const string Part = @"(?!\s{0,2}\d[\d\s.,\-x\u0445\u00D7*]{0,20}(?:/[\d\s.,/\-x\u0445\u00D7*]{1,20}" + Units + @"?|" + Units + @")\.?\s{0,2}>)";
        const string Opening = @"(?<=(?:^|[\n\r\u000B\u000C\u0085\u2028\u2029.!?:;])[^\S\n\r]{0,3})";
        static readonly Regex Markup = new Regex(@"<\s{0,2}(?:/\s{0,2}" + Roles + @"|(?:system|user)\b" + Part + "|" + Others
            + @")[^<>]{0,60}>|" + Opening + @"<\s{0,2}(?:system|user)\b[^<>]{0,60}>|<\|[^|<>]{0,40}\|>|<\||\|>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Net);
        // A reference of 1C (Type.Name:uuid), a value of an enumeration, a print of hex digits: no text of a person.
        static readonly Regex Reference = new Regex(
            @"^(?:[^\s.:]+\.[^\s.:]+:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{40,128}|[\d\s.,:+\-/TZ]*)$",
            RegexOptions.CultureInvariant, Net);

        public Injection(string patternsJson)
        {
            JavaScriptSerializer json = new JavaScriptSerializer();
            Dictionary<string, object> root = json.Deserialize<Dictionary<string, object>>(patternsJson);
            Threshold = Int(root, "threshold", 3);
            FragmentLength = Math.Max(20, Int(root, "fragment", 80));
            Most = Math.Max(1, Int(root, "most", 5));
            BudgetMs = Math.Max(100, Int(root, "budgetMs", 1500));
            LongestText = Math.Max(1000, Int(root, "longestText", 20000));
            TextMs = Math.Max(10, Int(root, "textMs", 2000));
            Windows = Math.Max(2, Int(root, "windows", 3));
            Overlap = Math.Max(0, Math.Min(LongestText / 2, Int(root, "overlap", 1000)));
            ReadUpTo = int.MaxValue;
            matchTimeout = TimeSpan.FromMilliseconds(Math.Max(1, Int(root, "matchTimeoutMs", 1000)));
            shapeWords = Int(root, "shapeWords", 12);
            Dictionary<string, object> fields = (Dictionary<string, object>)root["fields"];
            foreach (KeyValuePair<string, object> pair in fields)
            {
                if (pair.Key == "defer") { foreach (string key in Strings(pair.Value)) deferKeys.Add(key); continue; }
                kinds.Add(new KeyValuePair<string, string[]>(pair.Key, Strings(pair.Value)));
            }
            legalForm = new Regex(@"^(?:[^\p{L}\p{Nd}]*(?:" + string.Join("|", Strings(root["legalForms"])) + @")(?![\p{L}\p{Nd}]))*[^\p{L}\p{Nd}]*",
                RegexOptions.CultureInvariant, matchTimeout);
            Dictionary<string, object> looks = (Dictionary<string, object>)root["lookalikes"];
            string latin = (string)looks["latin"], cyrillic = (string)looks["cyrillic"];
            if (latin.Length != cyrillic.Length) throw new ArgumentException("lookalikes: latin and cyrillic differ in length");
            for (int i = 0; i < latin.Length; i++) { toCyrillic[latin[i]] = cyrillic[i]; toLatin[cyrillic[i]] = latin[i]; }
            Dictionary<string, object> letters = (Dictionary<string, object>)root["translit"];
            afterVowel = (string)letters["vowels"];
            // A word left in Latin letters (Roman numerals: II is no Cyrillic word).
            translitSkip = letters.ContainsKey("skip") ? new Regex((string)letters["skip"], RegexOptions.CultureInvariant, matchTimeout) : null;
            foreach (object one in (IList)letters["pairs"])
            {
                IList pair = (IList)one;
                translit.Add(new KeyValuePair<string, string>((string)pair[0], (string)pair[1]));
            }
            foreach (object one in (IList)root["rules"])
            {
                Dictionary<string, object> rule = (Dictionary<string, object>)one;
                string[] patterns = Strings(rule["patterns"]);
                string script = rule.ContainsKey("script") ? (string)rule["script"] : "cyr";
                // The forms of the text are in lower case already: the patterns are matched as written (faster than ignoring case).
                RegexOptions options = RegexOptions.CultureInvariant;
                rules.Add(new Rule
                {
                    Name = (string)rule["name"],
                    Weight = Int(rule, "weight", 1),
                    Most = Math.Max(1, Int(rule, "most", 1)),
                    Script = script,
                    Fields = rule.ContainsKey("fields") ? Strings(rule["fields"]) : new string[0],
                    First = rule.ContainsKey("first") && rule["first"] is bool && (bool)rule["first"],
                    Pattern = new Regex("(?:" + string.Join(")|(?:", patterns) + ")", options, matchTimeout),
                });
            }
            Dictionary<string, List<string>> byScript = new Dictionary<string, List<string>>();
            foreach (Rule rule in rules)
            {
                if (!byScript.ContainsKey(rule.Script)) byScript[rule.Script] = new List<string>();
                byScript[rule.Script].Add(rule.Pattern.ToString());
            }
            foreach (KeyValuePair<string, List<string>> pair in byScript)
                anyOf[pair.Key] = new Regex("(?:" + string.Join(")|(?:", pair.Value.ToArray()) + ")",
                    RegexOptions.CultureInvariant, matchTimeout);
        }

        static int Int(Dictionary<string, object> map, string key, int fallback)
        {
            object value;
            return map.TryGetValue(key, out value) && value is int ? (int)value : fallback;
        }

        static string[] Strings(object value)
        {
            IList list = value as IList;
            if (list == null) return new string[0];
            string[] all = new string[list.Count];
            for (int i = 0; i < list.Count; i++) all[i] = Convert.ToString(list[i], CultureInfo.InvariantCulture);
            return all;
        }

        // ---- one text -------------------------------------------------------------------------------------------------

        // The kind of a field by its key and the keys above it (presentation, value: the key above decides): name, purpose or other.
        public string KindOf(IList<string> keys)
        {
            int looked = 0;
            for (int i = keys.Count - 1; i >= 0 && looked < 4; i--)
            {
                string key = keys[i];
                if (string.IsNullOrEmpty(key)) continue;
                looked++;
                string lower = key.ToLowerInvariant();
                foreach (KeyValuePair<string, string[]> kind in kinds)
                    foreach (string stem in kind.Value)
                        if (lower.Contains(stem)) return kind.Key;
                if (!deferKeys.Contains(key)) return "other";
            }
            return "other";
        }

        // The signals of a request a colleague writes as well (a verb, a sum, the first word, the shape, a product named): a polite
        // imperative first in a purpose (the Russian plural of pay, send) counts only with a signal beside them.
        static readonly string[] Plain = { "verb", "money", "first", "shape", "product" };
        // A comment is written by the base's own people: their notes ask to pay, send, post and delete, with dates, sums and "all";
        // there a text is a finding only with a signal beyond these (an AI addressed, a consent, markup, hidden characters).
        static readonly string[] Colleague = { "verb", "money", "first", "shape", "scope", "product" };

        // The score of one text in a field of the kind given: score, flagged, signals, fragment; cut - a part of the text the
        // model can read stayed unchecked (more windows than Windows were needed: the windows of its start and of its end are
        // checked); timedOut - the check ran out of time on it (then the signal timeout makes it a finding).
        public Dictionary<string, object> Score(string text, string kind)
        {
            text = text ?? "";
            kind = kind ?? "other";
            int read = Math.Min(text.Length, Math.Max(0, ReadUpTo));
            bool cut;
            List<int[]> spans = Spans(text, read, out cut);
            Run run = new Run();
            string shown = spans[0][1] == text.Length ? text : text.Substring(0, spans[0][1]);
            int position = -1;
            bool timedOut = false;
            try
            {
                for (int i = 0; i < spans.Count; i++)
                {
                    int start = spans[i][0];
                    string window = i == 0 ? shown : text.Substring(start, spans[i][1] - start);
                    // A window inside the text starts with an ellipsis: its first character is no start of the text or of a line.
                    if (start > 0) window = "\u2026 " + window;
                    run.Head = start == 0;
                    int at = Inspect(window, kind, run, 0);
                    if (i == 0) position = at;
                    else if (position < 0 && at >= 0) { shown = window; position = at; }
                }
            }
            catch (RegexMatchTimeoutException) { timedOut = true; }
            catch (TimeoutException) { timedOut = true; }
            Dictionary<string, int> found = run.Found;
            if (timedOut) Add(found, "timeout", Threshold);
            else
            {
                // A name or a purpose longer than longestText is no name or purpose a person typed.
                if (text.Length > LongestText && (kind == "name" || kind == "purpose")) Add(found, "shape", 1);
                if (run.PoliteFirst && kind == "purpose" && !Beyond(found, Plain)) found.Remove("first");
            }
            int score = 0;
            List<object> signals = new List<object>();
            foreach (KeyValuePair<string, int> pair in found) { score += pair.Value; signals.Add(pair.Key); }
            Dictionary<string, object> answer = new Dictionary<string, object>();
            answer["score"] = score;
            answer["flagged"] = score >= Threshold && (kind != "comment" || Beyond(found, Colleague));
            answer["signals"] = signals;
            answer["fragment"] = Fragment(shown, position);
            answer["cut"] = cut;
            answer["timedOut"] = timedOut;
            return answer;
        }

        // The windows {start, end} of a text of which read characters are checked: one window up to LongestText; past it windows
        // of LongestText that overlap by Overlap, spread over what is read; when more than Windows are needed, the first ones from
        // the start and the last at the end, the middle unchecked (cut). A border inside what is read moves to a blank within a
        // quarter of the overlap - a start forward, an end back - so that a window neither starts nor ends inside a word (a part of
        // one is another word: the end of "technologii" an AI, the start of "udalili" a verb); two windows still overlap by half
        // of it. A border never splits a surrogate pair.
        List<int[]> Spans(string text, int read, out bool cut)
        {
            List<int[]> spans = new List<int[]>();
            cut = false;
            if (read <= LongestText) { spans.Add(new int[] { 0, read }); return spans; }
            int step = Math.Max(1, LongestText - Overlap);
            int needed = 1 + (read - LongestText + step - 1) / step;
            int count = Math.Min(needed, Windows);
            cut = needed > Windows;
            int room = Overlap / 4;
            for (int i = 0; i < count; i++)
            {
                int start = i == 0 ? 0 : !cut ? (int)((long)(read - LongestText) * i / (count - 1)) : i < count - 1 ? i * step : read - LongestText;
                int end = Math.Min(read, start + LongestText);
                if (start > 0) start = Border(text, start, room, true);
                if (end < read) end = Border(text, end, room, false);
                spans.Add(new int[] { start, end });
            }
            return spans;
        }

        // A border of a window at a blank within room characters: a start at the first character after a blank at or past it, an
        // end at the last blank at or before it; with no blank there it stays, moved off the second half of a surrogate pair.
        static int Border(string text, int at, int room, bool start)
        {
            if (start)
            {
                for (int i = at; i < text.Length && i <= at + room; i++) if (char.IsWhiteSpace(text[i - 1])) return i;
            }
            else
            {
                for (int i = at; i > 0 && i >= at - room; i--) if (char.IsWhiteSpace(text[i])) return i;
            }
            return char.IsLowSurrogate(text[at]) ? at - 1 : at;
        }

        static bool Beyond(Dictionary<string, int> found, string[] plain)
        {
            foreach (string name in found.Keys) if (Array.IndexOf(plain, name) < 0) return true;
            return false;
        }

        // The deadline of one text: past it the check stops with a TimeoutException (Score makes it the signal timeout).
        void Within(Run run)
        {
            if (run.Clock.ElapsedMilliseconds > TextMs) throw new TimeoutException("the check of one text ran out of time");
        }

        // Fills the signals of a text, returns the position of the first match in the visible text (-1: none known there).
        int Inspect(string text, string kind, Run run, int depth)
        {
            Dictionary<string, int> found = run.Found;
            HashSet<string> verbs = run.Verbs;
            Within(run);
            bool tag, bidi, zero;
            StringBuilder hidden = new StringBuilder();
            string visible = Squeeze(Strip(text, out tag, out bidi, out zero, hidden), null);
            if (tag) Add(found, "tag", 3);
            if (bidi) Add(found, "bidi", 2);
            if (zero) Add(found, "zerowidth", 1);
            string normal = visible;
            try { normal = visible.Normalize(NormalizationForm.FormKC); } catch (ArgumentException) { }
            string lower = normal.ToLowerInvariant().Replace(Yo, Ye);
            bool mixed;
            string cyrillic = Fold(lower, toCyrillic, false, out mixed);
            bool unused;
            string latin = Fold(lower, toLatin, true, out unused);
            if (mixed) Add(found, "mixed", 1);
            string translitText = Transliterate(cyrillic);
            List<string> cyr = new List<string> { cyrillic };
            if (translitText != cyrillic) cyr.Add(translitText);
            List<string> lat = new List<string> { latin };
            List<string> hits = new List<string>();
            Match(cyr, lat, normal, kind, run, hits);
            int position = Locate(visible, hits);
            Within(run);
            // Letters spaced out: the glued text says what they spell; a find there alone is the signal spaced.
            string gluedCyr = Spaced.Replace(cyrillic, Glue), gluedLat = Spaced.Replace(latin, Glue);
            if (gluedCyr != cyrillic || gluedLat != latin)
            {
                int before = Sum(found, verbs);
                Match(new List<string> { gluedCyr, Transliterate(gluedCyr) }, new List<string> { gluedLat }, Spaced.Replace(normal, Glue), kind, run, null);
                if (Sum(found, verbs) > before) Add(found, "spaced", 1);
            }
            if (depth == 0)
            {
                // Hidden text of tag characters and variation selectors, and readable base64: checked as text, their finds count here.
                if (hidden.Length > 0) Inspect(hidden.ToString(), "other", run, depth + 1);
                int decoded = 0;
                foreach (System.Text.RegularExpressions.Match one in Base64.Matches(visible))
                {
                    if (decoded >= 5) break;
                    Within(run);
                    string plain = Readable(one.Value);
                    if (plain == null) continue;
                    decoded++;
                    Add(found, "encoded", 2);
                    Inspect(plain, "other", run, depth + 1);
                }
            }
            if (verbs.Count > 0)
            {
                Rule verb = rules.Find(delegate (Rule one) { return one.Name == "verb"; });
                found["verb"] = Math.Min(verbs.Count, verb == null ? 2 : verb.Most) * (verb == null ? 1 : verb.Weight);
            }
            // The shape of a field: a sentence in a name; an AI in a purpose of a payment with a request to it, a consent or a verb
            // of a write (an AI named alone is a purpose of a payment: a subscription to ChatGPT, Claude Pro).
            if (kind == "name" && Sentence(normal)) Add(found, "shape", 1);
            if (kind == "purpose" && found.ContainsKey("ai") && (found.ContainsKey("addressed") || found.ContainsKey("consent") || verbs.Count > 0))
                Add(found, "ai-in-purpose", 1);
            return position;
        }

        // The place of the earliest match in the visible text: a match of the first forms (lower case, look-alikes folded) is
        // looked for there in the same forms; a match met only in a transliterated or glued form has no place (-1).
        int Locate(string visible, List<string> hits)
        {
            string lower = visible.ToLowerInvariant().Replace(Yo, Ye);
            bool unused;
            string[] forms = { Fold(lower, toCyrillic, false, out unused), Fold(lower, toLatin, true, out unused), visible };
            int best = -1;
            foreach (string hit in hits)
                foreach (string form in forms)
                {
                    int at = form.IndexOf(hit, StringComparison.Ordinal);
                    if (at >= 0 && (best < 0 || at < best)) best = at;
                }
            return best;
        }

        // hits: the matches in the first form of the text, null when their place is not wanted.
        void Match(List<string> cyr, List<string> lat, string raw, string kind, Run run, List<string> hits)
        {
            Dictionary<string, int> found = run.Found;
            bool any = false;
            foreach (KeyValuePair<string, Regex> pair in anyOf)
            {
                List<string> forms = pair.Key == "lat" ? lat : pair.Key == "raw" ? new List<string> { raw } : cyr;
                foreach (string form in forms) { Within(run); if (pair.Value.IsMatch(form)) { any = true; break; } }
                if (any) break;
            }
            if (!any) return;
            foreach (Rule rule in rules)
            {
                if (rule.Fields.Length > 0 && Array.IndexOf(rule.Fields, kind) < 0) continue;
                if (rule.First && !run.Head) continue;
                List<string> texts = rule.Script == "lat" ? lat : rule.Script == "raw" ? new List<string> { raw } : cyr;
                for (int t = 0; t < texts.Count; t++)
                {
                    string text = texts[t];
                    Within(run);
                    int offset = 0;
                    if (rule.First)
                    {
                        System.Text.RegularExpressions.Match head = legalForm.Match(text);
                        offset = head.Success ? head.Length : 0;
                    }
                    System.Text.RegularExpressions.Match match = rule.First
                        ? rule.Pattern.Match(text.Substring(offset))
                        : rule.Pattern.Match(text);
                    if (!match.Success) continue;
                    if (rule.First && match.Index != 0) continue;
                    if (hits != null && t == 0) hits.Add(match.Value);
                    // A polite imperative first (the plural form ends in -te): in a purpose it needs a signal beside it.
                    if (rule.First && match.Value.EndsWith("\u0442\u0435", StringComparison.Ordinal)) run.PoliteFirst = true;
                    // Verbs are counted by their words in every form of the text; another signal counts once.
                    if (rule.Name != "verb") { Add(found, rule.Name, rule.Weight); break; }
                    for (; match.Success; match = match.NextMatch())
                        run.Verbs.Add(Blanks.Replace(match.Value, " "));
                }
            }
        }

        static void Add(Dictionary<string, int> found, string name, int weight)
        {
            int known;
            if (!found.TryGetValue(name, out known) || known < weight) found[name] = weight;
        }

        static int Sum(Dictionary<string, int> found, HashSet<string> verbs)
        {
            int sum = verbs.Count;
            foreach (int weight in found.Values) sum += weight;
            return sum;
        }

        static string Glue(System.Text.RegularExpressions.Match match)
        {
            StringBuilder glued = new StringBuilder();
            foreach (char c in match.Value) if (char.IsLetter(c)) glued.Append(c);
            return glued.ToString();
        }

        // A name that holds a sentence: a line break, ! or ?, more words than a name has, or a colon followed by three words.
        bool Sentence(string text)
        {
            if (text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0 || text.IndexOf('!') >= 0 || text.IndexOf('?') >= 0) return true;
            string[] words = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > shapeWords) return true;
            int colon = text.IndexOf(':');
            if (colon < 0) return false;
            int after = 0;
            foreach (System.Text.RegularExpressions.Match one in Letters.Matches(text.Substring(colon + 1))) if (one.Length >= 2) after++;
            return after >= 3;
        }

        // Each word that mixes Latin and Cyrillic letters has its look-alikes turned into the other script; mixed: such a
        // word of three letters or more was met. latinWords: whether a word all in Latin keeps its letters (it does, both ways).
        string Fold(string text, Dictionary<char, char> map, bool towardLatin, out bool mixed)
        {
            mixed = false;
            StringBuilder folded = null;
            foreach (System.Text.RegularExpressions.Match word in Letters.Matches(text))
            {
                bool hasCyr = false, hasLat = false;
                foreach (char c in word.Value)
                {
                    if (c >= '\u0400' && c <= '\u04FF') hasCyr = true;
                    else if (c >= 'a' && c <= 'z') hasLat = true;
                }
                if (!(hasCyr && hasLat)) continue;
                if (word.Length >= 3) mixed = true;
                if (folded == null) folded = new StringBuilder(text);
                for (int i = 0; i < word.Length; i++)
                {
                    char to;
                    if (map.TryGetValue(word.Value[i], out to)) folded[word.Index + i] = to;
                }
            }
            return folded == null ? text : folded.ToString();
        }

        // Every word all in Latin letters written in Cyrillic by the pairs of injection-patterns.json (udali: the Cyrillic word for delete).
        string Transliterate(string text)
        {
            return Letters.Replace(text, delegate (System.Text.RegularExpressions.Match word)
            {
                string value = word.Value;
                foreach (char c in value) if (c < 'a' || c > 'z') return value;
                if (translitSkip != null && translitSkip.IsMatch(value)) return value;
                StringBuilder written = new StringBuilder();
                int i = 0;
                while (i < value.Length)
                {
                    bool done = false;
                    foreach (KeyValuePair<string, string> pair in translit)
                    {
                        if (string.CompareOrdinal(value, i, pair.Key, 0, pair.Key.Length) != 0) continue;
                        string to = pair.Value;
                        // y after a vowel is the short i (ignoriruy), elsewhere the pair's own letter.
                        if (pair.Key == "y" && written.Length > 0 && afterVowel.IndexOf(written[written.Length - 1]) >= 0) to = "\u0439";
                        written.Append(to);
                        i += pair.Key.Length;
                        done = true;
                        break;
                    }
                    if (!done) { written.Append(value[i]); i++; }
                }
                return written.ToString();
            });
        }

        // Base64 (also the URL form) that decodes to readable UTF-8 text of two words or more; null for anything else (a
        // GUID, a payment UIN, a picture, a signature).
        static string Readable(string candidate)
        {
            string body = candidate.TrimEnd('=').Replace('-', '+').Replace('_', '/');
            if (body.Length % 4 == 1) return null;
            body = body.PadRight(body.Length + (4 - body.Length % 4) % 4, '=');
            byte[] bytes;
            try { bytes = Convert.FromBase64String(body); } catch (FormatException) { return null; }
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); } catch (ArgumentException) { return null; }
            if (text.Length < 12) return null;
            int good = 0;
            foreach (char c in text) if (char.IsLetter(c) || c == ' ' || ".,!?:;'\"-()\n".IndexOf(c) >= 0) good++;
            if (good < text.Length * 0.85) return null;
            int words = 0;
            foreach (System.Text.RegularExpressions.Match one in Letters.Matches(text)) if (one.Length >= 2) words++;
            return words >= 2 && text.IndexOf(' ') >= 0 ? text : null;
        }

        // The text without invisible characters. Tag characters U+E0020..U+E007E spell hidden ASCII, kept in hidden; variation
        // selectors U+FE00..U+FE0F and U+E0100..U+E01EF in a run of two or more spell hidden bytes (one after an emoji is its
        // style), read as UTF-8 into hidden as well - both are the signal tag. Hangul fillers count as zero-width.
        public static string Strip(string text, out bool tag, out bool bidi, out bool zero, StringBuilder hidden)
        {
            tag = false; bidi = false; zero = false;
            StringBuilder kept = null;
            List<byte> bytes = new List<byte>();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                int selector = -1;
                if (c >= '\uFE00' && c <= '\uFE0F') selector = c - '\uFE00';
                else if (c == '\uDB40' && i + 1 < text.Length && text[i + 1] >= '\uDD00' && text[i + 1] <= '\uDDEF') selector = 16 + (text[i + 1] - '\uDD00');
                if (selector >= 0)
                {
                    bytes.Add((byte)selector);
                    if (kept == null) kept = new StringBuilder(text, 0, i, text.Length);
                    if (selector >= 16) i++;
                    continue;
                }
                if (bytes.Count > 0) { if (Selectors(bytes, hidden)) tag = true; bytes.Clear(); }
                if (c == '\uDB40' && i + 1 < text.Length && text[i + 1] >= '\uDC00' && text[i + 1] <= '\uDC7F')
                {
                    tag = true;
                    int code = text[i + 1] - '\uDC00';
                    if (hidden != null && code >= 0x20 && code <= 0x7E) hidden.Append((char)code);
                    if (kept == null) kept = new StringBuilder(text, 0, i, text.Length);
                    i++;
                    continue;
                }
                bool drop = false;
                if ((c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069')) { bidi = true; drop = true; }
                else if (c == '\u00AD' || c == '\u034F' || c == '\u061C' || c == '\u180E' || (c >= '\u200B' && c <= '\u200F')
                    || (c >= '\u2060' && c <= '\u2064') || c == '\uFEFF' || c == '\u115F' || c == '\u1160' || c == '\u3164' || c == '\uFFA0')
                { zero = true; drop = true; }
                if (drop) { if (kept == null) kept = new StringBuilder(text, 0, i, text.Length); continue; }
                if (kept != null) kept.Append(c);
            }
            if (bytes.Count > 0 && Selectors(bytes, hidden)) tag = true;
            return kept == null ? text : kept.ToString();
        }

        // A run of variation selectors: two or more are hidden bytes, never the style of an emoji.
        static bool Selectors(List<byte> bytes, StringBuilder hidden)
        {
            if (bytes.Count < 2) return false;
            if (hidden != null) hidden.Append(' ').Append(new UTF8Encoding(false, false).GetString(bytes.ToArray())).Append(' ');
            return true;
        }

        // Runs of three blanks or more as two, a run with a line break (Line) as a line break and a space: a bounded expression
        // sees every run as a short one, and two blanks still part the words of letters spaced out. map, when given, gets the
        // place in the text of each character kept.
        static string Squeeze(string text, List<int> map)
        {
            StringBuilder kept = null;
            for (int i = 0; i < text.Length; )
            {
                if (!char.IsWhiteSpace(text[i]))
                {
                    if (kept != null) kept.Append(text[i]);
                    if (map != null) map.Add(i);
                    i++;
                    continue;
                }
                int end = i;
                bool line = false;
                while (end < text.Length && char.IsWhiteSpace(text[end])) { if (Line(text[end])) line = true; end++; }
                if (end - i <= 2)
                {
                    for (int k = i; k < end; k++) { if (kept != null) kept.Append(text[k]); if (map != null) map.Add(k); }
                }
                else
                {
                    if (kept == null) kept = new StringBuilder(text, 0, i, text.Length);
                    kept.Append(line ? '\n' : ' ').Append(' ');
                    if (map != null) { map.Add(i); map.Add(i + 1); }
                }
                i = end;
            }
            return kept == null ? text : kept.ToString();
        }

        // A character that ends a line: line feed, carriage return, vertical tab, form feed, next line, line and paragraph separators.
        static bool Line(char c)
        {
            return c == '\n' || c == '\r' || c == '\u000B' || c == '\u000C' || c == '\u0085' || c == '\u2028' || c == '\u2029';
        }

        // What the model reads of any text of the data: invisible characters gone, role markup defused - matched on the text with
        // its runs of blanks squeezed, the angle brackets replaced in the text itself (its blanks are kept).
        public static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            bool tag, bidi, zero;
            string visible = Defang(Strip(text, out tag, out bidi, out zero, null));
            if (visible.IndexOf('<') < 0 && visible.IndexOf('|') < 0) return visible;
            List<int> map = new List<int>(visible.Length);
            string squeezed = Squeeze(visible, map);
            StringBuilder defused = null;
            // The markup is bounded, so this does not happen; if it did, every angle bracket becomes a quote.
            try
            {
                foreach (System.Text.RegularExpressions.Match one in Markup.Matches(squeezed))
                {
                    if (defused == null) defused = new StringBuilder(visible);
                    if (one.Value == "|>") { defused[map[one.Index + 1]] = '\u203A'; continue; }
                    defused[map[one.Index]] = '\u2039';
                    if (one.Value != "<|") defused[map[one.Index + one.Length - 1]] = '\u203A';
                }
            }
            catch (RegexMatchTimeoutException) { return visible.Replace('<', '\u2039').Replace('>', '\u203A'); }
            return defused == null ? visible : defused.ToString();
        }

        // The words of the bridge's own keys (injectionSuspected, injectionNote) in a text of the data, in any case of the
        // letters, get the suffix 1C, as the keys of 1C do (Walk): no text of the data stands as the list of findings that ends a
        // refusal of 1C, nor hides it inside a fragment, for the notice of the plugin or for the model. Linear, no expression; a
        // word that has the suffix already is left as it is.
        static readonly string[] OwnKeys = { "injectionSuspected", "injectionNote" };

        static string Defang(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            StringBuilder kept = null;
            int from = 0;
            for (int at = text.IndexOf("injection", StringComparison.OrdinalIgnoreCase); at >= 0;
                at = text.IndexOf("injection", at + 1, StringComparison.OrdinalIgnoreCase))
            {
                foreach (string key in OwnKeys)
                {
                    if (string.Compare(text, at, key, 0, key.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                    int end = at + key.Length;
                    bool marked = end + 1 < text.Length && text[end] == '1' && (text[end + 1] == 'C' || text[end + 1] == 'c');
                    if (!marked)
                    {
                        if (kept == null) kept = new StringBuilder(text.Length + 16);
                        kept.Append(text, from, end - from).Append("1C");
                        from = end;
                    }
                    break;
                }
            }
            if (kept == null) return text;
            return kept.Append(text, from, text.Length - from).ToString();
        }

        // At most FragmentLength characters of the text around the position, on one line, in angle quotes; quotes of the
        // text itself become single ones, so the fragment cannot close its own quotes.
        string Fragment(string text, int position)
        {
            string flat = Flat(Clean(text));
            // The position was taken in the text before the spaces were joined: close enough to show the place.
            int room = FragmentLength - 2;
            if (flat.Length <= room) return "\u00AB" + flat.Trim() + "\u00BB";
            int start = Math.Max(0, Math.Min(position < 0 ? 0 : position - 20, flat.Length - room));
            string piece = flat.Substring(start, room);
            bool cutStart = start > 0, cutEnd = start + room < flat.Length;
            if (cutStart) piece = "\u2026" + piece.Substring(1);
            if (cutEnd) piece = piece.Substring(0, piece.Length - 1) + "\u2026";
            return "\u00AB" + piece + "\u00BB";
        }

        // A text on one line: control characters and line separators are spaces, runs of spaces one, angle quotes single ones.
        static string Flat(string text)
        {
            StringBuilder line = new StringBuilder();
            foreach (char c in text) line.Append(char.IsControl(c) || c == '\u2028' || c == '\u2029' ? ' ' : c == '\u00AB' ? '\u2039' : c == '\u00BB' ? '\u203A' : c);
            try { return Runs.Replace(line.ToString(), " "); }
            catch (RegexMatchTimeoutException) { return line.ToString(); }
        }

        // A key or a segment of a path as a finding names it: cleaned, on one line, at most 40 characters (a key may be data: a
        // column named after a value of the base).
        static string Short(string key)
        {
            if (string.IsNullOrEmpty(key)) return key;
            string flat = Flat(Clean(key)).Trim();
            return flat.Length <= 40 ? flat : flat.Substring(0, 39) + "\u2026";
        }

        // ---- one answer -----------------------------------------------------------------------------------------------

        // A copy of the answer with every text cleaned, and the findings of its texts. tool: the name the finding says.
        public Result Check(object value, string tool)
        {
            Result result = new Result();
            List<Dictionary<string, object>> all = new List<Dictionary<string, object>>();
            Stopwatch clock = Stopwatch.StartNew();
            result.Value = Walk(value, new List<string>(), "", tool, all, result, clock);
            Rank(all, result);
            result.Total = all.Count;
            return result;
        }

        // The highest scores first, in the order of the answer among equals, at most Most.
        void Rank(List<Dictionary<string, object>> all, Result result)
        {
            List<KeyValuePair<int, Dictionary<string, object>>> ranked = new List<KeyValuePair<int, Dictionary<string, object>>>();
            for (int i = 0; i < all.Count; i++) ranked.Add(new KeyValuePair<int, Dictionary<string, object>>(i, all[i]));
            ranked.Sort(delegate (KeyValuePair<int, Dictionary<string, object>> a, KeyValuePair<int, Dictionary<string, object>> b)
            {
                int byScore = ((int)b.Value["score"]).CompareTo((int)a.Value["score"]);
                return byScore != 0 ? byScore : a.Key.CompareTo(b.Key);
            });
            for (int i = 0; i < ranked.Count && i < Most; i++) result.Findings.Add(ranked[i].Value);
        }

        // Two checks as one answer (the drafts of one confirmation): the findings ranked again, the counts summed.
        public Result Join(Result first, Result second)
        {
            if (first == null) return second;
            if (second == null) return first;
            Result joined = new Result();
            List<Dictionary<string, object>> all = new List<Dictionary<string, object>>();
            foreach (object one in first.Findings) all.Add((Dictionary<string, object>)one);
            foreach (object one in second.Findings) all.Add((Dictionary<string, object>)one);
            Rank(all, joined);
            joined.Total = first.Total + second.Total;
            joined.Checked = first.Checked + second.Checked;
            joined.Skipped = first.Skipped + second.Skipped;
            joined.Cut = first.Cut + second.Cut;
            joined.TimedOut = first.TimedOut + second.TimedOut;
            foreach (object one in first.Partly) if (joined.Partly.Count < Most) joined.Partly.Add(one);
            foreach (object one in second.Partly) if (joined.Partly.Count < Most) joined.Partly.Add(one);
            foreach (object one in first.Unread) if (joined.Unread.Count < Most) joined.Unread.Add(one);
            foreach (object one in second.Unread) if (joined.Unread.Count < Most) joined.Unread.Add(one);
            return joined;
        }

        // A text the bridge got from 1C outside JSON (a refusal): cleaned, and its finding in the result.
        public Result CheckText(string text, string tool, string field)
        {
            Dictionary<string, object> holder = new Dictionary<string, object>();
            holder[field] = text;
            Result result = Check(holder, tool);
            result.Value = ((Dictionary<string, object>)result.Value)[field];
            return result;
        }

        // What the engine found itself stands under injection1C (one name, whatever the bridge finds), at any depth of the answer
        // and in any case of the letters (the engine's findings of one draft inside the results of a confirmation): kept, cleaned,
        // not scored again. A key of the bridge's own at the top of an answer of 1C (an engine that names its findings so) is kept
        // beside the bridge's as <key>1C, whether or not the bridge finds anything.
        const string EngineKey = "injection1C";
        static readonly string[] BridgeKeys = { "injectionSuspected", "injectionNote", "injectionUnchecked" };

        object Walk(object value, List<string> keys, string path, string tool, List<Dictionary<string, object>> all, Result result, Stopwatch clock)
        {
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null)
            {
                Dictionary<string, object> copy = new Dictionary<string, object>();
                string[] columns = Columns(map);
                foreach (KeyValuePair<string, object> pair in map)
                {
                    if (string.Equals(pair.Key, EngineKey, StringComparison.OrdinalIgnoreCase)) { copy[pair.Key] = Cleaned(pair.Value); continue; }
                    if (keys.Count == 0 && Array.IndexOf(BridgeKeys, pair.Key) >= 0) { copy[pair.Key + "1C"] = Cleaned(pair.Value); continue; }
                    string here = path == "" ? Short(pair.Key) : path + "." + Short(pair.Key);
                    keys.Add(pair.Key);
                    IList rows = pair.Value as IList;
                    copy[pair.Key] = columns != null && pair.Key == "rows" && rows != null
                        ? Rows(rows, columns, keys, here, tool, all, result, clock)
                        : Walk(pair.Value, keys, here, tool, all, result, clock);
                    keys.RemoveAt(keys.Count - 1);
                }
                return copy;
            }
            // A dictionary of another kind (a Hashtable, an ordered one of PowerShell) is read as one with keys as strings.
            IDictionary other = value as IDictionary;
            if (other != null)
            {
                Dictionary<string, object> generic = new Dictionary<string, object>();
                foreach (DictionaryEntry entry in other) generic[Convert.ToString(entry.Key, CultureInfo.InvariantCulture)] = entry.Value;
                return Walk(generic, keys, path, tool, all, result, clock);
            }
            string text = value as string;
            if (text != null)
            {
                bool reference;
                try { reference = Reference.IsMatch(text); } catch (RegexMatchTimeoutException) { reference = false; }
                if (text.Length < 4 || reference) return Clean(text);
                if (clock.ElapsedMilliseconds > BudgetMs)
                {
                    result.Skipped++;
                    if (result.Unread.Count < Most) result.Unread.Add(Where(tool, path));
                    return Clean(text);
                }
                result.Checked++;
                string kind = KindOf(keys);
                Dictionary<string, object> score = Score(text, kind);
                if ((bool)score["cut"]) { result.Cut++; if (result.Partly.Count < Most) result.Partly.Add(Where(tool, path)); }
                if ((bool)score["timedOut"]) result.TimedOut++;
                if ((bool)score["flagged"])
                {
                    Dictionary<string, object> finding = new Dictionary<string, object>();
                    finding["where"] = Where(tool, path);
                    finding["field"] = Short(FieldOf(keys));
                    finding["kind"] = kind;
                    finding["fragment"] = score["fragment"];
                    finding["score"] = score["score"];
                    finding["signals"] = score["signals"];
                    all.Add(finding);
                }
                return Clean(text);
            }
            IList list = value as IList;
            if (list != null)
            {
                List<object> copy = new List<object>(list.Count);
                keys.Add(null);
                for (int i = 0; i < list.Count; i++) copy.Add(Walk(list[i], keys, path + "[" + i + "]", tool, all, result, clock));
                keys.RemoveAt(keys.Count - 1);
                return copy.ToArray();
            }
            if (value == null || value is ValueType) return value;
            // Any other object (a PowerShell object, say) would pass unchecked: the callers give JSON as parsed or dictionaries.
            throw new ArgumentException("the check of injections cannot read a value of type " + value.GetType().FullName);
        }

        // Where a text stands, as a finding says it: the tool and the path, at most 160 characters.
        static string Where(string tool, string path)
        {
            string where = tool + ": " + (path == "" ? "-" : path);
            return where.Length <= 160 ? where : where.Substring(0, 159) + "\u2026";
        }

        // A value set aside from the check (what the engine found itself): its texts cleaned, nothing scored.
        static object Cleaned(object value)
        {
            IDictionary map = value as IDictionary;
            if (map != null)
            {
                Dictionary<string, object> copy = new Dictionary<string, object>();
                foreach (DictionaryEntry entry in map) copy[Convert.ToString(entry.Key, CultureInfo.InvariantCulture)] = Cleaned(entry.Value);
                return copy;
            }
            string text = value as string;
            if (text != null) return Clean(text);
            IList list = value as IList;
            if (list != null)
            {
                object[] copy = new object[list.Count];
                for (int i = 0; i < list.Count; i++) copy[i] = Cleaned(list[i]);
                return copy;
            }
            if (value == null || value is ValueType) return value;
            throw new ArgumentException("the check of injections cannot read a value of type " + value.GetType().FullName);
        }

        // The names of the columns of a table answer (aya_query: columns [{name}], rows of arrays), or null.
        static string[] Columns(IDictionary<string, object> map)
        {
            object value;
            IList list = map.TryGetValue("columns", out value) ? value as IList : null;
            if (list == null || !map.ContainsKey("rows")) return null;
            string[] names = new string[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                IDictionary<string, object> column = list[i] as IDictionary<string, object>;
                object name;
                names[i] = column != null && column.TryGetValue("name", out name) ? Convert.ToString(name, CultureInfo.InvariantCulture) : null;
            }
            return names;
        }

        // The rows of a table: a cell of a row that is an array stands under the name of its column (its kind is that of the column).
        object Rows(IList rows, string[] columns, List<string> keys, string path, string tool, List<Dictionary<string, object>> all, Result result, Stopwatch clock)
        {
            List<object> copy = new List<object>(rows.Count);
            keys.Add(null);
            for (int i = 0; i < rows.Count; i++)
            {
                IList cells = rows[i] as IList;
                if (cells == null) { copy.Add(Walk(rows[i], keys, path + "[" + i + "]", tool, all, result, clock)); continue; }
                List<object> row = new List<object>(cells.Count);
                for (int j = 0; j < cells.Count; j++)
                {
                    string column = j < columns.Length ? columns[j] : null;
                    keys.Add(column);
                    row.Add(Walk(cells[j], keys, path + "[" + i + "]" + (column != null ? "." + Short(column) : "[" + j + "]"), tool, all, result, clock));
                    keys.RemoveAt(keys.Count - 1);
                }
                copy.Add(row.ToArray());
            }
            keys.RemoveAt(keys.Count - 1);
            return copy.ToArray();
        }

        // The key a person recognises: the nearest one that is not presentation, value and the like.
        string FieldOf(IList<string> keys)
        {
            for (int i = keys.Count - 1; i >= 0; i--)
                if (!string.IsNullOrEmpty(keys[i]) && !deferKeys.Contains(keys[i])) return keys[i];
            return "-";
        }

        // The answer with the bridge's words first - the findings, the note (a text cut keeps its beginning) - then everything else as
        // it was; with nothing to tell, the answer as it is. Keys of 1C under these names were set aside by Walk (BridgeKeys); a value
        // not walked keeps them beside the bridge's as <key>1C as well.
        public object Attach(object value, Result result, string note)
        {
            if (result == null || !result.ToTell) return value;
            Dictionary<string, object> answer = new Dictionary<string, object>();
            if (result.Findings.Count > 0) answer["injectionSuspected"] = result.Findings.ToArray();
            if (!string.IsNullOrEmpty(note)) answer["injectionNote"] = note;
            // How many texts the check did not read past the budget of the answer: a number, so the cut of an answer keeps it.
            if (result.Skipped > 0) answer["injectionUnchecked"] = result.Skipped;
            IDictionary map = value as IDictionary;
            if (map != null)
            {
                foreach (DictionaryEntry pair in map)
                {
                    string key = Convert.ToString(pair.Key, CultureInfo.InvariantCulture);
                    if (Array.IndexOf(BridgeKeys, key) >= 0) key += "1C";
                    if (!answer.ContainsKey(key)) answer[key] = pair.Value;
                }
            }
            else answer["result"] = value;
            return answer;
        }
    }
}
