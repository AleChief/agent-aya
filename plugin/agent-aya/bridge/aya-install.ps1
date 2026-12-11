# Agent aYa bridge: install, update, rollback and uninstall of the 1C extensions, dot-sourced by aya-bridge.ps1. Keep this file
# ASCII: PowerShell 5.1 reads a script without BOM in the ANSI code page. aya_install writes a job (JSON, no secret) into a folder
# of the plugin data that only this Windows user can read, checks the files of the install set against its manifest and starts the
# 1C thin client with the installer processing (aya-installer.epf, copied into the same folder) and the path of the job. No user
# name or password goes into the command line: the person signs in to 1C in its own window, reads what will be written and answers
# there. The bridge waits for the installer's state file; when the installer has written the extensions and the person has no link
# yet, the bridge opens its pairing window and puts the one-time code into pair.json of the job folder, which the installer
# deletes as soon as it reads it (the administrator is paired without typing the code). Settings: AYA_INSTALL_SET
# (the folder of the set: manifest.json, aya-installer.epf, the .cfe files; default <plugin>\install), AYA_1C_BIN (the bin folder of the
# 1C platform; default the newest installed one that fits the manifest). For checks only: AYA_INSTALL_WAIT_SECONDS (10..7200,
# default 900). The operations that write (install, update, rollback, uninstall, policy) are on; AYA_CHAT_INSTALL=off switches
# them off and the chat has status only (decision 158; an administrator's choice). $ChatInstallOn is read in aya-bridge.ps1,
# before the protected copy drops AYA_*.

$InstallSet = if ($env:AYA_INSTALL_SET) { $env:AYA_INSTALL_SET } else { Join-Path $PluginRoot 'install' }
$InstallRoot = Join-Path $DataDir 'install'
$InstallWaitSeconds = 900
$parsedInstallWait = 0
if ([int]::TryParse([string]$env:AYA_INSTALL_WAIT_SECONDS, [ref]$parsedInstallWait)) { $InstallWaitSeconds = [Math]::Max(10, [Math]::Min(7200, $parsedInstallWait)) }
$InstallNames = @('AgentAYa', 'AgentAYaWrite', 'AgentAYaLink')
$InstallOperations = @('install', 'update', 'rollback', 'uninstall', 'status', 'policy', 'open')
# The policy of Claude Code for the accountant's computer (decision 117): the folders it writes. AYA_POLICY_TEST_ROOT is for
# checks only: it stands for C:\Program Files, and the script then runs without elevation.
$PolicyRoot = if ($env:AYA_POLICY_TEST_ROOT) { $env:AYA_POLICY_TEST_ROOT } else { $env:ProgramFiles }
$PolicyTemplatePath = 'C:\Program Files\AgentAYa\marketplace'
# PowerShell by its full path in the policy and in the copy of the plugin (decision 125): a powershell.exe earlier in PATH must
# not stand in for the bridge. The template names it under C:\Windows; the system folder of this Windows replaces it.
$PolicyTemplateShell = 'C:/Windows/System32/WindowsPowerShell/v1.0/powershell.exe'
$PowerShellExe = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
# The window of auto-compaction the policy sets (decision 117, supplement 5): the template's 150000 tokens, or the value an
# administrator gives (contextWindow) within the bounds Claude Code 2.1.325 takes; it compacts at about the window minus 33000
# (min(maxOutputTokens, 20000) + 13000).
$PolicyWindowMin = 100000
$PolicyWindowMax = 1000000
$PolicyWindowDefault = 150000
$PolicyCompactOffset = 33000

function Install-Sha256([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($Path)
    try { return (-join ($sha.ComputeHash($stream) | ForEach-Object { $_.ToString('x2') })) }
    finally { $stream.Dispose(); $sha.Dispose() }
}

# The manifest of the set with every file checked against its SHA-256: @{ manifest } or @{ error }.
function Install-Manifest([bool]$InstallerOnly = $false) {
    $path = Join-Path $script:InstallSet 'manifest.json'
    # What to do is said with it: the set is not in the plugin until it ships with it.
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return @{ error = ('No install set: ' + $path + ' is missing, so nothing was started. Tell the person: the install set (manifest.json, aya-installer.epf and the .cfe files) comes with the plugin of Agent aYa: update or reinstall the plugin, or put the files of the set in ' + $script:InstallSet + ', and ask again. An administrator can also do it by hand in 1C (' + [string]$script:Texts.install.readme + '): install or update - ' + [string]$script:Texts.install.readmeWay2 + ' (it needs the .cfe files of the set); removal - ' + [string]$script:Texts.install.readmeRemove + ', ' + [string]$script:Texts.install.manualRemove + '.') } }
    try { $manifest = [System.IO.File]::ReadAllText($path, $script:Utf8NoBom) | ConvertFrom-Json }
    catch { return @{ error = 'The manifest of the install set is not valid JSON: ' + $path } }
    if ($null -eq $manifest.installer -or @($manifest.extensions).Count -eq 0) { return @{ error = 'The manifest of the install set names no installer or no extensions.' } }
    $entries = if ($InstallerOnly) { @($manifest.installer) } else { @($manifest.installer) + @($manifest.extensions) }
    foreach ($entry in $entries) {
        $name = [string]$entry.file
        if ($name -notmatch '^[A-Za-z0-9_.-]+$') { return @{ error = 'The manifest names a file outside the set: ' + $name } }
        $full = Join-Path $script:InstallSet $name
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { return @{ error = 'A file of the set is missing: ' + $name } }
        if ((Install-Sha256 $full) -ne ([string]$entry.sha256).ToLowerInvariant()) {
            return @{ error = 'The checksum of ' + $name + ' does not match the manifest of the set: the file was changed after the release. Nothing was started.' }
        }
    }
    foreach ($extension in @($manifest.extensions)) {
        if ($script:InstallNames -notcontains [string]$extension.name) { return @{ error = 'The manifest names an extension that is not Agent aYa: ' + $extension.name } }
    }
    return @{ manifest = $manifest }
}

# The bases of the 1C start list of this Windows user (name, connect, version).
function Install-StartList {
    $list = @()
    $path = Join-Path $env:APPDATA '1C\1CEStart\ibases.v8i'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $list }
    $current = $null
    foreach ($line in [System.IO.File]::ReadAllLines($path)) {
        if ($line -match '^\[(.+)\]\s*$') { $current = [pscustomobject]@{ name = $Matches[1]; connect = ''; version = '' }; $list += $current }
        elseif ($null -ne $current -and $line -match '^Connect=(.*)$') { $current.connect = $Matches[1].Trim() }
        elseif ($null -ne $current -and $line -match '^Version=(.*)$') { $current.version = $Matches[1].Trim() }
    }
    return @($list | Where-Object { $_.connect })
}

# A connection string of 1C as a target: @{ kind = file|server; path | server, ref; key } or @{ error }.
function Install-Parse([string]$Connect) {
    if ($Connect -match '(?i)\bFile\s*=\s*"([^"]+)"') {
        $path = $Matches[1].TrimEnd('\')
        return @{ kind = 'file'; path = $path; key = 'file:' + $path.ToLowerInvariant() }
    }
    if ($Connect -match '(?i)\bSrvr\s*=\s*"([^"]+)"') {
        $server = $Matches[1]
        if ($Connect -match '(?i)\bRef\s*=\s*"([^"]+)"') { return @{ kind = 'server'; server = $server; ref = $Matches[1]; key = 'server:' + ($server + '\' + $Matches[1]).ToLowerInvariant() } }
    }
    return @{ error = 'Only a file base or a base of a 1C server cluster can be installed into (not a web publication).' }
}

# The base the person named: a name of the start list, the folder of a file base or server\base; without a name the one
# base this bridge is linked to. @{ kind; path | server, ref; key; title; version } or @{ error }.
function Install-Target([string]$Base) {
    $Base = ([string]$Base).Trim()
    $title = $Base
    $version = ''
    if ($Base -eq '') {
        $known = @($script:Link.Infobases())
        if ($known.Count -ne 1) { return @{ error = 'Name the 1C base: its name in the 1C start list, the folder of a file base or server\base. This bridge is linked to ' + $known.Count + ' bases.' } }
        $connect = [string]$known[0]
        $title = $connect
    } else {
        if ($Base.Contains('"')) { return @{ error = 'A base name with quotes is refused.' } }
        $entries = @(Install-StartList)
        $exact = @($entries | Where-Object { $_.name -ceq $Base })
        if ($exact.Count -gt 1) { return @{ error = 'Several bases of the 1C start list are named "' + $Base + '": name the folder of a file base (C:\...) or server\base.' } }
        $entry = $exact | Select-Object -First 1
        if ($null -eq $entry -and $Base -notmatch '^([A-Za-z]:\\|\\\\[^\\])' -and $Base -notmatch '^([^\\/\s]+)\\([^\\/\s]+)$') {
            # A base as people call it (decision 198): its name in any case, the last folder of a file base or the base of a
            # server, then whole words of the name from 4 characters (a letter, digit or underscore next to them is no boundary:
            # «demo» is no part of «demo_old») - taken only when exactly one base of the list fits.
            $hits = @($entries | Where-Object { $_.name -ieq $Base })
            if ($hits.Count -eq 0) {
                $hits = @($entries | Where-Object {
                    $parsed = Install-Parse $_.connect
                    -not $parsed.error -and (($parsed.kind -eq 'file' -and (([string]$parsed.path -split '[\\/]')[-1]) -ieq $Base) -or
                        ($parsed.kind -eq 'server' -and $parsed.ref -ieq $Base)) })
            }
            if ($hits.Count -eq 0 -and $Base.Length -ge 4) {
                $words = '(?<![\p{L}\p{N}_])' + [regex]::Escape($Base) + '(?![\p{L}\p{N}_])'
                $hits = @($entries | Where-Object { [regex]::IsMatch($_.name, $words, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase) })
            }
            if ($hits.Count -gt 1) {
                # The names only for a request of 4 characters or more and at most 5 of them: the list may name other clients' bases.
                if ($Base.Length -lt 4) { return @{ error = 'Several bases of the 1C start list fit "' + $Base + '". Name the base by its whole name in the start list.' } }
                $named = (@($hits | Select-Object -First 5 | ForEach-Object { [string][char]0xAB + $_.name + [char]0xBB })) -join ', '
                if ($hits.Count -gt 5) { $named += ' and ' + ($hits.Count - 5) + ' more' }
                return @{ error = 'Several bases of the 1C start list fit "' + $Base + '": ' + $named + '. Name one of them by its whole name.' }
            }
            if ($hits.Count -eq 1) { $entry = $hits[0]; $title = $entry.name }
        }
        if ($null -ne $entry) { $connect = $entry.connect; $version = $entry.version }
        elseif ($Base -match '^([A-Za-z]:\\|\\\\[^\\])') { $connect = 'File="' + $Base + '";' }
        elseif ($Base -match '^([^\\/\s]+)\\([^\\/\s]+)$') { $connect = 'Srvr="' + $Matches[1] + '";Ref="' + $Matches[2] + '";' }
        else {
            # The other names of the list are not given: they may name the bases of other clients.
            return @{ error = 'Unknown base "' + $Base + '": name a base as the 1C start list shows it (or a part of its name, or the name of its folder), the folder of a file base (C:\...) or server\base.' }
        }
    }
    $target = Install-Parse $connect
    if ($target.error) { return $target }
    # A network folder (\\server\share, \\?\UNC\...) the 1C start list does not have is refused before it is looked at: a look at a
    # server nobody chose would send it the Windows sign-in of the user (NTLM). The bases of the list and of a link are the person's.
    if ($Base -ne '' -and $target.kind -eq 'file' -and ([string]$target.path).StartsWith('\\')) {
        $listed = @(Install-StartList | Where-Object { $parsed = Install-Parse $_.connect; -not $parsed.error -and $parsed.key -eq $target.key })
        if ($listed.Count -eq 0) {
            return @{ error = 'A file base in a network folder is taken only when the 1C start list has it: add the base to the list in 1C, then name it by its name in the list or by its folder as the list has it.' }
        }
    }
    # A base named by its folder or server\base is looked up in the start list too (a base whose properties say 8.3 was opened by
    # 8.5): the version of its entry chooses the client, as for a base named by its entry.
    if ($version -eq '') {
        foreach ($entry in @(Install-StartList)) {
            $parsed = Install-Parse $entry.connect
            if (-not $parsed.error -and $parsed.key -eq $target.key -and $entry.version) { $version = $entry.version; break }
        }
    }
    if ($target.kind -eq 'file' -and -not (Test-Path -LiteralPath (Join-Path $target.path '1Cv8.1CD') -PathType Leaf)) {
        return @{ error = 'There is no file base in ' + $target.path + ' (no 1Cv8.1CD there).' }
    }
    $target.title = $title
    # The base taken, as the installer form of 1C shows it before the «да» («База: File=...»): a base found by a part of its name is named.
    $target.connect = if ($target.kind -eq 'file') { 'File="' + $target.path + '"' } else { 'Srvr="' + $target.server + '";Ref="' + $target.ref + '"' }
    $target.version = $version
    return $target
}

# The 1C thin client: AYA_1C_BIN, or the newest installed platform not older than the manifest asks and, when the start
# list gives a version mask for the base, one that fits it. @{ exe; version } or @{ error }.
function Install-Client([string]$Required, [string]$Mask) {
    if ($env:AYA_1C_BIN) {
        $exe = Join-Path $env:AYA_1C_BIN '1cv8c.exe'
        if (Test-Path -LiteralPath $exe -PathType Leaf) { return @{ exe = $exe; version = '' } }
        return @{ error = 'AYA_1C_BIN has no 1cv8c.exe: ' + $env:AYA_1C_BIN }
    }
    $minimum = [version]((@(([string]$Required).Split('.')) + @('0', '0', '0', '0'))[0..3] -join '.')
    # Without a version of the start list the client stays on the branch the set asks (8.3 for 8.3.27): a newer branch, such as
    # 8.5, is not taken by itself - the base and the extensions are made for this one.
    if (-not $Mask) { $Mask = [string]$minimum.Major + '.' + [string]$minimum.Minor + '.' }
    $best = $null
    # AYA_1C_ROOTS_TEST (folders separated by ;) stands for the Program Files folders in the scripted checks only.
    $roots = if ($env:AYA_1C_ROOTS_TEST) { @(([string]$env:AYA_1C_ROOTS_TEST).Split(';')) } else { @($env:ProgramFiles, ${env:ProgramFiles(x86)}) }
    foreach ($root in $roots) {
        if (-not $root) { continue }
        $folder = Join-Path $root '1cv8'
        if (-not (Test-Path -LiteralPath $folder)) { continue }
        foreach ($dir in @(Get-ChildItem -LiteralPath $folder -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' })) {
            $exe = Join-Path $dir.FullName 'bin\1cv8c.exe'
            $version = [version]$dir.Name
            if (-not (Test-Path -LiteralPath $exe -PathType Leaf) -or $version -lt $minimum) { continue }
            if ($Mask -and -not $dir.Name.StartsWith($Mask)) { continue }
            if ($null -eq $best -or $version -gt $best.version) { $best = @{ exe = $exe; version = $version } }
        }
    }
    if ($null -eq $best) { return @{ error = 'No 1C thin client ' + $Required + ' or newer is installed on this computer for version ' + $Mask.TrimEnd('.') + '. Install that platform, or set the version of the base in the 1C start list.' } }
    return @{ exe = $best.exe; version = [string]$best.version }
}

# A folder only the current Windows user can open: no inherited rights, the user as owner with full control.
function New-PrivateDir([string]$Path) {
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetAccessRuleProtection($true, $false)
    $me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    $security.SetOwner($me)
    $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($me, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
    if (Test-Path -LiteralPath $Path) { [System.IO.Directory]::SetAccessControl($Path, $security) }
    else { [void][System.IO.Directory]::CreateDirectory($Path, $security) }
}

function Write-InstallJson([string]$Path, $Value) {
    $temporary = $Path + '.tmp'
    [System.IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json -Depth 12), $script:Utf8NoBom)
    Move-Item -LiteralPath $temporary -Destination $Path -Force
}

function Read-InstallJson([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    try { return ([System.IO.File]::ReadAllText($Path) | ConvertFrom-Json) } catch { return $null }
}

function Install-Journal {
    $path = Join-Path $script:InstallRoot 'journal.jsonl'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return @() }
    return @([System.IO.File]::ReadAllLines($path, $script:Utf8NoBom) | Where-Object { $_.Trim() } | ForEach-Object { try { $_ | ConvertFrom-Json } catch { } })
}

# Whether this bridge keeps a link of the base: then the installer does not pair the administrator again.
function Install-Linked([string]$Key) {
    foreach ($known in @($script:Link.Infobases())) {
        $parsed = Install-Parse ([string]$known)
        if ($parsed.key -eq $Key) { return $true }
    }
    return $false
}

# The extensions of a rollback: the files the installer kept before an update, checked against the hashes it recorded,
# and the extensions that update added (to remove). @{ extensions; remove; of } or @{ error }.
function Install-RollbackSet([string]$Of, [string]$TargetKey) {
    # What the installer wrote counts (its receipt), not how the wait of the bridge ended (cancelled, timeout, closed).
    $entries = @(Install-Journal | Where-Object { ($_.operation -eq 'update' -or $_.operation -eq 'install') -and $_.base -eq $TargetKey } | Where-Object {
        $written = Read-InstallJson (Join-Path (Join-Path $script:InstallRoot $_.id) 'receipt.json')
        $null -ne $written -and $written.ok -eq $true
    })
    if ($Of) { $entries = @($entries | Where-Object { $_.id -eq $Of }) }
    if ($entries.Count -eq 0) { return @{ error = 'No finished update of this base to roll back' + $(if ($Of) { ' with id ' + $Of } else { '' }) + '.' } }
    $entry = $entries[$entries.Count - 1]
    $receipt = Read-InstallJson (Join-Path (Join-Path $script:InstallRoot $entry.id) 'receipt.json')
    if ($null -eq $receipt) { return @{ error = 'The receipt of ' + $entry.id + ' is missing.' } }
    $kept = @($receipt.kept)
    $extensions = @()
    foreach ($name in $script:InstallNames) {
        $item = $kept | Where-Object { $_.name -eq $name } | Select-Object -First 1
        if ($null -eq $item) { continue }
        $file = [string]$item.file
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { return @{ error = 'The kept file of ' + $name + ' is missing: ' + $file } }
        if ((Install-Sha256 $file) -ne ([string]$item.sha256).ToLowerInvariant()) { return @{ error = 'The kept file of ' + $name + ' was changed since the update: ' + $file } }
        $extensions += [ordered]@{ name = $name; file = $file; sha256 = [string]$item.sha256; safeMode = [bool]$item.safeMode; protection = [bool]$item.protection; optional = $false }
    }
    $remove = @(@($receipt.items) | Where-Object { $_.action -eq 'installed' } | ForEach-Object { [string]$_.name })
    if ($extensions.Count -eq 0) { return @{ error = 'The operation ' + $entry.id + ' kept no previous version to go back to (it installed into a base without Agent aYa): remove it with uninstall instead.' } }
    return @{ extensions = $extensions; remove = $remove; of = [string]$entry.id }
}

# The status names of the 1C start list only the bases this bridge is linked to and counts the others (decision 198, supplement):
# the list of an accountant or a franchisee may hold the bases of other clients, and the model reads the answer.
function Invoke-InstallStatus {
    $check = Install-Manifest
    $set = [ordered]@{ folder = $script:InstallSet }
    if ($check.error) { $set.error = $check.error }
    else {
        $set.version = [string]$check.manifest.version
        $set.installer = [string]$check.manifest.installer.version
        $set.extensions = @($check.manifest.extensions | ForEach-Object { [string]$_.name })
    }
    $journal = @(Install-Journal)
    $last = if ($journal.Count -gt 5) { $journal[($journal.Count - 5)..($journal.Count - 1)] } else { $journal }
    $linkedKeys = @(@($script:Link.Infobases()) | ForEach-Object { Install-Parse ([string]$_) } | Where-Object { -not $_.error } | ForEach-Object { $_.key })
    $entries = @(Install-StartList)
    $linkedNames = @($entries | Where-Object { $parsed = Install-Parse $_.connect; -not $parsed.error -and $linkedKeys -contains $parsed.key } | ForEach-Object { $_.name })
    return Text-Result ([ordered]@{
        set = $set
        startList = [ordered]@{ bases = $entries.Count; linked = $linkedNames }
        linkedBases = @($script:Link.Infobases()).Count
        recent = @($last)
    })
}

# The managed settings of Claude Code for the accountant's computer (decision 117): only the MCP server of Agent aYa, no shell
# and no file writes, no bypass or auto mode, only the marketplace of Agent aYa, the plugin in a folder the user cannot change.
# Written by an elevated PowerShell: the UAC prompt of Windows is the administrator's consent, nothing is written without it;
# the elevated commands go in the command line itself (-EncodedCommand), so nothing the user can change lies between the
# consent and the run. The files: <Program Files>\AgentAYa\marketplace (the plugin and its marketplace.json) and
# <Program Files>\ClaudeCode\managed-settings.json. A managed-settings.json that is not ours is never replaced (the policy of an
# organization: its administrator adds the keys), nor is a policy in the registry, which Claude Code reads first. The removal
# weakens the protection: it is never done from the chat (a Windows administrator deletes the files, README of the repository).
function Invoke-InstallPolicy([bool]$Remove, $Window) {
    if ($Remove) {
        return Text-Result ([ordered]@{ operation = 'policy'; remove = $true; outcome = 'refused'; tellPerson = 'Removing the policy of Claude Code weakens the protection of Agent aYa, so it is not done from the chat: a Windows administrator deletes ' + (Join-Path $script:PolicyRoot 'ClaudeCode\managed-settings.json') + ' and the folder ' + (Join-Path $script:PolicyRoot 'AgentAYa') + ' by hand (' + [string]$script:Texts.install.readme + ', ' + [string]$script:Texts.install.readmePolicy + ').' }) $true
    }
    $template = Join-Path $PluginRoot 'policy\claude-managed-settings.json'
    if (-not (Test-Path -LiteralPath $template -PathType Leaf)) { return Text-Result ('No policy template: ' + $template) $true }
    $market = Join-Path $script:PolicyRoot 'AgentAYa\marketplace'
    $claudeDir = Join-Path $script:PolicyRoot 'ClaudeCode'
    $settings = Join-Path $claudeDir 'managed-settings.json'
    $mark = Join-Path $script:PolicyRoot 'AgentAYa\managed-settings.sha256'
    # Claude Code takes the first managed source that delivers a key: the registry (HKLM) before the file.
    $registry = if ($env:AYA_POLICY_TEST_ROOT) { 'HKCU:\Software\AgentAYaPolicyTest\ClaudeCode' } else { 'HKLM:\SOFTWARE\Policies\ClaudeCode' }
    if (Test-Path -LiteralPath $registry) {
        return Text-Result ([ordered]@{ operation = 'policy'; outcome = 'refused'; registry = $registry; tellPerson = 'This computer has a policy of Claude Code in the registry (' + $registry + '): Claude Code reads it before any file, so a file of Agent aYa would not act. Its administrator adds the keys of the template ' + $template + ' there himself.' }) $true
    }
    $text = [System.IO.File]::ReadAllText($template, $script:Utf8NoBom)
    # The template names the folder of the release (in JSON with doubled backslashes, in the command with forward slashes);
    # a check writes into its own folder.
    $from = $script:PolicyTemplatePath
    $text = $text.Replace($from.Replace('\', '\\'), $market.Replace('\', '\\')).Replace($from.Replace('\', '/'), $market.Replace('\', '/'))
    $shell = $script:PowerShellExe.Replace('\', '/')
    $text = $text.Replace($script:PolicyTemplateShell, $shell)
    $present = Test-Path -LiteralPath $settings -PathType Leaf
    $ours = $present -and (Test-Path -LiteralPath $mark -PathType Leaf) -and (([System.IO.File]::ReadAllText($mark)).Trim() -eq (Install-Sha256 $settings))
    if ($present -and -not $ours) {
        return Text-Result ([ordered]@{ operation = 'policy'; outcome = 'refused'; settings = $settings; tellPerson = 'This computer already has a policy of Claude Code that Agent aYa did not write (' + $settings + '): it is not replaced. Its administrator adds the keys of the template ' + $template + ' himself.' }) $true
    }
    # The window of auto-compaction: the setting and its variable (the variable comes first in Claude Code) get one value - the one
    # given, else the one our policy written before holds (an administrator's choice survives a rewrite), else the template's.
    $windowFrom = 'given'
    if ($null -eq $Window) {
        $windowFrom = 'default'
        if ($ours) {
            try {
                $kept = ([System.IO.File]::ReadAllText($settings, $script:Utf8NoBom) | ConvertFrom-Json).autoCompactWindow
                if ((($kept -is [int]) -or ($kept -is [long])) -and $kept -ge $script:PolicyWindowMin -and $kept -le $script:PolicyWindowMax) { $Window = [long]$kept; $windowFrom = 'kept' }
            } catch { }
        }
    }
    $windowSetting = '"autoCompactWindow": ' + $script:PolicyWindowDefault
    $windowVariable = '"CLAUDE_CODE_AUTO_COMPACT_WINDOW": "' + $script:PolicyWindowDefault + '"'
    if (([regex]::Matches($text, [regex]::Escape($windowSetting))).Count -ne 1 -or ([regex]::Matches($text, [regex]::Escape($windowVariable))).Count -ne 1) {
        return Text-Result ('The policy template does not set the window of auto-compaction (' + $windowSetting + ', ' + $windowVariable + ').') $true
    }
    if ($null -ne $Window) {
        $text = $text.Replace($windowSetting, '"autoCompactWindow": ' + $Window).Replace($windowVariable, '"CLAUDE_CODE_AUTO_COMPACT_WINDOW": "' + $Window + '"')
    }
    try { [void]($text | ConvertFrom-Json) } catch { return Text-Result 'The policy template is not valid JSON.' $true }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $hash = -join ($sha.ComputeHash($script:Utf8NoBom.GetBytes($text)) | ForEach-Object { $_.ToString('x2') })
    $sha.Dispose()
    # The bridge that runs from the protected copy cannot copy itself over it: that copy is changed by hand (README of the repository).
    $rootFull = [System.IO.Path]::GetFullPath($PluginRoot).TrimEnd('\') + '\'
    if ($rootFull.StartsWith(([System.IO.Path]::GetFullPath($market).TrimEnd('\') + '\'), [System.StringComparison]::OrdinalIgnoreCase)) {
        return Text-Result ([ordered]@{ operation = 'policy'; outcome = 'refused'; plugin = $PluginRoot; tellPerson = 'The policy is already written and Agent aYa runs from its protected copy (' + $PluginRoot + '): it is not rewritten from that copy. A new version is put there by a Windows administrator (' + [string]$script:Texts.install.readme + ', ' + [string]$script:Texts.install.readmePolicy + ').' }) $true
    }
    $marketJson = [ordered]@{ name = 'aya-plugins'; description = 'Agent aYa, installed for this computer'; owner = [ordered]@{ name = 'AleChief' }; plugins = @([ordered]@{ name = 'agent-aya'; source = './plugin/agent-aya'; description = 'Agent aYa' }) } | ConvertTo-Json -Depth 5 -Compress
    # Every value goes into the elevated script as base64 of its UTF-8, decoded there: no quote of any kind in a path or a
    # template (PowerShell takes U+2018-U+201B for quotes as well) can end a literal and run as code of the administrator.
    $q = { param([string]$s) '([System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String(''' + [Convert]::ToBase64String($script:Utf8NoBom.GetBytes($s)) + ''')))' }
    # What the person consented to is the plugin folder as it is now: the elevated step copies it and checks the copy file by file
    # against this list, so that a change of the folder between the consent and the copy is not taken into Program Files.
    $pluginFull = [System.IO.Path]::GetFullPath($PluginRoot).TrimEnd('\')
    $listed = [string[]]@(Get-ChildItem -LiteralPath $pluginFull -Recurse -File -Force | Where-Object { $_.FullName.Substring($pluginFull.Length + 1) -notmatch '^evals(-outdated)?\\' } | ForEach-Object { $_.FullName.Substring($pluginFull.Length + 1) + '|' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash })
    [System.Array]::Sort($listed, [System.StringComparer]::Ordinal)
    # Its hash only goes into the elevated script: the command line of Start-Process holds at most 32767 characters.
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $manifest = -join ($sha.ComputeHash($script:Utf8NoBom.GetBytes($listed -join "`n")) | ForEach-Object { $_.ToString('x2') })
    $sha.Dispose()
    $utf8 = 'New-Object System.Text.UTF8Encoding($false)'
    # The new copy is made beside the old one and takes its place only when it is complete.
    $staged = $market + '.new'
    $lines = @('$ErrorActionPreference = ''Stop''', 'try {')
    $lines += '  if (Test-Path -LiteralPath ' + (& $q $staged) + ') { Remove-Item -LiteralPath ' + (& $q $staged) + ' -Recurse -Force }'
    $lines += '  [void][System.IO.Directory]::CreateDirectory(' + (& $q (Join-Path $staged '.claude-plugin')) + ')'
    $lines += '  [void][System.IO.Directory]::CreateDirectory(' + (& $q (Join-Path $staged 'plugin')) + ')'
    $lines += '  [System.IO.File]::WriteAllText(' + (& $q (Join-Path $staged '.claude-plugin\marketplace.json')) + ', ' + (& $q $marketJson) + ', (' + $utf8 + '))'
    $lines += '  Copy-Item -LiteralPath ' + (& $q $PluginRoot) + ' -Destination ' + (& $q (Join-Path $staged 'plugin\agent-aya')) + ' -Recurse'
    $lines += '  foreach ($n in ''evals'', ''evals-outdated'') { $p = Join-Path ' + (& $q (Join-Path $staged 'plugin\agent-aya')) + ' $n; if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force } }'
    $lines += '  $r = ' + (& $q (Join-Path $staged 'plugin\agent-aya')) + '; $h = [string[]]@(Get-ChildItem -LiteralPath $r -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($r.Length + 1) + ''|'' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }); [System.Array]::Sort($h, [System.StringComparer]::Ordinal); $s = [System.Security.Cryptography.SHA256]::Create(); $d = -join ($s.ComputeHash((New-Object System.Text.UTF8Encoding($false)).GetBytes($h -join "`n")) | ForEach-Object { $_.ToString(''x2'') }); if ($d -ne ' + (& $q $manifest) + ') { throw ''the plugin folder changed after the consent'' }'
    # The copy starts the bridge by the full path the policy allows (the command must match it exactly).
    $lines += '  $m = Join-Path ' + (& $q (Join-Path $staged 'plugin\agent-aya')) + ' ''.mcp.json''; $j = [System.IO.File]::ReadAllText($m); if (-not $j.Contains(''"command": "powershell.exe"'')) { throw ''.mcp.json'' }; [System.IO.File]::WriteAllText($m, $j.Replace(''"command": "powershell.exe"'', ' + (& $q ('"command": "' + $shell + '"')) + '), (' + $utf8 + '))'
    $lines += '  if (Test-Path -LiteralPath ' + (& $q $market) + ') { Remove-Item -LiteralPath ' + (& $q $market) + ' -Recurse -Force }'
    $lines += '  Move-Item -LiteralPath ' + (& $q $staged) + ' -Destination ' + (& $q $market)
    $lines += '  [void][System.IO.Directory]::CreateDirectory(' + (& $q $claudeDir) + ')'
    $lines += '  [System.IO.File]::WriteAllText(' + (& $q $mark) + ', ' + (& $q $hash) + ')'
    $lines += '  [System.IO.File]::WriteAllText(' + (& $q $settings) + ', ' + (& $q $text) + ', (' + $utf8 + '))'
    # A failed step leaves no half-made copy beside the folder of the plugin.
    $lines += '} catch { if (Test-Path -LiteralPath ' + (& $q $staged) + ') { Remove-Item -LiteralPath ' + (& $q $staged) + ' -Recurse -Force -ErrorAction SilentlyContinue }; exit 1 }'
    $lines += 'exit 0'
    $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes(($lines -join "`n")))
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand ' + $encoded
    # A command line of Windows holds 32767 characters with the path of the program: past it Start-Process fails, and that is not
    # the administrator's decline (decision 175).
    if (($script:PowerShellExe.Length + 3 + $arguments.Length) -gt 32000) {
        return Text-Result ([ordered]@{ operation = 'policy'; outcome = 'failed'; tellPerson = 'The step for the administrator is too long for a command line of Windows (' + $arguments.Length + ' characters): nothing was written, no UAC prompt was shown. The policy template is larger than this version of Agent aYa expects - report it to the developer.' }) $true
    }
    try {
        if ($env:AYA_POLICY_TEST_ROOT) { $process = Start-Process -FilePath $script:PowerShellExe -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden }
        else { $process = Start-Process -FilePath $script:PowerShellExe -ArgumentList $arguments -Verb RunAs -Wait -PassThru -WindowStyle Hidden }
    } catch {
        return Text-Result ([ordered]@{ operation = 'policy'; outcome = 'declined'; tellPerson = 'Windows did not get the consent of an administrator (the UAC prompt was declined or there is none): nothing was written.' })
    }
    # The elevated process may run as another Windows user (the administrator's credentials in the UAC prompt): the outcome is
    # its exit code and the files themselves, which this user reads.
    $written = (Test-Path -LiteralPath $settings -PathType Leaf) -and ((Install-Sha256 $settings) -eq $hash) -and (Test-Path -LiteralPath (Join-Path $market 'plugin\agent-aya\bridge\aya-bridge.ps1') -PathType Leaf)
    if (-not $written -or $process.ExitCode -ne 0) { return Text-Result ([ordered]@{ operation = 'policy'; outcome = 'failed'; exitCode = $process.ExitCode; tellPerson = 'The policy was not written completely (the elevated step ended with code ' + $process.ExitCode + '): check ' + $settings + ' and ' + $market + '.' }) $true }
    $answer = [ordered]@{ operation = 'policy'; outcome = 'done'; settings = $settings; plugin = (Join-Path $market 'plugin\agent-aya'); contextWindow = $(if ($null -ne $Window) { $Window } else { $script:PolicyWindowDefault }); contextWindowFrom = $windowFrom }
    $answer.tellPerson = 'The policy is written. It acts on Claude Code on this computer - the terminal, the IDE extensions, the Code tab of Claude Desktop and Cowork - and NOT on the plain chat of Claude Desktop: there only the checks of Agent aYa in 1C hold. In Claude Code only the Agent aYa server and plugin remain, without the shell and without reading, searching or writing files; it takes effect after Claude is restarted, and /status in Claude Code then shows "Enterprise managed settings (file)" among the setting sources - if it does not, a policy of the organization on claude.ai acts instead. Only a Windows administrator changes or removes it.'
    $answer.tellPerson += ' The auto-compact window of Claude Code is ' + $answer.contextWindow + ' tokens' + $(if ($windowFrom -eq 'kept') { ' (kept from the policy written before)' } else { '' }) + ': it compacts the conversation at about ' + ($answer.contextWindow - $script:PolicyCompactOffset) + ' tokens; an administrator chooses the window when the policy is written.'
    # A server-managed policy of claude.ai (Team, Enterprise) wins over the file without a word: its cached copy says it is there.
    $configDir = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $env:USERPROFILE '.claude' }
    if (Test-Path -LiteralPath (Join-Path $configDir 'remote-settings.json')) { $answer.warning = 'A policy of the organization on claude.ai is cached on this computer: it is read before the file, so the file may not act. Check /status.' }
    return Text-Result $answer
}

# The 1C clients of this computer that run the base (decision 199): 1cv8c.exe, or 1cv8.exe in ENTERPRISE mode (a Designer or the
# agent of EDT is not a session of the link), whose command line names its folder or server\base, or its name of the start list
# (/IBName, as the 1C launcher starts a base). The ids of their processes.
function Install-RunningClients($Target) {
    $names = @(Install-StartList | Where-Object { $parsed = Install-Parse $_.connect; -not $parsed.error -and $parsed.key -eq $Target.key } | ForEach-Object { $_.name })
    $end = '(?=["\s;\\]|$)'
    $pattern = if ($Target.kind -eq 'file') { '(?i)(/F\s*"*|File\s*=\s*"*)' + [regex]::Escape($Target.path) + $end }
        else { '(?i)(/S\s*"*' + [regex]::Escape($Target.server + '\' + $Target.ref) + $end + '|Srvr\s*=\s*"*' + [regex]::Escape($Target.server) + '"*\s*;\s*Ref\s*=\s*"*' + [regex]::Escape($Target.ref) + $end + ')' }
    $found = @()
    foreach ($process in @(Get-CimInstance Win32_Process -Filter "Name='1cv8c.exe' OR Name='1cv8.exe'" -ErrorAction SilentlyContinue)) {
        $line = [string]$process.CommandLine
        if (-not $line -or ($process.Name -ieq '1cv8.exe' -and $line -notmatch '(?i)\bENTERPRISE\b')) { continue }
        $hit = $line -match $pattern
        foreach ($name in $names) { if (-not $hit -and $line -match ('(?i)/IBName\s*"' + [regex]::Escape($name) + '"')) { $hit = $true } }
        if ($hit) { $found += [int]$process.ProcessId }
    }
    return $found
}

# The base of a link as a target of open: its connection as the link keeps it, the version of its entry in the start list.
function Open-LinkedTarget([string]$Connect) {
    $target = Install-Parse $Connect
    if ($target.error) { return $target }
    if ($target.kind -eq 'file' -and -not (Test-Path -LiteralPath (Join-Path $target.path '1Cv8.1CD') -PathType Leaf)) {
        return @{ error = 'There is no file base in ' + $target.path + ' (no 1Cv8.1CD there).' }
    }
    $target.version = ''
    foreach ($entry in @(Install-StartList)) {
        $parsed = Install-Parse $entry.connect
        if (-not $parsed.error -and $parsed.key -eq $target.key -and $entry.version) { $target.version = $entry.version; break }
    }
    $target.connect = if ($target.kind -eq 'file') { 'File="' + $target.path + '"' } else { 'Srvr="' + $target.server + '";Ref="' + $target.ref + '"' }
    return $target
}

# aya_install open (decision 199): the 1C client of a base linked to Agent aYa whose 1C is not on the link - by the person's word
# in the chat or the button of the pane that opens 1C. Only the client with the base (/F or /S), no user, no password, no
# processing, no /C: the person signs in in the window of 1C, and the link of that session comes back by itself. Not from a pass
# with the model (aya_install is in Never of AyaPass.cs).
function Invoke-InstallOpen([string]$Base, $Arguments) {
    $started = [DateTime]::UtcNow
    $plain = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    if ($Arguments -is [System.Collections.Generic.Dictionary[string,object]]) { foreach ($key in @($Arguments.Keys)) { $plain[$key] = $Arguments[$key] } }
    $context = Call-Context $plain
    [void]$plain.Remove('operation')
    $answer = [ordered]@{ operation = 'open'; outcome = 'refused' }
    $outcome = 'refused'
    try {
        $known = @($script:Link.Infobases())
        if ($known.Count -eq 0) {
            $answer.tellPerson = 'No 1C base is linked to Agent aYa on this computer, so there is nothing to open: install Agent aYa into the base or pair it first. Nothing was started.'
            return Text-Result $answer $true
        }
        # The base of a link is taken as the link names it (decision 199; a Ref with a space is no server\base of Install-Target):
        # without a name the base this session works with; a name equal to the folder or server\base of a link - that link.
        # Otherwise Install-Target: the one linked base without a name, or a name of the start list.
        $linked = $null
        $said = $Base.Trim().TrimEnd('\')
        if ($said -eq '' -and $null -ne $script:BoundLink) {
            $bound = $script:Link.DescribeLink($script:BoundLink)
            if ($null -ne $bound) { $linked = [string]$bound[0] }
        } elseif ($said -ne '') {
            foreach ($one in $known) {
                $parsed = Install-Parse ([string]$one)
                if (-not $parsed.error -and (($parsed.kind -eq 'file' -and $parsed.path -ieq $said) -or ($parsed.kind -eq 'server' -and ($parsed.server + '\' + $parsed.ref) -ieq $said))) { $linked = [string]$one; break }
            }
        }
        $target = if ($null -ne $linked) { Open-LinkedTarget $linked } else { Install-Target $Base }
        if ($target.error) { $answer.tellPerson = $target.error + ' Nothing was started.'; return Text-Result $answer $true }
        # The base as the person knows it: its name in the 1C start list, else the folder of a file base or the base of a server.
        $listed = @(Install-StartList | Where-Object { $parsed = Install-Parse $_.connect; -not $parsed.error -and $parsed.key -eq $target.key } | Select-Object -First 1)
        $name = if ($listed.Count -gt 0) { [string]$listed[0].name } else { Base-Name $target.connect }
        $answer.base = $name
        $links = @($script:Link.LinkIds() | Where-Object { $described = $script:Link.DescribeLink($_); $null -ne $described -and (Install-Parse ([string]$described[0])).key -eq $target.key })
        if ($links.Count -eq 0) {
            $answer.tellPerson = 'Agent aYa is not linked to the base "' + $name + '": this call opens only a base linked to it. The person opens other bases in 1C as usual. Nothing was started.'
            return Text-Result $answer $true
        }
        # The name of the user of the link goes to the model as its label; the plugin draws the name for the person.
        $user = $script:Masker.MaskUser([string]($script:Link.DescribeLink([string]$links[$links.Count - 1]))[1])
        if ($user) { $answer.user = $user }
        if (@($links | Where-Object { $script:Link.LinkAlive([string]$_) }).Count -gt 0) {
            $outcome = 'connected'
            $answer.outcome = $outcome
            $answer.tellPerson = '1C of the base "' + $name + '" is on the link already: nothing was started.'
            return Text-Result $answer
        }
        $running = @(Install-RunningClients $target)
        if ($running.Count -gt 0) {
            $outcome = 'running'
            $answer.outcome = $outcome
            $answer.tellPerson = '1C of the base "' + $name + '" is already open or starting on this computer: a second client is not started (it would take one more place of the 1C licence). Sign in in its window' + $(if ($user) { ' as ' + $user } else { '' }) + ' and wait up to a minute: the link comes back by itself. If 1C is open under another user, the link stays offline until that user signs in.'
            return Text-Result $answer $true
        }
        $required = '8.3'
        try {
            $manifest = [System.IO.File]::ReadAllText((Join-Path $script:InstallSet 'manifest.json'), $script:Utf8NoBom) | ConvertFrom-Json
            if ($manifest.requires.platform) { $required = [string]$manifest.requires.platform }
        } catch { }
        $client = Install-Client $required $target.version
        if ($client.error) { $answer.tellPerson = $client.error + ' Nothing was started.'; return Text-Result $answer $true }
        $where = if ($target.kind -eq 'file') { '/F "' + $target.path + '"' } else { '/S "' + $target.server + '\' + $target.ref + '"' }
        try { $process = Start-Process -FilePath $client.exe -ArgumentList ('ENTERPRISE ' + $where) -PassThru }
        catch {
            $outcome = 'failed'
            $answer.outcome = $outcome
            $answer.tellPerson = '1C did not start: ' + $_.Exception.Message
            return Text-Result $answer $true
        }
        $outcome = 'started'
        $answer.outcome = $outcome
        $answer.client = [string]$client.version
        $answer.process = $process.Id
        $answer.tellPerson = '1C is opening for the base "' + $name + '": sign in in the window of 1C' + $(if ($user) { ' as ' + $user + ' (the user of the link)' } else { '' }) + ' - the password is typed only there, never in the chat. The link comes back by itself within about a minute after the sign-in; then check it with aya_ping.'
        return Text-Result $answer
    } finally {
        $script:Journal.Write('open', $plain, ($outcome -eq 'started' -or $outcome -eq 'connected'), $outcome, [long]([DateTime]::UtcNow - $started).TotalMilliseconds, $context)
    }
}

function Invoke-Install($Arguments, $CallId) {
    $operation = 'install'
    $base = ''
    $of = ''
    $removePolicy = $false
    $silent = $false
    if ($Arguments -is [System.Collections.Generic.Dictionary[string,object]]) {
        if ($Arguments.ContainsKey('operation')) { $operation = [string]$Arguments['operation'] }
        if ($Arguments.ContainsKey('base')) { $base = [string]$Arguments['base'] }
        if ($Arguments.ContainsKey('receipt')) { $of = [string]$Arguments['receipt'] }
        if ($Arguments.ContainsKey('remove')) { $removePolicy = $Arguments['remove'] -eq $true }
        # Silent: the person asked in words in the chat to do it without questions; 1C then asks nothing and installs as into a
        # working base - the write extension and the copy mark go only by a person's answer in 1C (decision 161). Only a boolean:
        # in PowerShell 'true' -eq $true and 1 -eq $true are true, and the guard of the plugin reads true alone.
        if ($Arguments.ContainsKey('silent')) {
            if (-not ($Arguments['silent'] -is [bool])) { return Text-Result 'silent is true or false. Nothing was started.' $true }
            $silent = [bool]$Arguments['silent']
        }
    }
    if ($silent -and $script:InjectionsSeen -and $script:InjectionsSeen.Count -gt 0) {
        return Text-Result ([ordered]@{ operation = $operation; outcome = 'refused'; tellPerson = 'Text that looks like a command to an AI was found in the data of 1C in this session, so nothing is done without questions: call again without silent, and 1C will ask the person.' }) $true
    }
    if ($script:InstallOperations -notcontains $operation) { return Text-Result ('Unknown operation "' + $operation + '": use install, update, rollback, uninstall, status, policy or open.') $true }
    # The window of auto-compaction (policy only): a whole number of tokens within the bounds of Claude Code, else nothing starts.
    $window = $null
    if ($Arguments -is [System.Collections.Generic.Dictionary[string,object]] -and $Arguments.ContainsKey('contextWindow')) {
        $given = $Arguments['contextWindow']
        $whole = ($given -is [int]) -or ($given -is [long])
        if ($operation -ne 'policy' -or -not $whole -or [long]$given -lt $script:PolicyWindowMin -or [long]$given -gt $script:PolicyWindowMax) {
            return Text-Result ([ordered]@{ operation = $operation; outcome = 'refused'; tellPerson = ('contextWindow is for the operation policy only and is a whole number of tokens from ' + $script:PolicyWindowMin + ' to ' + $script:PolicyWindowMax + ' (the bounds of Claude Code; it compacts at about the window minus ' + $script:PolicyCompactOffset + '); without it the policy keeps the window it wrote before, else ' + $script:PolicyWindowDefault + '. Nothing was started.') }) $true
        }
        $window = [long]$given
    }
    if ($operation -eq 'status') { return Invoke-InstallStatus }
    # open writes nothing (decision 199): it stays with status when the operations that write are switched off.
    if ($operation -eq 'open') { return Invoke-InstallOpen $base $Arguments }
    if (-not $script:ChatInstallOn) {
        # The manual way of each operation: way 2 of the README covers install and update only.
        $byHand = switch ($operation) {
            'uninstall' { 'An administrator removes Agent aYa by hand: the three extensions deleted in ' + [string]$script:Texts.install.manual + ' (' + [string]$script:Texts.install.readme + ', ' + [string]$script:Texts.install.readmeRemove + ').' }
            'rollback' { 'An administrator rolls an update back by hand in 1C: ' + [string]$script:Texts.install.manual + ', ' + [string]$script:Texts.install.manualRollback + ' with the earlier .cfe file that update kept in install\<its code>\before\ of the data of the plugin.' }
            'policy' { 'An administrator writes the policy of Claude Code by hand from policy\claude-managed-settings.json of the plugin (' + [string]$script:Texts.install.readme + ', ' + [string]$script:Texts.install.readmePolicy + ').' }
            default { 'An administrator installs or updates Agent aYa by hand in 1C: ' + [string]$script:Texts.install.manual + ', with the .cfe files of the set - ' + [string]$script:Texts.install.readme + ', ' + [string]$script:Texts.install.readmeWay2 + '.' }
        }
        return Text-Result ([ordered]@{ operation = $operation; outcome = 'off'; tellPerson = ('Installing from the chat is switched off on this computer by a setting: nothing was started. ' + $byHand + ' The status of the base can be asked here.') }) $true
    }
    if ($operation -eq 'policy') { return Invoke-InstallPolicy $removePolicy $window }
    $target = Install-Target $base
    if ($target.error) { return Text-Result $target.error $true }
    # An uninstall or a rollback writes no .cfe of the set: only the installer is checked for them.
    $check = Install-Manifest ($operation -eq 'uninstall' -or $operation -eq 'rollback')
    if ($check.error) { return Text-Result $check.error $true }
    $manifest = $check.manifest
    $client = Install-Client ([string]$manifest.requires.platform) $target.version
    if ($client.error) { return Text-Result $client.error $true }

    $extensions = @()
    $remove = @()
    $rollbackOf = $null
    if ($operation -eq 'rollback') {
        $rollback = Install-RollbackSet $of $target.key
        if ($rollback.error) { return Text-Result $rollback.error $true }
        $extensions = $rollback.extensions
        $remove = $rollback.remove
        $rollbackOf = $rollback.of
    } elseif ($operation -ne 'uninstall') {
        foreach ($name in $script:InstallNames) {
            $item = @($manifest.extensions) | Where-Object { $_.name -eq $name } | Select-Object -First 1
            if ($null -eq $item) { continue }
            $extensions += [ordered]@{ name = $name; file = (Join-Path $script:InstallSet ([string]$item.file)); sha256 = ([string]$item.sha256).ToLowerInvariant(); safeMode = [bool]$item.safeMode; protection = [bool]$item.protection; optional = [bool]$item.optional }
        }
    }

    New-PrivateDir $script:InstallRoot
    $id = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + ([guid]::NewGuid().ToString('N').Substring(0, 6))
    $dir = Join-Path $script:InstallRoot $id
    New-PrivateDir $dir
    foreach ($sub in 'before', 'export') { [void][System.IO.Directory]::CreateDirectory((Join-Path $dir $sub)) }
    # The installer runs from the private folder, checked once more after the copy.
    $epf = Join-Path $dir 'aya-installer.epf'
    Copy-Item -LiteralPath (Join-Path $script:InstallSet ([string]$manifest.installer.file)) -Destination $epf
    if ((Install-Sha256 $epf) -ne ([string]$manifest.installer.sha256).ToLowerInvariant()) {
        Remove-Item -LiteralPath $dir -Recurse -Force
        return Text-Result 'The installer changed while it was copied. Nothing was started.' $true
    }
    $job = [ordered]@{
        id = $id
        operation = $operation
        dir = $dir
        pairing = ($operation -ne 'uninstall' -and -not (Install-Linked $target.key))
        bridge = $script:BridgeVersion
        requires = [ordered]@{ platform = [string]$manifest.requires.platform; configurations = @($manifest.requires.configurations) }
        extensions = @($extensions)
        remove = @($remove)
        silent = $silent
    }
    $jobPath = Join-Path $dir 'job.json'
    Write-InstallJson $jobPath $job
    $where = if ($target.kind -eq 'file') { '/F "' + $target.path + '"' } else { '/S "' + $target.server + '\' + $target.ref + '"' }
    # The language and the locale of the session are Russian (/Lru /VLru), as the installer and BP are written: the session of a
    # client started by a script on a Windows of another language would show its dates and numbers in that language.
    # The client runs no scheduled jobs (/AllowExecuteScheduledJobs -Off, as BSP starts its update; decision 158): a client of a
    # file base runs them itself, and such a job holds the base when the platform writes an extension with data.
    $line = 'ENTERPRISE ' + $where + ' /Lru /VLru /AllowExecuteScheduledJobs -Off /Execute "' + $epf + '" /C "aya-job=' + $jobPath + '"'
    try { $process = Start-Process -FilePath $client.exe -ArgumentList $line -PassThru }
    catch {
        Remove-Item -LiteralPath $dir -Recurse -Force
        return Text-Result ('1C did not start: ' + $_.Exception.Message) $true
    }
    try { $wait = Wait-Install $job $dir $process $CallId }
    finally {
        foreach ($left in 'job.json', 'pair.json') {
            $path = Join-Path $dir $left
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
        }
    }
    $receipt = Read-InstallJson (Join-Path $dir 'receipt.json')
    $items = @()
    if ($null -ne $receipt) {
        $items = @(@($receipt.items) | Where-Object { $_.name } | ForEach-Object {
            [ordered]@{ name = [string]$_.name; shown = $(if ($script:Texts.install.names.([string]$_.name)) { [string]$script:Texts.install.names.([string]$_.name) } else { [string]$_.name }); action = [string]$_.action; before = $(if ($_.before) { [string]$_.before.version } else { $null }); after = $(if ($_.after) { [string]$_.after.version } else { $null }); safeMode = $(if ($_.after) { [bool]$_.after.safeMode } else { $null }) }
        })
    }
    $journalLine = [ordered]@{ id = $id; at = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'); operation = $operation; base = $target.key; outcome = $wait.outcome; items = $items; rollbackOf = $rollbackOf; bridge = $script:BridgeVersion; set = [string]$manifest.version }
    [System.IO.File]::AppendAllText((Join-Path $script:InstallRoot 'journal.jsonl'), (($journalLine | ConvertTo-Json -Depth 6 -Compress) + "`n"), $script:Utf8NoBom)
    # The installer removes the links of every user in 1C before the extensions: the bridge forgets them as soon as that is
    # done, also when the removal stopped later.
    if ($operation -eq 'uninstall' -and ($wait.outcome -eq 'done' -or $script:InstallUnlinked)) {
        foreach ($known in @($script:Link.Infobases())) {
            $parsed = Install-Parse ([string]$known)
            if ($parsed.key -eq $target.key) { [void]$script:Link.ForgetInfobase([string]$known) }
        }
    }
    $answer = [ordered]@{ operation = $operation; base = $target.title; connect = $target.connect; outcome = $wait.outcome; id = $id; folder = $dir; items = $items; client = [string]$client.version }
    if ($null -ne $receipt) {
        if ($receipt.pairing) { $answer.pairing = [string]$receipt.pairing }
        if ($wait.pairing) { $answer.pairing = $wait.pairing }
        if ($receipt.error) { $answer.error = [string]$receipt.error }
        if ($receipt.exported) { $answer.exported = @($receipt.exported).Count }
        if ($receipt.notes) { $answer.notes = @($receipt.notes) }
        if ($receipt.build) { $answer.build = [string]$receipt.build }
        if ($receipt.baseMode) { $answer.baseMode = [string]$receipt.baseMode }
        if ($receipt.copyMark) { $answer.copyMark = [string]$receipt.copyMark }
    }
    if ($wait.text) { $answer.reason = [string]$wait.text }
    if ($script:InstallListenerError) { $answer.listener = $script:InstallListenerError }
    $answer.tellPerson = switch ($wait.outcome) {
        'done' { if ($operation -eq 'uninstall') { 'Agent aYa is removed from the base; its data are exported to the folder named here, the history of changes stays on. 1C restarts by itself. To remove the plugin too: Claude Desktop, Plugins.' } else { 'The extensions are written; 1C restarts by itself in a few seconds and they work after it: the person restarts nothing by hand (other users who keep this base open reopen their 1C). Name the extensions to the person by shown of items, never by name. If the person chose the copy of the base in 1C, the installer marks the base a copy and switches the history of changes on after the restart (copyMark says what it did; if it could not: ' + [string]$script:Texts.console + ', ' + [string]$script:Texts.install.copy + '); after the answer of a working base Agent aYa only reads in this base.' } }
        'declined' { 'The person answered Cancel or No in 1C: nothing was written.' }
        'failed' { 'The installer stopped: reason says why; the 1C window and the receipt say what was put back and what is left.' }
        'closed' { '1C or the installer window was closed before the end: nothing was written unless items or the receipt say otherwise.' }
        'timeout' { 'No answer from the installer in time; the 1C window may still be open. Nothing more is done by this call.' }
        default { 'The wait for the installer ended: ' + $wait.outcome }
    }
    return Text-Result $answer ($wait.outcome -ne 'done' -and $wait.outcome -ne 'declined')
}

# A 1C client whose command line names this job folder (the installer's process after 1C restarted itself), or $null.
function Install-ClientOf([string]$Dir) {
    $found = @(Get-CimInstance Win32_Process -Filter "Name='1cv8c.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($Dir) })
    if ($found.Count -eq 0) { return $null }
    try { return [System.Diagnostics.Process]::GetProcessById([int]$found[0].ProcessId) } catch { return $null }
}

# Waits for the installer's state file; requests that come meanwhile are queued for the main loop, a ping is answered at
# once, the cancel of this call ends the wait. When the installer has written the extensions (stage written) the bridge
# opens its pairing window and hands the one-time code over in pair.json.
function Wait-Install($Job, [string]$Dir, $Process, $CallId) {
    $deadline = [DateTime]::UtcNow.AddSeconds($script:InstallWaitSeconds)
    $paired = $false
    $exitedAt = $null
    $restartAt = $null
    $notPaired = 'not done: the installer did not come back after the restart of 1C; the person pairs as usual (aya_pair_start)'
    $script:InstallListenerError = ''
    $script:InstallUnlinked = $false
    while ($true) {
        $state = Read-InstallJson (Join-Path $Dir 'state.json')
        $stage = if ($null -ne $state) { [string]$state.stage } else { '' }
        if ($null -ne $state -and ([string]$state.text).Contains('links removed')) { $script:InstallUnlinked = $true }
        # Written and waiting for the restart: the installer opens again in the new session to pair the administrator.
        if ($stage -eq 'restart' -and $null -eq $restartAt) { $restartAt = [DateTime]::UtcNow }
        if ($stage -eq 'restart' -and ([DateTime]::UtcNow - $restartAt).TotalSeconds -ge 600) { return @{ outcome = 'done'; pairing = $notPaired } }
        if ($stage -eq 'written' -and $Job.pairing -and -not $paired) {
            $paired = $true
            $code = $script:Link.StartPairing()
            if ($script:Link.IsListening) {
                Write-InstallJson (Join-Path $Dir 'pair.json') ([ordered]@{ address = $script:Link.Address + ':' + $script:Link.Port; code = $code })
            } else { $script:InstallListenerError = [string]$script:Link.Error }
        }
        if (@('done', 'failed', 'declined', 'closed') -contains $stage) { return @{ outcome = $stage; text = [string]$state.text } }
        if ($Process.HasExited) {
            # 1C may restart its client (BSP after an update of the base): the job goes on in the new process.
            $next = Install-ClientOf $Dir
            if ($null -ne $next) { $Process = $next; $exitedAt = $null; continue }
            if ($null -eq $exitedAt) { $exitedAt = [DateTime]::UtcNow }
            elseif ($stage -eq 'restart' -and ([DateTime]::UtcNow - $exitedAt).TotalSeconds -ge [Math]::Min(120, $script:InstallWaitSeconds / 3)) { return @{ outcome = 'done'; pairing = $notPaired } }
            elseif ($stage -ne 'restart' -and ([DateTime]::UtcNow - $exitedAt).TotalSeconds -ge 4) { return @{ outcome = 'closed' } }
        }
        if ([DateTime]::UtcNow -ge $deadline) { return @{ outcome = 'timeout' } }
        $line = Read-Line 2000
        if ($script:ReadTimedOut) { continue }
        if ($null -eq $line) { $script:InputClosed = $true; return @{ outcome = 'closed by Claude' } }
        if ($line.Trim() -eq '') { continue }
        try { $message = $line | ConvertFrom-Json } catch { Hold-Message $line $null; continue }
        $names = @($message.PSObject.Properties.Name)
        if ([string]$message.method -eq 'notifications/cancelled' -and $null -ne $CallId -and [string]$message.params.requestId -eq [string]$CallId) {
            return @{ outcome = 'cancelled'; text = 'the call was cancelled in Claude; the installer may still finish in 1C (aya_install status shows it) but the administrator is not paired by it' }
        }
        if ([string]$message.method -eq 'ping' -and ($names -contains 'id')) { Write-Result $message.id ([ordered]@{}); continue }
        Hold-Message $line $message
    }
}
