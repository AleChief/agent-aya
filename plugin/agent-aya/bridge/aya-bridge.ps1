# Agent aYa bridge: MCP server over stdio for Claude (newline-delimited JSON-RPC 2.0) and the listener the 1C link dials in to
# (AyaLink.cs, compiled here with Add-Type). PowerShell 5.1 and .NET Framework only, nothing to install. Keep this file ASCII:
# PowerShell 5.1 reads a script without BOM in the ANSI code page. Settings: AYA_LINK_ADDRESS (127.0.0.1 only: 1C links to no
# other address, decision 121), AYA_LINK_PORT (default: the port of the Windows user - chosen once from 47390-47489, kept in
# link-port.txt of the data folder and claimed in %ProgramData%\AgentAYa\link-ports\<port>.txt with the SID of the user, decision
# 167); AYA_PORTS_TEST_ROOT (checks only: a folder in place of %ProgramData%). For checks only: AYA_PAIR_TTL_SECONDS (5..300,
# default 300), AYA_CALL_TIMEOUT_MS (1000..30000, default 30000) and AYA_ANSWER_CAP (1000..2000000 characters, default 40000);
# AYA_LIMIT_TEST_USER and AYA_LIMIT_TEST_MACHINE (MAX_MCP_OUTPUT_TOKENS of the Windows user and of the computer as the warning of
# aya_ping reads them; none - no variable); AYA_INJECTION_TEXT_MS (10 up to textMs of injection-patterns.json: a shorter deadline
# of the check of one text, it can only make more texts findings); AYA_INJECTION_BUDGET_MS (budgetMs of injection-patterns.json up
# to 60000: a longer budget of one answer, it can only make more texts checked); AYA_INJECTION_SHORT_BUDGET_MS (1 up to budgetMs:
# a shorter budget of one answer, the texts past it said unchecked to the model and in the window of a draft, never passed as
# checked); AYA_WRITE_CHECK_SECONDS (1..60, default 60: how long the status of a ping holds before the next one - only shorter, so
# 1C is asked more often and a stale mode of the base holds less, never longer). AYA_JOURNAL_DAYS (1..365, default 30): how long
# the anonymized journal of engine calls is kept (data\journal). AYA_CONFIRM_WAIT_SECONDS (10..3600, default 600): how long
# aya_confirm waits for the person's answer in the dialog. The engine tools (bridge\tools.json) go to 1C through the masking of
# AyaMask.cs: the model sees labels, not personal data; the dictionary of labels lives in this process only. The listener runs
# only while a link exists or a pairing window is open. Links are stored encrypted (DPAPI) in $env:CLAUDE_PLUGIN_DATA\links.dat,
# or %LOCALAPPDATA%\AgentAYa\links.dat outside a plugin. Writes (decision 28): aya_draft makes a draft in 1C; the one-time code 1C
# returns with it never reaches the model, the bridge keeps it in memory. aya_confirm asks the person in a dialog of the Claude
# client (MCP elicitation) and sends the code to 1C only on their yes; a client without the dialog sends the person to the 1C form
# instead. A draft the agent made in 1C (or one whose code this bridge dropped) gets a new code from 1C (rekey) at confirmation;
# up to 20 drafts are confirmed in one dialog, a box per draft, ticked in advance only for a draft 1C calls confident; each
# changed value carries the mark of its source that 1C gives. Incoming files (aya_inbox, AyaInbox.cs): the person drops UPD XML
# files into <root>\<base>\<incoming>; the bridge sends each to 1C (inbox_add) and moves it into the subfolder of its state; sync
# asks 1C (inbox_state) about the files in work. 1C gets the name and the bytes of a file, never a path, and names none.
# AYA_INBOX_ROOT (an absolute path) replaces the root <Documents>\Agent aYa. Install (aya_install, aya-install.ps1): the installer
# processing of the set writes the extensions in a 1C client the bridge starts; the person signs in and confirms there. Injections
# in data (decision 137, AyaInjection.cs, injection-patterns.json): every answer of an engine tool and of aya_inbox, every refusal
# of 1C and every receipt of aya_confirm is checked before the model reads it; a text that looks like a command to an AI is put
# first in the answer as injectionSuspected with a note (texts.json), kept for the board (aya_status injections) and named in the
# window of a draft, of one or of a batch. A warning, never a refusal. Every text of those answers loses its invisible characters,
# role markup is defused. A text the check could not finish in time is said as not checked, one the model reads but the check read
# only in part (start and end) is named in the note. Passes of agents (AyaPass.cs): the bridge that holds the port of the link
# asks 1C goal_due and runs a pass in `claude -p` with fixed flags, its tools checked before the first message; the child bridge
# of a pass (aya-bridge.ps1 --pass <ticket>) lists only the tools of its ticket and relays each call by POST /pass. For checks
# only: AYA_CLAUDE_EXE (the path of claude.exe, or a JSON array: an exe and its leading arguments - a stand-in),
# AYA_PASS_FIRST_SECONDS (0..120, default 120: the first goal_due after 1C connected), AYA_PASS_EVERY_SECONDS (1..60, default 60),
# AYA_PASS_FLUSH_SECONDS (1..60, default 60: the retry of the outbox) and AYA_MASK_SECONDS (1..10, default 10: the whole masking
# of what 1C says of a pass - only shorter).

$ErrorActionPreference = 'Stop'
$Utf8NoBom = New-Object System.Text.UTF8Encoding $false
[Console]::InputEncoding = $Utf8NoBom
[Console]::OutputEncoding = $Utf8NoBom

$BridgeVersion = '0.17.81'
$PluginRoot = Split-Path -Parent $PSScriptRoot
# Decision 125: the protected copy (under Program Files, where the policy of Claude Code starts the bridge) takes no AYA_*
# override: a variable of the Windows user must not move the inbox, open another address or lengthen the wait of the window there.
# Program Files is read from Windows, not from a variable of the process. Install from the chat (aya-install.ps1) is on unless
# AYA_CHAT_INSTALL is off, trimmed, in any case (decision 158, revises 121); any other value leaves it on. Read before the
# protected copy drops AYA_*: it can only switch the operations off.
$ChatInstallOn = ([string]$env:AYA_CHAT_INSTALL).Trim().ToLowerInvariant() -ne 'off'
$ProtectedRoots = @([Environment]::GetFolderPath('ProgramFiles'), [Environment]::GetFolderPath('ProgramFilesX86'), $env:ProgramW6432) | Where-Object { $_ }
$ProtectedCopy = @($ProtectedRoots | Where-Object { ([System.IO.Path]::GetFullPath($PSScriptRoot) + '\').StartsWith($_.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
if ($ProtectedCopy) {
    foreach ($name in @(Get-ChildItem env: | Where-Object { $_.Name -like 'AYA_*' } | ForEach-Object { $_.Name })) { Remove-Item -LiteralPath ('env:' + $name) }
}
$SupportedProtocols = @('2025-06-18', '2025-03-26', '2024-11-05')
$CallTimeoutMs = 30000
if ($env:AYA_CALL_TIMEOUT_MS) { $CallTimeoutMs = [Math]::Max(1000, [Math]::Min(30000, [int]$env:AYA_CALL_TIMEOUT_MS)) }
# The ceiling of one answer of a tool in characters, whatever the tool (decision 132): Claude Code 2.1.325 leaves an answer of an
# MCP server untouched up to 50000 characters by its own estimate (characters / 4 within half of MAX_MCP_OUTPUT_TOKENS, 25000), so
# the bridge cuts first, as JSON, and the model sees what was cut and why (AyaLink.Capped).
$AnswerCap = 40000
$capOverride = 0
if ([int]::TryParse([string]$env:AYA_ANSWER_CAP, [ref]$capOverride)) { $AnswerCap = [Math]::Max(1000, [Math]::Min(2000000, $capOverride)) }
# The tool whose answer Text-Result shapes: aya_confirm keeps every result, aya_agents every agent (AyaLink.Capped).
$CurrentTool = ''
# «Полная проверка» of aya_anomalies (full) runs up to two minutes in 1C; AYA_FULL_TIMEOUT_MS (1000..300000) is for checks.
$FullTimeoutMs = 130000
$fullOverride = 0
if ([int]::TryParse([string]$env:AYA_FULL_TIMEOUT_MS, [ref]$fullOverride) -and $fullOverride -gt 0) { $FullTimeoutMs = [Math]::Max(1000, [Math]::Min(300000, $fullOverride)) }

Add-Type -Path (Join-Path $PSScriptRoot 'AyaLink.cs'), (Join-Path $PSScriptRoot 'AyaMask.cs'), (Join-Path $PSScriptRoot 'AyaInbox.cs'), (Join-Path $PSScriptRoot 'AyaInjection.cs'), (Join-Path $PSScriptRoot 'AyaPass.cs') -ReferencedAssemblies 'System.Security', 'System.Web.Extensions'

# The child bridge of a pass of an agent: no listener, no store of links, no window - the tools of the ticket, relayed to the
# bridge that started the pass.
if ($args.Count -ge 2 -and [string]$args[0] -eq '--pass') {
    exit ([AgentAYa.PassChild]::Run([string]$args[1], [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'tools.json'), $Utf8NoBom),
        [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'texts.json'), $Utf8NoBom), $BridgeVersion))
}

$DataDir = if ($env:CLAUDE_PLUGIN_DATA) { $env:CLAUDE_PLUGIN_DATA } else { Join-Path $env:LOCALAPPDATA 'AgentAYa' }
$LinkAddress = if ($env:AYA_LINK_ADDRESS) { $env:AYA_LINK_ADDRESS } else { '127.0.0.1' }
$Link = New-Object AgentAYa.Link (Join-Path $DataDir 'links.dat')
# The port of this Windows user (a terminal server: each user's bridge on its own port, chosen once, kept in the data folder of
# the plugin and claimed by the SID of the user in the folder of the computer, read from Windows, not from a variable of the
# process; a single user gets 47390, as before, a user with links already keeps it); AYA_LINK_PORT fixes it.
$PortsRoot = if ($env:AYA_PORTS_TEST_ROOT) { $env:AYA_PORTS_TEST_ROOT } else { [Environment]::GetFolderPath('CommonApplicationData') }
$LinkPort = if ($env:AYA_LINK_PORT) { [int]$env:AYA_LINK_PORT } else {
    [AgentAYa.Link]::OwnPort((Join-Path $DataDir 'link-port.txt'), (Join-Path $PortsRoot 'AgentAYa\link-ports'),
        [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value, [AgentAYa.Link]::FirstPort, [AgentAYa.Link]::PortCount,
        (@($Link.LinkIds()).Count -gt 0))
}
if ($env:AYA_PAIR_TTL_SECONDS) { $Link.PairTtlSeconds = [Math]::Max(5, [Math]::Min(300, [int]$env:AYA_PAIR_TTL_SECONDS)) }
$Link.Start($LinkAddress, $LinkPort)
$Masker = New-Object AgentAYa.Masker
# Label numbers never repeat across runs of the bridge (decision 162): reserved in this file, kinds and numbers only.
$LabelsFile = Join-Path $DataDir 'labels.json'
$Masker.Persist($LabelsFile)
# The key of this run for aya_labels (decision 162): given only before any data of 1C left the bridge (the same key to every claim
# while that lasts) - the plugin claims it at the start of the session; a call without it is refused. Where the plugin's hooks did not
# load, a claim made by the model before its first call of data would get it: decision 162, risks.
$script:LabelsKey = $null
$script:LabelsClaimOpen = $true
$JournalDays = 30
$parsedDays = 0
if ([int]::TryParse([string]$env:AYA_JOURNAL_DAYS, [ref]$parsedDays)) { $JournalDays = $parsedDays }
$Journal = New-Object AgentAYa.Journal -ArgumentList (Join-Path $DataDir 'journal'), $JournalDays
$EngineTools = @(([System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'tools.json'), $Utf8NoBom) | ConvertFrom-Json).tools)
# A tool marked local (aya_confirm, aya_inbox) is answered by the bridge itself; the others go to the engine in 1C.
$EngineNames = @($EngineTools | Where-Object { -not $_.local } | ForEach-Object { $_.name })
$Texts = ([System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'texts.json'), $Utf8NoBom) | ConvertFrom-Json)
# The check of injections in data (decision 137): a broken file of patterns stops the bridge at start, never a check skipped.
$Injection = New-Object AgentAYa.Injection ([System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'injection-patterns.json'), $Utf8NoBom))
# The model reads at most the ceiling of an answer of a text (Capped keeps the start): the check reads as far.
$Injection.ReadUpTo = $AnswerCap
$textMsOverride = 0
if ([int]::TryParse([string]$env:AYA_INJECTION_TEXT_MS, [ref]$textMsOverride)) { $Injection.Tighten($textMsOverride) }
$budgetOverride = 0
if ([int]::TryParse([string]$env:AYA_INJECTION_BUDGET_MS, [ref]$budgetOverride)) { $Injection.Widen($budgetOverride) }
$shortBudget = 0
if ([int]::TryParse([string]$env:AYA_INJECTION_SHORT_BUDGET_MS, [ref]$shortBudget)) { $Injection.Shorten($shortBudget) }
# What it found in this session, the newest first, for the board (aya_status injections); dropped with the base of the session.
$InjectionsSeen = New-Object 'System.Collections.Generic.List[object]'
$InjectionsKept = 5
. (Join-Path $PSScriptRoot 'aya-install.ps1')
# Passes of agents: only this bridge's link port holder runs them, on a thread of the host.
$PassHost = New-Object AgentAYa.PassHost -ArgumentList $Link, $Journal, $Injection, $DataDir, $PSCommandPath, $BridgeVersion, ([System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'texts.json'), $Utf8NoBom))
$PassHost.ReadTools = [string[]]@($EngineTools | Where-Object { -not $_.local -and $_.readOnly -ne $false } | ForEach-Object { [string]$_.name })
$PassHost.AllTools = [string[]](@('aya_status', 'aya_pair_start', 'aya_ping', 'aya_unlink') + @($EngineTools | ForEach-Object { [string]$_.name }))
$PassHost.CallTimeoutMs = $CallTimeoutMs
$PassHost.AnswerCap = $AnswerCap
$PassHost.InjectionNote = [string]$Texts.injection.note
$PassHost.UncheckedNote = [string]$Texts.injection.unchecked
# Under a policy of Claude Code (the protected copy) the flags of a pass are not proven to isolate it (decision 139): 1C holds
# passes with a model then.
$PassHost.Managed = $ProtectedCopy
$PassHost.Isolated = -not $ProtectedCopy
if ($env:AYA_CLAUDE_EXE) {
    $PassHost.Claude = if ($env:AYA_CLAUDE_EXE.TrimStart().StartsWith('[')) { [string[]]@($env:AYA_CLAUDE_EXE | ConvertFrom-Json | ForEach-Object { $_ }) } else { [string[]]@($env:AYA_CLAUDE_EXE) }
} else {
    $claudeExe = [AgentAYa.PassFiles]::FindClaude()
    if ($claudeExe) { $PassHost.Claude = [string[]]@($claudeExe) }
}
foreach ($pair in @(@('AYA_MASK_SECONDS', 'MaskSeconds', 1, 10), @('AYA_PASS_FIRST_SECONDS', 'FirstSeconds', 0, 120), @('AYA_PASS_EVERY_SECONDS', 'EverySeconds', 1, 60), @('AYA_PASS_FLUSH_SECONDS', 'FlushSeconds', 1, 60))) {
    $parsedPass = 0
    if ([int]::TryParse([string][Environment]::GetEnvironmentVariable($pair[0]), [ref]$parsedPass)) { $PassHost.($pair[1]) = [Math]::Max($pair[2], [Math]::Min($pair[3], $parsedPass)) }
}
$PassHost.Start()
# Codes of the drafts made in this run, by draftId, oldest first: the person's key to a write, never shown to the
# model. An expired draft is dropped; past the cap the oldest goes (1C refuses an expired code anyway).
$DraftCodes = [ordered]@{}
$DraftCap = 100
# The longest field of a plan of a goal the window shows whole: what 1C keeps of a saved query (aya_Goals.QueryLength); a longer
# one gets no window.
$PlanFieldLimit = 20000
# Drafts the person declined in this run: the chat does not ask for them again (no new code from 1C either).
$DeclinedDrafts = New-Object 'System.Collections.Generic.List[string]'
$BatchCap = 20
# Several drafts in one window only when the base allows it (setting confirm.batch, from the ping; decision 121: off by default).
$BatchOn = $false
$ConfirmWaitSeconds = 600
$parsedWait = 0
if ([int]::TryParse([string]$env:AYA_CONFIRM_WAIT_SECONDS, [ref]$parsedWait)) { $ConfirmWaitSeconds = [Math]::Max(10, [Math]::Min(3600, $parsedWait)) }
# Claude's input, read in the background: a wait for the person can end without a line, and the read it left
# pending is the next line of the main loop, so nothing is lost. [Console]::In cannot be used: its ReadLineAsync
# blocks (a synchronized reader in .NET Framework).
$StdIn = New-Object System.IO.StreamReader -ArgumentList ([Console]::OpenStandardInput()), $Utf8NoBom, $false
$ReadTask = $null
$ReadTimedOut = $false
$ClientElicits = $false
$InputClosed = $false
# Whether 1C can write (the write extension and the history of changes), from the last ping; refreshed by aya_status
# when older than a minute, so that the board's polling does not ask 1C every time.
$WriteState = $null
$WriteCheckedAt = [DateTime]::MinValue
$WriteCheckSeconds = 60
$checkOverride = 0
if ([int]::TryParse([string]$env:AYA_WRITE_CHECK_SECONDS, [ref]$checkOverride)) { $WriteCheckSeconds = [Math]::Max(1, [Math]::Min(60, $checkOverride)) }
# The write gate from the last ping (writeMode) and whether aya_ping has told the person of the read-only mode already.
$WriteMode = $null
$WriteModeTold = $false
$ReleaseTold = $false
# What the agent may do here from the last ping (capabilities): told to the person once a session instead of the write gate alone,
# and carried by aya_status for the board.
$Capabilities = $null
$SetupMode = $null
# The mode of the base from the last ping (decision 136): work - a working base, Agent aYa only reads there; copy - a copy an
# administrator marked in 1C. Shown in the status and told to the person once a session in a working base; 1C decides the writes.
$BaseMode = $null
$BaseModeTold = $false
# Fail closed for a window: the last mode 1C told for the base of the link holds while a ping fails or an engine stops saying it,
# and without an answer of 1C to its last ping no window of a document is shown.
$LinkBaseMode = $null
$PingAnswered = $false
# Whether the engine of the base named modelPasses in its ping (it knows the passes of agents with a model): only then aya_status
# says this computer runs none without claude.exe.
$ModelPasses = $false
# Whether this aya_confirm has asked 1C its mode already (Working-Base): once a call, not once per draft of a batch.
$ModeAsked = $false
$RecentCalls = New-Object 'System.Collections.Generic.List[string]'
$FreshSeconds = 120
# The window may only be made longer from outside: a shorter one would weaken the batch.
$freshAsked = 0
if ([int]::TryParse([string]$env:AYA_FRESH_SECONDS, [ref]$freshAsked) -and $freshAsked -gt 120) { $FreshSeconds = $freshAsked }
$ElicitCount = 0
# The folder the bridge started in: the folder of the session, whose .claude the guard of the window reads (decision 121).
$StartFolder = (Get-Location).Path
# Messages read from Claude while the bridge waited for the person's answer, handled after it; past the cap a request
# is refused as busy.
$Pending = New-Object 'System.Collections.Generic.Queue[string]'
$PendingCap = 200
# Incoming files: at most 20 taken per scan and 200 checked per sync, 50 hashes per question to 1C; a file written
# within 2 s waits.
$InboxRoot = $env:AYA_INBOX_ROOT
$InboxScanCap = 20
$InboxStateBatch = 50
$InboxQuietMs = 2000
$InboxFolders = [string[]]@([AgentAYa.Inbox]::Keys | ForEach-Object { [string]$Texts.inbox.folders.$_ })
$InboxSyncCap = 200
# Files 1C refused with an error (a file 1C will never take gets a state instead, so an error means: later), by link and
# hash ("linkId|sha256" -> until, reason, name): such a file stays and is not sent again for $InboxHoldSeconds unless its
# bytes change, and every answer lists it with 1C's last reason. Silence of 1C is not a refusal: the file goes again at
# the next scan. AYA_INBOX_HOLD_SECONDS (1..3600, default 900) is for checks.
$InboxHoldSeconds = 900
$parsedHold = 0
if ([int]::TryParse([string]$env:AYA_INBOX_HOLD_SECONDS, [ref]$parsedHold)) { $InboxHoldSeconds = [Math]::Max(1, [Math]::Min(3600, $parsedHold)) }
$InboxHeld = @{}
# A refusal of the whole tool for rights (1C's own texts, ru and en): it stops the run like an unknown tool.
$InboxRightsPattern = '\u041d\u0435\u0434\u043e\u0441\u0442\u0430\u0442\u043e\u0447\u043d\u043e \u043f\u0440\u0430\u0432|\u041d\u0430\u0440\u0443\u0448\u0435\u043d\u0438\u0435 \u043f\u0440\u0430\u0432|Insufficient rights|Access right violation'

# The next line from Claude, $null when the input closed. A timeout (ms, -1 for none) that passes without a line sets
# $ReadTimedOut and leaves the read pending for the next call.
function Read-Line([int]$TimeoutMs) {
    $script:ReadTimedOut = $false
    if ($null -eq $script:ReadTask) { $script:ReadTask = $script:StdIn.ReadLineAsync() }
    $isDone = $true
    try { $isDone = $script:ReadTask.Wait($TimeoutMs) } catch { $isDone = $true }
    if (-not $isDone) { $script:ReadTimedOut = $true; return $null }
    $finished = $script:ReadTask
    $script:ReadTask = $null
    if ($finished.Status -ne [System.Threading.Tasks.TaskStatus]::RanToCompletion) { return $null }
    return $finished.Result
}

function Write-Message($Message) {
    $json = $Message | ConvertTo-Json -Depth 20 -Compress
    [Console]::Out.Write($json + "`n")
    [Console]::Out.Flush()
}

function Write-Result($Id, $Result) {
    Write-Message ([ordered]@{ jsonrpc = '2.0'; id = $Id; result = $Result })
}

function Write-Error-Response($Id, [int]$Code, [string]$Text) {
    Write-Message ([ordered]@{ jsonrpc = '2.0'; id = $Id; error = [ordered]@{ code = $Code; message = $Text } })
}

function Text-Result($Value, [bool]$IsError = $false) {
    $text = if ($Value -is [string]) { $Value } else { $Value | ConvertTo-Json -Depth 20 }
    $text = $script:Link.Capped($text, $script:AnswerCap, $script:CurrentTool)
    return [ordered]@{ content = @([ordered]@{ type = 'text'; text = $text }); isError = $IsError }
}

function Get-Configurations {
    $path = Join-Path $PluginRoot 'config\configurations.json'
    $text = [System.IO.File]::ReadAllText($path, $Utf8NoBom)
    return ($text | ConvertFrom-Json).configurations
}

function New-Tool($Name, $Title, $Description, [bool]$ReadOnly) {
    return [ordered]@{
        name = $Name
        title = $Title
        description = $Description
        inputSchema = [ordered]@{ type = 'object'; properties = [ordered]@{}; additionalProperties = $false }
        annotations = [ordered]@{ readOnlyHint = $ReadOnly; destructiveHint = $false; openWorldHint = $false }
    }
}

# aya_labels is listed because the plugin reaches only the tools of the session ($.mcp.call); the plugin refuses a call of the model
# (tool.call) and the bridge answers only with the key of the run: decision 162.
function New-LabelsTool {
    $tool = New-Tool 'aya_labels' 'Agent aYa labels (the plugin only)' 'Not for the model: the plugin of Agent aYa draws the values of labels for the person with it. Never call it and never ask the person to.' $true
    $tool.inputSchema = [ordered]@{ type = 'object'; properties = [ordered]@{ labels = [ordered]@{ type = 'array'; items = [ordered]@{ type = 'string' }; maxItems = 100 } } }
    return $tool
}

# aya_card (decision 185): a button of a card of the pane stops an agent or lowers its level one step - only what narrows. Listed for the
# plugin, which refuses the model's calls; the bridge answers only a call with the key of the run (as aya_labels, decision 162).
function New-CardTool {
    $tool = New-Tool 'aya_card' 'Agent aYa card (the plugin only)' 'Not for the model: a button of the pane of Agent aYa stops an agent or lowers its level with it. Never call it and never ask the person to.' $false
    $tool.inputSchema = [ordered]@{ type = 'object'; properties = [ordered]@{ agent = [ordered]@{ type = 'string' }; action = [ordered]@{ type = 'string'; enum = @('stop', 'lower') } } }
    return $tool
}

# The call of a card: only with the key of this run, only stop or lower; the key never reaches 1C, the journal names the button.
function Invoke-Card($Arguments) {
    $key = $null
    if ($Arguments -is [System.Collections.IDictionary]) { $key = $Arguments['key'] }
    if ($null -eq $script:LabelsKey -or -not ($key -is [string]) -or -not [string]::Equals($key, $script:LabelsKey, [System.StringComparison]::Ordinal)) {
        return Text-Result 'card: the key of the run is needed. Nothing was changed.' $true
    }
    $action = [string]$Arguments['action']
    if ($action -ne 'stop' -and $action -ne 'lower') { return Text-Result 'card: action is stop or lower. Nothing was changed.' $true }
    $plain = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $plain['agent'] = [string]$Arguments['agent']
    $plain['action'] = $action
    $via = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $via['key'] = $key
    $via['button'] = 'card-' + $action
    $plain['via'] = $via
    return Invoke-Engine 'card' $plain
}

function Get-Tools {
    return @(
        (New-Tool 'aya_status' 'Agent aYa status' 'State of the link between Claude and the 1C infobase (not_paired, waiting, connected, paired_offline, error), which base and user, and which 1C configurations Agent aYa supports; passes, when present, says why agents with a model get no pass on this computer (no claude.exe) - tell the person. Call it first when the user asks about Agent aYa, agents or the 1C connection.' $true),
        (New-Tool 'aya_pair_start' 'Start pairing with 1C' 'Opens a 5-minute pairing window and returns a one-time 6-digit code and the bridge address. Show both to the user: they enter them in 1C (Agent aYa link form). Each call replaces the previous code.' $false),
        (New-Tool 'aya_ping' 'Ping the 1C infobase' 'Round trip to the paired 1C infobase through the link: returns the infobase, configuration, user, the engine safe mode, writeMode (write, or read: the agents find, answer and propose but make no drafts until the history of changes keeps what they write; missing names what to switch on), baseMode (work: a working base - Agent aYa only reads, finds, answers and proposes, aya_draft gives a preview and nothing is written; copy: a copy an administrator marked in 1C, till when) and capabilities (per operation - questions, findings L1, proposals L2, drafts and yes L3 per agent kind, rules, a new agent, a change of an agent, setup mode - available or not, why and who switches it on; the ceiling of the rights of the agent; text). tellPerson, when present, is said to the person once. Fails with a clear message when 1C is not connected.' $true),
        (New-Tool 'aya_unlink' 'Forget the 1C link' 'Removes the stored link on this computer; 1C has to be paired again. Use only when the user asks to disconnect.' $false),
        (New-LabelsTool),
        (New-CardTool)
    ) + @($EngineTools | ForEach-Object {
        [ordered]@{
            name = $_.name
            title = $_.title
            description = $_.description
            inputSchema = $_.inputSchema
            annotations = [ordered]@{ readOnlyHint = ($_.readOnly -ne $false); destructiveHint = $false; openWorldHint = $false }
        }
    })
}

function Get-LinkState {
    $state = $Link.State()
    $link = [ordered]@{}
    # linkId is for the bridge's own calls (aya_inbox), not for the model or the pane.
    foreach ($key in $state.Keys) { if ($key -ne 'linkId') { $link[$key] = $state[$key] } }
    # A session bound to a base (decision 125) shows that base, not the one that polled last.
    if ($null -ne $script:BoundLink) {
        $described = $script:Link.DescribeLink($script:BoundLink)
        $link.bound = $true
        $link.infobase = $(if ($null -ne $described) { $described[0] } else { Bound-Said })
        $link.user = $(if ($null -ne $described) { $described[1] } else { $null })
        $link.state = $(if ($script:Link.LinkAlive($script:BoundLink)) { 'connected' } elseif ($null -ne $described) { 'paired_offline' } else { 'not_paired' })
        if ($link.state -ne 'connected') { $link.lastSeen = $null; $link.latencyMs = $null }
    }
    if ($link.state -eq 'not_paired' -or $link.state -eq 'paired_offline') {
        $link.steps = @(
            $(if ($script:ChatInstallOn) { 'Install the Agent aYa extensions into the 1C infobase: aya_install with operation install (the person confirms in 1C).' } else { 'Install the Agent aYa extensions into the 1C infobase: installing from the chat is switched off on this computer by a setting, an administrator installs them by hand in 1C, ' + [string]$script:Texts.install.manual + ', with the .cfe files of the set (' + [string]$script:Texts.install.readme + ', ' + [string]$script:Texts.install.readmeWay2 + ').' }),
            'Pair: call aya_pair_start, then enter the 6-digit code and the bridge address in 1C (Agent aYa link form). 1C must stay open: the link runs inside the user''s 1C session.'
        )
        # A link whose 1C is closed: opening 1C comes first (decision 199).
        if ($link.state -eq 'paired_offline') { $link.steps = @([string]$script:Texts.hints.offline) + $link.steps }
    }
    # The name of the user of 1C is personal data: the model gets its label, the plugin draws the name for the person (decision
    # 162). The name of the computer of 1C is of use to neither.
    $link.Remove('device')
    if ($link.user) { $link.user = $script:Masker.MaskUser([string]$link.user) }
    return $link
}

# Decision 125: a session of Claude works with one base. The first call of the model that reaches 1C binds the session to that
# link; later calls go only there, so a second base that polls the same bridge never gets the calls, the codes or the yes of this
# session. A pairing that completed (a new link) or the unlink in this session binds it anew; the codes of drafts, the labels of
# personal data and what the ping told are dropped then.
$BoundLink = $null
$BoundBase = ''
$BoundUser = ''
$PairLinksBefore = $null
$PairUntil = $null

function Bind-Link([string]$LinkId) {
    $rebind = $null -ne $script:BoundLink -and $script:BoundLink -ne $LinkId
    $script:BoundLink = $LinkId
    $script:BoundBase = Bound-Base
    $described = $script:Link.DescribeLink($LinkId)
    $script:BoundUser = $(if ($null -ne $described) { [string]$described[1] } else { '' })
    Reset-BaseState $rebind
}

function Unbind-Link {
    $had = $null -ne $script:BoundLink
    $script:BoundLink = $null
    $script:BoundBase = ''
    $script:BoundUser = ''
    Reset-BaseState $had
}

# What the bridge keeps of a base: dropped when the session moves to another base ($All: the codes and the labels too).
function Reset-BaseState([bool]$All) {
    $script:WriteState = $null
    $script:WriteCheckedAt = [DateTime]::MinValue
    $script:WriteMode = $null
    $script:Capabilities = $null
    $script:SetupMode = $null
    $script:BaseMode = $null
    $script:LinkBaseMode = $null
    $script:PingAnswered = $false
    $script:ModelPasses = $false
    # Another base is told its own mode once.
    $script:BaseModeTold = $false
    $script:BatchOn = $false
    if ($All) {
        $script:InjectionsSeen.Clear()
        $script:DraftCodes.Clear()
        $script:DeclinedDrafts.Clear()
        $script:Masker = New-Object AgentAYa.Masker
        $script:Masker.Persist($script:LabelsFile)
    }
}

# A pairing started in this session binds it to the link that pairing made, once 1C has paired.
function Sync-Pairing {
    if ($null -eq $script:PairLinksBefore) { return }
    # Only a link paired within the window of this session binds it, also when the session asks long after the window: a link
    # another Claude window pairs later (the bridges share links.dat, decision 131) does not.
    $new = @($script:Link.LinkIdsBefore($script:PairUntil) | Where-Object { $script:PairLinksBefore -notcontains $_ })
    if ($new.Count -gt 0) {
        $script:PairLinksBefore = $null
        $script:PairUntil = $null
        Bind-Link ([string]$new[$new.Count - 1])
    } elseif ([DateTime]::UtcNow -gt $script:PairUntil) {
        $script:PairLinksBefore = $null
        $script:PairUntil = $null
    }
}

function Call-Bound([string]$Tool, $Arguments, [int]$TimeoutMs, [switch]$NoBind) {
    Sync-Pairing
    if ($null -eq $script:BoundLink) {
        $call = $script:Link.Call($Tool, $Arguments, $TimeoutMs)
        if ($call.LinkId -and -not $NoBind) { Bind-Link ([string]$call.LinkId) }
        return $call
    }
    $call = $script:Link.CallLink($Tool, $Arguments, $TimeoutMs, $script:BoundLink)
    if (-not $call.Ok -and [string]$call.Error -eq '1C is not connected on this link') {
        $call.Error = '1C of the base this session works with (' + (Bound-Said) + ') is not connected: the person opens 1C of that base (offer it: aya_install with operation open, after their yes, or at once if they asked to open 1C), or pairs again (aya_pair_start); for another base the person closes this session of Claude and starts a new one'
    }
    return $call
}

# 1C does not answer: the link state, and for a link whose 1C is closed the offer to open it (decision 199) - the model offers, the
# person says yes or asks, then aya_install open; never a password.
function Offline-Text([string]$State) {
    $text = '1C is not connected (link state: ' + $State + ').'
    if ($State -eq 'paired_offline') { $text += ' ' + [string]$script:Texts.hints.offline }
    return $text
}

# The name of a base for the person: the base of a server connection (Ref), the folder of a file base, else the string as 1C sent it.
function Base-Name([string]$Infobase) {
    if ($Infobase -match '(?i)\bRef\s*=\s*"([^"]+)"') { return $Matches[1] }
    if ($Infobase -match '(?i)\bFile\s*=\s*"([^"]+)"') { return [System.IO.Path]::GetFileName($Matches[1].TrimEnd('\', '/')) }
    return $Infobase
}

# The base and the user of the bound link, for the person: 'base (user)'; empty when the session is not bound or the link is gone.
function Bound-Base {
    if ($null -eq $script:BoundLink) { return '' }
    $described = $script:Link.DescribeLink($script:BoundLink)
    if ($null -eq $described) { return '' }
    return ((Base-Name ([string]$described[0])) + $(if ($described[1]) { ' (' + [string]$described[1] + ')' } else { '' }))
}

# The same in a text the model reads: the name of the user of 1C as its label.
function Bound-Said {
    if (-not $script:BoundUser) { return $script:BoundBase }
    return $script:BoundBase.Replace('(' + $script:BoundUser + ')', '(' + $script:Masker.MaskUser($script:BoundUser) + ')')
}

function Remember-Write($PingResult) {
    # The write gate of the engine: read only until the history of changes keeps what the agents write.
    if ($PingResult -is [System.Collections.Generic.Dictionary[string,object]] -and $PingResult['writeMode'] -is [System.Collections.Generic.Dictionary[string,object]]) {
        $script:WriteMode = $PingResult['writeMode']
    }
    if ($PingResult -is [System.Collections.Generic.Dictionary[string,object]]) {
        $script:PingAnswered = $true
        # A 1C without capabilities (an older engine) leaves none: those of a base linked before are not shown.
        $script:Capabilities = if ($PingResult['capabilities'] -is [System.Collections.Generic.Dictionary[string,object]]) { $PingResult['capabilities'] } else { $null }
        # The setup mode of 1C (decision 104): shown in the status and the pane; only a person in 1C switches it.
        $script:SetupMode = if ($PingResult['setupMode'] -is [System.Collections.Generic.Dictionary[string,object]]) { $PingResult['setupMode'] } else { $null }
        # The mode of the base (decision 136): an engine older than it says none, and none of a base linked before is shown.
        $script:BaseMode = if ($PingResult['baseMode'] -is [System.Collections.Generic.Dictionary[string,object]]) { $PingResult['baseMode'] } else { $null }
        if ($null -ne $script:BaseMode) { $script:LinkBaseMode = $script:BaseMode }
        # An engine that does not say it (older than decision 121) keeps the batch off.
        $script:BatchOn = $PingResult['confirmBatch'] -eq $true
        # A base that allows the passes of agents (modelPasses.allowed true): only then aya_status says this computer runs none
        # without claude.exe - a base that forbids them hears nothing of Claude Code.
        $passes = $PingResult['modelPasses']
        $script:ModelPasses = $passes -is [System.Collections.Generic.Dictionary[string,object]] -and $passes['allowed'] -eq $true
    }
    if ($PingResult -is [System.Collections.Generic.Dictionary[string,object]] -and $PingResult.ContainsKey('write')) {
        $write = $PingResult['write']
        if ($write -is [System.Collections.Generic.Dictionary[string,object]]) {
            $write['checkedAt'] = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
            $script:WriteState = $write
            $script:WriteCheckedAt = [DateTime]::UtcNow
        }
    }
}

function Current-Write([switch]$Fresh) {
    if ($script:Link.State()['state'] -ne 'connected') {
        # Asked fresh for a window (Working-Base), a link that is not connected is no answer of 1C.
        if ($Fresh) { $script:PingAnswered = $false }
        return $null
    }
    if ($Fresh -or ([DateTime]::UtcNow - $WriteCheckedAt).TotalSeconds -ge $WriteCheckSeconds) {
        # The status of the pane does not choose the base of the session (decision 125): only a call of the model binds it. A
        # window asks fresh and waits as long as its commit would; the status of the pane waits 5 s.
        $wait = if ($Fresh) { $CallTimeoutMs } else { [Math]::Min(5000, $CallTimeoutMs) }
        $call = Call-Bound 'ping' (New-Object 'System.Collections.Generic.Dictionary[string,object]') $wait -NoBind
        # Only a map is an answer: a result of another kind kept the mode of the previous ping. A missed ping keeps the modes 1C
        # told last for the pane, with a note; no window and no batch is shown without an answer (PingAnswered).
        $script:PingAnswered = $call.Ok -and ($call.Result -is [System.Collections.Generic.Dictionary[string,object]])
        if ($script:PingAnswered) { Remember-Write $call.Result } else { $script:WriteCheckedAt = [DateTime]::UtcNow }
    }
    return $WriteState
}

function Invoke-Status {
    $configurations = @(Get-Configurations | ForEach-Object { [ordered]@{ title = $_.title; status = $_.status } })
    $link = Get-LinkState
    $status = [ordered]@{
        bridgeVersion = $BridgeVersion
        connected = ($link.state -eq 'connected')
        link = $link
        write = $null
        configurations = $configurations
    }
    # 1C and the bridge give times in UTC (ending in Z): the model says them in the time of this computer by its offset.
    $offset = [TimeZoneInfo]::Local.GetUtcOffset([DateTime]::UtcNow)
    $status.clock = [ordered]@{
        local = [DateTime]::Now.ToString('yyyy-MM-dd HH:mm', [System.Globalization.CultureInfo]::InvariantCulture)
        offset = $(if ($offset -lt [TimeSpan]::Zero) { '-' } else { '+' }) + $offset.Duration().ToString('hh\:mm')
    }
    $write = Current-Write
    if ($null -ne $write) { $status.write = $script:Link.Serialize($write) | ConvertFrom-Json }
    if ($null -ne $write -and $null -ne $script:WriteMode) { $status.writeMode = $script:Link.Serialize($script:WriteMode) | ConvertFrom-Json }
    if ($null -ne $write -and $null -ne $script:Capabilities) { $status.capabilities = $script:Link.Serialize($script:Capabilities) | ConvertFrom-Json }
    if ($null -ne $write -and $null -ne $script:SetupMode) { $status.setupMode = $script:Link.Serialize($script:SetupMode) | ConvertFrom-Json }
    if ($null -ne $write -and $null -ne $script:BaseMode) { $status.baseMode = $script:Link.Serialize($script:BaseMode) | ConvertFrom-Json }
    if ($null -ne $write -and -not $script:PingAnswered) { $status.modeNote = '1C did not answer its last check: the modes shown are those 1C told last, and no draft is confirmed from the chat until 1C answers.' }
    # No claude.exe of Claude Code found (a computer with Claude Desktop only, an npm claude.cmd): agents with a model get no pass
    # here, and 1C is not asked for one, said when the base allows the passes in its ping.
    if ($script:ModelPasses -and $PassHost.PassProblem) {
        $status.passes = [ordered]@{ ready = $false; text = [string]$script:Texts.pass.noClaude }
    }
    # A pass of an agent runs now on this computer: since when and which agent - never its token or its data.
    $running = $PassHost.RunningPass()
    if ($null -ne $running) { $status.passRunning = [ordered]@{ since = [string]$running['since']; agent = [string]$running['agent'] } }
    if ($Journal.Error) { $status.journalError = $Journal.Error }
    if ([AgentAYa.Link]::PortNote) { $status.portNote = [AgentAYa.Link]::PortNote }
    # The model may call aya_status too: the fragments it reads there carry their own note.
    if ($script:InjectionsSeen.Count -gt 0) { $status.injections = $script:InjectionsSeen.ToArray(); $status.injectionNote = [string]$script:Texts.injection.seen }
    return Text-Result $status
}

function Invoke-PairStart {
    if ($Link.Error -and -not $Link.Error.StartsWith('listener ' + $Link.Address + ':')) {
        return Text-Result ("The bridge cannot pair: " + $Link.Error) $true
    }
    $code = $Link.StartPairing()
    if (-not $Link.IsListening) { return Text-Result ("The bridge listener is not running: " + $Link.Error) $true }
    # The session moves to the base paired now once 1C has paired (Sync-Pairing, decision 125): a pairing window alone moves
    # nothing, and only while it is open (a few seconds more for the pairing in flight).
    $script:PairLinksBefore = @($Link.LinkIds())
    $script:PairUntil = [DateTime]::UtcNow.AddSeconds($Link.PairTtlSeconds + 10)
    return Text-Result ([ordered]@{
        code = $code
        address = $Link.Address + ':' + $Link.Port
        expiresInSeconds = $Link.PairTtlSeconds
        note = 'Show the code and the address to the user. They enter them in 1C, section Administration, form Claude connection; the code works once.'
    })
}

function Invoke-Ping {
    $state = $Link.State()
    if ($state['state'] -ne 'connected') { return Text-Result (Offline-Text ([string]$state['state'])) $true }
    $call = Call-Bound 'ping' (New-Object 'System.Collections.Generic.Dictionary[string,object]') $CallTimeoutMs
    # A ping without an answer, or with a result that is not a map, is no answer of 1C about its modes.
    if (-not ($call.Ok -and $call.Result -is [System.Collections.Generic.Dictionary[string,object]])) { $script:PingAnswered = $false }
    # The text of an error may come from 1C, also one that reads as the bridge's own: checked and cleaned as every text of the
    # data.
    if (-not $call.Ok) {
        $checked = $script:Injection.CheckText([string]$call.Error, 'aya_ping', 'error')
        $said = [string]$checked.Value
        return Text-Result ($(if ($said -like '1C did not answer*') { $said } else { '1C answered with an error: ' + $said }) + (Injection-Tail $checked)) $true
    }
    if (-not ($call.Result -is [System.Collections.Generic.Dictionary[string,object]])) { return Text-Result '1C answered its ping with something that is not its status: no mode of the base is known, and no draft is confirmed from the chat until 1C answers.' $true }
    Remember-Write $call.Result
    # An engine that names modelPasses knows the passes of agents: a host silent since an Unknown tool of goal_due asks again.
    if ($call.Result -is [System.Collections.Generic.Dictionary[string,object]] -and $call.Result.ContainsKey('modelPasses')) { $PassHost.SawModelPasses() }
    # Once a session the person hears what the agent can do here, what not, why and who switches it on (capabilities); a 1C
    # without them tells the write gate alone.
    $mode = $call.Result['writeMode']
    $capabilities = $call.Result['capabilities']
    if ($capabilities -is [System.Collections.Generic.Dictionary[string,object]] -and [string]$capabilities['text'] -and -not $script:WriteModeTold) {
        $call.Result['tellPerson'] = 'Tell the person once, in their language, in plain words, what Agent aYa can and cannot do here, why and who switches it on: ' + [string]$capabilities['text']
        $script:WriteModeTold = $true
    } elseif ($mode -is [System.Collections.Generic.Dictionary[string,object]] -and [string]$mode['mode'] -eq 'read' -and -not $script:WriteModeTold) {
        $call.Result['tellPerson'] = 'Tell the person once, in their language: ' + [string]$mode['text']
        $script:WriteModeTold = $true
    }
    # A working base (decision 136): once a session the person hears that Agent aYa only reads here and where a copy is marked,
    # unless that text was told already; any mode but exactly copy is a working base.
    $base = if ($call.Result.ContainsKey('baseMode')) { $call.Result['baseMode'] } else { $null }
    if ($base -is [System.Collections.Generic.Dictionary[string,object]] -and [string]$base['mode'] -cne 'copy' -and [string]$base['text'] -and -not $script:BaseModeTold) {
        $said = if ($call.Result.ContainsKey('tellPerson')) { [string]$call.Result['tellPerson'] } else { '' }
        if (-not $said.Contains([string]$base['text'])) {
            $told = 'Tell the person once, in their language: ' + [string]$base['text']
            $call.Result['tellPerson'] = if ($said) { $said + ' ' + $told } else { $told }
        }
        $script:BaseModeTold = $true
    }
    # A release of BP the build was not tested on (decision 121): a warning once a session, never a refusal.
    $release = if ($call.Result.ContainsKey('release')) { $call.Result['release'] } else { $null }
    if ($release -is [System.Collections.Generic.Dictionary[string,object]] -and $release['tested'] -eq $false -and [string]$release['text'] -and -not $script:ReleaseTold) {
        $warning = 'Warn the person once, in their language: ' + [string]$release['text']
        $call.Result['tellPerson'] = if ($call.Result.ContainsKey('tellPerson')) { [string]$call.Result['tellPerson'] + ' ' + $warning } else { $warning }
        $script:ReleaseTold = $true
    }
    $low = Low-ClientLimit
    if ($null -ne $low -and -not $script:LimitTold) {
        $need = [Math]::Ceiling($script:AnswerCap / 2)
        $cut = 'answers of Agent aYa longer than about ' + (2 * $low.tokens) + ' characters (it answers up to ' + $script:AnswerCap + ') reach the model cut to their first 2000 characters'
        $fix = ' A Windows administrator removes the variable or sets it to ' + $need + ' or more.'
        # Only a low value in the environment of this session is a fact of it; a variable of Windows acts where it wins over the policy.
        $warning = if ($low.here) { 'Warn the person once, in their language: MAX_MCP_OUTPUT_TOKENS=' + $low.tokens + ' in the environment of this session of Claude Code: ' + $cut + '.' + $fix }
            else { 'Warn the person once, in their language: ' + $low.where + ' sets MAX_MCP_OUTPUT_TOKENS=' + $low.tokens + '. In a new session of Claude Code without the policy, and in a session that Claude Desktop or Cowork starts (there that variable wins over the policy), ' + $cut + '.' + $fix }
        $call.Result['tellPerson'] = if ($call.Result.ContainsKey('tellPerson')) { [string]$call.Result['tellPerson'] + ' ' + $warning } else { $warning }
        $script:LimitTold = $true
    }
    # 1C names its user in plain text: the model gets the label, as in aya_status.
    if ($call.Result['user'] -is [string]) { $call.Result['user'] = $script:Masker.MaskUser([string]$call.Result['user']) }
    return Text-Result $call.Result
}

# Decision 117, supplement 4: the limit of an MCP answer of Claude Code, MAX_MCP_OUTPUT_TOKENS, below what the ceiling of the bridge
# needs (Claude Code keeps an answer whole up to about 2 x the limit characters): in the environment Claude Code started the bridge
# with (here: a fact of this session), else in the variables of the Windows user or of the computer (they win over the policy in a
# session of Claude Desktop). $null when none is lower. AYA_LIMIT_TEST_USER and AYA_LIMIT_TEST_MACHINE stand for those variables in
# checks (none: no variable).
$LimitTold = $false
function Low-ClientLimit {
    $user = if ($null -ne $env:AYA_LIMIT_TEST_USER) { $env:AYA_LIMIT_TEST_USER } else { [Environment]::GetEnvironmentVariable('MAX_MCP_OUTPUT_TOKENS', 'User') }
    $machine = if ($null -ne $env:AYA_LIMIT_TEST_MACHINE) { $env:AYA_LIMIT_TEST_MACHINE } else { [Environment]::GetEnvironmentVariable('MAX_MCP_OUTPUT_TOKENS', 'Machine') }
    $places = @(@('the environment of Claude Code', $env:MAX_MCP_OUTPUT_TOKENS, $true), @('A variable of the Windows user', $user, $false),
                @('A variable of the computer', $machine, $false))
    foreach ($place in $places) {
        $tokens = 0
        if ([int]::TryParse([string]$place[1], [ref]$tokens) -and $tokens -gt 0 -and 2 * $tokens -lt $script:AnswerCap) {
            return @{ tokens = $tokens; where = $place[0]; here = $place[2] }
        }
    }
    return $null
}

# An engine tool: labels in the arguments become values, the call goes to 1C, personal data in the result becomes
# labels; every call leaves one anonymized line in the journal.
function Invoke-Engine([string]$Tool, $Arguments) {
    # A completed pairing moves the session before the labels are read (decision 125): the labels of one base never reach another.
    Sync-Pairing
    $state = $Link.State()
    if ($state['state'] -ne 'connected') { return Text-Result (Offline-Text ([string]$state['state'])) $true }
    if ($null -eq $Arguments -or -not ($Arguments -is [System.Collections.Generic.Dictionary[string,object]])) {
        $Arguments = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    }
    $context = Call-Context $Arguments
    # What the model read before a request for a change (Note-Call): the background polls of the plugin - the counter of «Вопросы»
    # and the pane of the cats - are no reads of the model and would push its own reads out of the window's list (decision 187). A
    # command of the plugin is noted: its text goes into the chat and the model reads it. Only the two polls themselves: the
    # counter is activity with count, the pane is agents - a mark of a button on any other tool is no background poll, and that
    # read stays in the window's list.
    $background = ($context['why'] -eq 'button:counter' -and $Tool -eq 'activity' -and $Arguments.ContainsKey('count') -and $Arguments['count'] -eq $true) `
        -or ($context['why'] -eq 'button:board' -and $Tool -eq 'agents')
    if (-not $background) { Note-Call $Tool }
    $badName = [AgentAYa.Masker]::BadName($Arguments)
    if ($null -ne $badName) {
        $Journal.Write($Tool, (New-Object 'System.Collections.Generic.Dictionary[string,object]'), $false, 'bad argument name', 0, $context)
        return Text-Result ("The name '" + $badName + "' is not allowed for an argument or a query parameter: use letters, digits and _ (a 1C identifier), as in &Period.") $true
    }
    # The task of a goal is kept in 1C and runs later without the bridge's labels: a label in it would store the personal value
    # and let the trial pass of the plan echo it in a column (decision 175). An object goes there by its reference.
    if ($Tool -eq 'goal' -and $Arguments.ContainsKey('task') -and [AgentAYa.Masker]::HasLabel($Arguments['task'])) {
        $Journal.Write($Tool, $Arguments, $false, 'label in a goal task', 0, $context)
        return Text-Result 'A goal''s task cannot hold labels of personal data: 1C keeps the task and runs it later without them. Name an object by its reference (Type:uuid from aya_find or aya_query), or set the condition by a field of the table. Nothing is changed.' $true
    }
    # The words of a goal (its title and why the model) are kept in 1C as free text: a label turned back into a name there comes
    # back to the model later as plain text, 1C cannot tell it is personal data (the delayed echo, decision 194).
    if ($Tool -eq 'goal' -and (($Arguments.ContainsKey('goal') -and [AgentAYa.Masker]::HasLabel($Arguments['goal'])) -or
        ($Arguments.ContainsKey('whyModel') -and [AgentAYa.Masker]::HasLabel($Arguments['whyModel'])))) {
        $Journal.Write($Tool, $Arguments, $false, 'label in the words of a goal', 0, $context)
        return Text-Result 'The words of a goal cannot hold labels of personal data: 1C keeps them as plain text, and a name put there comes back unmasked. Word the goal without the name (for example: the debt of a counterparty) and give the object by its reference (Type:uuid from aya_find or aya_query) in the task or the parameters of the template. Nothing is changed.' $true
    }
    $unknown = New-Object 'System.Collections.Generic.List[string]'
    $plain = $Masker.UnmaskArguments($Tool, $Arguments, $unknown)
    if ($unknown.Count -gt 0) {
        $Journal.Write($Tool, $Arguments, $false, 'unknown labels', 0, $context)
        return Text-Result ('Unknown labels: ' + ($unknown -join ', ') + '. Labels are valid only while this bridge runs: find the objects again with aya_find or query them anew.') $true
    }
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    # «Полная проверка» of aya_anomalies (full) runs up to two minutes in 1C (aya_Anomalies.FullBudget): the bridge waits for it.
    $timeout = if ($Tool -eq 'anomalies' -and $plain.ContainsKey('full') -and $plain['full'] -eq $true) { $FullTimeoutMs } else { $CallTimeoutMs }
    $call = Call-Bound $Tool $plain $timeout
    $ms = $watch.ElapsedMilliseconds
    if (-not $call.Ok) {
        $message = $Masker.MaskKnown([string]$call.Error)
        $Journal.Write($Tool, $Arguments, $false, [AgentAYa.Journal]::Failure($message), $ms, $context)
        if ($message -like '1C did not answer*' -or $message -like '1C is not connected*') {
            # 1C may send such a text too: checked and cleaned, without «1C refused».
            $checked = $script:Injection.CheckText($message, ('aya_' + $Tool), 'error')
            return Text-Result ([string]$checked.Value + (Injection-Tail $checked)) $true
        }
        $refusal = Refusal-Of $message ('aya_' + $Tool) 'error'
        return Text-Result ($refusal.reason + (Injection-Tail $refusal.checked)) $true
    }
    # A draft of the setup mode (aya_setup) has a code of its own as well, and so has the plan of an agent (aya_activate, aya_setup
    # with change agent): a new agent, its level and its interval change only by the person's yes in the window or in 1C.
    if ($Tool -eq 'activate' -or $Tool -eq 'setup') {
        # An engine older than this plugin answers the plan with a key the model could send back by itself: the key stays here.
        $old = $call.Result
        if ($old -is [System.Collections.Generic.Dictionary[string,object]] -and $old.ContainsKey('plan') -and $old.ContainsKey('key') -and -not $old.ContainsKey('draftId')) {
            $Journal.Write($Tool, $Arguments, $false, 'old engine: a plan with a key', $ms, $context)
            return Text-Result ('The extensions of Agent aYa in 1C are older than this plugin: they confirm an agent without the person''s window. Nothing is changed. Tell the person: ' + $Texts.agent.oldEngine) $true
        }
    }
    # The plan of an agent with a goal (aya_goal) is a draft of the operation agent as well: a code 1C sent anyway stays here, and
    # the yes goes by the window to 'activate' (Confirm-Drafts).
    if ($Tool -eq 'draft' -or $Tool -eq 'setup' -or $Tool -eq 'activate' -or $Tool -eq 'goal') { Keep-DraftCode $call.Result }
    # «Запустить сейчас» (aya_goal with agent and run true): 1C hands the pass of a model agent out at the next goal_due - asked
    # at once, not at the time 1C named; a refusal asks nothing.
    if ($Tool -eq 'goal' -and $plain['run'] -is [bool] -and $plain['run'] -and $call.Result -is [System.Collections.Generic.Dictionary[string,object]] -and -not $call.Result.ContainsKey('refused')) { $PassHost.Soon() }
    $masked = $Masker.Mask($call.Result)
    # A value the model named by its label and 1C echoed back (a parameter or a literal in the select list) goes out as its label again.
    if ([AgentAYa.Masker]::HasLabel($Arguments)) { $masked = $Masker.MaskEcho($masked) }
    # The data as the model reads them: checked for injections and cleaned before the bridge adds its own words.
    $checked = $script:Injection.Check($masked, ('aya_' + $Tool))
    $masked = $checked.Value
    # What to do next, in the bridge's words (texts.json hints): a draft or a plan waits for the person's next message, the
    # questions of a proposal go back as given.
    if ($masked -is [System.Collections.Generic.Dictionary[string,object]]) {
        if ($Tool -eq 'draft' -and $masked['preview'] -is [bool] -and $masked['preview']) {
            # A working base (decision 136): what 1C would fill, no draft and nothing to confirm.
            $masked['next'] = [string]$Texts.hints.preview
        } elseif (($Tool -eq 'draft' -or $Tool -eq 'setup' -or $Tool -eq 'activate' -or $Tool -eq 'goal') -and $masked.ContainsKey('draftId') -and [string]$masked['draftId']) {
            $masked['next'] = [string]$Texts.hints.draft
        }
        if ($Tool -eq 'propose' -and $masked.ContainsKey('questions') -and $masked['questions'] -is [System.Collections.IList] -and $masked['questions'].Count -gt 0) {
            $masked['howToAnswer'] = [string]$Texts.hints.questions
        }
    }
    $outcome = ''
    if ($masked -is [System.Collections.Generic.Dictionary[string,object]]) {
        foreach ($key in 'rowCount', 'more') { if ($masked.ContainsKey($key)) { $outcome += $key + '=' + $masked[$key] + ' ' } }
        if ($masked.ContainsKey('items')) { $outcome += 'items=' + @($masked['items']).Count + ' more=' + $masked['more'] }
    }
    # The journal keeps how many texts were found, never the texts.
    if ($checked.Total -gt 0) { $outcome += ' injection=' + $checked.Total }
    # Unchecked: past the budget of the answer, longer than the windows of the check (start and end only) or out of time (a
    # finding too).
    if ($checked.Unchecked -gt 0) { $outcome += ' injectionUnchecked=' + $checked.Unchecked }
    # What went to the model, by its shape: the text as the model reads it, cut by the ceiling of an answer as Text-Result cuts it.
    $text = $Link.Serialize((Add-Injections $masked $checked))
    $shown = $Link.Capped($text, $script:AnswerCap, $script:CurrentTool)
    $rows = 0
    if ($masked -is [System.Collections.Generic.Dictionary[string,object]]) {
        if ($masked.ContainsKey('rowCount') -and $masked['rowCount'] -is [int]) { $rows = $masked['rowCount'] }
        elseif ($masked.ContainsKey('items')) { $rows = @($masked['items']).Count }
        elseif ($masked.ContainsKey('rows') -and $masked['rows'] -is [System.Collections.IList]) { $rows = $masked['rows'].Count }
    }
    $more = $masked -is [System.Collections.Generic.Dictionary[string,object]] -and $masked['more'] -is [bool] -and $masked['more']
    $context['sent'] = [AgentAYa.Journal]::Sent($shown, $rows, ($more -or $shown.Length -lt $text.Length), $Masker)
    if ($masked -is [System.Collections.Generic.Dictionary[string,object]] -and $masked['draftId'] -is [string]) { $context['draftId'] = $masked['draftId'] }
    # The counter of the button «Вопросы» reads every minute and sends the model nothing: only its failures are journalled
    # (above), not 1440 lines a day of the same number (decision 187).
    $counter = $Tool -eq 'activity' -and $context['why'] -eq 'button:counter' -and $Arguments.ContainsKey('count') -and $Arguments['count'] -eq $true
    if (-not $counter) { $Journal.Write($Tool, $Arguments, $true, $outcome.Trim(), $ms, $context) }
    return Text-Result $text
}

# The context of a call for the journal: why - a button of the plugin only when the call carries the key of this run (via: {key,
# button}, the key of aya_labels, decision 162), every other call a turn of the chat; who - the link, never a person. via is taken
# out of the arguments: 1C never gets it, and a via of the model without the key changes nothing.
function Call-Context($Arguments) {
    $call = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $call['why'] = 'user'
    if ($Arguments.ContainsKey('via')) {
        $via = $Arguments['via']
        [void]$Arguments.Remove('via')
        if ($via -is [System.Collections.Generic.Dictionary[string,object]] -and $null -ne $script:LabelsKey -and $via['key'] -is [string] `
            -and [string]::Equals([string]$via['key'], $script:LabelsKey, [System.StringComparison]::Ordinal) `
            -and $via['button'] -is [string] -and [string]$via['button'] -cmatch '^[a-z][a-z\-]{0,19}$') {
            $call['why'] = 'button:' + [string]$via['button']
        }
    }
    # who: the link the call goes to - only a connected one (State names the last link when none is connected).
    $state = $script:Link.State()
    if ($state['state'] -eq 'connected' -and $state['linkId'] -is [string]) { $call['who'] = [string]$state['linkId'] }
    return $call
}

# The findings of a check put first in an answer with the note of texts.json (decision 137) and kept for the board: the newest
# first, at most $InjectionsKept, each with the time, the tool, the field, the fragment and the score.
function Add-Injections($Answer, $Checked) {
    # The comma keeps an answer that is a list whole: PowerShell would unroll it on the way out.
    if ($null -eq $Checked -or -not $Checked.ToTell) { return ,$Answer }
    Note-Injections $Checked
    return ,($script:Injection.Attach($Answer, $Checked, (Injection-Note $Checked)))
}

# The note of the answer: texts that look like commands to an AI, texts the check could not finish in time (a finding without a
# likeness to a command, said in its own words), the count past the list, texts the model reads that were checked only in part and
# texts not checked at all past the budget of the answer.
function Injection-Note($Checked) {
    $text = $script:Texts.injection
    $lines = New-Object 'System.Collections.Generic.List[string]'
    if ($Checked.Total -gt $Checked.TimedOut) { $lines.Add([string]$text.note) }
    if ($Checked.TimedOut -gt 0) { $lines.Add(([string]$text.timedOut -f $Checked.TimedOut)) }
    if ($Checked.Skipped -gt 0) { $lines.Add(([string]$text.unchecked -f $Checked.Skipped, (@($Checked.Unread) -join '; '))) }
    if ($Checked.Total -gt $Checked.Findings.Count) { $lines.Add(([string]$text.more -f $Checked.Findings.Count, $Checked.Total)) }
    if ($Checked.Partly.Count -gt 0) { $lines.Add(([string]$text.partly -f $Checked.Cut, (@($Checked.Partly) -join '; '))) }
    return ($lines -join ' ')
}

# A refusal of 1C quotes the data it refused (a name of a counterparty, an item, a file): checked and cleaned as the data are,
# in every place the bridge passes one on (an engine tool, a new code of a draft, the yes of aya_confirm). reason: the text the
# model reads; checked: the check, for Injection-Tail or Add-Injections.
function Refusal-Of([string]$Failure, [string]$Tool, [string]$Field) {
    $checked = $script:Injection.CheckText($Failure, $Tool, $Field)
    return @{ reason = ('1C refused: ' + [string]$checked.Value); checked = $checked }
}

# A text answer (a refusal of 1C) ends with the note and the findings instead.
function Injection-Tail($Checked) {
    if ($null -eq $Checked -or -not $Checked.ToTell) { return '' }
    Note-Injections $Checked
    $tail = "`n" + (Injection-Note $Checked)
    if ($Checked.Findings.Count -gt 0) { $tail += ' injectionSuspected: ' + $script:Link.Serialize($Checked.Findings.ToArray()) }
    return $tail
}

# A finding of a text the check could not finish in time (signal timeout): the board says "not checked", not "a command".
function Injection-TimedOut($Finding) {
    return (@($Finding['signals']) -contains 'timeout')
}

function Note-Injections($Checked) {
    $at = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
    for ($i = $Checked.Findings.Count - 1; $i -ge 0; $i--) {
        $one = $Checked.Findings[$i]
        $script:InjectionsSeen.Insert(0, [ordered]@{ at = $at; tool = ([string]$one['where']).Split(':')[0]; field = [string]$one['field']; fragment = [string]$one['fragment']; score = [int]$one['score']; timedOut = (Injection-TimedOut $one) })
    }
    while ($script:InjectionsSeen.Count -gt $script:InjectionsKept) { $script:InjectionsSeen.RemoveAt($script:InjectionsSeen.Count - 1) }
}

# The values of the labels of this bridge for the plugin alone (decision 162), which draws them to the person in place of the labels.
# Listed for the plugin, which refuses the model's calls; answers only with the key of the run; not journaled; not cut by the ceiling of an answer
# (a cut answer would be no JSON): at most 100 labels and 20000 characters of values a call. unknown lists the labels asked of that this run never gave;
# no value while the numbers of labels are not unique. session names this run of the masker: the plugin keeps the values of one run
# and turns the person's values back only into its labels.
function Invoke-Labels($Arguments) {
    $labels = $null
    $claim = $null
    $key = $null
    if ($Arguments -is [System.Collections.IDictionary]) { $labels = $Arguments['labels']; $claim = $Arguments['claim']; $key = $Arguments['key'] }
    if ($claim -is [bool] -and $claim) {
        if (-not $script:LabelsClaimOpen) { return Text-Result 'labels: the key of this run is not given any more. Nothing was read.' $true }
        if ($null -eq $script:LabelsKey) {
            $bytes = New-Object byte[] 32
            $random = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
            $random.GetBytes($bytes)
            $random.Dispose()
            $script:LabelsKey = ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
        }
        $given = New-Object 'System.Collections.Generic.Dictionary[string,object]'
        $given['session'] = $script:Masker.Session
        $given['unique'] = $script:Masker.Unique
        $given['key'] = $script:LabelsKey
        return [ordered]@{ content = @([ordered]@{ type = 'text'; text = $script:Link.Serialize($given) }); isError = $false }
    }
    if ($null -eq $script:LabelsKey -or -not ($key -is [string]) -or -not [string]::Equals($key, $script:LabelsKey, [System.StringComparison]::Ordinal)) {
        return Text-Result 'labels: the key of the run is needed. Nothing was read.' $true
    }
    if (-not ($labels -is [System.Collections.IList])) { return Text-Result 'labels: a list of labels is expected. Nothing was read.' $true }
    if ($labels.Count -gt 100) { return Text-Result 'labels: at most 100 labels a call. Nothing was read.' $true }
    $unknown = New-Object 'System.Collections.Generic.List[string]'
    $values = $script:Masker.Values($labels, 100, 20000, $unknown)
    $answer = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $answer['session'] = $script:Masker.Session
    $answer['unique'] = $script:Masker.Unique
    $answer['values'] = $values
    $answer['unknown'] = $unknown.ToArray()
    return [ordered]@{ content = @([ordered]@{ type = 'text'; text = $script:Link.Serialize($answer) }); isError = $false }
}

# The bridge's own answer before a call (nothing reaches 1C, nothing is journaled), or $null to go on: help: "<topic>" of a
# tool of tools.json returns the detail of that topic from texts.json (the descriptions are cut by the client at 4096
# characters); an unknown topic is refused with the topics; aya_draft without a known operation is refused with the
# operations and what each does.
function Answer-Before1C([string]$Name, $Arguments) {
    if (-not (@($script:EngineTools | ForEach-Object { $_.name }) -contains $Name)) { return $null }
    $given = @()
    if ($Arguments -is [System.Management.Automation.PSCustomObject]) { $given = @($Arguments.PSObject.Properties.Name) }
    if ($given -contains 'help') {
        $topics = $script:Texts.help.$Name
        $names = if ($null -ne $topics) { @($topics.PSObject.Properties.Name) } else { @() }
        $topic = [string]$Arguments.help
        if ($names -ccontains $topic) { return Text-Result ([string]$topics.$topic) }
        $listed = if ($names.Count -gt 0) { 'The topics of ' + $Name + ': ' + ($names -join ', ') + '.' } else { $Name + ' has no help topics: its description is all there is.' }
        return Text-Result ('Unknown help topic "' + (Clean-Text $topic 60) + '". ' + $listed + ' Nothing was sent to 1C.') $true
    }
    if ($Name -eq 'aya_draft') {
        $tool = @($script:EngineTools | Where-Object { $_.name -eq $Name })[0]
        $operation = if ($given -contains 'operation') { [string]$Arguments.operation } else { '' }
        if (-not (@($tool.inputSchema.properties.operation.enum) -ccontains $operation)) { return Text-Result ([string]$script:Texts.hints.operations) $true }
    }
    return $null
}

function Format-Value($Value) {
    if ($null -eq $Value) { return '-' }
    if ($Value -is [System.Collections.IDictionary]) {
        if ($Value.ContainsKey('presentation')) { return Format-Value $Value['presentation'] }
        if ($Value.ContainsKey('value')) { return [string]$Value['value'] }
        return '-'
    }
    return [string]$Value
}

# A value as the window shows it (decision 104): names from a supplier's file and reasons typed by people reach the dialog, so
# line breaks, control and direction-changing characters are removed and a long text is cut.
function Clean-Text([string]$Value, [int]$Limit = 120) {
    $clean = [regex]::Replace($Value, '[\u0000-\u001F\u007F-\u009F\u00AD\u061C\u200B-\u200F\u2028-\u202E\u2060-\u2069\uFEFF]+', ' ')
    # A run of white space of any width (no-break, em, ideographic) is one space too: it would push a line apart.
    $clean = [regex]::Replace($clean, '[ \u00A0\u1680\u2000-\u200A\u202F\u205F\u3000]{2,}', ' ').Trim()
    if ($clean.Length -gt $Limit) { $clean = $clean.Substring(0, $Limit) + [string][char]0x2026 }
    return $clean
}

# The last calls of the tools of 1C in this session, names only: a window of a settings change says what was read before it.
function Note-Call([string]$Tool) {
    $script:RecentCalls.Add($Tool)
    while ($script:RecentCalls.Count -gt 8) { $script:RecentCalls.RemoveAt(0) }
}

# Where a request to change settings, the base or an agent came from: always the chat; and what was read just before it, in
# the person's words. The names come from this bridge, never from the model or the data. No line about data does not mean
# nothing was read: the bridge does not see files or other servers the client read.
function Draft-Origin($Draft) {
    $text = $script:Texts.confirm
    $lines = @($text.fromChat)
    $read = New-Object 'System.Collections.Generic.List[string]'
    foreach ($tool in $script:RecentCalls) {
        $word = $text.reads.$tool
        if ($word -is [string] -and $word -ne '' -and -not $read.Contains($word)) { $read.Add($word) }
    }
    if ($read.Count -gt 0) { $lines += ($text.readBefore -f ($read -join ', ')) }
    return $lines
}

function Field-Of($Snapshot, [string]$Name) {
    if ($Snapshot -is [System.Collections.IDictionary] -and $Snapshot['fields'] -is [System.Collections.IDictionary]) {
        return $Snapshot['fields'][$Name]
    }
    return $null
}

# What the person reads in the dialog: the document, the fields that change, the entries after the write. Real
# values, not labels: the dialog is shown to the person by the client and does not reach the model.
function Draft-Message($Draft, [string]$Warning = '') {
    $text = $Texts.confirm
    $title = $text.title
    $extra = @()
    # A draft of the setup mode has its own window; a change that weakens the protection of the base says what follows in plain
    # words and asks for the typed word.
    if ([string]$Draft['operation'] -eq 'agent') { $title = $Texts.agent.title }
    # Text of the data of the draft that looks like a command to an AI (decision 137, Draft-Warning): said by code, above all.
    $warnFirst = @()
    if ($Warning -ne '') { $warnFirst += $Warning }
    if ([string]$Draft['operation'] -eq 'setup') {
        $title = $Texts.setup.title
        if (Draft-Weakens $Draft) {
            if ($Draft['consequences'] -is [string] -and [string]$Draft['consequences'] -ne '') { $extra += [string]$Draft['consequences'] }
            $extra += ($Texts.setup.typeWord -f $Texts.setup.word)
        }
    }
    $operation = [string]$Draft['operation']
    $head = @($title)
    if ($operation -eq 'setup' -or $operation -eq 'settings' -or $operation -eq 'agent') { $head += (Draft-Origin $Draft) }
    # What 1C warns about (a plan under a pause, an agent that is stopped): above the values.
    # A warning is never cut to a short line (decision 113): the limit is a guard against a flood, not a length of a line.
    if ($Draft['warning'] -is [string] -and [string]$Draft['warning'] -ne '') { $head += ($text.warning -f (Clean-Text ([string]$Draft['warning']) 4000)) }
    # What to look at in a draft 1C is not confident of: said for one draft as in a batch, above the values and their source
    # marks, whole.
    if ($Draft['check'] -is [string] -and [string]$Draft['check'] -ne '' -and -not (($Draft['confident'] -is [bool]) -and $Draft['confident'])) {
        $head += ($text.check -f (Clean-Text ([string]$Draft['check']) 3000))
    }
    $parts = $warnFirst + $head + @((Draft-Body $Draft)) + $extra
    # A draft of a УПД has no term (its documents are in 1C): 1C sends the far end of its dates, and no term is said.
    $expiry = Draft-Expiry $Draft['expiresAt']
    if ($expiry.Year -lt 3999) { $parts += ($text.expires -f (Shown-Time $expiry)) }
    return ($parts -join "`n")
}

# The document, its changes and its entries: one draft's part of a dialog.
function Draft-Body($Draft) {
    $text = $Texts.confirm
    $lines = New-Object 'System.Collections.Generic.List[string]'
    $object = Clean-Text (Format-Value $Draft['object'])
    if ([string]$Draft['operation'] -eq 'setup' -and $object -eq 'base') { $object = $Texts.setup.base }
    # A plan of a goal has no object: its title names it.
    if (($object -eq '' -or $object -eq '-') -and $Draft['title'] -is [string] -and [string]$Draft['title'] -ne '') { $object = Clean-Text ([string]$Draft['title']) }
    $lines.Add($object)
    $after = $Draft['after']
    if (Goal-Plan $Draft) {
        foreach ($line in (Goal-PlanLines $Draft)) { $lines.Add($line) }
        return ($lines -join "`n")
    }
    $changed = 0
    if ($after -is [System.Collections.IDictionary] -and $after['fields'] -is [System.Collections.IDictionary]) {
        # A field that is a warning (vatWarning: the VAT stays on account 19, decision 100) is a line of its own, first and whole.
        # get_Keys: a field named Keys or Values would stand for the collection in PowerShell.
        foreach ($name in $after['fields'].get_Keys()) {
            if ($name -notmatch 'Warning$') { continue }
            $warning = Clean-Text (Format-Value (Field-Of $after $name)) 4000
            if ($warning -ne '') { $lines.Add(($text.warning -f $warning)); $changed++ }
        }
        foreach ($name in $after['fields'].get_Keys()) {
            if ($name -match 'Warning$') { continue }
            $was = Format-Value (Field-Of $Draft['before'] $name)
            $will = Format-Value (Field-Of $after $name)
            if ($was -ne $will) {
                # Where 1C says the value comes from ("from the statement", "by the history: 5 of 6"), shown as given.
                $mark = ''
                if ($Draft['sources'] -is [System.Collections.IDictionary] -and $Draft['sources'][$name] -is [string]) { $mark = $Draft['sources'][$name] }
                $will = Clean-Text $will
                if ($mark -ne '') { $will += ' (' + (Clean-Text $mark) + ')' }
                $lines.Add($name + ': ' + (Clean-Text $was) + $text.arrow + $will)
                $changed++
            }
        }
        if ($changed -eq 0) { $lines.Add($text.noChange) }
        $entries = @($after['entries'] | Where-Object { $_ -is [System.Collections.IDictionary] })
        if ($entries.Count -gt 0) {
            $lines.Add($text.entries)
            foreach ($entry in $entries) {
                $accounts = $text.dt + ' ' + $entry['dt'] + ' ' + $text.kt + ' ' + $entry['kt']
                $lines.Add($accounts + ' ' + (Format-Value $entry['amount']) + ' (' + (Clean-Text (Format-Value $entry['subcontoDt'])) + ' / ' + (Clean-Text (Format-Value $entry['subcontoKt'])) + ')')
            }
        }
        # The lines of the document (a УПД: item, quantity, price, sum): the first twelve, the rest are counted.
        $rows = @($after['lines'] | Where-Object { $_ -is [System.Collections.IDictionary] })
        if ($rows.Count -gt 0) {
            $lines.Add($text.lines)
            $shown = [Math]::Min($rows.Count, 12)
            for ($i = 0; $i -lt $shown; $i++) {
                $row = $rows[$i]
                $lines.Add(([string]($i + 1)) + '. ' + (Clean-Text (Format-Value $row['item']) 80) + ': ' + (Format-Value $row['quantity']) + ' x ' + (Format-Value $row['price']) + ' = ' + (Format-Value $row['sum']))
            }
            if ($rows.Count -gt $shown) { $lines.Add(($text.moreLines -f ($rows.Count - $shown))) }
        }
    }
    return ($lines -join "`n")
}

# A plan of a goal is a draft of the operation agent whose plan names a goal; a plan of aya_activate names a kind.
function Goal-Plan($Draft) {
    return ([string]$Draft['operation'] -eq 'agent') -and ($Draft['plan'] -is [System.Collections.IDictionary]) -and $Draft['plan'].ContainsKey('goal')
}

# The window of a plan of a goal (decision 152, supplements 1-3): before and after are {fields, entries} of the fields the yes
# applies, as 1C builds them for the route of the plan (aya_Goals.PlanShown, decision 91). Every field is shown whole up to
# $PlanFieldLimit, its name too - what goes to the model, the account and a saved query are long; a plan with a longer field or
# name, without fields or with no field that changes gets no window (Goal-PlanRefusal). The organization (the object of the draft)
# and the warning of the plan are said unless a line of their field says them; why the level is lower or the interval longer than
# asked come from the plan.
function Goal-PlanLines($Draft) {
    $t = $Texts.agent.plan
    $out = New-Object 'System.Collections.Generic.List[string]'
    $fields = @(Goal-PlanFields $Draft)
    # The organization stands first unless a line of its field names it: a field of it that is null or stays as it was has no
    # line, so it is said here - from the plan, else from that field.
    if (@($fields | Where-Object { $_.name -ceq $t.organizationField }).Count -eq 0) {
        $organization = Plan-Text $Draft['plan']['organization']
        $afterFields = Field-Map $Draft['after']
        if ($organization -eq '') { $organization = Plan-Text $afterFields[$t.organizationField] }
        if ($organization -ne '') { $out.Add(($t.organization -f (Clean-Text $organization $PlanFieldLimit))) } else { $out.Add($t.noOrganization) }
    }
    foreach ($field in $fields) { $out.Add($field.line) }
    # Why a value is lower than asked, in the words of its field: the level, the drafts a day, any other by its name.
    foreach ($low in @($Draft['lowered'] | Where-Object { $_ -is [System.Collections.IDictionary] })) {
        $given = Clean-Text ([string]$low['given'])
        $asked = Clean-Text ([string]$low['asked'])
        $why = Clean-Text ([string]$low['why']) 300
        $field = Clean-Text ([string]$low['field'])
        if ($field -eq '' -or $field -eq 'level') { $out.Add(($t.lowered -f $given, $asked, $why)) }
        elseif ($field -eq 'drafts.perDay') { $out.Add(($t.loweredPerDay -f $given, $asked, $why)) }
        else { $out.Add(($t.loweredOther -f $field, $given, $asked, $why)) }
    }
    $raised = $Draft['raised']
    if ($raised -is [System.Collections.IDictionary] -and [string]$raised['why'] -ne '') {
        $out.Add(($t.raised -f (Format-Value $raised['floor']), (Clean-Text ([string]$raised['why']) 300)))
    }
    # The warning of the plan stands in every window of a plan: 1C names it in the field «Предупреждение» only where it asks the
    # consent (the route of the model); otherwise the bridge says it, once - another field with the same words does not stand for
    # it, nor does that field when it has no line, null or as it was.
    $warning = Clean-Text ([string]$Draft['plan']['warning']) 4000
    $said = @($fields | Where-Object { $_.name -ceq $t.warningField -and (Clean-Text $_.will 4000) -ceq $warning }).Count -gt 0
    if ($warning -ne '' -and -not $said) { $out.Add(($Texts.confirm.warning -f $warning)) }
    return $out
}

# The lines of the fields of a plan of a goal, in the order of after and then of the names only before has, each with its name and
# its value after ('' for none): a field before names too as «was -> will», left out when it stays (compared whole); a field only
# before names or that after empties as «was -> -»; any other as «name: value»; a field without a value in after or before, no line.
function Goal-PlanFields($Draft) {
    $after = Field-Map $Draft['after']
    $before = Field-Map $Draft['before']
    # get_Keys: a field named Keys or Values would stand for the collection in PowerShell.
    $names = New-Object 'System.Collections.Generic.List[string]'
    foreach ($name in $after.get_Keys()) { $names.Add([string]$name) }
    foreach ($name in $before.get_Keys()) { if (-not $after.ContainsKey($name)) { $names.Add([string]$name) } }
    $fields = New-Object 'System.Collections.Generic.List[object]'
    foreach ($name in $names) {
        $will = $(if ($after.ContainsKey($name)) { Plan-Text $after[$name] } else { '' })
        $was = $(if ($before.ContainsKey($name)) { Plan-Text $before[$name] } else { '' })
        # A name is shown whole as well; one past the limit gets no window.
        $label = Clean-Text $name $PlanFieldLimit
        if ($before.ContainsKey($name)) {
            if ($was -ceq $will) { continue }
            $from = $(if ($was -eq '') { '-' } else { Clean-Text $was $PlanFieldLimit })
            $to = $(if ($will -eq '') { '-' } else { Clean-Text $will $PlanFieldLimit })
            $line = $label + ': ' + $from + $Texts.confirm.arrow + $to
        }
        elseif ($will -ne '') { $line = $label + ': ' + (Clean-Text $will $PlanFieldLimit) }
        else { continue }
        $fields.Add(@{ name = $name; will = $will; line = $line })
    }
    return $fields
}

# A value of a field of a plan as the window shows it, or '' for none: null, a reference with neither presentation nor value
# (Format-Value says «-» of it), a text of nothing but white space, invisible marks and fillers (U+2800, U+3164, U+115F, U+1160,
# U+FFA0, the tags U+E0000-E007F, the variation selectors U+FE00-FE0F and U+E0100-E01EF show nothing).
function Plan-Text($Value) {
    if ($Value -is [System.Collections.IDictionary]) {
        if ($Value.ContainsKey('presentation')) { return Plan-Text $Value['presentation'] }
        if (-not $Value.ContainsKey('value')) { return '' }
        $Value = $Value['value']
    }
    if ($null -eq $Value) { return '' }
    $text = Clean-Text ([string]$Value) ([int]::MaxValue)
    if ([regex]::Replace($text, '[\s\u034F\u115F\u1160\u17B4\u17B5\u180E\u206A-\u206F\u2800\u3164\uFE00-\uFE0F\uFFA0]|\uD834[\uDD59\uDD73-\uDD7A]|\uDB40[\uDC00-\uDC7F\uDD00-\uDDEF]', '') -eq '') { return '' }
    return $text
}

# Why a plan of a goal gets no window, or $null: the person must see what the yes starts, so 1C must send the fields of the plan
# (or only empty ones), and none may be longer than the window shows whole. Like a change that weakens the base (decision 106),
# such a plan is never asked.
function Goal-PlanRefusal($Draft) {
    if (-not (Goal-Plan $Draft)) { return $null }
    if ((Goal-PlanFilled $Draft) -eq 0) {
        return @{ journal = 'not written: 1C sent no fields of the plan, update the extensions'
            reason = '1C sent no fields of this plan of a goal, so the person cannot see what the yes would start: no window is shown and nothing is written. Tell the person that the extensions of Agent aYa in 1C are older than this plugin: update them (aya_install), then make the plan again.' }
    }
    # The name of a field counts as its value does.
    $longest = 0
    foreach ($map in @((Field-Map $Draft['after']), (Field-Map $Draft['before']))) {
        foreach ($name in $map.get_Keys()) {
            $longest = [Math]::Max($longest, ([string]$name).Length)
            if ($null -ne $map[$name]) { $longest = [Math]::Max($longest, (Format-Value $map[$name]).Length) }
        }
    }
    # The organization of the plan, said when no line of its field says it, is shown whole too.
    if ($null -ne $Draft['plan']['organization']) { $longest = [Math]::Max($longest, (Format-Value $Draft['plan']['organization']).Length) }
    if ($longest -gt $script:PlanFieldLimit) {
        return @{ journal = ('not written: a field of the plan has ' + $longest + ' characters, the window shows ' + $script:PlanFieldLimit)
            reason = ('A field of this plan of a goal has ' + $longest + ' characters, longer than the window shows whole (' + $script:PlanFieldLimit + '), so no window is shown and nothing is written. Tell the person; a shorter goal or query makes a plan the window can show.') }
    }
    # Every field as it was: the window would show no change, so the person could not see what the yes does.
    if (@(Goal-PlanFields $Draft).Count -eq 0) {
        return @{ journal = 'not written: no field of the plan changes'
            reason = '1C sent a plan of a goal whose fields all stay as they are, so the window would not show what the yes changes: no window is shown and nothing is written. Tell the person; if a change was meant, make the plan again with that change named.' }
    }
    return $null
}

# How many fields of after of a plan carry a value (Plan-Text: a null, an empty reference or a text that shows nothing is none).
function Goal-PlanFilled($Draft) {
    $filled = 0
    foreach ($value in (Field-Map $Draft['after']).get_Values()) {
        if ((Plan-Text $value) -ne '') { $filled++ }
    }
    return $filled
}

# The fields of a snapshot of a draft ({fields, entries}), or none.
function Field-Map($Snapshot) {
    if ($Snapshot -is [System.Collections.IDictionary] -and $Snapshot['fields'] -is [System.Collections.IDictionary]) { return $Snapshot['fields'] }
    return @{}
}

# The line of the window about text of the data of a draft that looks like a command to an AI (decision 137), or ''. The draft as
# 1C sent it, with real values: the window shows them, and a draft made by an agent in 1C (rekey) has no other check. The model's
# answer is checked apart, after the masking (a finding there must not show personal data). line: '' without a finding; timedOut:
# the line is of a text the check could not finish in time, or of texts it did not read past the budget of the answer (said so,
# not as a command).
function Draft-Warning($Draft) {
    $found = $script:Injection.Check($Draft, 'aya_draft')
    if ($found.Findings.Count -eq 0) {
        if ($found.Skipped -gt 0) { return @{ line = ($script:Texts.confirm.injectionUnchecked -f $found.Skipped); timedOut = $true } }
        return @{ line = ''; timedOut = $false }
    }
    # Texts past the budget beside a finding: said in a line of their own under it.
    $unread = if ($found.Skipped -gt 0) { "`n" + ($script:Texts.confirm.injectionUnchecked -f $found.Skipped) } else { '' }
    $suspect = @($found.Findings | Where-Object { -not (Injection-TimedOut $_) })
    if ($suspect.Count -gt 0) { return @{ line = ($script:Texts.confirm.injection -f [string]$suspect[0]['fragment'], [string]$suspect[0]['field']) + $unread; timedOut = $false } }
    return @{ line = ($script:Texts.confirm.injectionTimeout -f [string]$found.Findings[0]['fragment'], [string]$found.Findings[0]['field']) + $unread; timedOut = $true }
}

# A draft of the setup mode that weakens the protection of the base (1C says so: the ceiling raised, the history rolled back).
function Draft-Weakens($Draft) {
    return ([string]$Draft['operation'] -eq 'setup') -and ($Draft['weakens'] -is [bool]) -and $Draft['weakens']
}

# The one-time code of a new draft leaves the answer before it is masked and stays in this process.
function Keep-DraftCode($Result) {
    if (-not ($Result -is [System.Collections.Generic.Dictionary[string,object]])) { return }
    # A preview of a working base (decision 136) is never confirmed: a code it carries anyway is dropped, and its draftId and term
    # do not reach the model, which has nothing to confirm.
    if ($Result['preview'] -is [bool] -and $Result['preview']) {
        foreach ($key in 'humanCode', 'draftId', 'expiresAt') { [void]$Result.Remove($key) }
        return
    }
    if (-not $Result.ContainsKey('humanCode')) { return }
    $code = [string]$Result['humanCode']
    [void]$Result.Remove('humanCode')
    $draftId = [string]$Result['draftId']
    if ($draftId -eq '' -or $code -eq '') { return }
    Drop-ExpiredDrafts
    if ($script:DraftCodes.Contains($draftId)) { $script:DraftCodes.Remove($draftId) }
    while ($script:DraftCodes.Count -ge $script:DraftCap) { $script:DraftCodes.RemoveAt(0) }
    # Confident (every value from the document itself, 1C decides): only a boolean true counts; check names what to look
    # at in a draft that is not.
    $check = ''
    if ($Result['check'] -is [string]) { $check = $Result['check'] }
    # The warning stays with the draft: the window of a batch says it at the draft's own place.
    $warning = Draft-Warning $Result
    $script:DraftCodes[$draftId] = @{
        code = $code; message = (Draft-Message $Result $warning.line); body = (Draft-Body $Result); injection = $warning.line
        injectionTimedOut = $warning.timedOut
        title = (Clean-Text (Format-Value $Result['object'])); expiresAt = (Draft-Expiry $Result['expiresAt'])
        confident = (($Result['confident'] -is [bool]) -and $Result['confident']); check = $check
        setup = ([string]$Result['operation'] -eq 'setup'); weakens = (Draft-Weakens $Result)
        agent = ([string]$Result['operation'] -eq 'agent'); settings = ([string]$Result['operation'] -eq 'settings')
        planRefused = (Goal-PlanRefusal $Result)
        bornAt = [DateTime]::UtcNow.AddSeconds(-(Draft-Age $Result))
    }
}

# How old the draft was when it came here, seconds: 1C says it for a draft it made before (ageSeconds of rekey); a draft just
# made through this bridge is new.
function Draft-Age($Result) {
    $age = 0.0
    if ($null -ne $Result['ageSeconds'] -and [double]::TryParse([string]$Result['ageSeconds'], [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$age) -and $age -gt 0) { return $age }
    return 0.0
}

# A draft made less than two minutes ago is not ticked in advance in a batch (decision 104): the person has not had the time
# to see it. The number is a first value: the journal of confirmations keeps the age for a later choice.
function Draft-Fresh($Kept) {
    return ([DateTime]::UtcNow - $Kept.bornAt).TotalSeconds -lt $script:FreshSeconds
}

# When the draft stops being valid, in UTC; a draft without a readable time is kept for a day at most.
function Draft-Expiry($Value) {
    if ($Value -is [DateTime]) { return $Value.ToUniversalTime() }
    $parsedAt = [DateTime]::MinValue
    $styles = [System.Globalization.DateTimeStyles]::AdjustToUniversal -bor [System.Globalization.DateTimeStyles]::AssumeUniversal
    if ([DateTime]::TryParse([string]$Value, [System.Globalization.CultureInfo]::InvariantCulture, $styles, [ref]$parsedAt)) { return $parsedAt }
    return [DateTime]::UtcNow.AddDays(1)
}

# A time as the person reads it: the local time of this computer (the bridge runs where the person works), never UTC.
function Shown-Time([DateTime]$Utc, [switch]$TimeOnly) {
    # A value of another kind keeps its moment: a local one is shown as it is, an unspecified one is read as UTC.
    $local = $(if ($Utc.Kind -eq [DateTimeKind]::Local) { $Utc } else { [DateTime]::SpecifyKind($Utc, [DateTimeKind]::Utc).ToLocalTime() })
    $format = $(if ($TimeOnly) { 'HH:mm' } else { 'dd.MM.yyyy HH:mm' })
    return $local.ToString($format, [System.Globalization.CultureInfo]::InvariantCulture)
}

function Drop-ExpiredDrafts {
    $now = [DateTime]::UtcNow
    $gone = @($script:DraftCodes.Keys | Where-Object { $script:DraftCodes[$_].expiresAt -le $now })
    foreach ($key in $gone) { $script:DraftCodes.Remove($key) }
}

# A message that came while the bridge waited for the person: queued for the main loop up to the cap; past it a
# request is refused as busy, a line that is not JSON gets its parse error now, a notification is dropped.
function Hold-Message([string]$Line, $Parsed) {
    if ($script:Pending.Count -lt $script:PendingCap) { $script:Pending.Enqueue($Line); return }
    if ($null -eq $Parsed) { Write-Error-Response $null -32700 'Parse error'; return }
    $fields = @($Parsed.PSObject.Properties.Name)
    if (($fields -contains 'id') -and ($fields -contains 'method')) {
        Write-Error-Response $Parsed.id -32000 "busy: waiting for the person's confirmation"
    }
}

# Decision 121: the yes of the chat window is the answer of the Claude client, and a hook of Claude Code (Elicitation,
# ElicitationResult) can give it without the person. Before every window the bridge reads the places Claude Code takes hooks from:
# the user's settings, the project's (the folder of the session and its parents), the managed policy (its file, its folder of
# fragments, the registry) and the plugins Claude Code installed. A hook found there: no window, the person confirms in 1C. A
# window answered faster than $MinAnswerMs: an automatic answer, refused. Another MCP server in the configuration of Claude that
# may reach 1C is named in the window. Not seen: hooks of skills and agents (their front matter), a settings file given with
# --settings, plugins loaded with --plugin-dir (the policy of decision 117 forbids them).
$MinAnswerMs = 1000
# A decline or a cancel faster than this is the client's own answer, not the person's «Нет»: the same second by default.
# AYA_DECLINE_AUTO_MS changes it for the scripted checks, whose stand-in client answers at once; a decline writes nothing either way.
$DeclineAutoMs = $MinAnswerMs
$parsedDecline = 0
if ([int]::TryParse([string]$env:AYA_DECLINE_AUTO_MS, [ref]$parsedDecline) -and $parsedDecline -ge 0) { $DeclineAutoMs = $parsedDecline }
# The places of hooks seen at the start of the bridge or at a window since, and the time of a window answered too fast (-1: none):
# both hold the windows of the rest of the session.
$HooksSeen = New-Object 'System.Collections.Generic.List[string]'
$FastAnswerMs = -1
$HookEventPattern = '"(Elicitation|ElicitationResult)"\s*:'
$OneCPattern = '(?i)1c|1\u0441|onec|1cv8|odata|/hs/|/ws/|infobase|\bbsl\b|\bedt\b'

function Claude-ConfigDir {
    if ($env:CLAUDE_CONFIG_DIR) { return $env:CLAUDE_CONFIG_DIR }
    return (Join-Path $env:USERPROFILE '.claude')
}

# The folder of the session and its parents, then the project folder Claude Code names: their .claude and .mcp.json.
function Project-Folders {
    $folders = New-Object 'System.Collections.Generic.List[string]'
    foreach ($start in @($env:CLAUDE_PROJECT_DIR, $script:StartFolder)) {
        $folder = [string]$start
        for ($depth = 0; $folder -ne '' -and $depth -lt 16; $depth++) {
            if (-not $folders.Contains($folder)) { $folders.Add($folder) }
            $parent = Split-Path -Parent $folder
            if ($parent -eq $folder) { break }
            $folder = [string]$parent
        }
    }
    return $folders
}

# The files of the plugins Claude Code installed (its registry and its folders of plugin copies), ours included, by name. The
# skills and the agents (subagents) Claude Code reads: their front matter may carry hooks too (decision 121). The user's and the
# project's folders, and the folders skills and agents of the plugins.
function Frontmatter-Files {
    $files = New-Object 'System.Collections.Generic.List[string]'
    $config = Claude-ConfigDir
    $roots = New-Object 'System.Collections.Generic.List[string]'
    foreach ($kind in 'skills', 'agents') {
        $roots.Add((Join-Path $config $kind))
        foreach ($folder in (Project-Folders)) { $roots.Add((Join-Path (Join-Path $folder '.claude') $kind)) }
    }
    foreach ($root in ($roots | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $root -PathType Container)) { continue }
        foreach ($file in @(Get-ChildItem -LiteralPath $root -Recurse -File -Depth 4 -Filter '*.md' -Force -ErrorAction SilentlyContinue)) {
            if (-not $files.Contains($file.FullName)) { $files.Add($file.FullName) }
        }
    }
    foreach ($file in (Plugin-Files @() '*.md')) {
        if ($file -match '\\(skills|agents)\\' -and -not $files.Contains($file)) { $files.Add($file) }
    }
    return $files
}

# A hook in the front matter of a skill or an agent: a key Elicitation or ElicitationResult in the block between the first two
# lines '---' (YAML), or a text whose front matter does not close counts as unparsed.
function Frontmatter-Hook([string]$Text) {
    $match = [regex]::Match($Text, '\A\s*---\r?\n(?:([\s\S]*?)\r?\n)?---')
    if (-not $match.Success) { return $(if ($Text -match '\A\s*---') { 'unparsed' } else { '' }) }
    # The key in a block or in a flow mapping ({Elicitation: [...]}).
    if ($match.Groups[1].Value -match '(?m)(^|[{,\s])["'']?(Elicitation|ElicitationResult)["'']?\s*:') { return 'hook' }
    return ''
}

# JSON as Claude Code reads it: keys that differ only in case are two keys (ConvertFrom-Json of PowerShell 5.1 refuses such a
# text). Throws on a text that does not parse.
function Json-Read([string]$Text) {
    $serializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
    $serializer.MaxJsonLength = [int]::MaxValue
    return $serializer.DeserializeObject($Text)
}

function Json-Field($Object, [string]$Name) {
    # Through IDictionary: the generic Dictionary of the serializer has no one-argument Contains in PowerShell 5.1.
    if ($Object -is [System.Collections.IDictionary] -and ([System.Collections.IDictionary]$Object).Contains($Name)) { return $Object[$Name] }
    return $null
}

function Plugin-Files([string[]]$Names, [string]$Filter = '') {
    $config = Claude-ConfigDir
    $roots = New-Object 'System.Collections.Generic.List[string]'
    $roots.Add($script:PluginRoot)
    # A registry that cannot be read or parsed is named by Window-Hooks itself (Hook-Files lists it).
    try {
        $installed = Json-Field (Json-Read ([System.IO.File]::ReadAllText((Join-Path $config 'plugins\installed_plugins.json')))) 'plugins'
        if ($installed -is [System.Collections.IDictionary]) {
            foreach ($copies in @($installed.Values)) {
                foreach ($copy in @($copies)) { $path = Json-Field $copy 'installPath'; if ($path -is [string] -and $path) { $roots.Add($path) } }
            }
        }
    } catch { }
    foreach ($folder in 'cache', 'synced') { $roots.Add((Join-Path $config ('plugins\' + $folder))) }
    $files = New-Object 'System.Collections.Generic.List[string]'
    foreach ($root in ($roots | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $root -PathType Container)) { continue }
        foreach ($file in @(Get-ChildItem -LiteralPath $root -Recurse -File -Depth 6 -Force -ErrorAction SilentlyContinue | Where-Object { $Names -contains $_.Name -or ($Filter -and $_.Name -like $Filter) })) {
            if (-not $files.Contains($file.FullName)) { $files.Add($file.FullName) }
        }
    }
    return $files
}

function Hook-Files {
    $files = New-Object 'System.Collections.Generic.List[string]'
    $config = Claude-ConfigDir
    foreach ($name in 'settings.json', 'settings.local.json') { $files.Add((Join-Path $config $name)) }
    foreach ($folder in (Project-Folders)) {
        foreach ($name in 'settings.json', 'settings.local.json') { $files.Add((Join-Path (Join-Path $folder '.claude') $name)) }
    }
    $managed = Join-Path $script:PolicyRoot 'ClaudeCode'
    $files.Add((Join-Path $managed 'managed-settings.json'))
    $fragments = Join-Path $managed 'managed-settings.d'
    if (Test-Path -LiteralPath $fragments -PathType Container) {
        foreach ($fragment in @(Get-ChildItem -LiteralPath $fragments -Filter '*.json' -File -Force -ErrorAction SilentlyContinue)) { $files.Add($fragment.FullName) }
    }
    # The registry of the installed plugins: one that cannot be read or parsed hides the plugins it names.
    $files.Add((Join-Path $config 'plugins\installed_plugins.json'))
    foreach ($file in (Plugin-Files @('hooks.json', 'plugin.json'))) {
        $files.Add($file)
        # A plugin may keep its hooks in a file it names in plugin.json (a plugin.json that does not parse is named by Hook-In).
        if ([System.IO.Path]::GetFileName($file) -ne 'plugin.json') { continue }
        try {
            $named = Json-Field (Json-Read ([System.IO.File]::ReadAllText($file))) 'hooks'
            $root = Split-Path -Parent (Split-Path -Parent $file)
            foreach ($path in @($named)) { if ($path -is [string]) { $files.Add([System.IO.Path]::GetFullPath((Join-Path $root $path))) } }
        } catch { }
    }
    return $files
}

# Whether a settings text names a hook of the window: 'hook', 'unparsed' (a text PowerShell cannot parse: Claude Code may read
# what PowerShell cannot, so it counts) or '' (decision 121). The text is read with its \uXXXX escapes undone: a name escaped in
# JSON is the same name for Claude Code.
function Hook-In([string]$Text) {
    $plain = [regex]::Replace($Text, '\\u([0-9a-fA-F]{4})', { param($m) [string][char][Convert]::ToInt32($m.Groups[1].Value, 16) })
    if ($plain -match $script:HookEventPattern) { return 'hook' }
    if ($Text.Trim() -eq '') { return '' }
    try {
        $serializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
        $serializer.MaxJsonLength = [int]::MaxValue
        $null = $serializer.DeserializeObject($Text)
    } catch { return 'unparsed' }
    return ''
}

# The keys of the registry Claude Code reads its policy from (the test root of aya_install has its own key).
function Policy-Keys {
    if ($env:AYA_POLICY_TEST_ROOT) { return @('HKCU:\Software\AgentAYaPolicyTest\ClaudeCode') }
    return @('HKLM:\SOFTWARE\Policies\ClaudeCode', 'HKCU:\SOFTWARE\Policies\ClaudeCode')
}

# The places where a hook may answer the window: a list of 'path' with what is wrong with it when it is not a hook as written
# (a file that cannot be read or parsed counts: Claude Code may read it).
function Window-Hooks {
    $found = New-Object 'System.Collections.Generic.List[string]'
    foreach ($file in (Hook-Files)) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
        try { $text = [System.IO.File]::ReadAllText($file) } catch { if (-not $found.Contains($file + ' (cannot be read)')) { $found.Add($file + ' (cannot be read)') }; continue }
        $kind = Hook-In $text
        $entry = $file + $(if ($kind -eq 'unparsed') { ' (cannot be parsed)' } else { '' })
        if ($kind -and -not $found.Contains($entry)) { $found.Add($entry) }
    }
    foreach ($file in (Frontmatter-Files)) {
        try { $text = [System.IO.File]::ReadAllText($file) } catch { if (-not $found.Contains($file + ' (cannot be read)')) { $found.Add($file + ' (cannot be read)') }; continue }
        $kind = Frontmatter-Hook $text
        $entry = $file + $(if ($kind -eq 'unparsed') { ' (cannot be parsed)' } else { '' })
        if ($kind -and -not $found.Contains($entry)) { $found.Add($entry) }
    }
    foreach ($key in (Policy-Keys)) {
        try { $text = [string](Get-ItemProperty -LiteralPath $key -Name 'Settings' -ErrorAction Stop).Settings } catch { continue }
        $kind = Hook-In $text
        if ($kind) { $found.Add($key + '\Settings' + $(if ($kind -eq 'unparsed') { ' (cannot be parsed)' } else { '' })) }
    }
    return $found

}

# Other MCP servers in the configuration of Claude that may reach 1C (a warning, not a refusal): 'name (file)'.
function Foreign-Servers {
    $serializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
    $serializer.MaxJsonLength = [int]::MaxValue
    $config = Claude-ConfigDir
    $files = New-Object 'System.Collections.Generic.List[string]'
    $files.Add($(if ($env:CLAUDE_CONFIG_DIR) { Join-Path $env:CLAUDE_CONFIG_DIR '.claude.json' } else { Join-Path $env:USERPROFILE '.claude.json' }))
    foreach ($folder in (Project-Folders)) { $files.Add((Join-Path $folder '.mcp.json')) }
    $files.Add((Join-Path (Join-Path $script:PolicyRoot 'ClaudeCode') 'managed-mcp.json'))
    if ($env:APPDATA) { $files.Add((Join-Path $env:APPDATA 'Claude\claude_desktop_config.json')) }
    foreach ($file in (Plugin-Files @('.mcp.json'))) { $files.Add($file) }
    $found = New-Object 'System.Collections.Generic.List[string]'
    foreach ($file in ($files | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
        try { $root = $serializer.DeserializeObject([System.IO.File]::ReadAllText($file)) } catch { continue }
        $lists = New-Object 'System.Collections.Generic.List[object]'
        if ($root -is [System.Collections.Generic.Dictionary[string,object]]) {
            $lists.Add($root)
            if ($root.ContainsKey('mcpServers')) { $lists.Add($root['mcpServers']) }
            if ($root.ContainsKey('projects') -and $root['projects'] -is [System.Collections.Generic.Dictionary[string,object]]) {
                foreach ($project in $root['projects'].Values) { if ($project -is [System.Collections.Generic.Dictionary[string,object]] -and $project.ContainsKey('mcpServers')) { $lists.Add($project['mcpServers']) } }
            }
        }
        foreach ($list in $lists) {
            if (-not ($list -is [System.Collections.Generic.Dictionary[string,object]])) { continue }
            foreach ($name in @($list.Keys)) {
                $server = $list[$name]
                if (-not ($server -is [System.Collections.Generic.Dictionary[string,object]])) { continue }
                if (-not ($server.ContainsKey('command') -or $server.ContainsKey('url'))) { continue }
                $text = $name + ' ' + $serializer.Serialize($server)
                if ($text -match 'aya-bridge') { continue }
                $entry = $name + ' (' + (Show-Path $file) + ')'
                if (($text -match $script:OneCPattern) -and -not $found.Contains($entry)) { $found.Add($entry) }
            }
        }
    }
    return $found
}

# Asks the person through the client (elicitation/create) and waits for their answer. Requests and notifications that
# come meanwhile are queued for the main loop; a ping is answered at once; the cancel of this tool call ends the wait.
# Without an answer in $ConfirmWaitSeconds the bridge withdraws the dialog and stops waiting. $Fields: the boolean
# properties of the dialog by name; the answer lists the names the person ticked (a boolean true only).
function Ask-Person([string]$Message, $Fields, $CallId) {
    $script:ElicitCount++
    $askId = 'aya-ask-' + $script:ElicitCount
    Write-Message ([ordered]@{
        jsonrpc = '2.0'; id = $askId; method = 'elicitation/create'
        params = [ordered]@{
            message = $Message
            requestedSchema = [ordered]@{ type = 'object'; properties = $Fields; required = @($Fields.Keys) }
        }
    })
    # How long the window stood before its answer: a person reads it, an automatic answer does not (decision 121).
    $shown = [System.Diagnostics.Stopwatch]::StartNew()
    $deadline = [DateTime]::UtcNow.AddSeconds($script:ConfirmWaitSeconds)
    while ($true) {
        $leftMs = [int][Math]::Max(0, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        $line = Read-Line $leftMs
        if ($script:ReadTimedOut) {
            Write-Message ([ordered]@{ jsonrpc = '2.0'; method = 'notifications/cancelled'; params = [ordered]@{ requestId = $askId; reason = 'The person did not answer in time.' } })
            return @{ action = 'timeout' }
        }
        if ($null -eq $line) { $script:InputClosed = $true; return @{ action = 'closed' } }
        if ($line.Trim() -eq '') { continue }
        try { $reply = $line | ConvertFrom-Json } catch { Hold-Message $line $null; continue }
        $names = @($reply.PSObject.Properties.Name)
        if (($names -contains 'id') -and -not ($names -contains 'method') -and [string]$reply.id -eq $askId) {
            if ($names -contains 'error') { return @{ action = 'error'; error = [string]$reply.error.message } }
            $content = $reply.result.content
            $ticked = @()
            if ($null -ne $content) {
                foreach ($fieldName in @($Fields.Keys)) {
                    $value = $content.$fieldName
                    if (($value -is [bool]) -and $value) { $ticked += $fieldName }
                }
            }
            return @{ action = [string]$reply.result.action; ticked = $ticked; values = $content; ms = $shown.ElapsedMilliseconds }
        }
        if ([string]$reply.method -eq 'notifications/cancelled' -and $null -ne $CallId -and [string]$reply.params.requestId -eq [string]$CallId) {
            return @{ action = 'cancelled' }
        }
        if ([string]$reply.method -eq 'ping' -and ($names -contains 'id')) { Write-Result $reply.id ([ordered]@{}); continue }
        Hold-Message $line $reply
    }
}

function Not-Written([string]$Reason, [bool]$IsError = $false, $Checked = $null) {
    $answer = [ordered]@{ written = $false; reason = $Reason }
    if ($null -eq $Checked -or -not $Checked.ToTell) { return Text-Result $answer $IsError }
    return Text-Result ($script:Link.Serialize((Add-Injections $answer $Checked))) $IsError
}

# checked: the check of what 1C said of this draft (its refusal or its receipt), for the answer's findings.
function Outcome-Of([bool]$Written, [string]$Reason, [bool]$IsError, $Receipt = $null, $Checked = $null) {
    return @{ written = $Written; reason = $Reason; isError = $IsError; receipt = $Receipt; checked = $Checked }
}

function Journal-Confirm([string]$DraftId, [bool]$Ok, [string]$Outcome, $Ms, $AnswerMs = $null, $ReceiptId = $null) {
    $journalArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $journalArgs['draftId'] = $DraftId
    if ($null -ne $AnswerMs) { $journalArgs['answerMs'] = [long]$AnswerMs }
    # The yes is the person's answer in the window; the line names its draft and the receipt 1C gave, as the receipt in 1C does.
    $call = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $call['why'] = 'user'
    $call['draftId'] = $DraftId
    if ($ReceiptId -is [string]) { $call['receiptId'] = $ReceiptId }
    $state = $script:Link.State()
    if ($state['linkId'] -is [string]) { $call['who'] = [string]$state['linkId'] }
    $script:Journal.Write('confirm', $journalArgs, $Ok, $Outcome, $Ms, $call)
}

# A draft whose code this bridge does not hold (made by an agent in 1C, or its code dropped): 1C issues a new code
# for it if it still waits, and the old one stops working. The code is kept here as for aya_draft and never journaled.
# Returns $null when the code is here, otherwise the reason (reason, and checked for a refusal of 1C).
# A working base (decision 136): 1C told a mode of the base and it is not exactly copy. There the chat confirms only the plan of an
# agent, the setup mode and the settings; any other draft gets no window from the bridge, whatever 1C would answer
# (a draft made while the base was a copy, or one 1C gives a new code for).
function Working-Base {
    # 1C is asked fresh, once an aya_confirm: only a draft the chat may not confirm in a working base comes here, so one ping of
    # at most 5 s costs nothing elsewhere, and neither a missed ping nor a mode older than this call holds a window or opens one.
    if (-not $script:ModeAsked) { $null = Current-Write -Fresh; $script:ModeAsked = $true }
    if (-not $script:PingAnswered) { return $true }
    $mode = if ($script:BaseMode -is [System.Collections.Generic.Dictionary[string,object]]) { $script:BaseMode } else { $script:LinkBaseMode }
    return ($mode -is [System.Collections.Generic.Dictionary[string,object]] -and [string]$mode['mode'] -cne 'copy')
}

function Working-Refused($Kept) {
    return ($null -ne $Kept) -and -not ($Kept.agent -or $Kept.setup -or $Kept.settings)
}

function Working-Reason {
    if (-not $script:PingAnswered) { return '1C did not answer the check of the mode of the base, so no window is shown and nothing is written; try again when 1C answers.' }
    $mode = if ($script:BaseMode -is [System.Collections.Generic.Dictionary[string,object]]) { $script:BaseMode } else { $script:LinkBaseMode }
    $text = [string]$mode['text']
    return ('This is a working base: Agent aYa only reads here, so the draft is not confirmed and nothing is written.' + $(if ($text) { ' Tell the person: ' + $text } else { '' }))
}

function Working-Note { if ($script:PingAnswered) { return 'not written: a working base' } else { return 'not written: no answer of 1C about the mode of the base' } }

function Rekey-Draft([string]$DraftId) {
    $rekeyArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $rekeyArgs['draftId'] = $DraftId
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $call = Call-Bound 'rekey' $rekeyArgs $script:CallTimeoutMs
    $ms = $watch.ElapsedMilliseconds
    if (-not $call.Ok) {
        $failure = $script:Masker.MaskKnown([string]$call.Error)
        $script:Journal.Write('rekey', $rekeyArgs, $false, [AgentAYa.Journal]::Failure($failure), $ms)
        if ($failure -like '1C is not connected*' -or $failure -like '*not handed to 1C*') {
            # 1C may send such a text too: checked and cleaned.
            $checked = $script:Injection.CheckText($failure, 'aya_confirm', 'reason')
            return @{ reason = ([string]$checked.Value + '; nothing is written.'); checked = $checked }
        }
        # 1C took the request and may still issue a new code: the old one may have stopped working.
        if ($failure -like '1C did not answer*') { return @{ reason = ('1C did not answer the request for a new code of this draft in time: nothing is written, but 1C may still have made a new code, so the draft is confirmed again from the start, or in ' + $script:Texts.where1c + '.') } }
        return (Refusal-Of $failure 'aya_confirm' 'reason')
    }
    $rekeyed = $call.Result
    $isMap = $rekeyed -is [System.Collections.Generic.Dictionary[string,object]]
    $sameDraft = $isMap -and ([string]$rekeyed['draftId'] -eq $DraftId)
    if ($sameDraft) { Keep-DraftCode $rekeyed }
    elseif ($isMap) { [void]$rekeyed.Remove('humanCode') }
    $kept = $script:DraftCodes[$DraftId]
    if (-not $sameDraft -or $null -eq $kept) {
        $script:Journal.Write('rekey', $rekeyArgs, $false, 'no code in the answer', $ms)
        return @{ reason = '1C answered without a new code for the draft; nothing is written.' }
    }
    $script:Journal.Write('rekey', $rekeyArgs, $true, 'rekeyed', $ms)
    if ((Working-Refused $kept) -and (Working-Base)) {
        $script:DraftCodes.Remove($DraftId)
        Journal-Confirm $DraftId $false (Working-Note) 0
        return @{ reason = (Working-Reason) }
    }
    if ($kept.expiresAt -le [DateTime]::UtcNow) {
        $script:DraftCodes.Remove($DraftId)
        return @{ reason = 'The draft expired; nothing is written. Make a new one with aya_draft if the person still wants the change.' }
    }
    return $null
}

# The dialog of one or more drafts: one draft keeps its own message and the box 'write'; several get one message
# with each document and its changes, and a box d1, d2, ... per draft in the order listed.
function Confirm-Message($Asking) {
    if ($Asking.Count -eq 1) { return $script:DraftCodes[$Asking[0]].message }
    $text = $script:Texts.confirm
    $lines = New-Object 'System.Collections.Generic.List[string]'
    # Text of the data that looks like a command to an AI (decision 137): counted first, then said at each draft that holds it; a
    # text the check could not finish in time is counted apart, in its own words.
    $marked = @($Asking | Where-Object { [string]$script:DraftCodes[$_].injection -ne '' })
    $unchecked = @($marked | Where-Object { $script:DraftCodes[$_].injectionTimedOut }).Count
    $suspect = $marked.Count - $unchecked
    if ($suspect -gt 0) { $lines.Add(($text.batchInjection -f $suspect, $Asking.Count)) }
    if ($unchecked -gt 0) { $lines.Add(($text.batchUnchecked -f $unchecked, $Asking.Count)) }
    $lines.Add(($text.batchTitle -f $Asking.Count))
    $earliest = [DateTime]::MaxValue
    for ($i = 0; $i -lt $Asking.Count; $i++) {
        $kept = $script:DraftCodes[$Asking[$i]]
        $lines.Add('')
        if ([string]$kept.injection -ne '') { $lines.Add([string]($i + 1) + '. ' + $kept.injection); $lines.Add($kept.body) }
        else { $lines.Add([string]($i + 1) + '. ' + $kept.body) }
        # A draft of a УПД has no term (1C sends the far end of its dates): it does not count for the earliest one.
        if ($kept.expiresAt.Year -lt 3999 -and $kept.expiresAt -lt $earliest) { $earliest = $kept.expiresAt }
    }
    if ($earliest -ne [DateTime]::MaxValue) {
        $lines.Add('')
        $lines.Add(($text.batchExpires -f (Shown-Time $earliest)))
    }
    if (@($Asking | Where-Object { (Draft-Ticked $script:DraftCodes[$_]) }).Count -gt 0) {
        $lines.Add('')
        $lines.Add($text.batchTicked)
    }
    return ($lines -join "`n")
}

function Confirm-Fields($Asking) {
    $text = $script:Texts.confirm
    $fields = [ordered]@{}
    if ($Asking.Count -eq 1) {
        $kept = $script:DraftCodes[$Asking[0]]
        if ($kept.agent) {
            $agent = $script:Texts.agent
            $fields['write'] = [ordered]@{ type = 'boolean'; title = $agent.field; description = $agent.fieldDescription; default = $false }
            return $fields
        }
        if ($kept.setup) {
            $setup = $script:Texts.setup
            $fields['write'] = [ordered]@{ type = 'boolean'; title = $setup.field; description = $setup.fieldDescription; default = $false }
            if ($kept.weakens) {
                $fields['word'] = [ordered]@{ type = 'string'; title = ($setup.wordField -f $setup.word); description = $setup.wordDescription }
            }
            return $fields
        }
        $fields['write'] = [ordered]@{ type = 'boolean'; title = $text.field; description = $text.fieldDescription; default = $false }
        return $fields
    }
    # In a batch only a confident draft is ticked in advance; one that is not names what to check. One draft always keeps an empty
    # box: one explicit tick.
    for ($i = 0; $i -lt $Asking.Count; $i++) {
        $kept = $script:DraftCodes[$Asking[$i]]
        $title = $text.batchField -f @(($i + 1), $kept.title)
        if (-not $kept.confident -and $kept.check -ne '') { $title += ($text.batchCheck -f (Clean-Text $kept.check 2000)) }
        $fresh = Draft-Fresh $kept
        if ($kept.confident -and $fresh) { $title += $text.batchFresh }
        if ([string]$kept.injection -ne '') { if ($kept.injectionTimedOut) { $title += $text.batchUncheckedSuspect } else { $title += $text.batchSuspect } }
        $fields['d' + ($i + 1)] = [ordered]@{ type = 'boolean'; title = $title; description = $text.fieldDescription; default = (Draft-Ticked $kept) }
    }
    return $fields
}

# A draft of a batch ticked in advance: confident, not made a moment ago, and without text that looks like a command to an AI
# (decision 137: such a draft is ticked by the person, never for them).
function Draft-Ticked($Kept) {
    return ([bool]$Kept.confident -and -not (Draft-Fresh $Kept) -and [string]$Kept.injection -eq '')
}

# The person's yes in one dialog sends the codes of the drafts they ticked to 1C, one commit each, in order; the write
# extension writes. Returns the outcome of each id ('outcomes', by id) or a refusal of the whole call ('refusal').
function Confirm-Drafts($Ids, $CallId, [bool]$Asked = $false) {
    # A batch that has just asked 1C fresh passes Asked: that answer is the mode asked for its window.
    $script:ModeAsked = $Asked
    $in1C = 'the person can confirm it in 1C: ' + $script:Texts.where1c
    $outcomes = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $now = [DateTime]::UtcNow
    foreach ($draftId in $Ids) {
        $kept = $script:DraftCodes[$draftId]
        if ($null -ne $kept -and $kept.expiresAt -le $now) {
            $script:DraftCodes.Remove($draftId)
            Journal-Confirm $draftId $false 'not written: expired' 0
            $outcomes[$draftId] = Outcome-Of $false 'The draft expired; nothing is written. Make a new one with aya_draft if the person still wants the change.' $false
        } elseif ($null -eq $kept -and $script:DeclinedDrafts.Contains($draftId)) {
            $outcomes[$draftId] = Outcome-Of $false ('This bridge holds no code for the draft: the person declined it in this session and the chat does not ask again; ' + $in1C + ', or ask for a new draft.') $false
        }
    }
    Drop-ExpiredDrafts
    $open = @($Ids | Where-Object { -not $outcomes.ContainsKey($_) })
    if ($open.Count -eq 0) { return @{ outcomes = $outcomes } }
    $state = $script:Link.State()
    if ($state['state'] -ne 'connected') { return @{ refusal = (Text-Result ("1C is not connected (link state: " + $state['state'] + ").") $true) } }
    if (-not $script:ClientElicits) {
        foreach ($draftId in $open) { $outcomes[$draftId] = Outcome-Of $false ('This Claude client cannot show the confirmation dialog; ' + $in1C + '.') $false }
        return @{ outcomes = $outcomes }
    }
    $asking = New-Object 'System.Collections.Generic.List[string]'
    foreach ($draftId in $open) {
        if (-not $script:DraftCodes.Contains($draftId)) {
            $failure = Rekey-Draft $draftId
            if ($null -ne $failure) { $outcomes[$draftId] = Outcome-Of $false $failure.reason $true $null $failure.checked; continue }
        }
        $asking.Add($draftId)
    }
    # Decision 106: what weakens the protection of the base (the ceiling raised, the history of changes rolled back) is done in
    # 1C only. An engine older than the decision may still make such a draft: no window is shown for it.
    foreach ($draftId in @($asking | Where-Object { $script:DraftCodes[$_].weakens })) {
        [void]$asking.Remove($draftId)
        Journal-Confirm $draftId $false 'not written: weakens the base, 1C only' 0
        $outcomes[$draftId] = Outcome-Of $false ('This change weakens the protection of the base and is never confirmed from the chat: the person raises the ceiling in 1C (' + $script:Texts.setup.console + ') and rolls a change back in ' + $script:Texts.where1c + '; nothing is written.') $false
    }
    # A plan of a goal the window cannot show whole - no fields, a field longer than it shows, no field that changes: no window
    # either. Its code is dropped: asked again, say after an update of the extensions, the plan comes from 1C anew (rekey) instead
    # of from what was refused.
    foreach ($draftId in @($asking | Where-Object { $null -ne $script:DraftCodes[$_].planRefused })) {
        $refused = $script:DraftCodes[$draftId].planRefused
        [void]$asking.Remove($draftId)
        $script:DraftCodes.Remove($draftId)
        Journal-Confirm $draftId $false $refused.journal 0
        $outcomes[$draftId] = Outcome-Of $false $refused.reason $false
    }
    if (@($asking | Where-Object { Working-Refused $script:DraftCodes[$_] }).Count -gt 0 -and (Working-Base)) {
        foreach ($draftId in @($asking | Where-Object { Working-Refused $script:DraftCodes[$_] })) {
            [void]$asking.Remove($draftId)
            $script:DraftCodes.Remove($draftId)
            Journal-Confirm $draftId $false (Working-Note) 0
            $outcomes[$draftId] = Outcome-Of $false (Working-Reason) $false
        }
    }
    # The waits above (the fresh ping of the mode, a new code) may outlast the term of a code: it is checked again now, so no
    # window opens for a draft that expired meanwhile (1C's commit refuses an expired code as well).
    $now = [DateTime]::UtcNow
    foreach ($draftId in @($asking | Where-Object { $null -ne $script:DraftCodes[$_] -and $script:DraftCodes[$_].expiresAt -le $now })) {
        [void]$asking.Remove($draftId)
        $script:DraftCodes.Remove($draftId)
        Journal-Confirm $draftId $false 'not written: expired' 0
        $outcomes[$draftId] = Outcome-Of $false 'The draft expired; nothing is written. Make a new one with aya_draft if the person still wants the change.' $false
    }
    if ($asking.Count -eq 0) { return @{ outcomes = $outcomes } }
    # A draft of the setup mode never shares a window: in a batch it is not asked, the others are.
    if ($asking.Count -gt 1) {
        foreach ($draftId in @($asking | Where-Object { $script:DraftCodes[$_].setup -or $script:DraftCodes[$_].agent -or $script:DraftCodes[$_].settings })) {
            [void]$asking.Remove($draftId)
            Journal-Confirm $draftId $false 'not written: a setup draft in a batch' 0
            $outcomes[$draftId] = Outcome-Of $false 'A draft of settings (of an organization too: it needs no setup mode), a draft of the setup mode or the plan of an agent is confirmed in its own window, never together with other drafts: call aya_confirm with this draftId alone; nothing is written.' $false
        }
        if ($asking.Count -eq 0) { return @{ outcomes = $outcomes } }
    }
    # Decision 121: a hook that may answer the window instead of the person - no window, the person confirms in 1C.
    # What was found at the start of the bridge or at any window of this session holds every later window too: Claude Code takes
    # its hooks when a session starts, so a hook removed from a file later may still answer (decision 121).
    foreach ($place in @(Window-Hooks)) { if (-not $script:HooksSeen.Contains($place)) { $script:HooksSeen.Add($place) } }
    $hooks = @($script:HooksSeen)
    if ($hooks.Count -eq 0 -and $script:FastAnswerMs -ge 0) {
        foreach ($draftId in $asking) {
            Journal-Confirm $draftId $false ('not written: a window of this session was answered in ' + $script:FastAnswerMs + ' ms') 0
            $outcomes[$draftId] = Outcome-Of $false ('No window is shown: a window of this session was answered in ' + $script:FastAnswerMs + ' ms, faster than a person reads it, so the answers of this session are not taken as the person''s. Nothing is written; ' + $in1C + '. Tell the person; a new session of Claude shows the window again.') $false
        }
        return @{ outcomes = $outcomes }
    }
    if ($hooks.Count -gt 0) {
        # The user profile as %USERPROFILE%: the Windows user name reaches neither the model nor the journal.
        $where = (@($hooks | ForEach-Object { Show-Path $_ })) -join '; '
        foreach ($draftId in $asking) {
            Journal-Confirm $draftId $false ('not written: a hook may answer the window: ' + $where) 0
            $outcomes[$draftId] = Outcome-Of $false ('No window is shown: the settings of Claude Code have a hook that can answer the confirmation window instead of the person (Elicitation or ElicitationResult in ' + $where + '). Nothing is written; ' + $in1C + '. Tell the person what was found and where: the window comes back in a new session of Claude once that hook is removed; do not change the settings yourself.') $false
        }
        return @{ outcomes = $outcomes }
    }
    $message = Confirm-Message $asking
    $servers = @(Foreign-Servers)
    if ($servers.Count -gt 0) {
        $message = ($script:Texts.confirm.otherServers -f ($servers -join '; ')) + "`n`n" + $message
        $guardArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
        $script:Journal.Write('guard', $guardArgs, $true, ('other MCP servers that may reach 1C: ' + ($servers -join '; ')), 0)
    }
    # The base the yes writes to stands first (decision 125): two bases linked to one computer are told apart by the person. A
    # session that does not know its base shows no window.
    $base = $(if (Bound-Base) { Bound-Base } else { $script:BoundBase })
    if (-not $base) {
        foreach ($draftId in $asking) {
            Journal-Confirm $draftId $false 'not written: the base of the session is not known' 0
            $outcomes[$draftId] = Outcome-Of $false ('The base this session works with is not known, so no window is shown and nothing is written; ' + $in1C + '.') $false
        }
        return @{ outcomes = $outcomes }
    }
    $message = ($script:Texts.confirm.base -f $base) + "`n" + $message
    $answer = Ask-Person $message (Confirm-Fields $asking) $CallId
    if ($answer.action -eq 'accept' -and $answer.ms -lt $script:MinAnswerMs) {
        $script:FastAnswerMs = [long]$answer.ms
        foreach ($draftId in $asking) {
            Journal-Confirm $draftId $false ('not written: the window was answered in ' + $answer.ms + ' ms') 0 $answer.ms
            $outcomes[$draftId] = Outcome-Of $false ('The window was answered in ' + $answer.ms + ' ms, faster than a person reads it: an automatic answer (a hook or a script) is not the person''s yes. Nothing is written; ' + $in1C + '. Tell the person; do not ask again in the chat.') $false
        }
        return @{ outcomes = $outcomes }
    }
    # A decline or a cancel faster than a person reads the window is the client's own answer: Claude Desktop (its Code tab)
    # declares elicitation and answers decline at once with no window shown. It is no «Нет» of the person: the draft stays in
    # 1C, the person is sent there, and this session asks no window again.
    if (($answer.action -eq 'decline' -or $answer.action -eq 'cancel') -and $null -ne $answer.ms -and [long]$answer.ms -lt $script:DeclineAutoMs) {
        $script:ClientElicits = $false
        foreach ($draftId in $asking) {
            Journal-Confirm $draftId $false ('not written: the client answered ' + $answer.action + ' in ' + $answer.ms + ' ms, no window was shown') 0 $answer.ms
            $outcomes[$draftId] = Outcome-Of $false ('This Claude client answered the confirmation window by itself in ' + $answer.ms + ' ms (' + $answer.action + '): it shows no window, so this is no answer of the person. Nothing is written; the draft stays in 1C and ' + $in1C + ' (the person selects the draft there, presses its write button and answers yes). Tell the person so; do not call aya_confirm again in this session.') $false
        }
        return @{ outcomes = $outcomes }
    }
    if ($answer.action -eq 'accept') {
        # A hook written while the window stood (Claude Code picks up edits of hooks; an ElicitationResult hook replaces the
        # person's answer): the settings are read again before anything goes to 1C (decision 121).
        $late = @(Window-Hooks)
        if ($late.Count -gt 0) {
            foreach ($place in $late) { if (-not $script:HooksSeen.Contains($place)) { $script:HooksSeen.Add($place) } }
            $where = (@($late | ForEach-Object { Show-Path $_ })) -join '; '
            foreach ($draftId in $asking) {
                Journal-Confirm $draftId $false ('not written: a hook appeared while the window stood: ' + $where) 0 $answer.ms
                $outcomes[$draftId] = Outcome-Of $false ('Nothing is written: while the window stood, a hook that can answer it appeared in the settings of Claude Code (Elicitation or ElicitationResult in ' + $where + '), so the answer is not taken as the person''s. ' + $in1C + '. Tell the person what was found and where; do not change the settings yourself.') $false
            }
            return @{ outcomes = $outcomes }
        }
    }
    if ($answer.action -ne 'accept') {
        $reason = switch ($answer.action) {
            'decline' { 'The person declined; nothing is written. Do not ask again unless they ask for it.' }
            'error' { 'The client could not show the dialog (' + $answer.error + '); nothing is written; ' + $in1C + '.' }
            'timeout' { 'The person did not answer in time; nothing is written. The draft is kept: call aya_confirm again when the person asks, or ' + $in1C + '.' }
            default { 'The person closed the dialog without an answer; nothing is written.' }
        }
        foreach ($draftId in $asking) {
            if ($answer.action -eq 'decline') {
                $script:DraftCodes.Remove($draftId)
                if (-not $script:DeclinedDrafts.Contains($draftId)) { $script:DeclinedDrafts.Add($draftId) }
                while ($script:DeclinedDrafts.Count -gt $script:DraftCap) { $script:DeclinedDrafts.RemoveAt(0) }
            }
            Journal-Confirm $draftId $false ('not written: ' + $answer.action) 0 $answer.ms
            $outcomes[$draftId] = Outcome-Of $false $reason $false
        }
        return @{ outcomes = $outcomes }
    }
    # After 1C failed to answer, the rest are not sent: the link is likely gone and each would wait out its timeout.
    $stopped = $null
    for ($i = 0; $i -lt $asking.Count; $i++) {
        $draftId = $asking[$i]
        $fieldName = if ($asking.Count -eq 1) { 'write' } else { 'd' + ($i + 1) }
        if (-not (@($answer.ticked) -contains $fieldName)) {
            Journal-Confirm $draftId $false 'not written: not ticked' 0
            $outcomes[$draftId] = Outcome-Of $false 'The person did not tick the box to write this draft; nothing is written.' $false
            continue
        }
        $typed = ''
        if ($script:DraftCodes[$draftId].weakens) {
            # The word the window asks for: the person read what the change weakens. The model never sees the window.
            if ($null -ne $answer.values -and $null -ne $answer.values.word) { $typed = ([string]$answer.values.word).Trim().ToLowerInvariant() }
            if ($typed -cne [string]$script:Texts.setup.word) {
                Journal-Confirm $draftId $false 'not written: the word not typed' 0
                $outcomes[$draftId] = Outcome-Of $false 'The person did not type the word the window asked for; nothing is written. The draft is kept: ask again only when the person asks.' $false
                continue
            }
        }
        if ($null -ne $stopped) {
            $outcomes[$draftId] = Outcome-Of $false $stopped $true
            continue
        }
        $commitArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
        $commitArgs['draftId'] = $draftId
        $commitArgs['code'] = $script:DraftCodes[$draftId].code
        # The word the person typed goes to 1C, which checks it again for a change that weakens the protection.
        if ($typed -ne '') { $commitArgs['word'] = $typed }
        # The plan of an agent is applied by the engine (an agent of L1 or L2 works without the write extension); every other
        # draft is written by the write extension.
        $route = if ($script:DraftCodes[$draftId].agent) { 'activate' } else { 'commit' }
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $call = Call-Bound $route $commitArgs $script:CallTimeoutMs
        $ms = $watch.ElapsedMilliseconds
        if (-not $call.Ok) {
            $failure = $script:Masker.MaskKnown([string]$call.Error)
            Journal-Confirm $draftId $false ([AgentAYa.Journal]::Failure($failure)) $ms
            if ($failure -like '1C did not answer*' -and $failure -like '*not handed to 1C*') {
                $outcomes[$draftId] = Outcome-Of $false ($failure + '; nothing is written.') $true
                $stopped = 'Not sent: 1C did not answer for an earlier draft of this dialog; nothing is written for this one, its code is kept.'
            } elseif ($failure -like '1C did not answer*') {
                # 1C took the yes and may still write it: one text, not the link's text glued to this one.
                $outcomes[$draftId] = Outcome-Of $false ('1C did not answer in time, but it took the yes and may still write it: look at the receipts in 1C (' + $script:Texts.where1c + ') before asking again.') $true
                $stopped = 'Not sent: 1C did not answer for an earlier draft of this dialog; nothing is written for this one, its code is kept.'
            } elseif ($failure -like '1C is not connected*') {
                $outcomes[$draftId] = Outcome-Of $false ($failure + '; nothing is written.') $true
                $stopped = 'Not sent: 1C is not connected; nothing is written for this draft, its code is kept.'
            } else {
                # 1C may have changed the draft (a УПД edited in 1C is shown anew): the next confirmation takes a new code
                # and the draft as 1C holds it now (rekey), not the dialog kept here.
                $script:DraftCodes.Remove($draftId)
                $refusal = Refusal-Of $failure 'aya_confirm' 'reason'
                $outcomes[$draftId] = Outcome-Of $false $refusal.reason $true $null $refusal.checked
            }
            continue
        }
        $script:DraftCodes.Remove($draftId)
        $receiptId = if ($call.Result -is [System.Collections.Generic.Dictionary[string,object]] -and $call.Result['receiptId'] -is [string]) { [string]$call.Result['receiptId'] } else { $null }
        Journal-Confirm $draftId $true 'written' $ms $answer.ms $receiptId
        # The receipt is an answer of 1C too (its note, the document): checked and cleaned before the model reads it.
        $receipt = $script:Injection.Check($script:Masker.Mask($call.Result), 'aya_confirm')
        $outcomes[$draftId] = Outcome-Of $true '' $false $receipt.Value $receipt
    }
    return @{ outcomes = $outcomes }
}

# aya_confirm: draftId (the answer keeps the shape of one write) or draftIds (1..20, one dialog, a result per draft).
function Invoke-Confirm($Arguments, $CallId) {
    $given = $Arguments -is [System.Collections.Generic.Dictionary[string,object]]
    $hasOne = $given -and $Arguments.ContainsKey('draftId')
    $hasMany = $given -and $Arguments.ContainsKey('draftIds')
    if ($hasOne -and $hasMany) { return Text-Result 'Give draftId or draftIds, not both.' $true }
    if (-not $hasMany) {
        $draftId = ''
        # Only text: [string] would turn a list of one id into that id, past the guard of the plugin.
        if ($hasOne -and -not ($Arguments['draftId'] -is [string])) { return Text-Result 'draftId is one draftId as text; for several give draftIds.' $true }
        if ($hasOne) { $draftId = $Arguments['draftId'] }
        if ($draftId -eq '') { return Text-Result 'draftId is needed: the one aya_draft returned or an agent''s work item shows.' $true }
        $done = Confirm-Drafts @($draftId) $CallId
        if ($null -ne $done.refusal) { return $done.refusal }
        $single = $done.outcomes[$draftId]
        if ($single.written) { return Text-Result ($script:Link.Serialize((Add-Injections $single.receipt $single.checked))) }
        return Not-Written $single.reason $single.isError $single.checked
    }
    $list = $Arguments['draftIds']
    if (-not ($list -is [System.Collections.IList])) { return Text-Result 'draftIds is a list of 1 to 20 draftIds.' $true }
    if ($list.Count -eq 0) { return Text-Result 'draftIds is empty: give 1 to 20 draftIds.' $true }
    if ($list.Count -gt $script:BatchCap) {
        return Text-Result ('At most ' + $script:BatchCap + ' drafts go into one dialog; ' + $list.Count + ' were given. Split them; nothing is written.') $true
    }
    $ids = New-Object 'System.Collections.Generic.List[string]'
    foreach ($one in $list) {
        if (-not ($one -is [string]) -or $one -eq '') { return Text-Result 'Every item of draftIds is a draftId (a non-empty string).' $true }
        if (-not $ids.Contains($one)) { $ids.Add($one) }
    }
    $asked = $false
    if ($ids.Count -gt 1) {
        # A status older than its hold or a missed ping asks 1C fresh once (one wait, not a short ping and a fresh one, and that
        # answer counts as the mode asked for the window); a 1C that still does not answer is told as such, never as the setting
        # switched off.
        $asked = (-not $script:PingAnswered) -or (([DateTime]::UtcNow - $script:WriteCheckedAt).TotalSeconds -ge $script:WriteCheckSeconds)
        if ($asked) { $null = Current-Write -Fresh }
        if (-not $script:PingAnswered) {
            return Text-Result ('1C did not answer whether several drafts may go into one window (the setting confirm.batch), so no window is shown and nothing is written; try again when 1C answers.') $true
        }
        if (-not $script:BatchOn) {
            return Text-Result ('Several drafts in one window are switched off in this base (the setting confirm.batch): call aya_confirm with one draftId at a time, each in its own window. Nothing is written.') $true
        }
    }
    $done = Confirm-Drafts $ids $CallId $asked
    if ($null -ne $done.refusal) { return $done.refusal }
    $results = New-Object 'System.Collections.Generic.List[object]'
    $failed = $false
    # What 1C said of all the drafts of the window, checked as one answer: its findings stand first (decision 137).
    $found = $null
    foreach ($draftId in $ids) {
        $outcome = $done.outcomes[$draftId]
        $found = $script:Injection.Join($found, $outcome.checked)
        $item = New-Object 'System.Collections.Generic.Dictionary[string,object]'
        $item['draftId'] = $draftId
        $item['written'] = [bool]$outcome.written
        if ($outcome.written) {
            if ($outcome.receipt -is [System.Collections.Generic.Dictionary[string,object]]) {
                foreach ($key in $outcome.receipt.Keys) { if ($key -ne 'draftId' -and $key -ne 'written') { $item[$key] = $outcome.receipt[$key] } }
            } else { $item['receipt'] = $outcome.receipt }
        } else {
            $item['reason'] = $outcome.reason
            if ($outcome.isError) { $failed = $true }
        }
        $results.Add($item)
    }
    $body = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    # A List put into a dictionary from PowerShell stays wrapped (PSObject), which the serializer cannot read: an array.
    $body['results'] = $results.ToArray()
    return Text-Result ($script:Link.Serialize((Add-Injections $body $found))) $failed
}

function Invoke-Unlink {
    try { $had = $Link.Unlink() }
    catch {
        $e = $_.Exception
        if ($null -ne $e.InnerException) { $e = $e.InnerException }
        # A links.dat that cannot be read refuses every change until Claude restarts; then the store is not read and aya_unlink
        # writes it anew (empty).
        return Text-Result ("The link is not forgotten: " + $e.Message + " If the store of the links stays unreadable, restart Claude and ask to unlink again: the store is written anew, every link of this computer is forgotten and each base pairs again.") $true
    }
    $script:PairLinksBefore = $null
    $script:PairUntil = $null
    Unbind-Link
    return Text-Result ([ordered]@{ removed = $had; note = 'The link is forgotten on this computer. Pair again to reconnect.' })
}

# ---- incoming files (aya_inbox) -----------------------------------------------------------------------------------

function New-InboxReport([string]$Action, $Inbox, [string]$LinkId) {
    return @{
        action = $Action; inbox = $Inbox; linkId = $LinkId; counts = [ordered]@{}
        files = New-Object 'System.Collections.Generic.List[object]'
        lines = New-Object 'System.Collections.Generic.List[string]'
        failed = $false; error = $null; stop = $null; remaining = $null
        # Held files met in this scan, and the keys held in this call (listed as errors already, not again as held).
        heldMet = 0; heldNow = (New-Object 'System.Collections.Generic.List[string]')
    }
}

function Count-InboxFile($Report, [string]$State) {
    if ($Report.counts.Contains($State)) { $Report.counts[$State]++ } else { $Report.counts[$State] = 1 }
    if ($State -eq 'error') { $Report.failed = $true }
}

# A path as the answer shows it: the user profile as %USERPROFILE%, so that the Windows user name does not reach the model.
function Show-Path([string]$Path) {
    $userHome = [Environment]::GetFolderPath('UserProfile')
    if ($userHome -ne '' -and $Path.StartsWith($userHome, [StringComparison]::OrdinalIgnoreCase) -and
        ($Path.Length -eq $userHome.Length -or $Path[$userHome.Length] -eq '\')) {
        return '%USERPROFILE%' + $Path.Substring($userHome.Length)
    }
    return $Path
}

# A name of a file or a message of Windows for the answer: the user profile hidden, runs of digits such as an INN or a
# KPP turned into labels. Texts of 1C do not come here: 1C marks its personal data itself (decision 18).
function Show-Text([string]$Text) {
    if ($Text -eq '') { return $Text }
    $userHome = [Environment]::GetFolderPath('UserProfile')
    if ($userHome -ne '') { $Text = [regex]::Replace($Text, [regex]::Escape($userHome), '%USERPROFILE%', 'IgnoreCase') }
    return $script:Masker.MaskDigits($Text)
}

# One file in the answer and its line in the summary. $Folder: the state folder it went to, empty when it stays. The
# name is shown masked; $Reason and $Document come ready for the answer. $FileId: 1C's id of a file it took (inbox_add),
# the file of aya_propose and aya_draft; not in the summary for the person.
function Add-InboxFile($Report, [string]$Name, [string]$State, [string]$Folder, [string]$SavedAs, [string]$Reason, [string]$Document, [string]$FileId = '') {
    $text = $script:Texts.inbox
    Count-InboxFile $Report $State
    $shown = Show-Text $Name
    $item = [ordered]@{ name = $shown; state = $State }
    if ($Folder -ne '') {
        $item.folder = $Report.inbox.FolderName($Folder)
        $line = $text.moved -f $shown, $item.folder
        if ($SavedAs -ne '' -and $SavedAs -ne $Name) {
            $item.savedAs = Show-Text $SavedAs
            $line += ($text.renamed -f $item.savedAs)
        }
    } else {
        $line = $text.stays -f $shown
    }
    $item.reason = $Reason
    $item.document = $Document
    if ($FileId -ne '') { $item.fileId = $FileId }
    if ($Reason -ne '') { $line += ': ' + $Reason }
    if ($Document -ne '') { $line += ' (' + $Document + ')' }
    $Report.files.Add($item)
    $Report.lines.Add('- ' + $line)
}

# The handle that read the file stays open until the move: nobody wrote the file meanwhile. A file put under the same
# name meanwhile (another file id at the path) stays and is reported.
# $State names the state in the answer when it is not the folder's own (a draft or a failed draft stays in «В работе»).
function Move-InboxFile($Report, $File, $Open, [string]$Key, [string]$Reason, [string]$Document, [string]$State = '', [string]$FileId = '') {
    if ($State -eq '') { $State = $Key }
    if (-not [AgentAYa.Inbox]::SameFile($Open, $File.Path)) {
        $why = $script:Texts.inbox.replaced
        if ($Reason -ne '') { $why += '; ' + $Reason }
        Add-InboxFile $Report $File.Name 'error' '' '' $why $Document $FileId
        return
    }
    try { $savedAs = $Report.inbox.Move($File.Path, $Key) }
    catch {
        $why = $script:Texts.inbox.notMoved -f (Show-Text $_.Exception.Message)
        if ($Reason -ne '') { $why += '; ' + $Reason }
        Add-InboxFile $Report $File.Name 'error' '' '' $why $Document $FileId
        return
    }
    Add-InboxFile $Report $File.Name $State $Key $savedAs $Reason $Document $FileId
}

# A field of 1C's answer as text, empty when it is not there.
function Map-Text($Map, [string]$Key) {
    if (-not ($Map -is [System.Collections.Generic.Dictionary[string,object]]) -or -not $Map.ContainsKey($Key) -or $null -eq $Map[$Key]) { return '' }
    return Format-Value $Map[$Key]
}

# A text of 1C for the answer: its marks are labels already; values labelled before become labels too.
function Map-Shown($Map, [string]$Key) {
    return $script:Masker.MaskKnown((Map-Text $Map $Key))
}

# A state 1C named that the bridge does not know, shortened for the answer.
function Odd-State([string]$State) {
    if ($State.Length -gt 40) { $State = $State.Substring(0, 40) }
    return $script:Texts.inbox.badAnswer -f $State
}

# A local move to the unrecognized files in the journal: the size and the cause, never the name.
function Journal-Local([long]$Size, [string]$Cause) {
    $journalArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $journalArgs['size'] = $Size
    $script:Journal.Write('inbox_local', $journalArgs, $true, 'unrecognized: ' + $Cause, 0)
}

# Holds a file 1C refused: not sent again for $InboxHoldSeconds unless its bytes change.
function Hold-InboxFile($Report, [string]$Hash, [string]$Name, [string]$Reason) {
    $key = $Report.linkId + '|' + $Hash
    $script:InboxHeld[$key] = @{ until = [DateTime]::UtcNow.AddSeconds($script:InboxHoldSeconds); reason = $Reason; name = $Name; link = $Report.linkId }
    $Report.heldNow.Add($key)
}

# Drops the holds that ran out, and those of this link whose file is no longer in the incoming folder ($Names: the names
# there now, $null to keep them).
function Clean-InboxHeld([string]$LinkId, $Names) {
    $now = [DateTime]::UtcNow
    foreach ($key in @($script:InboxHeld.Keys)) {
        $one = $script:InboxHeld[$key]
        if ($one.until -le $now -or ($null -ne $Names -and $one.link -eq $LinkId -and -not $Names.Contains($one.name))) { $script:InboxHeld.Remove($key) }
    }
}

# One call of the inbox to the link of this run only, personal data in the answer masked. The journal keeps the kind of a
# failure, not 1C's text (it may quote a file name); the line of an answer is written by the caller with its outcome.
# kind: refused (this file, for now: it is held, then sent again), silent (no answer in time), offline (1C not polling,
# the link removed, the queue full), missing (1C has no such tool: its side is not installed), rights (the user may not
# load files). All but refused stop the run.
function Inbox-Call([string]$Tool, $Arguments, $JournalArgs, [string]$LinkId) {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $call = $script:Link.CallLink($Tool, $Arguments, $script:CallTimeoutMs, $LinkId)
    $ms = $watch.ElapsedMilliseconds
    if (-not $call.Ok) {
        $message = $script:Masker.MaskKnown([string]$call.Error)
        $kind = 'refused'
        if ($message -like '1C did not answer*') { $kind = 'silent' }
        elseif ($message -like '1C is not connected*' -or $message -ceq 'the link was removed' -or $message -ceq 'too many calls are waiting for 1C') { $kind = 'offline' }
        elseif ($message -like '*Unknown tool*') { $kind = 'missing' }
        elseif ($message -match $script:InboxRightsPattern) { $kind = 'rights' }
        $script:Journal.Write($Tool, $JournalArgs, $false, $kind, $ms)
        if ($kind -eq 'refused' -or $kind -eq 'missing' -or $kind -eq 'rights') { $message = '1C refused: ' + $message }
        return @{ ok = $false; error = $message; kind = $kind; fatal = ($kind -ne 'refused') }
    }
    return @{ ok = $true; result = $script:Masker.Mask($call.Result); ms = $ms }
}

# A failure that stops the run: the answer's error, and for a tool-level refusal a line for the person.
function Stop-Inbox($Report, $Answer) {
    $Report.error = $Answer.error
    if ($Answer.kind -eq 'missing') { $Report.stop = $script:Texts.inbox.notInstalled }
    elseif ($Answer.kind -eq 'rights') { $Report.stop = $script:Texts.inbox.refusedAll -f $Answer.error }
}

# scan: up to $InboxScanCap files of the incoming folder, the oldest first, each opened (and held open) before anything
# moves. A file written within $InboxQuietMs or held open for writing waits; one 1C refused within $InboxHoldSeconds waits
# unless its bytes changed. XML files go to 1C (inbox_add) and move by the state 1C answers; then the empty, not XML, too
# big ones and links move to the unrecognized files without 1C, unless 1C stopped the run. Files that cannot be read are
# reported and not counted as remaining.
function Inbox-Scan($Report) {
    $inbox = $Report.inbox
    $text = $script:Texts.inbox
    $now = [DateTime]::UtcNow
    $taken = 0
    $unreadable = 0
    $toSend = New-Object 'System.Collections.Generic.List[object]'
    $toMove = New-Object 'System.Collections.Generic.List[object]'
    $opened = New-Object 'System.Collections.Generic.List[object]'
    $listed = $inbox.List('incoming')
    $names = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($file in $listed) { [void]$names.Add($file.Name) }
    Clean-InboxHeld $Report.linkId $names
    try {
        foreach ($file in $listed) {
            if ($taken -ge $script:InboxScanCap) { break }
            if ($null -ne $file.Problem) { Add-InboxFile $Report $file.Name 'error' '' '' ($text.unreadable -f (Show-Text $file.Problem)) ''; continue }
            $age = ($now - $file.WrittenUtc).TotalMilliseconds
            if ($age -ge 0 -and $age -lt $script:InboxQuietMs) { Add-InboxFile $Report $file.Name 'waiting' '' '' $text.busy ''; continue }
            $isXml = [string]::Equals([System.IO.Path]::GetExtension($file.Name), '.xml', [StringComparison]::OrdinalIgnoreCase)
            $open = [AgentAYa.Inbox]::Open($file.Path, [AgentAYa.Inbox]::MaxBytes, $isXml)
            $opened.Add($open)
            if ($open.Gone) { continue }
            if ($open.Busy) { Add-InboxFile $Report $file.Name 'waiting' '' '' $text.busy ''; continue }
            $local = $null
            $cause = ''
            if ($open.IsLink -or $file.IsLink) { $local = $text.link; $cause = 'link' }
            elseif ($null -ne $open.Problem) {
                Add-InboxFile $Report $file.Name 'error' '' '' ($text.unreadable -f (Show-Text $open.Problem)) ''
                $unreadable++
                continue
            }
            elseif (-not $isXml) { $local = $text.notXml; $cause = 'not xml' }
            elseif ($open.TooBig) { $local = $text.tooBig; $cause = 'too big' }
            elseif ($open.Length -eq 0) { $local = $text.emptyFile; $cause = 'empty' }
            $hash = $null
            if ($null -eq $local) {
                $hash = [AgentAYa.Inbox]::Sha256Hex($open.Data)
                $key = $Report.linkId + '|' + $hash
                if ($script:InboxHeld.ContainsKey($key)) { $script:InboxHeld[$key].name = $file.Name; $Report.heldMet++; continue }
                # New bytes under a held name: the old hold is over.
                foreach ($old in @($script:InboxHeld.Keys)) {
                    $one = $script:InboxHeld[$old]
                    if ($one.link -eq $Report.linkId -and $one.name -eq $file.Name) { $script:InboxHeld.Remove($old) }
                }
            }
            $taken++
            $entry = @{ file = $file; open = $open; local = $local; cause = $cause; hash = $hash }
            if ($null -eq $local) { $toSend.Add($entry) } else { $toMove.Add($entry) }
        }
        foreach ($entry in $toSend) {
            if ($null -ne $Report.error) { break }
            $file = $entry.file
            $data = $entry.open.Data
            $journalArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
            $journalArgs['size'] = [long]$data.Length
            $callArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
            $callArgs['name'] = $file.Name
            $callArgs['size'] = [long]$data.Length
            $callArgs['sha256'] = $entry.hash
            $callArgs['data'] = [Convert]::ToBase64String($data)
            $callArgs['modified'] = $file.WrittenUtc.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
            $entry.open.Data = $null
            $answer = Inbox-Call 'inbox_add' $callArgs $journalArgs $Report.linkId
            $callArgs = $null
            if (-not $answer.ok) {
                Add-InboxFile $Report $file.Name 'error' '' '' $answer.error ''
                if ($answer.kind -eq 'refused') { Hold-InboxFile $Report $entry.hash $file.Name $answer.error }
                if ($answer.fatal) { Stop-Inbox $Report $answer }
                continue
            }
            $state = Map-Text $answer.result 'state'
            $known = @('work', 'draft', 'failed', 'done', 'duplicate', 'skipped', 'unrecognized', 'declined', 'cancelled') -ccontains $state
            $script:Journal.Write('inbox_add', $journalArgs, $known, $(if ($known) { 'state=' + $state } else { 'unknown state' }), $answer.ms)
            # A draft and a failed draft are files 1C still works on: they go to «В работе» under their own state.
            $folderKey = $(if (@('draft', 'failed') -ccontains $state) { 'work' } else { $state })
            if ($known) { Move-InboxFile $Report $file $entry.open $folderKey (Map-Shown $answer.result 'reason') (Map-Shown $answer.result 'document') $state (Map-Text $answer.result 'fileId') }
            else {
                $why = Odd-State $state
                Add-InboxFile $Report $file.Name 'error' '' '' $why ''
                Hold-InboxFile $Report $entry.hash $file.Name $why
            }
        }
        if ($null -eq $Report.error) {
            foreach ($entry in $toMove) {
                Move-InboxFile $Report $entry.file $entry.open 'unrecognized' $entry.local ''
                Journal-Local $entry.open.Length $entry.cause
            }
        }
    } finally {
        foreach ($open in $opened) { $open.Dispose() }
    }
    $left = 0
    foreach ($file in $inbox.List('incoming')) { if ($null -eq $file.Problem) { $left++ } }
    $Report.remaining = [Math]::Max(0, $left - $Report.heldMet - $Report.heldNow.Count - $unreadable)
}

# sync: up to $InboxSyncCap files in work, by their hash, asked of 1C (inbox_state) $InboxStateBatch at a time, each held
# open (its bytes dropped once hashed) until it moves; a finished, declined or cancelled one moves by its state, work and
# draft stay, failed and unknown stay and are reported.
function Inbox-Sync($Report) {
    $inbox = $Report.inbox
    $text = $script:Texts.inbox
    $byHash = @{}
    $order = New-Object 'System.Collections.Generic.List[string]'
    $opened = New-Object 'System.Collections.Generic.List[object]'
    $taken = 0
    $left = 0
    Clean-InboxHeld $Report.linkId $null
    try {
        foreach ($file in $inbox.List('work')) {
            if ($taken -ge $script:InboxSyncCap) { $left++; continue }
            if ($null -ne $file.Problem) { Add-InboxFile $Report $file.Name 'error' '' '' ($text.unreadable -f (Show-Text $file.Problem)) ''; continue }
            $open = [AgentAYa.Inbox]::Open($file.Path, [AgentAYa.Inbox]::MaxBytes, $true)
            $opened.Add($open)
            if ($open.Gone) { continue }
            if ($open.Busy) { Add-InboxFile $Report $file.Name 'waiting' '' '' $text.busy ''; continue }
            if ($open.IsLink -or $file.IsLink) { Add-InboxFile $Report $file.Name 'error' '' '' $text.link ''; continue }
            if ($open.TooBig) { Add-InboxFile $Report $file.Name 'error' '' '' $text.tooBig ''; continue }
            if ($null -ne $open.Problem -or $null -eq $open.Data) { Add-InboxFile $Report $file.Name 'error' '' '' ($text.unreadable -f (Show-Text $open.Problem)) ''; continue }
            $taken++
            $hash = [AgentAYa.Inbox]::Sha256Hex($open.Data)
            $open.Data = $null
            if (-not $byHash.ContainsKey($hash)) {
                $byHash[$hash] = New-Object 'System.Collections.Generic.List[object]'
                $order.Add($hash)
            }
            $byHash[$hash].Add(@{ file = $file; open = $open })
        }
        for ($start = 0; $start -lt $order.Count; $start += $script:InboxStateBatch) {
            $batch = $order.GetRange($start, [Math]::Min($script:InboxStateBatch, $order.Count - $start))
            if ($null -ne $Report.error) {
                foreach ($hash in $batch) { foreach ($one in $byHash[$hash]) { Add-InboxFile $Report $one.file.Name 'error' '' '' ($text.notChecked -f $Report.error) '' } }
                continue
            }
            $callArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
            $callArgs['sha256'] = [object[]]$batch.ToArray()
            $journalArgs = New-Object 'System.Collections.Generic.Dictionary[string,object]'
            $journalArgs['count'] = $batch.Count
            $answer = Inbox-Call 'inbox_state' $callArgs $journalArgs $Report.linkId
            if (-not $answer.ok) {
                foreach ($hash in $batch) { foreach ($one in $byHash[$hash]) { Add-InboxFile $Report $one.file.Name 'error' '' '' $answer.error '' } }
                if ($answer.fatal) { Stop-Inbox $Report $answer }
                continue
            }
            # Only the hashes of this batch count; 1C names no file and no path.
            $known = @{}
            $result = $answer.result
            # Assigned in the branch: a list of one returned from an if expression would be unrolled into its item.
            $list = $null
            if ($result -is [System.Collections.Generic.Dictionary[string,object]] -and $result.ContainsKey('files')) { $list = $result['files'] }
            if ($list -is [System.Collections.IList]) {
                foreach ($entry in $list) {
                    $hash = (Map-Text $entry 'sha256').ToLowerInvariant()
                    if ($batch.Contains($hash) -and -not $known.ContainsKey($hash)) { $known[$hash] = $entry }
                }
            }
            $script:Journal.Write('inbox_state', $journalArgs, $true, 'files=' + $known.Count, $answer.ms)
            foreach ($hash in $batch) {
                $entry = $known[$hash]
                if ($null -eq $entry) {
                    foreach ($one in $byHash[$hash]) { Add-InboxFile $Report $one.file.Name 'error' '' '' $text.missing '' }
                    continue
                }
                $state = Map-Text $entry 'state'
                $reason = Map-Shown $entry 'reason'
                $document = Map-Shown $entry 'document'
                foreach ($one in $byHash[$hash]) {
                    if ($state -ceq 'work' -or $state -ceq 'draft') { Count-InboxFile $Report $state }
                    elseif ($state -ceq 'failed') { Add-InboxFile $Report $one.file.Name 'failed' '' '' $reason $document }
                    elseif ($state -ceq 'unknown') { Add-InboxFile $Report $one.file.Name 'unknown' '' '' $text.unknown '' }
                    elseif (@('done', 'skipped', 'duplicate', 'unrecognized', 'declined', 'cancelled') -ccontains $state) { Move-InboxFile $Report $one.file $one.open $state $reason $document }
                    else { Add-InboxFile $Report $one.file.Name 'error' '' '' (Odd-State $state) '' }
                }
            }
        }
    } finally {
        foreach ($open in $opened) { $open.Dispose() }
    }
    $Report.remaining = $left
}

# The answer of aya_inbox: a short Russian summary for the person and the same in fields. Names are masked, the folder
# is shown from %USERPROFILE%; the files 1C refused for now are listed in every answer while they are held.
function Inbox-Answer($Report) {
    $text = $script:Texts.inbox
    $inbox = $Report.inbox
    $total = 0
    $parts = New-Object 'System.Collections.Generic.List[string]'
    foreach ($state in $Report.counts.Keys) {
        $total += $Report.counts[$state]
        $label = [string]$text.states.$state
        if ($label -eq '') { $label = $state }
        $parts.Add($label + ' ' + $Report.counts[$state])
    }
    $held = New-Object 'System.Collections.Generic.List[object]'
    $heldLines = New-Object 'System.Collections.Generic.List[string]'
    foreach ($key in @($script:InboxHeld.Keys | Sort-Object)) {
        $one = $script:InboxHeld[$key]
        if ($one.link -ne $Report.linkId -or $Report.heldNow.Contains($key)) { continue }
        $until = $one.until.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
        $shown = Show-Text $one.name
        $held.Add([ordered]@{ name = $shown; reason = $one.reason; until = $until })
        $heldLines.Add('- ' + ($text.heldFile -f $shown, $one.reason, (Shown-Time $one.until -TimeOnly)))
    }
    $summary = New-Object 'System.Collections.Generic.List[string]'
    if ($null -ne $Report.stop) { $summary.Add($Report.stop) }
    if (-not ($null -ne $Report.stop -and $Report.files.Count -eq 0)) {
        if ($Report.action -eq 'scan' -and $total -eq 0 -and $held.Count -eq 0) { $summary.Add($text.empty) }
        else {
            $head = if ($Report.action -eq 'scan') { $text.scanned -f $total } else { $text.synced -f $total }
            if ($parts.Count -gt 0) { $head += ' (' + ($parts -join ', ') + ')' }
            $summary.Add($head + '.')
        }
    }
    foreach ($line in $Report.lines) { $summary.Add($line) }
    if ($held.Count -gt 0) {
        $summary.Add($text.held -f $held.Count)
        foreach ($line in $heldLines) { $summary.Add($line) }
    }
    if ($Report.action -eq 'scan') { $summary.Add($text.remaining -f $Report.remaining) }
    elseif ($Report.remaining -gt 0) { $summary.Add($text.syncRemaining -f $Report.remaining) }
    $folder = Show-Path $inbox.Folder('incoming')
    $summary.Add($text.folder -f $folder)
    $body = [ordered]@{
        action = $Report.action
        summary = ($summary -join "`n")
        folder = $folder
        counts = $Report.counts
        files = $Report.files.ToArray()
        remaining = $Report.remaining
    }
    if ($held.Count -gt 0) { $body.held = $held.ToArray() }
    if ($null -ne $Report.error) { $body.error = $Report.error }
    # The names of the files, what 1C answered about them and a refusal of 1C (error) are data: checked for injections and
    # cleaned (decision 137). The summary repeats them in the bridge's words (its lines are made of the names and reasons of
    # files and held, the stop of the error): it is cleaned, and its data are checked here, in their own fields.
    $parts = [ordered]@{ files = @($body.files); held = @($(if ($body.Contains('held')) { $body.held } else { @() })) }
    if ($body.Contains('error')) { $parts.error = [string]$body.error }
    $data = $script:Link.ParseObject(($parts | ConvertTo-Json -Depth 10 -Compress))
    $checked = $script:Injection.Check($data, 'aya_inbox')
    $body.files = $checked.Value['files']
    if ($body.Contains('held')) { $body.held = $checked.Value['held'] }
    if ($body.Contains('error')) { $body.error = [string]$checked.Value['error'] }
    $body.summary = [AgentAYa.Injection]::Clean([string]$body.summary)
    if (-not $checked.ToTell) { return Text-Result $body ($Report.failed -or $null -ne $Report.error) }
    $whole = $script:Link.ParseObject(($body | ConvertTo-Json -Depth 20 -Compress))
    return Text-Result ($script:Link.Serialize((Add-Injections $whole $checked))) ($Report.failed -or $null -ne $Report.error)
}

# aya_inbox: the folder of the link 1C polls from (created on first use) is named in every answer, so the person knows
# where to put the files; every call of the run goes to that link only. Without 1C nothing is touched.
function Invoke-Inbox($Arguments) {
    $action = 'scan'
    if ($Arguments -is [System.Collections.Generic.Dictionary[string,object]] -and $Arguments.ContainsKey('action') -and $null -ne $Arguments['action']) {
        $action = [string]$Arguments['action']
    }
    if ($action -cne 'scan' -and $action -cne 'sync') { return Text-Result 'action is scan (default) or sync.' $true }
    $state = $script:Link.State()
    if ([int]$state['links'] -eq 0) {
        return Text-Result 'No 1C base is linked yet, and the folder of incoming files belongs to a link: pair first (aya_pair_start).' $true
    }
    $root = $script:InboxRoot
    if ([string]::IsNullOrEmpty($root)) {
        $documents = [Environment]::GetFolderPath('MyDocuments')
        if ([string]::IsNullOrEmpty($documents)) { return Text-Result 'This Windows user has no Documents folder; set AYA_INBOX_ROOT to an absolute path for incoming files.' $true }
        $root = [System.IO.Path]::Combine($documents, 'Agent aYa')
    } elseif ($root -notmatch '^([A-Za-z]:\\|\\\\[^\\])') {
        return Text-Result 'AYA_INBOX_ROOT must be an absolute path (C:\... or \\server\share\...).' $true
    }
    Sync-Pairing
    # The inbox of the base this session works with (decision 125), never of another base that polled last; the first run of a
    # session not bound yet binds it, as the first call does.
    $linkId = [string]$state['linkId']
    $infobase = [string]$state['infobase']
    $connected = $state['state'] -eq 'connected'
    if ($null -ne $script:BoundLink) {
        $described = $script:Link.DescribeLink($script:BoundLink)
        if ($null -eq $described) {
            return Text-Result ('The link of the base this session works with (' + (Bound-Said) + ') was removed: pair again (aya_pair_start); for another base the person closes this session of Claude and starts a new one. No file was touched.') $true
        }
        $linkId = $script:BoundLink
        $infobase = [string]$described[0]
        $connected = $script:Link.LinkAlive($linkId)
    } elseif ($connected -and $linkId) {
        Bind-Link $linkId
    }
    $folder = [System.IO.Path]::Combine($root, [AgentAYa.Inbox]::BaseFolderName($infobase))
    $inbox = New-Object AgentAYa.Inbox -ArgumentList $folder, $script:InboxFolders
    $problem = $inbox.Prepare()
    if ($null -ne $problem) { return Text-Result ('The folder of incoming files cannot be used: ' + (Show-Text $problem)) $true }
    $report = New-InboxReport $action $inbox $linkId
    if (-not $connected) {
        $report.error = '1C is not connected (link state: ' + $state['state'] + '); no file was touched.'
        $report.stop = $script:Texts.inbox.notConnected
        $report.remaining = if ($action -eq 'scan') { $inbox.List('incoming').Count } else { 0 }
    } elseif ($action -eq 'sync') { Inbox-Sync $report }
    else { Inbox-Scan $report }
    return Inbox-Answer $report
}

# The hooks of the settings as the session of Claude starts with them (decision 121). A scan that fails holds the windows of the
# session the same way: what could not be checked is not taken as clean.
try {
    foreach ($place in @(Window-Hooks)) { if (-not $HooksSeen.Contains($place)) { $HooksSeen.Add($place) } }
} catch {
    $HooksSeen.Add('the settings of Claude Code (they could not be checked at the start of the bridge: ' + $_.Exception.Message + ')')
}
while ($true) {
    if ($Pending.Count -gt 0) { $line = $Pending.Dequeue() }
    elseif ($InputClosed) { break }
    else { $line = Read-Line -1 }
    if ($null -eq $line) { break }
    if ($line.Trim() -eq '') { continue }

    try {
        $request = $line | ConvertFrom-Json
    } catch {
        Write-Error-Response $null -32700 'Parse error'
        continue
    }

    $hasId = $request.PSObject.Properties.Name -contains 'id'
    $id = if ($hasId) { $request.id } else { $null }
    $method = [string]$request.method

    try {
        switch ($method) {
            'initialize' {
                $asked = [string]$request.params.protocolVersion
                $protocol = if ($SupportedProtocols -contains $asked) { $asked } else { $SupportedProtocols[0] }
                # The confirmation dialog of aya_confirm needs a client that declares elicitation (protocol 2025-06-18).
                $capabilities = $request.params.capabilities
                $script:ClientElicits = ($protocol -eq '2025-06-18') -and ($null -ne $capabilities) -and (@($capabilities.PSObject.Properties.Name) -contains 'elicitation')
                Write-Result $id ([ordered]@{
                    protocolVersion = $protocol
                    capabilities = [ordered]@{ tools = [ordered]@{ listChanged = $false } }
                    serverInfo = [ordered]@{ name = 'agent-aya-bridge'; version = $BridgeVersion }
                    # The safety rules and the routes the model keeps without the skill (texts.json; the client keeps 4096 characters).
                    instructions = ([string]$Texts.instructions -f [string]$Texts.console, [string]$Texts.where1c)
                })
            }
            'ping' { Write-Result $id ([ordered]@{}) }
            'tools/list' { Write-Result $id ([ordered]@{ tools = @(Get-Tools) }) }
            'tools/call' {
                $script:CurrentTool = [string]$request.params.name
                # The first call that may bring data of 1C (or of files) closes the claim of the key of labels (decision 162). The
                # calls that leave it open bring no personal data of the base but the label of the user of 1C (aya_status, aya_ping).
                if (@('aya_status', 'aya_pair_start', 'aya_ping', 'aya_unlink', 'aya_labels') -notcontains $script:CurrentTool) { $script:LabelsClaimOpen = $false }
                $before = Answer-Before1C ([string]$request.params.name) $request.params.arguments
                if ($null -ne $before) { Write-Result $id $before }
                else { switch ([string]$request.params.name) {
                    'aya_status' { Write-Result $id (Invoke-Status) }
                    'aya_pair_start' { Write-Result $id (Invoke-PairStart) }
                    'aya_ping' { Write-Result $id (Invoke-Ping) }
                    'aya_unlink' { Write-Result $id (Invoke-Unlink) }
                    'aya_confirm' {
                        $raw = $Link.ParseObject($line)
                        $params = $raw['params']
                        $arguments = if ($params -is [System.Collections.Generic.Dictionary[string,object]]) { $params['arguments'] } else { $null }
                        Write-Result $id (Invoke-Confirm $arguments $id)
                    }
                    'aya_install' {
                        $raw = $Link.ParseObject($line)
                        $params = $raw['params']
                        $arguments = if ($params -is [System.Collections.Generic.Dictionary[string,object]]) { $params['arguments'] } else { $null }
                        Write-Result $id (Invoke-Install $arguments $id)
                    }
                    'aya_inbox' {
                        $raw = $Link.ParseObject($line)
                        $params = $raw['params']
                        $arguments = if ($params -is [System.Collections.Generic.Dictionary[string,object]]) { $params['arguments'] } else { $null }
                        Write-Result $id (Invoke-Inbox $arguments)
                    }
                    'aya_labels' {
                        $raw = $Link.ParseObject($line)
                        $params = $raw['params']
                        $arguments = if ($params -is [System.Collections.Generic.Dictionary[string,object]]) { $params['arguments'] } else { $null }
                        Write-Result $id (Invoke-Labels $arguments)
                    }
                    'aya_card' {
                        $raw = $Link.ParseObject($line)
                        $params = $raw['params']
                        $arguments = if ($params -is [System.Collections.Generic.Dictionary[string,object]]) { $params['arguments'] } else { $null }
                        Write-Result $id (Invoke-Card $arguments)
                    }
                    { $EngineNames -contains $_ } {
                        $raw = $Link.ParseObject($line)
                        $params = $raw['params']
                        $arguments = if ($params -is [System.Collections.Generic.Dictionary[string,object]]) { $params['arguments'] } else { $null }
                        Write-Result $id (Invoke-Engine ($_.Substring(4)) $arguments)
                    }
                    default { Write-Error-Response $id -32602 ("Unknown tool: " + $request.params.name) }
                } }
            }
            default {
                # Notifications (no id) need no answer, nor does an answer of the client (a dialog answered after the
                # bridge stopped waiting); unknown requests get "method not found".
                $fields = @($request.PSObject.Properties.Name)
                $isAnswer = ($method -eq '') -and (($fields -contains 'result') -or ($fields -contains 'error'))
                if ($hasId -and -not $isAnswer) { Write-Error-Response $id -32601 "Method not found: $method" }
            }
        }
    } catch {
        if ($hasId) { Write-Error-Response $id -32603 ("Internal error: " + $_.Exception.Message) }
    }
}
