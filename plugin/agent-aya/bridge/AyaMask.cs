// Agent aYa bridge, masking and journal. Compiled by aya-bridge.ps1 together with AyaLink.cs (C# 5, .NET Framework 4.x).
//
// 1C marks personal data in a result as {"pd": kind, "value": text} (aya_Output). Before the model sees the result the
// bridge replaces every mark with a label such as [<kind>-1]; the same value always gets the same label. Labels in the
// model's arguments are turned back into values before the call goes to 1C. The dictionary lives in this process only
// and is never written anywhere (decision 18): when the bridge stops, the labels mean nothing.
//
// The journal keeps one line per call in <data>\journal\yyyy-MM-dd.jsonl for the analysis of what the model asked:
// the tool, the arguments as the model sent them with the text of literals and free strings reduced to their length,
// the outcome and the time. No value from the base goes into it.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace AgentAYa
{
    public class Masker
    {
        public const int MaxLabels = 50000;
        static readonly Regex LabelPattern = new Regex(@"\[(\p{L}[^\[\]\r\n\-]{0,39})-(\d{1,6})\]");
        static readonly Regex Identifier = new Regex(@"^[\p{L}_][\p{L}\p{Nd}_]{0,99}$");
        static readonly Regex DigitRun = new Regex(@"(?<![0-9])[0-9]{9,}(?![0-9])");
        // The longest one match of MaskWhole may take: past it the pass fails with «task» before claude -p.
        public static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);
        // MaskWhole: what a value never replaces inside - a label this masker gave (any other bracket is text), a reference of
        // 1C, a date (with its time); a value fit for the goal. A reference is found by its «:<uuid>» and takes the run of
        // letters, digits, «_» and «.» before it («1Документ.X:<uuid>», «.Документ.X:<uuid>»), so a long run without a space
        // costs one scan, not one try per character. A date only when it is one: a day up to 31 and a month up to 12 with one
        // separator and a year of 4 or 2 digits, or yyyy-mm-dd, no digit or hyphen on either side - «123-45-67»,
        // «8-495-123-45-67», «45-05-1234» and «12-3/2026» are no dates.
        static readonly Regex ProtectedSpan = new Regex(@"(?<label>\[[^\[\]\r\n]{1,40}-\d{1,6}\])"
            + @"|(?<ref>:[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})"
            + @"|(?<![\d-])(?:(?:3[01]|[12][0-9]|0?[1-9])(?<sep>[./-])(?:1[0-2]|0?[1-9])\k<sep>(?:[0-9]{4}|[0-9]{2})"
            + @"|[0-9]{4}-(?:1[0-2]|0[1-9])-(?:3[01]|[12][0-9]|0[1-9]))(?:T\d{1,2}:\d{2}(?::\d{2}(?:\.\d+)?)?Z?)?(?![\d-])",
            RegexOptions.None, MatchTimeout);
        static readonly Regex GoalValue = new Regex(@"\S\s+\S|(?<![0-9])[0-9]{9,}(?![0-9])");
        static readonly Regex Space = new Regex(@"\s+");
        static readonly Regex NineDigits = new Regex(@"[0-9]{9}");
        // One clock over the whole masking of what 1C says of a pass: MatchTimeout bounds one match, and thousands of values
        // matched every thousand characters took 7 s per 200 000 characters, minutes per megabyte. Past the clock the next step
        // of MaskWhole throws as a match past its time does. Per thread: the relay of a pass masks on its own threads.
        public const string BudgetPattern = "the masking of a pass";
        [ThreadStatic] static long budgetEnd;
        [ThreadStatic] static TimeSpan budgetSpan;

        public static void StartBudget(TimeSpan budget)
        {
            budgetSpan = budget;
            budgetEnd = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
        }

        public static void EndBudget() { budgetEnd = 0; }

        static void Spend()
        {
            if (budgetEnd != 0 && Stopwatch.GetTimestamp() > budgetEnd)
                throw new RegexMatchTimeoutException("", BudgetPattern, budgetSpan);
        }

        readonly object sync = new object();
        readonly Dictionary<string, string> labelByKey = new Dictionary<string, string>();
        readonly Dictionary<string, string> valueByLabel = new Dictionary<string, string>();
        readonly Dictionary<string, int> countByKind = new Dictionary<string, int>();
        // The pattern of MaskWhole for the data (0) and the goal (1), built again only when a label was added: Known masks every
        // string of what 1C says of a pass, and a pattern of thousands of values built per string took minutes.
        readonly Whole[] wholeOf = new Whole[2];

        sealed class Whole
        {
            public int Count;
            public Regex Pattern;
            public readonly Dictionary<string, string> LabelOf = new Dictionary<string, string>();
            public readonly Dictionary<string, bool> Given = new Dictionary<string, bool>();
            public bool Capped;
        }

        public int Count { get { lock (sync) return valueByLabel.Count; } }

        // This run of the masker: the labels the model may use now are of this run (the plugin turns the person's values back into them).
        public readonly string Session = Guid.NewGuid().ToString("N");

        // Numbers that never repeat across runs (decision 162): the numbers of a kind are reserved in blocks in a file of the data folder
        // before they are given, under a lock file shared by every bridge of the computer, so a label of an earlier run (a resumed
        // conversation, another Claude window) never names another value here: unknown to this run, it stays a label. The file keeps
        // kinds and numbers only and is written whole by a replace, so a bridge stopped in the middle leaves the old file or the new.
        // A file that cannot be read or written turns the values off for the plugin (Values gives none) and the plugin drops what it
        // kept of other runs: labels are then shown as labels, never with a value another run may have given them. Lost, the file
        // starts again at 1 (a resumed conversation may then show its old labels with the values of the new run: decision 162, risks).
        public const int ReserveBlock = 100;
        public const int NumberCeiling = 999999;
        string reservePath;
        bool unique = true;
        readonly Dictionary<string, int> reservedByKind = new Dictionary<string, int>();

        public void Persist(string path) { lock (sync) reservePath = path; }

        public bool Unique { get { lock (sync) return unique && reservePath != null; } }

        // The next number of a kind, under sync.
        int NextNumber(string kind)
        {
            int number;
            countByKind.TryGetValue(kind, out number);
            number++;
            if (reservePath != null && unique)
            {
                int reserved;
                if (!reservedByKind.TryGetValue(kind, out reserved) || number > reserved)
                {
                    int start = Reserve(kind, number);
                    if (start <= 0) unique = false;
                    else
                    {
                        number = start;
                        reservedByKind[kind] = start + ReserveBlock - 1;
                    }
                }
            }
            countByKind[kind] = number;
            return number;
        }

        // The first number of a block of the kind reserved in the file at number or past every number reserved before; past the ceiling
        // the numbers of the kind start again at 1. 0 when the file cannot be read (not an object of kinds and numbers, larger than
        // 1 MB) or the lock is not had within 3 seconds.
        int Reserve(string kind, int number)
        {
            Stopwatch wait = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    using (new FileStream(reservePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        Dictionary<string, object> high = new Dictionary<string, object>();
                        if (File.Exists(reservePath))
                        {
                            if (new FileInfo(reservePath).Length > 1048576) return 0;
                            high = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(reservePath, Encoding.UTF8)) as Dictionary<string, object>;
                            if (high == null) return 0;
                        }
                        int last = 0;
                        object given;
                        if (high.TryGetValue(kind, out given))
                        {
                            if (!(given is int)) return 0;
                            last = (int)given;
                            if (last < 0) return 0;
                        }
                        int start = Math.Max(last + 1, number);
                        if (start + ReserveBlock - 1 > NumberCeiling) start = 1;
                        high[kind] = start + ReserveBlock - 1;
                        string fresh = reservePath + ".new";
                        File.WriteAllText(fresh, new JavaScriptSerializer().Serialize(high), new UTF8Encoding(false));
                        if (File.Exists(reservePath)) File.Replace(fresh, reservePath, null);
                        else File.Move(fresh, reservePath);
                        return start;
                    }
                }
                catch (IOException)
                {
                    if (wait.ElapsedMilliseconds > 3000) return 0;
                    System.Threading.Thread.Sleep(20);
                }
                catch (Exception)
                {
                    return 0;
                }
            }
        }

        // The values of labels this bridge gave, at most max and maxChars of values in all, for the plugin that draws them to the
        // person (decision 162); unknown gets the labels asked of that this run never gave and those whose value alone is longer
        // than maxChars (a label past the limits of the call is in neither). None while the numbers are not unique. Never an
        // answer the model reads: the bridge answers only with the key of its run, and the plugin refuses the model's call.
        // Whether a label was given by this masker (the journal counts only its own labels: a text of 1C that looks like a label
        // is data).
        public bool Knows(string label)
        {
            if (label == null) return false;
            lock (sync) return valueByLabel.ContainsKey(label);
        }

        public Dictionary<string, object> Values(IEnumerable labels, int max, int maxChars, List<string> unknown)
        {
            Dictionary<string, object> result = new Dictionary<string, object>();
            if (labels == null) return result;
            lock (sync)
            {
                if (!unique || reservePath == null) return result;
                int chars = 0;
                foreach (object one in labels)
                {
                    string label = one as string;
                    if (label == null || result.ContainsKey(label)) continue;
                    string value;
                    if (!valueByLabel.TryGetValue(label, out value))
                    {
                        if (unknown != null && !unknown.Contains(label)) unknown.Add(label);
                        continue;
                    }
                    if (value.Length > maxChars)
                    {
                        if (unknown != null && !unknown.Contains(label)) unknown.Add(label);
                        continue;
                    }
                    if (result.Count >= max || chars + value.Length > maxChars) break;
                    result[label] = value;
                    chars += value.Length;
                }
            }
            return result;
        }

        // A copy of a parsed result with every {pd, value} replaced by its label.
        public object Mask(object value)
        {
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null)
            {
                if (map.Count == 2 && map.ContainsKey("pd") && map.ContainsKey("value"))
                    return Label(Convert.ToString(map["pd"], CultureInfo.InvariantCulture),
                        Convert.ToString(map["value"], CultureInfo.InvariantCulture));
                Dictionary<string, object> copy = new Dictionary<string, object>();
                foreach (KeyValuePair<string, object> pair in map) copy[pair.Key] = Mask(pair.Value);
                return copy;
            }
            if (value is string) return value;
            IList list = value as IList;
            if (list != null)
            {
                List<object> copy = new List<object>();
                foreach (object item in list) copy.Add(Mask(item));
                return copy;
            }
            return value;
        }

        // Whether a value (the arguments of a call) holds a label anywhere in its strings: the call may then echo the value of
        // the label back («ВЫБРАТЬ &P» with P = «[ФИО-1]» answered the name unmasked).
        public static bool HasLabel(object value)
        {
            string text = value as string;
            if (text != null) return LabelPattern.IsMatch(text);
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null)
            {
                foreach (KeyValuePair<string, object> pair in map) if (HasLabel(pair.Value)) return true;
                return false;
            }
            IList list = value as IList;
            if (list != null) foreach (object item in list) if (HasLabel(item)) return true;
            return false;
        }

        static readonly Regex ReferenceText = new Regex(@"^[\p{L}_.]+:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");

        // A masked result of a call whose arguments held labels: every value labelled already becomes its label again in every plain
        // string (MaskKnown: anywhere in the string, so «x» + &P is caught too), references left as they are.
        public object MaskEcho(object value)
        {
            // The values known, the longest first, taken once for the whole answer (decision 175).
            List<KeyValuePair<string, string>> known;
            lock (sync) known = new List<KeyValuePair<string, string>>(valueByLabel);
            known.RemoveAll(delegate (KeyValuePair<string, string> pair) { return pair.Value.Length < 3; });
            known.Sort(delegate (KeyValuePair<string, string> a, KeyValuePair<string, string> b) { return b.Value.Length.CompareTo(a.Value.Length); });
            return Echo(value, known);
        }

        static object Echo(object value, List<KeyValuePair<string, string>> known)
        {
            string text = value as string;
            if (text != null)
            {
                if (ReferenceText.IsMatch(text)) return text;
                foreach (KeyValuePair<string, string> pair in known) text = text.Replace(pair.Value, pair.Key);
                return text;
            }
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null)
            {
                Dictionary<string, object> copy = new Dictionary<string, object>();
                foreach (KeyValuePair<string, object> pair in map) copy[pair.Key] = Echo(pair.Value, known);
                return copy;
            }
            IList list = value as IList;
            if (list != null)
            {
                List<object> copy = new List<object>();
                foreach (object item in list) copy.Add(Echo(item, known));
                return copy;
            }
            return value;
        }

        // A text the bridge itself shows (the name of a file in the inbox, such as ON_NSCHFDOPPR_2BM-<INN>-<KPP>-...):
        // every run of 9 or more digits becomes a label, of an INN (10 or 12 digits), a KPP (9) or personal data (other
        // lengths); the same INN gets the same label as in 1C's marks.
        public string MaskDigits(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return DigitRun.Replace(text, delegate (Match match)
            {
                int length = match.Value.Length;
                string kind = length == 10 || length == 12 ? "\u0418\u041d\u041d" : length == 9 ? "\u041a\u041f\u041f" : "\u041f\u0414";
                return Label(kind, match.Value);
            });
        }

        // The name of the user of 1C the bridge itself tells the model (the state of the link, the ping, the open of 1C, a link
        // that is not connected): the label of the kind 1C marks a user with, so the same name has one label.
        public string MaskUser(string name)
        {
            return Label("\u041f\u043e\u043b\u044c\u0437\u043e\u0432\u0430\u0442\u0435\u043b\u044c", name);
        }

        // A text that may hold values already labelled (an error message of 1C quoting the query): values become labels.
        public string MaskKnown(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            List<KeyValuePair<string, string>> known;
            lock (sync) known = new List<KeyValuePair<string, string>>(valueByLabel);
            known.Sort(delegate (KeyValuePair<string, string> a, KeyValuePair<string, string> b) { return b.Value.Length.CompareTo(a.Value.Length); });
            foreach (KeyValuePair<string, string> pair in known)
            {
                if (pair.Value.Length < 3) continue;
                // A message of 1C quoting the text of a query keeps a string literal with its quotes doubled (ООО ""Ромашка""):
                // that form is a label as well (decision 175).
                if (pair.Value.IndexOf('"') >= 0) text = text.Replace(pair.Value.Replace("\"", "\"\""), pair.Key);
                text = text.Replace(pair.Value, pair.Key);
            }
            return text;
        }

        // What 1C says of a pass and the goal of the person: a value labelled already becomes its label only as a whole token (no
        // letter or digit on either side) and never inside a label, a reference or a date - «Ким» stays in «Кимры», «4005» in
        // «40050» and in a reference...-4005-...; values of 3 characters and more, the longest first. In the goal (goal true)
        // only a value of two words or more or one with a run of 9 digits or more: a one-word name (a card «кроме», a user
        // «Мария») would rewrite the person's own words. A value matches in any case, with any run of white space between its
        // words and е for ё; a number is no value inside an amount (4005 stays in 4005.50 and 4005,00). A match past MatchTimeout
        // or a masking past the clock of StartBudget throws RegexMatchTimeoutException: the caller fails the pass.
        public string MaskWhole(string text, bool goal)
        {
            if (string.IsNullOrEmpty(text)) return text;
            Spend();
            Whole w = Matcher(goal);
            if (w.Pattern == null) return text;
            // The values are found in a folded copy of the text (lower case, е for ё: the same length), the labels put into the text.
            string folded = Fold(text);
            StringBuilder b = new StringBuilder();
            Action<int, int> plain = delegate (int start, int length)
            {
                int last = start;
                foreach (Match m in w.Pattern.Matches(folded.Substring(start, length)))
                {
                    Spend();
                    string label;
                    if (!w.LabelOf.TryGetValue(Space.Replace(m.Value, " "), out label)) continue;
                    b.Append(text, last, start + m.Index - last).Append(label);
                    last = start + m.Index + m.Length;
                }
                b.Append(text, last, start + length - last);
            };
            int at = 0, from = 0;
            while (from < text.Length)
            {
                Spend();
                Match span = ProtectedSpan.Match(text, from);
                if (!span.Success) break;
                // A bracket this masker gave no label for («[Иванов Иван Иванович, дог. 15-2]») is text: a reference or a date in it is
                // still looked for.
                if (span.Groups["label"].Success && !w.Given.ContainsKey(span.Value) && !(w.Capped && span.Value.EndsWith("-0]")))
                {
                    from = span.Index + 1;
                    continue;
                }
                // A reference: its «:<uuid>» and the run of letters, digits, «_» and «.» before it, not past what is masked already.
                int start = span.Index;
                if (span.Groups["ref"].Success)
                    while (start > at && (char.IsLetter(text[start - 1]) || char.IsNumber(text[start - 1]) || text[start - 1] == '_'
                        || text[start - 1] == '.')) start--;
                plain(at, start - at);
                b.Append(text, start, span.Index + span.Length - start);
                at = from = span.Index + span.Length;
            }
            plain(at, text.Length - at);
            return b.ToString();
        }

        // The labels this masker gave and the pattern of the values fit for the data or the goal, of 3 characters and more, the longest
        // first; null as the pattern when no value is fit.
        Whole Matcher(bool goal)
        {
            List<KeyValuePair<string, string>> known;
            lock (sync)
            {
                Whole cached = wholeOf[goal ? 1 : 0];
                if (cached != null && cached.Count == valueByLabel.Count) return cached;
                known = new List<KeyValuePair<string, string>>(valueByLabel);
            }
            Whole w = new Whole { Count = known.Count, Capped = known.Count >= MaxLabels };
            foreach (KeyValuePair<string, string> pair in known)
            {
                w.Given[pair.Key] = true;
                string value = Fold(Space.Replace(pair.Value, " ").Trim());
                if (value.Length < 3 || goal && !GoalValue.IsMatch(value)) continue;
                if (!w.LabelOf.ContainsKey(value)) w.LabelOf[value] = pair.Key;
                // A 1C string literal and the text of a query keep the quotes of a value doubled (ООО ""Ромашка""): that form is
                // its label as well, as in MaskKnown. Only all quotes doubled, so a part of the value or a longer name that
                // starts with it stays text.
                string doubled = value.Replace("\"", "\"\"");
                if (doubled != value && !w.LabelOf.ContainsKey(doubled)) w.LabelOf[doubled] = pair.Key;
            }
            if (w.LabelOf.Count > 0)
            {
                List<string> values = new List<string>(w.LabelOf.Keys);
                values.Sort(delegate (string x, string y) { int c = y.Length.CompareTo(x.Length); return c != 0 ? c : string.CompareOrdinal(x, y); });
                w.Pattern = new Regex(@"(?<![\p{L}\p{N}])(?:" + string.Join("|", values.ConvertAll(Loose).ToArray()) + @")(?![\p{L}\p{N}])",
                    RegexOptions.CultureInvariant, MatchTimeout);
            }
            lock (sync) wholeOf[goal ? 1 : 0] = w;
            return w;
        }

        // Lower case and е for ё, char by char: the length stays.
        static string Fold(string text) { return text.ToLowerInvariant().Replace('\u0451', '\u0435'); }

        // A folded value as a pattern of MaskWhole: its words with any run of white space between them (a line break, a no-break
        // space, two spaces); a value that starts or ends with a digit is not the integer or the fractional part of an amount -
        // unless it holds a run of 9 digits (an INN, an account), which no amount is cut from («1,770123456789»).
        static string Loose(string value)
        {
            StringBuilder p = new StringBuilder();
            bool amount = !NineDigits.IsMatch(value);
            if (amount && char.IsDigit(value[0])) p.Append(@"(?<!\d[.,])");
            foreach (char c in value) p.Append(c == ' ' ? @"\s+" : Regex.Escape(c.ToString()));
            if (amount && char.IsDigit(value[value.Length - 1])) p.Append(@"(?![.,]\d)");
            return p.ToString();
        }

        // Labels back to values in the model's arguments. In a query text a value goes inside a 1C string literal, so its
        // quotes are doubled. Labels this bridge does not know are collected in unknown and left as they are.
        public object Unmask(object value, bool queryText, List<string> unknown)
        {
            string text = value as string;
            if (text != null) return UnmaskText(text, queryText, unknown);
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null)
            {
                Dictionary<string, object> copy = new Dictionary<string, object>();
                foreach (KeyValuePair<string, object> pair in map) copy[pair.Key] = Unmask(pair.Value, false, unknown);
                return copy;
            }
            IList list = value as IList;
            if (list != null)
            {
                List<object> copy = new List<object>();
                foreach (object item in list) copy.Add(Unmask(item, false, unknown));
                return copy;
            }
            return value;
        }

        // The arguments of an engine tool: the query text with quotes doubled in values, everything else as it is.
        public Dictionary<string, object> UnmaskArguments(string tool, Dictionary<string, object> args, List<string> unknown)
        {
            Dictionary<string, object> copy = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> pair in args)
                copy[pair.Key] = Unmask(pair.Value, tool == "query" && pair.Key == "text", unknown);
            if (tool == "query")
            {
                // 1C is told which values the model named by labels: they go into conditions only, never into a selected column
                // (aya_Query.CheckLabelled, decision 175). Only the bridge says it: the model's own key is dropped.
                copy.Remove("labelled");
                List<object> names = new List<object>();
                List<object> values = new List<object>();
                object given;
                IDictionary<string, object> parameters = args.TryGetValue("parameters", out given) ? given as IDictionary<string, object> : null;
                if (parameters != null)
                    foreach (KeyValuePair<string, object> pair in parameters) if (HasLabel(pair.Value)) names.Add(pair.Key);
                string text = args.TryGetValue("text", out given) ? given as string : null;
                if (text != null)
                    foreach (Match match in LabelPattern.Matches(text))
                    {
                        string found;
                        lock (sync) if (!valueByLabel.TryGetValue(match.Value, out found)) continue;
                        if (!values.Contains(found)) values.Add(found);
                    }
                if (names.Count > 0 || values.Count > 0)
                    copy["labelled"] = new Dictionary<string, object> { { "parameters", names }, { "values", values } };
            }
            return copy;
        }

        // The first name among the keys of the arguments (and of their objects) that is not an identifier of 1C, or null.
        public static string BadName(object value)
        {
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null)
            {
                foreach (KeyValuePair<string, object> pair in map)
                {
                    if (!Identifier.IsMatch(pair.Key)) return pair.Key;
                    string inner = BadName(pair.Value);
                    if (inner != null) return inner;
                }
                return null;
            }
            IList list = value as IList;
            if (list != null && !(value is string))
                foreach (object item in list)
                {
                    string inner = BadName(item);
                    if (inner != null) return inner;
                }
            return null;
        }

        string UnmaskText(string text, bool queryText, List<string> unknown)
        {
            if (text.IndexOf('[') < 0) return text;
            return LabelPattern.Replace(text, delegate (Match match)
            {
                string found;
                lock (sync)
                {
                    if (!valueByLabel.TryGetValue(match.Value, out found))
                    {
                        if (unknown != null && !unknown.Contains(match.Value)) unknown.Add(match.Value);
                        return match.Value;
                    }
                }
                return queryText ? found.Replace("\"", "\"\"") : found;
            });
        }

        string Label(string kind, string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            kind = Regex.Replace(kind ?? "", @"[\[\]\r\n\-]", "");
            if (kind.Length == 0 || kind.Length > 40) kind = "\u041f\u0414";
            lock (sync)
            {
                string key = kind + "\u0001" + value;
                string label;
                if (labelByKey.TryGetValue(key, out label)) return label;
                // Past the cap a value is still hidden, only its label cannot be turned back.
                if (valueByLabel.Count >= MaxLabels) return "[" + kind + "-0]";
                int number = NextNumber(kind);
                label = "[" + kind + "-" + number.ToString(CultureInfo.InvariantCulture) + "]";
                // A number given again after the ceiling (decision 162) never names two values in one run.
                if (valueByLabel.ContainsKey(label)) return "[" + kind + "-0]";
                labelByKey[key] = label;
                valueByLabel[label] = value;
                return label;
            }
        }
    }

    public class Journal
    {
        static readonly Regex Literal = new Regex("\"(?:[^\"]|\"\")*\"");
        static readonly Regex Keep = new Regex(
            @"^(\[\p{L}[^\[\]\r\n\-]{0,39}-\d{1,6}\]|[\p{L}]+\.[\p{L}\p{Nd}_]+:[0-9a-fA-F\-]{36}|\d{4}-\d{2}-\d{2}(T[\d:]{8})?)$");

        readonly object sync = new object();
        readonly string folder;
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        public readonly int KeepDays;
        public string Error;
        DateTime purgedDay;

        public Journal(string folder, int keepDays)
        {
            this.folder = folder;
            KeepDays = Math.Max(1, Math.Min(365, keepDays));
            Purge();
        }

        public string Folder { get { return folder; } }

        public void Write(string tool, Dictionary<string, object> args, bool ok, string outcome, long ms)
        {
            Write(tool, args, ok, outcome, ms, null);
        }

        // Why a call was made, as the bridge knows it: user - a turn of the chat, button:<name> - a button or a command of the
        // plugin (only with the key of the run), pass:<id> - a pass of a goal with the model. Never words of the model.
        static readonly Regex WhyCode = new Regex(@"^(user|button:[a-z][a-z\-]{0,19}|pass:[0-9A-Za-z\-]{1,64})$");
        static readonly Regex IdText = new Regex(@"^[0-9A-Za-z\-]{1,64}$");
        static readonly Regex LabelIn = new Regex(@"\[(\p{L}[^\[\]\r\n\-]{0,39})-\d{1,6}\]");

        // A line with the context of the call beside its arguments: why, who (the link, never a person), callId, the pass and its agent,
        // the draft and the receipt, and sent - the shape of what went to the model (Sent). A value of another form is left out.
        public void Write(string tool, Dictionary<string, object> args, bool ok, string outcome, long ms, Dictionary<string, object> call)
        {
            Dictionary<string, object> entry = new Dictionary<string, object>();
            entry["time"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            entry["tool"] = tool;
            entry["args"] = Anonymized(args, tool == "query", false);
            entry["ok"] = ok;
            entry["outcome"] = AnonymizedText(outcome, true);
            entry["ms"] = ms;
            entry["callId"] = Guid.NewGuid().ToString("N").Substring(0, 12);
            if (call != null)
            {
                foreach (string key in new[] { "why", "who", "passId", "agent", "draftId", "receiptId" })
                {
                    object value;
                    string text = call.TryGetValue(key, out value) ? value as string : null;
                    if (text == null) continue;
                    if (key == "why" ? WhyCode.IsMatch(text) : key == "agent" ? Keep.IsMatch(text) : IdText.IsMatch(text)) entry[key] = text;
                }
                object sent;
                if (call.TryGetValue("sent", out sent) && sent is Dictionary<string, object>) entry["sent"] = sent;
            }
            try
            {
                lock (sync)
                {
                    if (purgedDay != DateTime.UtcNow.Date) Purge();
                    Directory.CreateDirectory(folder);
                    string path = Path.Combine(folder, DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");
                    File.AppendAllText(path, json.Serialize(entry) + "\n", new UTF8Encoding(false));
                }
                Error = null;
            }
            catch (Exception e) { Error = "journal not written: " + e.Message; }
        }

        // The shape of an answer as the model got it, never its values: rows, the labels of personal data the masker gave by their kind
        // (each label once), the bytes of the text and whether the bridge or 1C cut it.
        public static Dictionary<string, object> Sent(string text, int rows, bool cut, Masker masker)
        {
            text = text ?? "";
            HashSet<string> seen = new HashSet<string>();
            SortedDictionary<string, object> kinds = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (Match match in LabelIn.Matches(text))
            {
                // Only a label of the masker of this answer: a text of 1C shaped like a label would put data into the journal.
                if (masker == null || !masker.Knows(match.Value) || !seen.Add(match.Value)) continue;
                string kind = match.Groups[1].Value;
                object count;
                kinds[kind] = (kinds.TryGetValue(kind, out count) ? (int)count : 0) + 1;
            }
            Dictionary<string, object> labels = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> pair in kinds) labels[pair.Key] = pair.Value;
            return new Dictionary<string, object> { { "rows", rows }, { "labels", labels }, { "bytes", Encoding.UTF8.GetByteCount(text) }, { "cut", cut } };
        }

        // What the journal keeps of a value: booleans, labels, references and dates as they are; the query text with its
        // string literals reduced to their length; any other text only by its length; numbers of the query parameters
        // (an INN may come as a number) only as [number], other numbers (limit) as they are.
        public static object Anonymized(object value, bool queryText, bool parameter)
        {
            string text = value as string;
            if (text != null) return queryText ? AnonymizedText(text, true) : Keep.IsMatch(text) ? text : "[text " + text.Length + "]";
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null)
            {
                Dictionary<string, object> copy = new Dictionary<string, object>();
                foreach (KeyValuePair<string, object> pair in map)
                    copy[pair.Key] = Anonymized(pair.Value, queryText && pair.Key == "text", parameter || pair.Key == "parameters");
                return copy;
            }
            IList list = value as IList;
            if (list != null)
            {
                List<object> copy = new List<object>();
                foreach (object item in list) copy.Add(Anonymized(item, false, parameter));
                return copy;
            }
            if (parameter && value != null && !(value is bool)) return "[number]";
            return value;
        }

        // The failures of a call the bridge itself words (AyaLink: Fail and the timeout), whole: anything else a failed call carries
        // came from 1C.
        static readonly Regex OwnFailure = new Regex(@"^(the link was removed|1C is not connected( on this link)?|too many calls are waiting for 1C|" +
            @"1C did not answer within \d{1,6} s: (the call was not handed to 1C, nothing is done|1C took the call and may still finish it - " +
            @"what it writes stays; look at the state in 1C before calling again))$");

        // A failure of a call of 1C as the journal keeps it: a phrase of the bridge exactly as it is, a text of 1C - a refusal,
        // an error of BP with a counterparty, a person, an INN or an account in any letters, also one that begins with a phrase
        // of the bridge - only by its length, as Inbox-Call keeps only the kind.
        public static string Failure(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return OwnFailure.IsMatch(text) ? text : "refused [text " + text.Length + "]";
        }

        // A code of a refusal of 1C (goal_pass_end) as the journal keeps it: a short word, else only its length.
        public static string Code(string code)
        {
            return code != null && Regex.IsMatch(code, @"^[a-z_.-]{1,40}$") ? code : "[code " + (code ?? "").Length + "]";
        }

        public static string AnonymizedText(string text, bool literals)
        {
            if (string.IsNullOrEmpty(text) || !literals) return text;
            return Literal.Replace(text, delegate (Match match)
            {
                string inner = match.Value.Substring(1, match.Value.Length - 2);
                return Keep.IsMatch(inner) || inner.Length == 0 ? match.Value : "\"[text " + inner.Length + "]\"";
            });
        }

        void Purge()
        {
            purgedDay = DateTime.UtcNow.Date;
            try
            {
                if (!Directory.Exists(folder)) return;
                DateTime oldest = DateTime.UtcNow.Date.AddDays(-KeepDays);
                foreach (string path in Directory.GetFiles(folder, "*.jsonl"))
                {
                    DateTime day;
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out day) && day < oldest) File.Delete(path);
                }
            }
            catch (Exception e) { Error = "journal not cleaned: " + e.Message; }
        }
    }
}
