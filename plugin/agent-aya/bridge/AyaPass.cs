// The parent side of a pass of mode (b): `claude -p` started by the bridge with the flags fixed here, in a Windows job object
// that kills its whole tree when the bridge ends, the composition of the session checked before the first message, and the
// supervision of the run. Facts of Claude Code 2.1.325: system/init comes only after the first user message, so the
// composition is read by the control requests initialize and mcp_status before it and checked again by system/init right after
// it; a rate limit shows as system/api_retry; the result may be subtype success with is_error true; the cap of --max-budget-usd
// may be passed, so a killed run counts its whole budget. Reason codes only: texts are the bridge's. C# 5, .NET Framework 4.x
// (Add-Type of PowerShell 5.1).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace AgentAYa
{
    public sealed class PassJob : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimit
        {
            public long PerProcessUserTimeLimit; public long PerJobUserTimeLimit; public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize; public UIntPtr MaximumWorkingSetSize; public uint ActiveProcessLimit;
            public UIntPtr Affinity; public uint PriorityClass; public uint SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct IoCounters { public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimit
        {
            public BasicLimit Basic; public IoCounters Io; public UIntPtr ProcessMemoryLimit; public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed; public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimit info, int length);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool QueryInformationJobObject(IntPtr job, int infoClass, IntPtr info, int length, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool TerminateJobObject(IntPtr job, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        const int BasicProcessIdList = 3, ExtendedLimitInformation = 9;
        const uint KillOnJobClose = 0x2000;
        IntPtr handle;

        public PassJob()
        {
            handle = CreateJobObject(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            ExtendedLimit info = new ExtendedLimit();
            info.Basic.LimitFlags = KillOnJobClose;
            if (!SetInformationJobObject(handle, ExtendedLimitInformation, ref info, Marshal.SizeOf(typeof(ExtendedLimit))))
            {
                int error = Marshal.GetLastWin32Error();
                CloseHandle(handle);
                handle = IntPtr.Zero;
                throw new Win32Exception(error);
            }
        }

        // A process joins right after its start; the processes it creates after that join with it. Whether the MCP child
        // joined is read by ProcessIds before the first message of a pass.
        public void Add(Process process)
        {
            if (!AssignProcessToJobObject(handle, process.Handle)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public int[] ProcessIds()
        {
            const int capacity = 256;
            int size = 8 + IntPtr.Size * capacity;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!QueryInformationJobObject(handle, BasicProcessIdList, buffer, size, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                int count = Marshal.ReadInt32(buffer, 4);
                int[] ids = new int[count];
                for (int i = 0; i < count; i++) ids[i] = (int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size).ToInt64();
                return ids;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        // Under a lock: the watchdog of a run may kill while the run closes the job, and a closed handle may be reused.
        public void Kill() { lock (this) if (handle != IntPtr.Zero) TerminateJobObject(handle, 1); }

        public void Dispose()
        {
            lock (this) if (handle != IntPtr.Zero) { CloseHandle(handle); handle = IntPtr.Zero; }
        }
    }

    // What the bridge decides for one pass; the flags themselves are fixed by PassProcess.Arguments.
    public sealed class PassSpec
    {
        public string Exe;                       // claude.exe (a stand-in only in the checks of a development copy)
        public string[] Leading = new string[0]; // arguments before the flags (the stand-in's script)
        public string WorkDir;                   // the folder of the pass
        public string McpConfig;                 // passes\<passId>\mcp.json: only the bridge, with the argument of the pass
        public string Server = "aya";
        public string Model;
        public int Turns = 30;
        public double Usd = 0.4;
        public int Seconds = 600;
        public int ConnectSeconds = 60;
        public string[] Tools = new string[0];      // the tools the child bridge lists (ticket tools and its local ones)
        public string[] Disallowed = new string[0]; // every other tool of Agent aYa
        public string[] Plugins = new string[0];    // the built-in plugins of the build a session may carry (path builtin)
        public string AppendSystemPrompt;
        public string Prompt;
        public Dictionary<string, string> Env = new Dictionary<string, string>();
        // The value Windows itself holds for a name of the login or the network (PassProcess.PassEnvironment): null - the registry of
        // this Windows user, then of the machine; a check gives its own.
        public Func<string, string> WindowsValue;
        // The environment Windows gives a new process of this user (PassProcess.LogonEnvironment): null - built by Windows; a check
        // gives its own, so that it never reads the real one.
        public Func<System.Collections.IDictionary> Logon;
    }

    public sealed class PassRun
    {
        public string Outcome = "failed";  // ended (a result without error), failed, held (a limit of the Claude account), cut
        public string Reason = "";         // composition, exit, error, account-limit, seconds, turns, start, no-init
        public string Detail = "";
        public string CostKind = "assumed";  // estimate (the price of the result), assumed (the budget), unknown (no usage or price)
        public double CostUsd;
        public long InputTokens, OutputTokens, CacheReadTokens, CacheWriteTokens;  // the usage of the result of claude -p
        public int Turns;
        public int ToolCalls;
        public long Ms;
        public string Model = "";
        public bool PromptSent;
        public int JobProcesses;
        public string ResultText = "";
        public List<string> Denials = new List<string>();
        public List<string> Names = new List<string>(); // what differs in the composition: tools, servers, plugins (for the person)
        internal volatile bool WatchdogFired;
    }

    public static class PassProcess
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        const int WatchdogSeconds = 5;
        // The environment of claude -p: an allow-list, never what the session of the bridge carries - the env of the settings of
        // Claude Code reaches the bridge and must not reach the pass. The names Windows gives every process with the values
        // of the logon environment of this Windows user (a settings env that sets Path, TEMP or USERPROFILE never reaches the
        // pass either); the names of the login and the network only with the value the Windows user or the machine holds (the
        // registry), so a settings env that adds or changes one never wins; Env on top. A gateway is its address and its key
        // together (ANTHROPIC_BASE_URL, ANTHROPIC_AUTH_TOKEN). Git Bash is not among them: 2.1.325 with --tools "" starts and
        // answers without it.
        public static readonly string[] SystemNames = { "SystemRoot", "SystemDrive", "windir", "ComSpec", "Path", "PATHEXT", "TEMP", "TMP",
            "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)",
            "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432", "USERNAME", "USERDOMAIN",
            "USERDOMAIN_ROAMINGPROFILE", "COMPUTERNAME", "LOGONSERVER", "OS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER",
            "PROCESSOR_LEVEL", "PROCESSOR_REVISION", "NUMBER_OF_PROCESSORS", "PUBLIC", "ALLUSERSPROFILE", "PSModulePath", "SESSIONNAME" };
        // CLAUDE_CODE_OAUTH_TOKEN (claude setup-token) is a login as the key is.
        public static readonly string[] WindowsNames = { "ANTHROPIC_API_KEY", "ANTHROPIC_BASE_URL", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN",
            "CLAUDE_CONFIG_DIR", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE" };

        public static string WindowsValue(string name)
        {
            return System.Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)
                ?? System.Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);
        }

        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool CreateEnvironmentBlock(out IntPtr block, IntPtr token, bool inherit);
        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool DestroyEnvironmentBlock(IntPtr block);

        // The variables Windows gives a new process of this user (its registry and profile, nothing of the process that asks), or null.
        public static System.Collections.IDictionary LogonEnvironment()
        {
            IntPtr block;
            using (System.Security.Principal.WindowsIdentity me = System.Security.Principal.WindowsIdentity.GetCurrent())
                if (!CreateEnvironmentBlock(out block, me.Token, false)) return null;
            try
            {
                System.Collections.Hashtable env = new System.Collections.Hashtable(StringComparer.OrdinalIgnoreCase);
                IntPtr at = block;
                while (true)
                {
                    string entry = Marshal.PtrToStringUni(at);
                    if (string.IsNullOrEmpty(entry)) break;
                    int eq = entry.IndexOf('=', 1);
                    if (eq > 0) env[entry.Substring(0, eq)] = entry.Substring(eq + 1);
                    at = new IntPtr(at.ToInt64() + (entry.Length + 1) * 2);
                }
                return env;
            }
            finally { DestroyEnvironmentBlock(block); }
        }

        // The environment claude -p of a pass gets; null when Windows gave no logon environment (the pass does not start). current is
        // the bridge's: no value of it reaches the pass (kept in the signature for the checks).
        public static Dictionary<string, string> PassEnvironment(PassSpec s, System.Collections.IDictionary current)
        {
            System.Collections.IDictionary logon = s.Logon != null ? s.Logon() : LogonEnvironment();
            if (logon == null) return null;
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry pair in logon)
            {
                string key = Convert.ToString(pair.Key);
                if (SystemNames.Contains(key, StringComparer.OrdinalIgnoreCase) && pair.Value != null) env[key] = Convert.ToString(pair.Value);
            }
            Func<string, string> windows = s.WindowsValue ?? new Func<string, string>(WindowsValue);
            foreach (string name in WindowsNames)
            {
                string value = windows(name);
                if (!string.IsNullOrEmpty(value)) env[name] = value;
            }
            foreach (KeyValuePair<string, string> pair in s.Env) env[pair.Key] = pair.Value;
            return env;
        }

        public static string[] Arguments(PassSpec s)
        {
            List<string> a = new List<string>(s.Leading);
            a.AddRange(new[] { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                "--tools", "", "--disable-slash-commands", "--permission-mode", "dontAsk", "--permission-prompts", "none",
                "--no-session-persistence", "--setting-sources", "", "--restricted", "--strict-mcp-config",
                "--mcp-config", s.McpConfig,
                "--max-turns", s.Turns.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--max-budget-usd", s.Usd.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) });
            if (!string.IsNullOrEmpty(s.Model)) { a.Add("--model"); a.Add(s.Model); }
            a.Add("--allowedTools"); a.Add(string.Join(",", s.Tools.Select(t => "mcp__" + s.Server + "__" + t)));
            if (s.Disallowed.Length > 0) { a.Add("--disallowedTools"); a.Add(string.Join(",", s.Disallowed.Select(t => "mcp__" + s.Server + "__" + t))); }
            if (!string.IsNullOrEmpty(s.AppendSystemPrompt)) { a.Add("--append-system-prompt"); a.Add(s.AppendSystemPrompt); }
            return a.ToArray();
        }

        // The rules of CommandLineToArgvW: an empty argument is "", backslashes double only before a quote.
        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"', '\n' }) < 0) return arg;
            StringBuilder b = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') { b.Append('\\', slashes * 2 + 1); b.Append('"'); }
                else { b.Append('\\', slashes); b.Append(c); }
                slashes = 0;
            }
            b.Append('\\', slashes * 2);
            return b.Append('"').ToString();
        }

        public static PassRun Run(PassSpec s) { return Run(s, null); }

        // Blocking: the parent runs it on a thread of its own. started receives the process once it is in the job.
        public static PassRun Run(PassSpec s, Action<Process> started)
        {
            PassRun run = new PassRun();
            Stopwatch clock = Stopwatch.StartNew();
            ProcessStartInfo info = new ProcessStartInfo(s.Exe, string.Join(" ", Arguments(s).Select(Quote)));
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = info.StandardErrorEncoding = new UTF8Encoding(false);
            info.WorkingDirectory = s.WorkDir;
            Dictionary<string, string> env = PassEnvironment(s, System.Environment.GetEnvironmentVariables());
            if (env == null) { run.Reason = "start"; run.Detail = "Windows gave no logon environment of this user"; run.CostKind = "estimate"; return run; }
            info.EnvironmentVariables.Clear();
            foreach (KeyValuePair<string, string> pair in env) info.EnvironmentVariables[pair.Key] = pair.Value;
            // The stdin of claude -p is written in Console.InputEncoding (.NET Framework has no encoding of its own for it), and
            // Process.Start writes its preamble into the pipe at once: the code page 65001 the console itself gives sends a BOM
            // before the first line, and claude -p never sees the initialize; another code page breaks the Russian of the prompt.
            // aya-bridge.ps1 sets UTF-8 without a BOM at its start; a host that did not is refused here instead of a pass waiting
            // out its seconds.
            Encoding stdin = Console.InputEncoding;
            if (stdin.CodePage != 65001 || stdin.GetPreamble().Length > 0)
            { run.Reason = "start"; run.Detail = "the input encoding of the console is not UTF-8 without a BOM"; run.CostKind = "estimate"; return run; }

            BlockingCollection<Dictionary<string, object>> events = new BlockingCollection<Dictionary<string, object>>();
            StringBuilder errors = new StringBuilder();
            using (PassJob job = new PassJob())
            {
                Process process = null;
                try
                {
                    process = Process.Start(info);
                    job.Add(process);
                }
                catch (Exception e)
                {
                    // Started but outside the job: nothing would end it with the bridge, and its stdin stays open.
                    if (process != null) { try { process.Kill(); process.WaitForExit(5000); } catch { } }
                    run.Reason = "start"; run.Detail = e.Message; run.CostKind = "estimate"; return run;
                }
                if (started != null) started(process);
                Thread reader = new Thread(delegate ()
                {
                    try
                    {
                        string line;
                        while ((line = process.StandardOutput.ReadLine()) != null)
                        {
                            Dictionary<string, object> e = null;
                            try { e = Json.DeserializeObject(line) as Dictionary<string, object>; } catch { }
                            if (e != null) events.Add(e);
                        }
                    }
                    catch { }
                    events.CompleteAdding();
                });
                reader.IsBackground = true;
                reader.Start();
                Thread drain = new Thread(delegate ()
                {
                    try
                    {
                        string line;
                        while ((line = process.StandardError.ReadLine()) != null) lock (errors) if (errors.Length < 4000) errors.AppendLine(line);
                    }
                    catch { }
                });
                drain.IsBackground = true;
                drain.Start();
                DateTime deadline = DateTime.UtcNow.AddSeconds(s.Seconds);
                // A write to the stdin of claude -p blocks once it stops reading and the pipe is full; the loop then never sees
                // its deadline. The watchdog ends the tree a little after it whatever the loop does: the write fails, the loop cuts.
                Timer watchdog = new Timer(delegate { run.WatchdogFired = true; job.Kill(); }, null, (s.Seconds + WatchdogSeconds) * 1000L, Timeout.Infinite);
                try
                {
                    Supervise(s, run, process, job, events, deadline);
                }
                finally
                {
                    watchdog.Dispose();
                    try { process.StandardInput.Close(); } catch { }
                    if (!process.WaitForExit(run.Outcome == "ended" ? 10000 : 0)) job.Kill();
                    process.WaitForExit(5000);
                    run.Ms = clock.ElapsedMilliseconds;
                    // A run stopped without its result counts its whole budget once the model had the task; before that
                    // nothing was sent to the model.
                    if (run.CostKind == "assumed" && !run.PromptSent) { run.CostKind = "estimate"; run.CostUsd = 0; }
                    else if (run.CostKind == "assumed") run.CostUsd = s.Usd;
                    if (run.Reason == "exit") lock (errors) run.Detail = Tail(errors.ToString(), 300);
                }
            }
            return run;
        }

        static void Supervise(PassSpec s, PassRun run, Process process, PassJob job,
            BlockingCollection<Dictionary<string, object>> events, DateTime deadline)
        {
            int ids = 0;
            Dictionary<string, object> answer;
            // 1. initialize: the mode of permissions and no commands.
            Send(process, Control("c" + (++ids), "initialize"));
            if (!Await(events, "c" + ids, deadline, out answer)) { Fail(run, process, deadline, "no-init", "initialize"); return; }
            string mode = Text(answer, "current_permission_mode");
            object commands = Value(answer, "commands");
            if (mode != "dontAsk" || (commands is System.Collections.ICollection && ((System.Collections.ICollection)commands).Count > 0))
            { Fail(run, "composition", "permission mode " + mode + ", commands " + Json.Serialize(commands)); return; }
            // 2. mcp_status until our server is connected: the only server, with exactly the tools of the pass.
            DateTime connect = DateTime.UtcNow.AddSeconds(Math.Min(s.ConnectSeconds, Math.Max(1, (deadline - DateTime.UtcNow).TotalSeconds)));
            while (true)
            {
                Send(process, Control("c" + (++ids), "mcp_status"));
                if (!Await(events, "c" + ids, deadline, out answer)) { Fail(run, process, deadline, "no-init", "mcp_status"); return; }
                object[] servers = List(Value(answer, "mcpServers"));
                string status = servers.Length == 1 ? Text(servers[0] as Dictionary<string, object>, "status") : "";
                if (servers.Length != 1 || Text(servers[0] as Dictionary<string, object>, "name") != s.Server
                    || (status != "connected" && status != "pending"))
                { Name(run, servers, s.Server); Fail(run, "composition", "servers " + Describe(servers)); return; }
                if (status == "connected")
                {
                    string[] tools = List(Value(servers[0] as Dictionary<string, object>, "tools"))
                        .Select(t => Text(t as Dictionary<string, object>, "name")).ToArray();
                    string diff = Differ(run, s.Tools, tools);
                    if (diff != "") { Fail(run, "composition", "tools of " + s.Server + ": " + diff); return; }
                    break;
                }
                if (DateTime.UtcNow > connect) { Fail(run, "composition", "server " + s.Server + " not connected"); return; }
                Thread.Sleep(250);
            }
            run.JobProcesses = job.ProcessIds().Length;
            if (run.JobProcesses < 2) { Fail(run, "composition", "the MCP server is not in the job of the pass"); return; }
            // 3. the first message, then system/init must say the same. The task counts as sent only once system/init came:
            // a write into the pipe succeeds whether claude -p reads it or not (a deaf one with a small first message), and
            // 2.1.325 sends system/init before its first request to the API, so a run without it spent nothing.
            Send(process, new Dictionary<string, object> { { "type", "user" }, { "message", new Dictionary<string, object> {
                { "role", "user" }, { "content", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", s.Prompt } } } } } } });
            bool init = false, login = false;
            int refused = 0;
            Dictionary<string, object> e;
            while (true)
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) { Cut(run, s, "seconds"); return; }
                if (!events.TryTake(out e, left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1)))
                {
                    if (events.IsCompleted) { Fail(run, "exit", ""); return; }
                    continue;
                }
                string type = Text(e, "type"), subtype = Text(e, "subtype");
                if (type == "system" && subtype == "init" && !init)
                {
                    init = true;
                    run.PromptSent = true;
                    run.Model = Text(e, "model");
                    string diff = Differ(run, s.Tools.Select(t => "mcp__" + s.Server + "__" + t).ToArray(),
                        List(Value(e, "tools")).Select(t => t as string).ToArray());
                    object[] servers = List(Value(e, "mcp_servers"));
                    if (servers.Length != 1 || Text(servers[0] as Dictionary<string, object>, "name") != s.Server
                        || Text(servers[0] as Dictionary<string, object>, "status") != "connected")
                    {
                        diff += (diff == "" ? "" : "; ") + "servers " + Describe(servers);
                        Name(run, servers, s.Server);
                    }
                    foreach (object p in List(Value(e, "plugins")))
                    {
                        Dictionary<string, object> plugin = p as Dictionary<string, object>;
                        if (Text(plugin, "path") != "builtin" || !s.Plugins.Contains(Text(plugin, "name")))
                        {
                            diff += (diff == "" ? "" : "; ") + "plugin " + Text(plugin, "name") + " (" + Text(plugin, "path") + ")";
                            run.Names.Add(Text(plugin, "name"));
                        }
                    }
                    if (Text(e, "permissionMode") != "dontAsk") diff += (diff == "" ? "" : "; ") + "permission mode " + Text(e, "permissionMode");
                    if (diff != "") { Fail(run, "composition", diff); return; }
                    continue;
                }
                if (!init && type != "control_response") { Fail(run, "composition", "an event before system/init: " + type + "/" + subtype); return; }
                if (type == "system" && subtype == "api_retry")
                {
                    string error = Text(e, "error");
                    if (error == "rate_limit" || error == "billing_error") { Held(run, s, error); return; }
                    // A key the API refuses is retried up to 10 times over minutes: no retry makes it valid.
                    // The first retry is let through: a subscription may refresh its token for it, not proven; the second
                    // (attempt 2, or the second such event of a build without the attempt) comes 0.5-1 s later and ends the pass.
                    // Only an event without its attempt is counted, and an answer of the model between two of them resets the
                    // count: a token that expires again later in the pass is let through once more, as the first time.
                    if (error == "authentication_failed" || Int(Value(e, "error_status")) == 401)
                    {
                        int attempt = Int(Value(e, "attempt"));
                        if (attempt >= 2 || (attempt <= 0 && ++refused >= 2)) { Login(run, error); return; }
                    }
                    continue;
                }
                if (type == "assistant")
                {
                    if (Text(e, "error") == "") refused = 0;
                    // Not logged in at all: the answer carries authentication_failed, the result is_error without a status.
                    if (Text(e, "error") == "authentication_failed") login = true;
                    foreach (object part in List(Value(Value(e, "message") as Dictionary<string, object>, "content")))
                        if (Text(part as Dictionary<string, object>, "type") == "tool_use") run.ToolCalls++;
                    // --max-turns is the hard limit; two calls past it the bridge stops the run itself.
                    if (run.ToolCalls > s.Turns + 2) { Cut(run, s, "turns"); return; }
                    continue;
                }
                if (type == "result")
                {
                    run.Turns = Int(Value(e, "num_turns"));
                    // The usage and the price of the result (2.1.325: usage.input_tokens, output_tokens, cache_read_input_tokens,
                    // cache_creation_input_tokens; total_cost_usd): without either the cost is unknown, never an estimate of 0.
                    Dictionary<string, object> usage = Value(e, "usage") as Dictionary<string, object>;
                    object price = Value(e, "total_cost_usd");
                    run.InputTokens = Long(Value(usage, "input_tokens"));
                    run.OutputTokens = Long(Value(usage, "output_tokens"));
                    run.CacheReadTokens = Long(Value(usage, "cache_read_input_tokens"));
                    run.CacheWriteTokens = Long(Value(usage, "cache_creation_input_tokens"));
                    bool priced = usage != null && price != null && !(price is string) && !(price is bool);
                    run.CostUsd = priced ? Double(price) : 0;
                    run.CostKind = priced ? "estimate" : "unknown";
                    run.ResultText = Tail(Text(e, "result"), 500);
                    foreach (object d in List(Value(e, "permission_denials")))
                        run.Denials.Add(Text(d as Dictionary<string, object>, "tool_name"));
                    bool isError = Value(e, "is_error") is bool && (bool)Value(e, "is_error");
                    int status = Int(Value(e, "api_error_status"));
                    if (!isError) { run.Outcome = "ended"; run.Reason = ""; }
                    else if (status == 429 || status == 402) { run.Outcome = "held"; run.Reason = "account-limit"; run.Detail = status.ToString(); }
                    else if (login || status == 401) { run.Outcome = "failed"; run.Reason = "login"; run.Detail = Tail(run.ResultText, 300); }
                    else if (subtype == "error_max_turns") { run.Outcome = "cut"; run.Reason = "turns"; }
                    else if (subtype == "error_max_budget_usd") { run.Outcome = "cut"; run.Reason = "budget"; }
                    else { run.Outcome = "failed"; run.Reason = "error"; run.Detail = subtype + (status > 0 ? " " + status : ""); }
                    return;
                }
            }
        }

        static void Fail(PassRun run, string reason, string detail) { run.Outcome = "failed"; run.Reason = reason; run.Detail = Tail(detail, 300); }
        static void Fail(PassRun run, Process process, DateTime deadline, string reason, string detail)
        {
            if (DateTime.UtcNow >= deadline) { run.Outcome = "cut"; run.Reason = "seconds"; return; }
            Fail(run, process.HasExited ? "exit" : reason, detail);
        }
        static void Cut(PassRun run, PassSpec s, string reason) { run.Outcome = "cut"; run.Reason = reason; run.CostKind = "assumed"; run.CostUsd = s.Usd; }
        static void Held(PassRun run, PassSpec s, string detail) { run.Outcome = "held"; run.Reason = "account-limit"; run.Detail = detail; run.CostKind = "assumed"; run.CostUsd = s.Usd; }
        // claude -p of this computer is not signed in, or its key is refused: a refused request costs nothing, a pass that had
        // made calls before keeps its whole budget assumed.
        static void Login(PassRun run, string detail)
        {
            run.Outcome = "failed"; run.Reason = "login"; run.Detail = Tail(detail, 300);
            if (run.ToolCalls == 0) { run.CostKind = "estimate"; run.CostUsd = 0; }
        }

        // Whether the line reached the pipe of claude -p (a task never written is no task sent).
        static bool Send(Process process, Dictionary<string, object> message)
        {
            try { process.StandardInput.WriteLine(Json.Serialize(message)); process.StandardInput.Flush(); return true; } catch { return false; }
        }

        static Dictionary<string, object> Control(string id, string subtype)
        {
            return new Dictionary<string, object> { { "type", "control_request" }, { "request_id", id },
                { "request", new Dictionary<string, object> { { "subtype", subtype } } } };
        }

        // The answer of one control request; any other event before it breaks the order of the start.
        static bool Await(BlockingCollection<Dictionary<string, object>> events, string id, DateTime deadline,
            out Dictionary<string, object> answer)
        {
            answer = null;
            Dictionary<string, object> e;
            while (DateTime.UtcNow < deadline)
            {
                if (!events.TryTake(out e, TimeSpan.FromMilliseconds(500))) { if (events.IsCompleted) return false; continue; }
                Dictionary<string, object> response = Value(e, "response") as Dictionary<string, object>;
                if (Text(e, "type") != "control_response" || Text(response, "request_id") != id) continue;
                if (Text(response, "subtype") != "success") return false;
                answer = Value(response, "response") as Dictionary<string, object> ?? new Dictionary<string, object>();
                return true;
            }
            return false;
        }

        // The difference for the journal; the names that differ go to the reason the person reads.
        static string Differ(PassRun run, string[] expected, string[] actual)
        {
            run.Names.AddRange(actual.Except(expected).Concat(expected.Except(actual)).Where(n => !string.IsNullOrEmpty(n)));
            return Difference(expected, actual);
        }

        // The servers of a session that is not ours alone: the others by name, ours when it is missing or not connected.
        static void Name(PassRun run, object[] servers, string ours)
        {
            foreach (object x in servers)
            {
                string name = Text(x as Dictionary<string, object>, "name");
                if (name != ours && name != "") run.Names.Add(name);
            }
            if (run.Names.Count == 0) run.Names.Add(ours);
        }

        public static string Difference(string[] expected, string[] actual)
        {
            string[] missing = expected.Except(actual).ToArray(), extra = actual.Except(expected).ToArray();
            List<string> parts = new List<string>();
            if (extra.Length > 0) parts.Add("extra " + string.Join(", ", extra));
            if (missing.Length > 0) parts.Add("missing " + string.Join(", ", missing));
            return string.Join("; ", parts);
        }

        static string Describe(object[] servers)
        {
            return string.Join(", ", servers.Select(x => Text(x as Dictionary<string, object>, "name") + " " + Text(x as Dictionary<string, object>, "status")));
        }

        static object Value(Dictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) ? v : null; }
        static string Text(Dictionary<string, object> d, string key) { object v = Value(d, key); return v == null ? "" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture); }
        static object[] List(object v) { System.Collections.ArrayList a = v as System.Collections.ArrayList; return a != null ? a.ToArray() : (v as object[] ?? new object[0]); }
        static int Int(object v) { try { return v == null ? 0 : Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return 0; } }
        static double Double(object v) { try { return v == null ? 0 : Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return 0; } }
        static long Long(object v) { try { return v == null ? 0 : Math.Max(0, Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture)); } catch { return 0; } }
        static string Tail(string text, int cap) { text = text ?? ""; return text.Length <= cap ? text : text.Substring(text.Length - cap); }
    }

    // ---- the files of a pass: the ticket and the outbox under DPAPI of the Windows user, the signature of /pass ------------
    public static class PassFiles
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AgentAYa.pass.1");

        public static void Write(string path, Dictionary<string, object> value)
        {
            byte[] bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(Json.Serialize(value)), Entropy, DataProtectionScope.CurrentUser);
            string next = path + ".new";
            File.WriteAllBytes(next, bytes);
            if (File.Exists(path)) File.Replace(next, path, null); else File.Move(next, path);
        }

        public static Dictionary<string, object> Read(string path)
        {
            try
            {
                byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
                return Json.DeserializeObject(Encoding.UTF8.GetString(plain)) as Dictionary<string, object>;
            }
            catch { return null; }
        }

        public static string Hex(byte[] bytes)
        {
            StringBuilder b = new StringBuilder(bytes.Length * 2);
            foreach (byte x in bytes) b.Append(x.ToString("x2"));
            return b.ToString();
        }

        public static string Sha256Hex(byte[] bytes) { using (SHA256 h = SHA256.Create()) return Hex(h.ComputeHash(bytes)); }

        // X-Aya-Pass = hex HMAC-SHA256(token, passId|seq|sha256 hex of the body as sent); the key is the token as text (UTF-8).
        public static string Sign(string token, string passId, long seq, byte[] body)
        {
            using (HMACSHA256 h = new HMACSHA256(Encoding.UTF8.GetBytes(token ?? "")))
                return Hex(h.ComputeHash(Encoding.UTF8.GetBytes(passId + "|" + seq.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + Sha256Hex(body))));
        }

        public static bool FixedEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static bool Alive(int pid)
        {
            try { using (Process p = Process.GetProcessById(pid)) return !p.HasExited; } catch { return false; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ProcessEntry
        {
            public uint Size, Usage, ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId, Threads, ParentProcessId;
            public int PriorityBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
        static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
        static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        // The processes above this one, the nearest first, at most depth of them (a snapshot of Windows: no WMI, no rights).
        public static int[] Ancestors(int pid, int depth)
        {
            Dictionary<int, int> parents = new Dictionary<int, int>();
            IntPtr snapshot = CreateToolhelp32Snapshot(2, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return new int[0];
            try
            {
                ProcessEntry e = new ProcessEntry();
                e.Size = (uint)Marshal.SizeOf(typeof(ProcessEntry));
                if (Process32First(snapshot, ref e))
                    do { parents[(int)e.ProcessId] = (int)e.ParentProcessId; } while (Process32Next(snapshot, ref e));
            }
            finally { CloseHandle(snapshot); }
            List<int> chain = new List<int>();
            int current = pid, parent;
            while (chain.Count < depth && parents.TryGetValue(current, out parent) && parent != 0 && !chain.Contains(parent))
            {
                chain.Add(parent);
                current = parent;
            }
            return chain.ToArray();
        }

        // claude.exe of this session: the process that started the bridge when it is the command line of Claude Code (not the
        // Desktop application, whose window is Claude.exe too), else claude.exe on the PATH, else the user's .local\bin.
        public static string FindClaude()
        {
            try
            {
                int[] up = Ancestors(Process.GetCurrentProcess().Id, 1);
                if (up.Length == 1)
                    using (Process p = Process.GetProcessById(up[0]))
                    {
                        string exe = p.MainModule.FileName;
                        if (Path.GetFileName(exe).Equals("claude.exe", StringComparison.OrdinalIgnoreCase)
                            && exe.IndexOf("\\AnthropicClaude\\", StringComparison.OrdinalIgnoreCase) < 0) return exe;
                    }
            }
            catch { }
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    string d = dir.Trim().Trim('"');
                    if (d != "" && Path.IsPathRooted(d) && File.Exists(Path.Combine(d, "claude.exe"))) return Path.Combine(d, "claude.exe");
                }
                catch { }
            }
            string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
            return File.Exists(local) ? local : null;
        }
    }

    // ---- the host of the passes in the bridge that holds the port of the link -- A thread of its own (the loop of
    // PowerShell waits on Claude's input): goal_due FirstSeconds after 1C connected, then every minute or at the next time 1C
    // names (at most 15 minutes); one pass at a time; the ticket of the pass for the child bridge; claude -p by PassProcess; the
    // calls of the child relayed by /pass with the mark of the pass, a Masker of the pass and the check of injections; the
    // outcome kept in the outbox until 1C has it. Texts are those of texts.json pass.
    public sealed class PassHost
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        static readonly System.Text.RegularExpressions.Regex Hex64 = new System.Text.RegularExpressions.Regex("^[0-9a-f]{64}$");
        static readonly System.Text.RegularExpressions.Regex AnyHex64 = new System.Text.RegularExpressions.Regex("[0-9a-fA-F]{64}");
        static readonly System.Text.RegularExpressions.Regex Day = new System.Text.RegularExpressions.Regex("^\\d{4}-\\d{2}-\\d{2}$");
        static readonly System.Text.RegularExpressions.Regex AgentRef = new System.Text.RegularExpressions.Regex("^Справочник\\.aya_Agents:[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\\z");
        static readonly System.Text.RegularExpressions.Regex Placeholder = new System.Text.RegularExpressions.Regex("\\{(\\w+)\\}");
        public const string ReportTool = "aya_pass_report";
        // The drafts of a pass: aya_pass_draft takes the arguments of aya_draft and goes to 1C as draft with the mark of
        // the pass. Only bank documents (upd.* go past PassGate of 1C, settings and rule never), never more than a
        // day of a plan (MostDrafts) whatever 1C says is left.
        public const string DraftTool = "aya_pass_draft";
        static readonly string[] DraftKinds = { "bank.fill" };
        // The fields of a bank.fill a pass may give (tools.json, aya_draft): the rest never reaches 1C.
        static readonly string[] DraftFields = { "counterparty", "contract", "cashFlowItem", "vatRate" };
        const int MostDrafts = 100;
        // A pass relays only tools that read; these never, whatever 1C lists (the gateway of 1C refuses them by the mark too).
        static readonly string[] Never = { "aya_confirm", "aya_install", "aya_inbox", "aya_setup", "aya_activate", "aya_goal",
            "aya_propose", "aya_draft", "aya_unlink", "aya_pair_start", "aya_status", "aya_ping" };
        // The tools a pass may read with: a tool of the engine that reads but is not named there is left out too.
        static readonly string[] PassTools = { "aya_query", "aya_find", "aya_readiness" };
        // The model of a pass goes into --model: up to 100 characters of letters, digits and . _ - : @ / [ ] (a Vertex id
        // claude-...@20250929, a route of a proxy agy/claude-...), never a flag, a space or a line break.
        static readonly System.Text.RegularExpressions.Regex ModelName = new System.Text.RegularExpressions.Regex(@"^[A-Za-z0-9][A-Za-z0-9._:@/\[\]-]{0,99}\z");
        // The least budget --max-budget-usd can carry: four decimals (Arguments), so less would become 0.
        const double LeastUsd = 0.0001;
        // The built-in plugins (path «builtin») of Claude Code 2.1.325 and of 2.1.327, which added cc-plugin-telemetry: another
        // one fails the composition until it is known.
        public static readonly string[] BuiltinPlugins = { "cc-plugin-agents-md", "cc-plugin-privacy", "cc-plugin-plugin-authoring",
            "cc-plugin-telemetry" };
        const int MostFindings = 20, MostNumbers = 100000;

        sealed class Active
        {
            public string PassId, Token, LinkId, Agent;
            public DateTime Since;
            public string[] Listed;
            public long Seq;
            public int Calls, Outside, Turns = 30;
            public string[] Kinds = new string[0];   // the kinds of drafts of this pass; none - aya_pass_draft is not listed
            public int DraftsLeft, Drafts;           // what 1C said is left for the pass, and the drafts made or being made
            public string Kill;
            public Process Process;
            public readonly Masker Masker = new Masker();
            public Dictionary<string, object> Report;
            public readonly List<object> Reads = new List<object>();
            public readonly List<object> Injections = new List<object>();
            public readonly HashSet<decimal> Numbers = new HashSet<decimal>();
        }

        readonly Link link;
        readonly Journal journal;
        readonly Injection injection;
        readonly string folder, script, version;
        readonly Dictionary<string, object> texts;
        public string[] Claude;                      // the command of claude -p: the exe and its leading arguments; null - not found
        public string[] ReadTools = new string[0];   // the engine tools that read (tools.json): a ticket lists only these
        public string[] AllTools = new string[0];    // every tool of Agent aYa: what a pass does not list is disallowed
        public bool Managed, Isolated = true;
        public int CallTimeoutMs = 30000, AnswerCap = 40000, FirstSeconds = 120, EverySeconds = 60, FlushSeconds = 60, ConnectSeconds = 60;
        public int OutboxDays = 7;
        public int MaskSeconds = 10;                 // the whole masking of what 1C says of a pass (AYA_MASK_SECONDS 1..10 for checks)
        public string InjectionNote = "";
        public string UncheckedNote = "";            // texts.json injection.unchecked: {0} how many texts, {1} where

        readonly object sync = new object(), flushing = new object();
        Active current;
        volatile bool silent, soon;
        bool noClaude;
        // The outcomes 1C did not take for a reason other than silence: the tries so far and the time of the next one.
        readonly Dictionary<string, KeyValuePair<int, DateTime>> retries = new Dictionary<string, KeyValuePair<int, DateTime>>();
        string said = "";
        DateTime connectedAt = DateTime.MinValue, dueAt = DateTime.MinValue, flushAt = DateTime.MinValue;

        public PassHost(Link link, Journal journal, Injection injection, string dataDir, string script, string version, string textsJson)
        {
            this.link = link;
            this.journal = journal;
            this.injection = injection;
            folder = Path.Combine(dataDir, "passes");
            this.script = script;
            this.version = version;
            Dictionary<string, object> all = Json.DeserializeObject(textsJson) as Dictionary<string, object>;
            texts = Value(all, "pass") as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        public bool Running { get { lock (sync) return current != null; } }

        // The pass that runs now, for aya_status (passRunning): since when (UTC) and which agent; never its token, ticket or data.
        public Dictionary<string, object> RunningPass()
        {
            lock (sync)
            {
                if (current == null) return null;
                return new Dictionary<string, object> {
                    { "since", current.Since.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) },
                    { "agent", current.Agent } };
            }
        }
        public bool Silent { get { return silent; } }
        public string Folder { get { return folder; } }

        // «Запустить сейчас» (aya_goal with agent and run true): 1C hands the pass of a model agent out at the next goal_due,
        // asked at the next tick instead of at the time 1C named.
        public void Soon() { soon = true; }

        // A ping that names modelPasses: the engine knows the passes, goal_due is asked again.
        public void SawModelPasses()
        {
            if (!silent) return;
            silent = false;
            dueAt = DateTime.MinValue;
            Say("goal_due", "the engine knows passes again");
        }

        public void Start()
        {
            try { Clean(); } catch (Exception e) { Say("clean", e.Message); }
            if (!ClaudeReady()) { Note("claude", ClaudeMissing(), false); noClaude = true; }
            link.PassHandler = Route;
            Thread loop = new Thread(Loop);
            loop.IsBackground = true;
            loop.Name = "aya-passes";
            loop.Start();
        }

        void Loop()
        {
            while (true)
            {
                try { Tick(); } catch (Exception e) { Say("loop", e.Message); }
                Thread.Sleep(1000);
            }
        }

        void Tick()
        {
            Dictionary<string, object> state = link.State();
            // Only the bridge that holds the port of the link runs passes (decision 131), and only while 1C polls it. A
            // «Запустить сейчас» heard while this bridge holds no link is dropped: kept, it would skip the first wait and the
            // backoff of a link this bridge takes later; 1C hands the pass out at its own next poll.
            if (!link.IsListening || Convert.ToString(state["state"]) != "connected") { connectedAt = DateTime.MinValue; soon = false; return; }
            DateTime now = DateTime.UtcNow;
            if (connectedAt == DateTime.MinValue)
            {
                connectedAt = now;
                if (dueAt < now.AddSeconds(FirstSeconds)) dueAt = now.AddSeconds(FirstSeconds);
            }
            if (soon) { soon = false; if (dueAt > now) dueAt = now; }
            if (now >= flushAt) { flushAt = now.AddSeconds(FlushSeconds); Flush(); }
            // Without claude.exe a pass would only fail (three failures stop the agent): 1C is not asked, its tick skips the slot.
            bool ready = ClaudeReady();
            if (!ready && !noClaude) Note("claude", ClaudeMissing(), false);
            noClaude = !ready;
            if (!ready || silent || now < dueAt) return;
            lock (sync) if (current != null) return;
            Due(Convert.ToString(state["linkId"]), now);
        }

        // For aya_status: why this computer runs no pass of an agent with a goal; "" when claude.exe is there or the engine of
        // the base has no passes.
        public string PassProblem { get { return silent || ClaudeReady() ? "" : ClaudeMissing(); } }

        bool ClaudeReady()
        {
            string[] claude = Claude;
            try { return claude != null && claude.Length > 0 && File.Exists(claude[0]); } catch { return false; }
        }

        string ClaudeMissing()
        {
            string[] claude = Claude;
            return "claude.exe not found" + (claude != null && claude.Length > 0 ? ": " + claude[0] : "") + " - no passes are asked for";
        }

        void Due(string linkId, DateTime now)
        {
            Dictionary<string, object> args = new Dictionary<string, object> { { "bridge", new Dictionary<string, object> {
                { "version", version }, { "policy", new Dictionary<string, object> { { "managed", Managed }, { "isolated", Isolated } } } } } };
            PendingCall call = link.CallLink("goal_due", args, CallTimeoutMs, linkId);
            if (!call.Ok)
            {
                string error = UncodeText(call.Error ?? "");
                if (error.IndexOf("Unknown tool", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    silent = true;
                    Say("goal_due", "the engine knows no passes: silent until a ping names modelPasses");
                    return;
                }
                bool absent = error.StartsWith("1C did not answer") || error.StartsWith("1C is not connected");
                // 1 and 5 intervals of goal_due (60 s and 300 s at work): a seam of the tests shortens the wait with the interval.
                dueAt = now.AddSeconds(absent ? EverySeconds : 5 * EverySeconds);
                if (!absent) Say("goal_due", Journal.Failure(Scrub(error)));
                return;
            }
            // The code of a person's yes is no part of a pass: cut before the task reaches the first message.
            Uncode(call.Result);
            Dictionary<string, object> answer = call.Result as Dictionary<string, object>;
            dueAt = now.AddSeconds(EverySeconds);
            DateTime next;
            if (DateTime.TryParse(Text(answer, "next"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out next))
                dueAt = next < now.AddSeconds(EverySeconds) ? now.AddSeconds(EverySeconds) : next > now.AddMinutes(15) ? now.AddMinutes(15) : next;
            object[] passes = List(Value(answer, "passes"));
            if (passes.Length == 0) return;
            Dictionary<string, object> pass = passes[0] as Dictionary<string, object>;
            Guid id;
            if (pass == null || !Guid.TryParse(Text(pass, "passId"), out id) || !Hex64.IsMatch(Text(pass, "token")))
            {
                Say("goal_due", "a pass without its id or token");
                return;
            }
            // The agent is told in aya_status only in its own form (a reference of aya_Agents), never another text of 1C.
            string agent = Text(pass, "agent");
            Active a = new Active { PassId = id.ToString(), Token = Text(pass, "token"), LinkId = linkId,
                Agent = AgentRef.IsMatch(agent) ? agent : "", Since = DateTime.UtcNow };
            List<string> listed = new List<string>(), dropped = new List<string>();
            foreach (object t in List(Value(pass, "tools")))
            {
                string name = t as string;
                if (name == null || listed.Contains(name)) continue;
                if (PassTools.Contains(name) && ReadTools.Contains(name) && !Never.Contains(name)) listed.Add(name); else dropped.Add(name);
            }
            if (dropped.Count > 0) Note("goal_due", a.PassId + ": not tools of a pass, left out: " + string.Join(", ", dropped), false);
            // Drafts only for a pass at L3 in a copy of the base (a working base takes L1), of the kinds a pass may draft, while
            // 1C says some are left; 1C checks the same by the mark of every draft.
            Dictionary<string, object> drafts = Value(pass, "drafts") as Dictionary<string, object>;
            string[] kinds = List(Value(drafts, "kinds")).Select(k => k as string).Where(k => k != null && DraftKinds.Contains(k)).Distinct().ToArray();
            int left = Clamp(Int(Value(drafts, "left")), 0, MostDrafts);
            if (Text(pass, "level") == "L3" && Text(pass, "baseMode") == "copy" && kinds.Length > 0 && left > 0)
            {
                a.Kinds = kinds;
                a.DraftsLeft = left;
                listed.Add(DraftTool);
            }
            listed.Add(ReportTool);
            a.Listed = listed.ToArray();
            lock (sync) current = a;
            Thread run = new Thread(delegate () { Pass(a, pass); });
            run.IsBackground = true;
            run.Name = "aya-pass";
            run.Start();
        }

        void Pass(Active a, Dictionary<string, object> pass)
        {
            string dir = Path.Combine(folder, a.PassId), ticket = Path.Combine(folder, a.PassId + ".json");
            Dictionary<string, object> end;
            try { end = Execute(a, pass, dir, ticket); }
            catch (Exception e)
            {
                Note("pass", a.PassId + ": " + e.Message, false);
                end = End(a, null, "failed", Why("error"), pass);
            }
            try { Keep(a, end); }
            catch (Exception e) { Note("goal_pass_end", a.PassId + ": the outcome not kept: " + Scrub(e.Message), false); }
            lock (sync) current = null;
            TryDelete(ticket);
            TryDelete(ticket + ".new");
            flushAt = DateTime.MinValue;
            // The folder is the working folder of claude -p: a process of the tree still going holds it for a moment, and a
            // folder without its ticket waits 10 minutes for the sweep of the next bridge.
            DeleteDir(dir, 10);
        }

        Dictionary<string, object> Execute(Active a, Dictionary<string, object> pass, string dir, string ticketPath)
        {
            // The goal, the title and the organization are a string, or {pd, value} where they hold personal data: anything
            // else is a pass out of the contract, failed before claude -p (a map would reach the first message as the name of its
            // type).
            string shapeless = new[] { "goal", "title", "organization" }.FirstOrDefault(key => !PlainOrMarked(Value(pass, key)));
            if (shapeless != null)
            {
                Note("pass", a.PassId + ": the " + shapeless + " of the pass is neither a string nor {pd, value}", false);
                return End(a, null, "failed", Why("contract") + ": " + shapeless, pass);
            }
            // The hash is of the text of the goal, the value of a marked one.
            string goal = Plain(Value(pass, "goal"));
            if (!PassFiles.FixedEquals(PassFiles.Sha256Hex(Encoding.UTF8.GetBytes(goal)), Text(pass, "goalHash").ToLowerInvariant()))
                return End(a, null, "failed", Why("goal"), pass);
            Dictionary<string, object> budget = Value(pass, "budget") as Dictionary<string, object>;
            int minutes = Clamp(Int(Value(budget, "minutes")), 1, 60);
            a.Turns = Clamp(Int(Value(budget, "turns")), 1, 200);
            double usd = Double(Value(budget, "usd"));
            if (!(usd >= LeastUsd)) return End(a, null, "failed", Why("noBudget"), pass);
            string model = Text(budget, "model");
            if (model != "" && !ModelName.IsMatch(model)) return End(a, null, "failed", Why("model"), pass);
            if (!ClaudeReady()) { Note("claude", ClaudeMissing(), false); return End(a, null, "failed", Why("start"), pass); }
            string prompt;
            // A masking that runs past its time is no first message either: one match past Masker.MatchTimeout or the whole
            // masking past MaskSeconds - minutes of masking would eat the lease of the pass in 1C.
            Masker.StartBudget(TimeSpan.FromSeconds(Clamp(MaskSeconds, 1, 10)));
            try { prompt = Prompt(a, pass); }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException e)
            {
                Note("pass", a.PassId + ": the masking of what 1C says of the pass ran past " + e.MatchTimeout.TotalSeconds + " s"
                    + (e.Pattern == Masker.BudgetPattern ? " in all" : " in one match"), false);
                return End(a, null, "failed", Why("task"), pass);
            }
            finally { Masker.EndBudget(); }
            if (prompt == null)
            {
                Note("pass", a.PassId + ": what 1C says of the pass does not fit the ceiling of an answer (" + AnswerCap + ") even cut", false);
                return End(a, null, "failed", Why("task"), pass);
            }
            Directory.CreateDirectory(dir);
            string mcp = Path.Combine(dir, "mcp.json");
            string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            Dictionary<string, object> server = new Dictionary<string, object> { { "type", "stdio" }, { "command", powershell },
                { "args", new object[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "--pass", ticketPath } } };
            File.WriteAllText(mcp, Json.Serialize(new Dictionary<string, object> { { "mcpServers", new Dictionary<string, object> { { "aya", server } } } }), new UTF8Encoding(false));
            Dictionary<string, object> ticket = new Dictionary<string, object> {
                { "passId", a.PassId }, { "linkId", a.LinkId }, { "token", a.Token }, { "tools", a.Listed }, { "level", Text(pass, "level") },
                { "expiresAt", DateTime.UtcNow.AddMinutes(minutes + 2).ToString("o") }, { "parentPid", Process.GetCurrentProcess().Id },
                { "address", link.Address }, { "port", link.Port }, { "callMs", CallTimeoutMs + 15000 }, { "claudePid", 0 } };
            PassFiles.Write(ticketPath, ticket);
            PassSpec s = new PassSpec
            {
                Exe = Claude[0], Leading = Claude.Skip(1).ToArray(), WorkDir = dir, McpConfig = mcp, Model = model,
                Turns = a.Turns, Usd = Math.Min(usd, 20), Seconds = minutes * 60, ConnectSeconds = ConnectSeconds, Tools = a.Listed,
                Disallowed = AllTools.Where(t => !a.Listed.Contains(t)).ToArray(), Plugins = BuiltinPlugins,
                AppendSystemPrompt = Str(texts, "instructions"), Prompt = prompt
            };
            PassRun run = PassProcess.Run(s, delegate (Process p)
            {
                lock (a) a.Process = p;
                ticket["claudePid"] = p.Id;
                PassFiles.Write(ticketPath, ticket);
            });
            string outcome, why, kill;
            lock (a) kill = a.Kill;
            if (kill != null) { outcome = "failed"; why = kill; }
            else if (run.Outcome == "ended")
            {
                if (a.Report == null) { outcome = "failed"; why = Why("noReport"); }
                else { outcome = Text(a.Report, "outcome"); why = Text(a.Report, "why"); }
            }
            else if (run.Outcome == "held") { outcome = "held"; why = Why("account"); }
            else if (run.Outcome == "cut") { outcome = "cut"; why = Why(run.Reason); }
            else
            {
                // The person reads the reason in Russian; the names of what differs are identifiers. The detail is for the
                // journal. A composition of the session that is not the one checked is no failure of the goal: 1C holds it
                // (held), so that the fuse of three failures in a row does not stop an agent for the state of this computer.
                outcome = run.Reason == "composition" ? "held" : "failed";
                why = Why(run.Reason) + (run.Reason == "composition" && run.Names.Count > 0 ? ": " + string.Join(", ", run.Names.Distinct()) : "");
            }
            if (run.Detail != "") Note("pass", a.PassId + ": " + run.Outcome + " " + run.Reason + ": " + run.Detail, run.Outcome == "ended");
            return End(a, run, outcome, why, pass);
        }

        // The text of a value PlainOrMarked passed: the string, or the value of {pd, value}; none is empty.
        static string Plain(object value)
        {
            Dictionary<string, object> marked = value as Dictionary<string, object>;
            return (marked != null ? marked["value"] as string : value as string) ?? "";
        }

        // A plain string of a pass (none counts as empty) or a value 1C marked: exactly {pd, value} with a string value.
        static bool PlainOrMarked(object value)
        {
            if (value == null || value is string) return true;
            Dictionary<string, object> marked = value as Dictionary<string, object>;
            return marked != null && marked.Count == 2 && marked.ContainsKey("pd") && marked["pd"] is string
                && marked.ContainsKey("value") && (marked["value"] == null || marked["value"] is string);
        }

        // The values a masker labelled already, as labels in every plain string of a value (MaskWhole: whole tokens, never inside
        // a label, a reference or a date, the longest first).
        static object Known(Masker m, object value)
        {
            string text = value as string;
            if (text != null) return m.MaskWhole(text, false);
            Dictionary<string, object> map = value as Dictionary<string, object>;
            if (map != null) return map.ToDictionary(p => p.Key, p => Known(m, p.Value));
            System.Collections.IEnumerable list = value as System.Collections.IEnumerable;
            if (list != null) return list.Cast<object>().Select(v => Known(m, v)).ToArray();
            return value;
        }

        string Prompt(Active a, Dictionary<string, object> pass)
        {
            // What 1C says of the pass is data as any answer of a tool: personal data as labels of the pass, the texts
            // checked for injections (the findings go into the outcome). The goal stays as the person said it, a value of two words or
            // more (or with a run of 9 digits) that 1C marked elsewhere as its label.
            // A goal 1C marked is personal data as a whole: its label, as the title's; a plain goal is shown below as the person said it.
            object goalValue = Value(pass, "goal");
            bool goalMarked = goalValue is Dictionary<string, object>;
            Dictionary<string, object> data = new Dictionary<string, object> {
                { "title", Value(pass, "title") ?? "" }, { "organization", Value(pass, "organization") ?? "" },
                { "freshness", Value(Value(pass, "freshness") as Dictionary<string, object>, "text") ?? "" },
                { "task", Value(pass, "task") ?? new Dictionary<string, object>() } };
            if (goalMarked) data["goal"] = goalValue;
            // A value 1C marked in one place and gave plain in another (the organization «ИП Иванов...» plain, the same name
            // marked in the task) is a label everywhere in the first message, as a whole token only.
            Injection.Result r = injection.Check(Known(a.Masker, a.Masker.Mask(data)), "goal_due");
            Collect(a, r);
            // The model reads of it no more than the check read (ReadUpTo is the ceiling of an answer): cut as an answer of a
            // tool is, so a text past the ceiling never reaches the model unchecked. What cannot be cut to it (a long text under
            // a key the cut keeps, a map of thousands of numbers) is no first message: the pass fails before claude -p.
            Dictionary<string, object> shown = null;
            try { shown = Json.DeserializeObject(link.Capped(Json.Serialize(r.Value), AnswerCap, "goal_due")) as Dictionary<string, object>; } catch { }
            if (shown == null) return null;
            Dictionary<string, object> values = new Dictionary<string, object> {
                { "title", Text(shown, "title") }, { "organization", Text(shown, "organization") }, { "goal", goalMarked ? Text(shown, "goal") : a.Masker.MaskWhole(Text(pass, "goal"), true) },
                { "level", Text(pass, "level") }, { "trigger", Text(pass, "trigger") }, { "baseMode", Text(pass, "baseMode") },
                { "freshness", Text(shown, "freshness") }, { "task", Json.Serialize(Value(shown, "task") ?? new Dictionary<string, object>()) },
                { "report", ReportTool } };
            // One pass over the template: a brace in the goal or the title stays as the person wrote it.
            string prompt = Placeholder.Replace(Str(texts, "prompt"), delegate (System.Text.RegularExpressions.Match m)
            {
                object v;
                return values.TryGetValue(m.Groups[1].Value, out v) ? Convert.ToString(v) : m.Value;
            });
            // What the check found, what it read only in part and what was cut, each said once.
            Func<List<object>, string> fields = list => string.Join(", ", list.Select(f => f as string ?? Text(f as Dictionary<string, object>, "field")).Where(f => f != "").Distinct());
            if (r.Findings.Count > 0) prompt += "\n" + Str(texts, "promptInjection").Replace("{fields}", fields(r.Findings));
            if (r.Partly.Count > 0) prompt += "\n" + Str(texts, "promptPartly").Replace("{fields}", fields(r.Partly));
            if (r.Skipped > 0) prompt += "\n" + Str(texts, "promptUnchecked").Replace("{fields}", fields(r.Unread));
            if (Text(shown, "truncated") != "") prompt += "\n" + Str(texts, "promptCut").Replace("{truncated}", Text(shown, "truncated"));
            // The drafts the pass may make, said once: their kinds and number, each waiting for a person's yes.
            if (a.DraftsLeft > 0)
                prompt += "\n" + Str(texts, "promptDrafts").Replace("{draft}", DraftTool).Replace("{kinds}", string.Join(", ", a.Kinds))
                    .Replace("{left}", a.DraftsLeft.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return prompt;
        }

        // The arguments of goal_pass_end: the labels of the pass back to values, an amount only when the answers of the pass had it.
        Dictionary<string, object> End(Active a, PassRun run, string outcome, string why, Dictionary<string, object> pass)
        {
            Dictionary<string, object> report = new Dictionary<string, object> { { "summary", "" }, { "findings", new object[0] }, { "freshTill", "" } };
            int dropped = 0;
            Dictionary<string, object> said;
            lock (a) said = a.Report;
            if (said != null)
            {
                report["summary"] = Said(a, Text(said, "summary"), 500);
                List<object> findings = new List<object>();
                foreach (object f in List(Value(said, "findings")))
                {
                    Dictionary<string, object> one = f as Dictionary<string, object>;
                    if (one == null) continue;
                    Dictionary<string, object> kept = new Dictionary<string, object> { { "object", Plain(a, Text(one, "object"), 200) },
                        { "reason", Said(a, Text(one, "reason"), 300) } };
                    // amount and date are null when the finding has none: the key is always there, never 0 or "".
                    object amount = Value(one, "amount");
                    decimal value;
                    kept["amount"] = null;
                    if (amount != null)
                    {
                        bool known;
                        lock (a) known = Number(amount, out value) && a.Numbers.Contains(value);
                        if (known) kept["amount"] = value; else dropped++;
                    }
                    string date = Text(one, "date");
                    kept["date"] = Day.IsMatch(date) ? date : null;
                    findings.Add(kept);
                }
                report["findings"] = findings.ToArray();
                string fresh = Text(said, "freshTill");
                report["freshTill"] = Day.IsMatch(fresh) ? fresh : "";
            }
            Dictionary<string, object> budget = Value(pass, "budget") as Dictionary<string, object>;
            object[] reads, injections;
            lock (a) { reads = a.Reads.ToArray(); injections = a.Injections.ToArray(); }
            return new Dictionary<string, object> {
                { "passId", a.PassId }, { "token", a.Token }, { "outcome", outcome }, { "why", Said(a, why ?? "", 300) },
                { "costUsd", run == null ? 0 : Math.Round(run.CostUsd, 6) }, { "costKind", run == null ? "estimate" : run.CostKind },
                { "inputTokens", run == null ? 0 : run.InputTokens }, { "outputTokens", run == null ? 0 : run.OutputTokens },
                { "cacheReadTokens", run == null ? 0 : run.CacheReadTokens }, { "cacheWriteTokens", run == null ? 0 : run.CacheWriteTokens },
                { "turns", run == null ? 0 : run.Turns > 0 ? run.Turns : a.Calls }, { "ms", run == null ? 0 : run.Ms },
                { "model", run != null && run.Model != "" ? run.Model : Text(budget, "model") },
                { "report", report }, { "reads", reads }, { "dropped", dropped }, { "injections", injections } };
        }

        // A word of the report (summary, reason, why): where a label of the pass stood, 1C gets the value marked {pd, value}, so
        // that it goes to a chat as a label of that chat's run, never as a plain name; without a label, the text.
        object Said(Active a, string text, int cap)
        {
            string given = text ?? "";
            string plain = Plain(a, given, cap);
            string capped = given.Length <= cap ? given : given.Substring(0, cap);
            return plain == capped && !Masker.HasLabel(given) ? (object)plain
                : new Dictionary<string, object> { { "pd", "\u041f\u0414" }, { "value", plain } };
        }

        string Plain(Active a, string text, int cap)
        {
            string plain = Convert.ToString(a.Masker.Unmask(text ?? "", false, new List<string>()));
            return plain.Length <= cap ? plain : plain.Substring(0, cap);
        }

        // ---- the outbox: goal_pass_end until 1C has it -------------------------------------------------------------------

        void Keep(Active a, Dictionary<string, object> end)
        {
            string box = Path.Combine(folder, "outbox");
            Directory.CreateDirectory(box);
            PassFiles.Write(Path.Combine(box, a.PassId + ".dat"), new Dictionary<string, object> {
                { "linkId", a.LinkId }, { "created", DateTime.UtcNow.ToString("o") }, { "end", end } });
        }

        // Sends what waits; a refusal of 1C (an unknown pass, a wrong token) drops the outcome after a line of the journal, silence
        // keeps it for the next minute, up to OutboxDays. Returns how many wait.
        public int Flush()
        {
            lock (flushing)
            {
                string box = Path.Combine(folder, "outbox");
                if (!Directory.Exists(box)) return 0;
                int left = 0;
                foreach (string file in Directory.GetFiles(box, "*.dat"))
                {
                    string passId = Path.GetFileNameWithoutExtension(file);
                    Dictionary<string, object> item = PassFiles.Read(file);
                    DateTime created;
                    if (item == null || !DateTime.TryParse(Text(item, "created"), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out created))
                    {
                        if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-OutboxDays)) TryDelete(file); else left++;
                        continue;
                    }
                    Dictionary<string, object> end = Value(item, "end") as Dictionary<string, object>;
                    Dictionary<string, object> named = new Dictionary<string, object> { { "passId", passId }, { "outcome", Text(end, "outcome") } };
                    // The line of the end of a pass names its pass and its link, as the lines of its calls do.
                    Dictionary<string, object> context = new Dictionary<string, object> { { "why", "pass:" + passId }, { "passId", passId },
                        { "who", Text(item, "linkId") } };
                    if (end == null || created.ToUniversalTime() < DateTime.UtcNow.AddDays(-OutboxDays))
                    {
                        TryDelete(file);
                        journal.Write("goal_pass_end", named, false, "dropped: older than " + OutboxDays + " days", 0, context);
                        continue;
                    }
                    string linkId = Text(item, "linkId");
                    if (!link.LinkAlive(linkId)) { left++; continue; }
                    KeyValuePair<int, DateTime> tried;
                    if (retries.TryGetValue(passId, out tried) && DateTime.UtcNow < tried.Value) { left++; continue; }
                    Stopwatch watch = Stopwatch.StartNew();
                    PendingCall call = link.CallLink("goal_pass_end", end, CallTimeoutMs, linkId);
                    Dictionary<string, object> answer = call.Ok ? call.Result as Dictionary<string, object> : null;
                    string refused = Text(answer, "refused");
                    // Gone from the outbox only when 1C recorded the outcome or refused it (an unknown pass, a wrong token).
                    if (refused != "" || Text(answer, "recorded") == "true")
                    {
                        journal.Write("goal_pass_end", named, refused == "", refused != ""
                            ? "refused " + Journal.Code(refused) + ": [text " + Text(answer, "text").Length + "]"
                            : "recorded again=" + Text(answer, "again") + " late=" + Text(answer, "late") + " stopped=" + Text(answer, "stopped"),
                            watch.ElapsedMilliseconds, context);
                        TryDelete(file);
                        retries.Remove(passId);
                        continue;
                    }
                    string error = call.Ok ? "1C answered without recorded" : call.Error ?? "";
                    if (error.IndexOf("Unknown tool", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // An engine without passes (a rollback of the extension) never takes it: dropped, not retried for a week.
                        TryDelete(file);
                        retries.Remove(passId);
                        journal.Write("goal_pass_end", named, false, "dropped: the engine knows no goal_pass_end", watch.ElapsedMilliseconds, context);
                        continue;
                    }
                    left++;
                    // Silence of 1C: the next flush. Any other error: a pause that doubles up to an hour.
                    if (error.StartsWith("1C did not answer") || error.StartsWith("1C is not connected")) retries.Remove(passId);
                    else
                    {
                        int tries = (retries.TryGetValue(passId, out tried) ? tried.Key : 0) + 1;
                        double pause = RetryPause(tries, FlushSeconds);
                        retries[passId] = new KeyValuePair<int, DateTime>(tries, DateTime.UtcNow.AddSeconds(pause));
                    }
                    Say("goal_pass_end", passId + ": waits in the outbox: " + Journal.Failure(Scrub(error)));
                }
                return left;
            }
        }

        // The pause before the next try of an outcome 1C refused with an error: the flush doubled each try, at most an hour.
        public static double RetryPause(int tries, int flushSeconds) { return Math.Min(3600, flushSeconds * Math.Pow(2, Math.Min(tries, 12))); }

        // At the start of the bridge: tickets and folders of passes whose bridge is gone (the job object took their processes).
        void Clean()
        {
            if (!Directory.Exists(folder)) return;
            int self = Process.GetCurrentProcess().Id;
            foreach (string file in Directory.GetFiles(folder, "*.json"))
            {
                Dictionary<string, object> t = PassFiles.Read(file);
                int parent = t == null ? 0 : Int(Value(t, "parentPid"));
                if (parent != 0 && parent != self && PassFiles.Alive(parent)) continue;
                string id = Path.GetFileNameWithoutExtension(file);
                TryDelete(file);
                TryDelete(file + ".new");
                DeleteDir(Path.Combine(folder, id), 2);
                Note("clean", "the rest of pass " + id + " removed", true);
            }
            foreach (string dir in Directory.GetDirectories(folder))
            {
                string id = Path.GetFileName(dir);
                if (id == "outbox" || File.Exists(Path.Combine(folder, id + ".json"))) continue;
                if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddMinutes(-10)) TryDeleteDir(dir);
            }
        }

        // ---- /pass: the calls of the child bridge ------------------------------------------------------------------------

        string Route(Dictionary<string, string> headers, byte[] body, out int status)
        {
            status = 200;
            Dictionary<string, object> request = null;
            try { request = Json.DeserializeObject(Encoding.UTF8.GetString(body)) as Dictionary<string, object>; } catch { }
            Active a;
            lock (sync) a = current;
            if (a == null || request == null || Text(request, "passId") != a.PassId) { status = 404; return "{\"error\":\"not found\"}"; }
            string sign;
            long seq;
            if (!headers.TryGetValue("X-Aya-Pass", out sign) || !long.TryParse(Text(request, "seq"), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out seq)
                || !PassFiles.FixedEquals(sign.ToLowerInvariant(), PassFiles.Sign(a.Token, a.PassId, seq, body)))
            { status = 401; return "{\"error\":\"unauthorized\"}"; }
            lock (a)
            {
                if (seq <= a.Seq) { status = 401; return "{\"error\":\"unauthorized\"}"; }
                a.Seq = seq;
            }
            Dictionary<string, object> args = Value(request, "args") as Dictionary<string, object> ?? new Dictionary<string, object>();
            return Json.Serialize(Serve(a, Text(request, "tool"), args));
        }

        Dictionary<string, object> Serve(Active a, string tool, Dictionary<string, object> args)
        {
            if (tool == ReportTool) return Report(a, args);
            if (!a.Listed.Contains(tool))
            {
                int outside;
                lock (a) outside = ++a.Outside;
                if (outside >= 3) Stop(a, Why("outside"));
                return Refusal(Answer("notTool"));
            }
            int calls;
            lock (a) calls = ++a.Calls;
            if (tool == DraftTool) return Draft(a, args, calls >= a.Turns - 2);
            return Relay(a, tool, args, calls >= a.Turns - 2);
        }

        // aya_pass_draft: one draft of a kind of the pass, never past the number 1C gave it; only the keys of aya_draft that make a
        // bank.fill (operation, object, fields) go to 1C. The code of the person's yes never reaches the model and is not kept here:
        // the yes is the person's, in 1C (Черновики aYa) or by the window of the chat, which takes a new code from 1C (rekey).
        Dictionary<string, object> Draft(Active a, Dictionary<string, object> args, bool soft)
        {
            string kind = Text(args, "operation");
            if (!a.Kinds.Contains(kind)) return Refusal(Answer("draftKind").Replace("{kinds}", string.Join(", ", a.Kinds)));
            // The bank document as a string, as the tool says: another type never goes to 1C, no place spent.
            if (!(Value(args, "object") is string) || Text(args, "object") == "") return Refusal(Answer("draftObject"));
            // Only the four fields of a bank.fill, each a string (a reference or its label), go to 1C; a call without one of them
            // is refused here and spends no place.
            Dictionary<string, object> given = Value(args, "fields") as Dictionary<string, object>, fields = new Dictionary<string, object>();
            if (given != null)
                foreach (string key in DraftFields)
                    if (given.ContainsKey(key) && given[key] is string && (string)given[key] != "") fields[key] = given[key];
            if (fields.Count == 0) return Refusal(Answer("draftFields").Replace("{fields}", string.Join(", ", DraftFields)));
            int left;
            lock (a)
            {
                if (a.Drafts >= a.DraftsLeft) return Refusal(Answer("draftsLeft").Replace("{n}", a.DraftsLeft.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                left = a.DraftsLeft - ++a.Drafts;
            }
            Dictionary<string, object> only = new Dictionary<string, object> { { "fields", fields } };
            foreach (string key in new[] { "operation", "object" })
                if (args.ContainsKey(key)) only[key] = args[key];
            Dictionary<string, object> answer = Relay(a, DraftTool, only, soft, "draft");
            Dictionary<string, object> result = Value(answer, "result") as Dictionary<string, object>;
            // A refusal of 1C, or an answer without a draft (a preview of a working base), makes no draft: its place stays. A
            // call 1C did not answer in time may still have made one: its place is spent.
            bool late = Value(answer, "retry") is bool && !(bool)Value(answer, "retry");
            if (!late && (!(Value(answer, "ok") is bool && (bool)Value(answer, "ok")) || result == null || Text(result, "draftId") == ""))
            {
                lock (a) a.Drafts--;
                return answer;
            }
            if (late)
            {
                // 1C took the call and may have made the draft: the pass hears that, and that its place is spent.
                answer["error"] = Answer("draftLate").Replace("{s}", (CallTimeoutMs / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Replace("{left}", left.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return answer;
            }
            result["next"] = Answer("draftMade").Replace("{left}", left.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return answer;
        }

        // The context of a call of a pass for the journal: why pass:<id>, the pass, its agent and its link; sent - what the model got.
        static Dictionary<string, object> PassCall(Active a, Dictionary<string, object> sent)
        {
            Dictionary<string, object> call = new Dictionary<string, object> { { "why", "pass:" + a.PassId }, { "passId", a.PassId } };
            if (a.Agent != null) call["agent"] = a.Agent;
            if (a.LinkId != null) call["who"] = a.LinkId;
            if (sent != null) call["sent"] = sent;
            return call;
        }

        static bool Cut(object value)
        {
            Dictionary<string, object> answer = value as Dictionary<string, object>;
            object more;
            return answer != null && answer.TryGetValue("more", out more) && more is bool && (bool)more;
        }

        void Stop(Active a, string why)
        {
            Process p;
            lock (a)
            {
                if (a.Kill == null) a.Kill = why;
                p = a.Process;
            }
            try { if (p != null) p.Kill(); } catch { }
        }

        Dictionary<string, object> Relay(Active a, string tool, Dictionary<string, object> args, bool soft, string engine = null)
        {
            // The guard of the path /pass: a pass reaches 1C only with a read of PassTools by its own name, or with draft from
            // aya_pass_draft - never another name, whatever a caller of this method passes.
            engine = engine ?? (tool.StartsWith("aya_") ? tool.Substring(4) : "");
            bool draft = engine == "draft";
            if (!(draft && tool == DraftTool) && !(!draft && PassTools.Contains(tool) && tool == "aya_" + engine && !Never.Contains(tool)))
            {
                Note("pass", a.PassId + ": " + tool + " -> " + engine + " is no call of a pass: refused", false);
                return Refusal(Answer("notTool"));
            }
            string bad = Masker.BadName(args);
            if (bad != null) return Refusal(Answer("badName").Replace("{name}", bad));
            List<string> unknown = new List<string>();
            Dictionary<string, object> plain = a.Masker.UnmaskArguments(engine, args, unknown);
            if (unknown.Count > 0) return Refusal(Answer("unknownLabels") + " " + string.Join(", ", unknown));
            // The mark of the pass: 1C knows the call as one of this pass (its gateway lets a pass read and make its drafts only).
            plain["pass"] = new Dictionary<string, object> { { "id", a.PassId }, { "token", a.Token } };
            Stopwatch watch = Stopwatch.StartNew();
            PendingCall call = link.CallLink(engine, plain, CallTimeoutMs, a.LinkId);
            long ms = watch.ElapsedMilliseconds;
            if (!call.Ok)
            {
                string error = a.Masker.MaskKnown(Scrub(UncodeText(call.Error ?? "")));
                journal.Write(engine, args, false, "pass: " + Journal.Failure(error), ms, PassCall(a, null));
                if (error.StartsWith("1C did not answer"))
                {
                    // A call still in the queue of the link was never handed to 1C: nothing is done, and a draft gives its place
                    // back; a call 1C took may still finish.
                    bool queued = error.Contains("not handed to 1C");
                    Dictionary<string, object> late = Refusal(Answer(queued ? "timeoutQueued" : "timeout").Replace("{s}", (CallTimeoutMs / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    late["retry"] = queued;
                    return late;
                }
                Injection.Result refused = injection.CheckText(error, tool, "error");
                Collect(a, refused);
                return Refusal(Convert.ToString(refused.Value));
            }
            // The code of a person's yes is never an answer of a pass, whatever 1C sends with it (a draft carries it as humanCode).
            Uncode(call.Result);
            object masked = a.Masker.Mask(call.Result);
            // A value named by its label and echoed back by 1C goes out as its label again.
            if (Masker.HasLabel(args)) masked = a.Masker.MaskEcho(masked);
            lock (a) Numbers(masked, a.Numbers);
            Injection.Result r = injection.Check(masked, tool);
            Collect(a, r);
            int rows = Rows(r.Value);
            // A draft is no read: the reads of goal_pass_end are what the pass read, 1C knows its drafts by their mark.
            if (!draft)
            {
                // An answer 1C cut (more: true, aya_query past its limit) makes the report of the pass not known to be whole: 1C
                // closes no finding by it (decision 177). The key stands only then, so a whole read keeps its shape.
                Dictionary<string, object> read = new Dictionary<string, object> { { "tool", tool }, { "rows", rows } };
                Dictionary<string, object> answered = r.Value as Dictionary<string, object>;
                object more;
                if (answered != null && answered.TryGetValue("more", out more) && more is bool && (bool)more) read["more"] = true;
                lock (a) a.Reads.Add(read);
            }
            Dictionary<string, object> shown = new Dictionary<string, object>();
            if (r.Findings.Count > 0) { shown["injectionSuspected"] = r.Findings.ToArray(); shown["injectionNote"] = InjectionNote; }
            // Texts the check did not read past the budget of the answer are said unchecked, never passed as checked; one note.
            if (r.Skipped > 0)
            {
                string unread = string.Format(System.Globalization.CultureInfo.InvariantCulture, UncheckedNote, r.Skipped, string.Join("; ", r.Unread));
                shown["injectionNote"] = r.Findings.Count > 0 ? InjectionNote + " " + unread : unread;
                shown["injectionUnchecked"] = r.Skipped;
            }
            if (soft) shown["limit"] = Answer("soft");
            Dictionary<string, object> value = r.Value as Dictionary<string, object>;
            if (value != null) foreach (KeyValuePair<string, object> pair in value) shown[pair.Key] = pair.Value;
            else shown["result"] = r.Value;
            // What the model gets is the answer as the ceiling cut it: the journal measures that text (cut and bytes after the cut).
            string whole = Json.Serialize(shown);
            string capped = link.Capped(whole, AnswerCap, tool);
            Dictionary<string, object> context = PassCall(a, Journal.Sent(capped, rows, Cut(r.Value) || capped.Length < whole.Length, a.Masker));
            if (draft) context["draftId"] = Text(r.Value as Dictionary<string, object>, "draftId");
            journal.Write(engine, args, true, (draft ? "pass: draft " + Text(r.Value as Dictionary<string, object>, "draftId") : "pass: rows=" + rows)
                + (r.Total > 0 ? " injection=" + r.Total : ""), ms, context);
            object result = Json.DeserializeObject(capped);
            return new Dictionary<string, object> { { "ok", true }, { "result", result } };
        }

        // The code of a person's yes in a text of 1C (an error that quotes the draft it refused): «humanCode» with its value, however
        // written (a key of JSON, «humanCode: 123», «humanCode=123»), is cut out.
        static readonly System.Text.RegularExpressions.Regex CodeInText = new System.Text.RegularExpressions.Regex("\"?humanCode\"?\\s*[:=]?\\s*\"?[^\",;}\\s]*\"?", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        // After the key, the first run of 4 or more digits within 24 characters goes too: an escaped quote (humanCode\":
        // \"626262\") or words between («humanCode is 626262»).
        static readonly System.Text.RegularExpressions.Regex CodeNear = new System.Text.RegularExpressions.Regex("humanCode[^0-9\\r\\n]{0,24}?[0-9]{4,}", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        static string UncodeText(string text)
        {
            // The digits near the key first, then the value of the key: the other way round CodeNear read the next number after
            // the key CodeInText had left («humanCode,"amount":150000») as the code.
            try { return CodeInText.Replace(CodeNear.Replace(text ?? "", "humanCode"), "humanCode"); }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return ""; }
        }

        static void Uncode(object value)
        {
            Dictionary<string, object> map = value as Dictionary<string, object>;
            if (map != null)
            {
                map.Remove("humanCode");
                foreach (object inner in map.Values) Uncode(inner);
                return;
            }
            foreach (object inner in List(value)) Uncode(inner);
        }

        // aya_pass_report: once a pass; the labels stay until the end, where the host puts the values back.
        Dictionary<string, object> Report(Active a, Dictionary<string, object> args)
        {
            string outcome = Text(args, "outcome");
            lock (a)
            {
                if (a.Report != null) return Refusal(Answer("reportTwice"));
                if (outcome != "done" && outcome != "nothing" && outcome != "unreachable") return Refusal(Answer("reportOutcome"));
                List<object> findings = new List<object>();
                foreach (object f in List(Value(args, "findings")))
                    if (f is Dictionary<string, object> && findings.Count < MostFindings) findings.Add(f);
                a.Report = new Dictionary<string, object> { { "outcome", outcome }, { "why", Text(args, "why") }, { "summary", Text(args, "summary") },
                    { "findings", findings.ToArray() }, { "freshTill", Text(args, "freshTill") } };
            }
            return new Dictionary<string, object> { { "ok", true }, { "result", new Dictionary<string, object> { { "recorded", true }, { "next", Answer("reportDone") } } } };
        }

        void Collect(Active a, Injection.Result r)
        {
            lock (a)
                foreach (object f in r.Findings)
                {
                    Dictionary<string, object> d = f as Dictionary<string, object>;
                    if (d == null || a.Injections.Count >= MostFindings) continue;
                    a.Injections.Add(new Dictionary<string, object> { { "field", Text(d, "field") }, { "fragment", Plain(a, Text(d, "fragment"), 200) },
                        { "score", Int(Value(d, "score")) } });
                }
        }

        static void Numbers(object value, HashSet<decimal> into)
        {
            if (into.Count >= MostNumbers) return;
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null) { foreach (object v in map.Values) Numbers(v, into); return; }
            string text = value as string;
            decimal d;
            if (text != null)
            {
                // 1C writes 10,5 for 10.5 and groups digits with spaces: a comma is the decimal point when there is no point, and
                // no separator of thousands is read (1,234,567 is no number here: an amount of it is dropped, never misread).
                string plain = text.Replace(" ", "").Replace("\u00a0", "");
                if (plain.IndexOf('.') < 0) plain = plain.Replace(',', '.');
                if (text.Length <= 40 && decimal.TryParse(plain, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out d)) into.Add(d);
                return;
            }
            System.Collections.IList list = value as System.Collections.IList;
            if (list != null) { foreach (object v in list) Numbers(v, into); return; }
            if (Number(value, out d)) into.Add(d);
        }

        static bool Number(object v, out decimal d)
        {
            d = 0;
            if (v == null || v is bool || v is string || v is IDictionary<string, object> || v is System.Collections.IList) return false;
            try { d = Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture); return true; } catch { return false; }
        }

        static int Rows(object value)
        {
            Dictionary<string, object> map = value as Dictionary<string, object>;
            if (map == null) return 0;
            object v;
            if (map.TryGetValue("rowCount", out v)) return Int(v);
            foreach (string key in new[] { "rows", "items", "results" })
                if (map.TryGetValue(key, out v) && v is System.Collections.ICollection) return ((System.Collections.ICollection)v).Count;
            return 0;
        }

        // A run of 64 hex digits (a token of a pass) never reaches the journal or a text of an error.
        static string Scrub(string text) { return AnyHex64.Replace(text ?? "", "<token>"); }

        void Say(string what, string text)
        {
            string line = what + ": " + text;
            lock (sync)
            {
                if (line == said) return;
                said = line;
            }
            journal.Write("pass", new Dictionary<string, object>(), false, Scrub(line), 0);
        }

        void Note(string what, string text, bool ok) { journal.Write("pass", new Dictionary<string, object>(), ok, Scrub(what + ": " + text), 0); }

        string Why(string key) { return Str(Value(texts, "why") as Dictionary<string, object>, key, key); }
        string Answer(string key) { return Str(Value(texts, "answers") as Dictionary<string, object>, key, key); }
        static Dictionary<string, object> Refusal(string error) { return new Dictionary<string, object> { { "ok", false }, { "error", error } }; }

        static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
        static void TryDeleteDir(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { } }

        // A folder removed with tries every 250 ms for up to the seconds given: a process that leaves it lets it go a moment later.
        static void DeleteDir(string path, int seconds)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                TryDeleteDir(path);
                if (!Directory.Exists(path) || DateTime.UtcNow >= until) return;
                Thread.Sleep(250);
            }
        }
        static int Clamp(int v, int low, int high) { return v < low ? low : v > high ? high : v; }
        internal static string Str(Dictionary<string, object> d, string key) { return Str(d, key, ""); }
        internal static string Str(Dictionary<string, object> d, string key, string fallback) { string v = Text(d, key); return v == "" ? fallback : v; }
        internal static object Value(Dictionary<string, object> d, string key) { object v; return d != null && key != null && d.TryGetValue(key, out v) ? v : null; }
        internal static string Text(Dictionary<string, object> d, string key)
        {
            object v = Value(d, key);
            if (v is bool) return (bool)v ? "true" : "false";
            return v == null ? "" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        }
        internal static object[] List(object v) { System.Collections.ArrayList a = v as System.Collections.ArrayList; return a != null ? a.ToArray() : (v as object[] ?? new object[0]); }
        internal static int Int(object v) { try { return v == null ? 0 : Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return 0; } }
        internal static double Double(object v) { try { return v == null ? 0 : Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return 0; } }
    }

    // ---- the child bridge of a pass: aya-bridge.ps1 --pass <ticket> ------------------------------------------------------
    // Started by claude -p of a pass from its mcp.json. No listener, no window (elicitation), no store of links: the tools of the
    // ticket and aya_pass_report, each call relayed to the parent by POST /pass. A ticket that cannot be read, has expired or
    // whose claude -p is not among the five nearest ancestors of this process gives no tools: the composition check of the
    // parent fails the pass before the model has its task.
    public static class PassChild
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        static readonly string[] Protocols = { "2025-06-18", "2025-03-26", "2024-11-05" };
        public const int Depth = 5;

        public static int Run(string ticketPath, string toolsJson, string textsJson, string version)
        {
            Dictionary<string, object> texts = PassHost.Value(Json.DeserializeObject(textsJson) as Dictionary<string, object>, "pass") as Dictionary<string, object>
                ?? new Dictionary<string, object>();
            Dictionary<string, object> answers = PassHost.Value(texts, "answers") as Dictionary<string, object>;
            Dictionary<string, object> ticket = Find(ticketPath);
            string[] listed = ticket == null ? new string[0]
                : PassHost.List(PassHost.Value(ticket, "tools")).Select(x => x as string).Where(x => x != null).ToArray();
            List<object> definitions = Definitions(listed, toolsJson, texts);
            ServicePointManager.Expect100Continue = false;
            StreamReader input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false);
            Stream output = Console.OpenStandardOutput();
            long seq = 0;
            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (line.Trim() == "") continue;
                Dictionary<string, object> request = null;
                try { request = Json.DeserializeObject(line) as Dictionary<string, object>; } catch { }
                if (request == null) { Write(output, Error(null, -32700, "Parse error")); continue; }
                if (!request.ContainsKey("id")) continue;
                object id = request["id"];
                string method = PassHost.Text(request, "method");
                Dictionary<string, object> parameters = PassHost.Value(request, "params") as Dictionary<string, object>;
                if (method == "initialize")
                {
                    string asked = PassHost.Text(parameters, "protocolVersion");
                    Write(output, Result(id, new Dictionary<string, object> {
                        { "protocolVersion", Protocols.Contains(asked) ? asked : Protocols[0] },
                        { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object> { { "listChanged", false } } } } },
                        { "serverInfo", new Dictionary<string, object> { { "name", "agent-aya-bridge" }, { "version", version } } },
                        { "instructions", PassHost.Str(texts, "childInstructions") } }));
                }
                else if (method == "ping") Write(output, Result(id, new Dictionary<string, object>()));
                else if (method == "tools/list") Write(output, Result(id, new Dictionary<string, object> { { "tools", definitions.ToArray() } }));
                else if (method == "tools/call")
                {
                    string name = PassHost.Text(parameters, "name");
                    Dictionary<string, object> args = PassHost.Value(parameters, "arguments") as Dictionary<string, object> ?? new Dictionary<string, object>();
                    string text;
                    bool isError = true;
                    if (ticket == null) text = PassHost.Str(answers, "noTicket", "noTicket");
                    else if (!listed.Contains(name)) text = PassHost.Str(answers, "notTool", "notTool");
                    else text = Call(ticket, ++seq, name, args, answers, out isError);
                    Write(output, Result(id, new Dictionary<string, object> {
                        { "content", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", text } } } }, { "isError", isError } }));
                }
                else if (method != "") Write(output, Error(id, -32601, "Method not found: " + method));
            }
            return 0;
        }

        // The ticket once claude -p of the pass is known in it (the parent writes its id right after the start).
        static Dictionary<string, object> Find(string path)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(15);
            while (true)
            {
                Dictionary<string, object> t = string.IsNullOrEmpty(path) ? null : PassFiles.Read(path);
                if (t == null) return null;
                DateTime expires;
                if (!DateTime.TryParse(PassHost.Text(t, "expiresAt"), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out expires) || expires.ToUniversalTime() < DateTime.UtcNow) return null;
                int claude = PassHost.Int(PassHost.Value(t, "claudePid"));
                if (claude != 0) return PassFiles.Ancestors(Process.GetCurrentProcess().Id, Depth).Contains(claude) ? t : null;
                if (DateTime.UtcNow > until) return null;
                Thread.Sleep(200);
            }
        }

        static List<object> Definitions(string[] listed, string toolsJson, Dictionary<string, object> texts)
        {
            List<Dictionary<string, object>> all = new List<Dictionary<string, object>>();
            foreach (object t in PassHost.List(PassHost.Value(Json.DeserializeObject(toolsJson) as Dictionary<string, object>, "tools")))
                if (t is Dictionary<string, object>) all.Add((Dictionary<string, object>)t);
            foreach (object t in PassHost.List(PassHost.Value(texts, "tools")))
                if (t is Dictionary<string, object>) all.Add((Dictionary<string, object>)t);
            List<object> shown = new List<object>();
            foreach (string name in listed)
            {
                Dictionary<string, object> d = all.FirstOrDefault(x => PassHost.Text(x, "name") == name);
                if (d == null) continue;
                shown.Add(new Dictionary<string, object> { { "name", name }, { "title", PassHost.Text(d, "title") },
                    { "description", PassHost.Text(d, "description") },
                    { "inputSchema", PassHost.Value(d, "inputSchema") ?? new Dictionary<string, object> { { "type", "object" } } },
                    { "annotations", new Dictionary<string, object> { { "readOnlyHint", name != PassHost.ReportTool && name != PassHost.DraftTool }, { "destructiveHint", false }, { "openWorldHint", false } } } });
            }
            return shown;
        }

        static string Call(Dictionary<string, object> ticket, long seq, string tool, Dictionary<string, object> args,
            Dictionary<string, object> answers, out bool isError)
        {
            isError = true;
            string passId = PassHost.Text(ticket, "passId"), token = PassHost.Text(ticket, "token");
            byte[] body = Encoding.UTF8.GetBytes(Json.Serialize(new Dictionary<string, object> {
                { "passId", passId }, { "seq", seq }, { "tool", tool }, { "args", args } }));
            int ms = Math.Max(5000, PassHost.Int(PassHost.Value(ticket, "callMs")));
            try
            {
                // The address the link of the parent listens on (a loopback one only, decision 121).
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create("http://" + PassHost.Str(ticket, "address", "127.0.0.1") + ":"
                    + PassHost.Int(PassHost.Value(ticket, "port")) + "/pass");
                request.Method = "POST";
                request.Proxy = null;
                request.KeepAlive = false;
                request.ContentType = "application/json; charset=utf-8";
                request.Timeout = request.ReadWriteTimeout = ms;
                request.Headers["X-Aya-Pass"] = PassFiles.Sign(token, passId, seq, body);
                request.ContentLength = body.Length;
                using (Stream s = request.GetRequestStream()) s.Write(body, 0, body.Length);
                string reply;
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                using (StreamReader r = new StreamReader(response.GetResponseStream(), new UTF8Encoding(false)))
                    reply = r.ReadToEnd();
                Dictionary<string, object> answer = Json.DeserializeObject(reply) as Dictionary<string, object>;
                bool ok = PassHost.Value(answer, "ok") is bool && (bool)PassHost.Value(answer, "ok");
                isError = !ok;
                return ok ? Json.Serialize(PassHost.Value(answer, "result")) : PassHost.Text(answer, "error");
            }
            catch (WebException e)
            {
                HttpWebResponse response = e.Response as HttpWebResponse;
                string status = response == null ? e.Status.ToString() : ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return PassHost.Str(answers, "bridge", "bridge {status}").Replace("{status}", status);
            }
            catch (Exception e) { return PassHost.Str(answers, "bridge", "bridge {status}").Replace("{status}", e.GetType().Name); }
        }

        static void Write(Stream output, Dictionary<string, object> message)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(message) + "\n");
            output.Write(bytes, 0, bytes.Length);
            output.Flush();
        }

        static Dictionary<string, object> Result(object id, object result)
        {
            return new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "result", result } };
        }

        static Dictionary<string, object> Error(object id, int code, string text)
        {
            return new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id },
                { "error", new Dictionary<string, object> { { "code", code }, { "message", text } } } };
        }
    }
}
