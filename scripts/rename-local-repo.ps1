[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$OldRepoPath,
    [string]$NewRepoName = 'AgentQuotaTray',
    [string]$RemoteUrl,
    [switch]$ShowDiagnostics,
    [switch]$BootstrapFromTemp
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($OldRepoPath)) {
    $OldRepoPath = Split-Path -Parent $PSScriptRoot
}
$OldRepoPath = [System.IO.Path]::GetFullPath($OldRepoPath.TrimEnd('\', '/'))
$repoParent = Split-Path -Parent $OldRepoPath
$NewRepoPath = [System.IO.Path]::GetFullPath((Join-Path $repoParent $NewRepoName))

# Self-unlock: if running from inside OldRepoPath (and not -WhatIf / not already bootstrapped),
# copy this script to TEMP and relaunch from TEMP so the shell/script handle does not lock OldRepoPath.
$currentLocation = [System.IO.Path]::GetFullPath((Get-Location).Path.TrimEnd('\', '/'))
$insideOldRepo = $currentLocation.StartsWith($OldRepoPath, [System.StringComparison]::OrdinalIgnoreCase) -or
                 $PSScriptRoot.StartsWith($OldRepoPath, [System.StringComparison]::OrdinalIgnoreCase)

if (-not $BootstrapFromTemp -and -not $WhatIfPreference -and $insideOldRepo) {
    $tempScript = Join-Path ([System.IO.Path]::GetTempPath()) ("rename-local-repo-" + [guid]::NewGuid().ToString("N") + ".ps1")
    Copy-Item -LiteralPath $PSCommandPath -Destination $tempScript -Force
    Set-Location -LiteralPath ([System.IO.Path]::GetTempPath())

    $forwardArgs = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', $tempScript,
        '-OldRepoPath', $OldRepoPath,
        '-NewRepoName', $NewRepoName,
        '-BootstrapFromTemp'
    )
    if (-not [string]::IsNullOrWhiteSpace($RemoteUrl)) {
        $forwardArgs += @('-RemoteUrl', $RemoteUrl)
    }
    if ($ShowDiagnostics) {
        $forwardArgs += '-ShowDiagnostics'
    }

    & powershell.exe @forwardArgs
    $exitCode = $LASTEXITCODE
    Remove-Item -LiteralPath $tempScript -Force -ErrorAction SilentlyContinue
    exit $exitCode
}

if ($insideOldRepo) {
    Set-Location -LiteralPath ([System.IO.Path]::GetTempPath())
}

$script:Ledger = [System.Collections.Generic.List[string]]::new()
$script:HasError = $false
$script:ErrorDetails = [System.Collections.Generic.List[string]]::new()

function Add-StepResult {
    param(
        [ValidateSet('OK', 'WHATIF', 'SKIP', 'BLAD')]
        [string]$Status,
        [string]$Step,
        [string]$Detail
    )

    $line = "[$Status] $Step - $Detail"
    $script:Ledger.Add($line)
    if ($Status -eq 'BLAD') {
        $script:HasError = $true
        $script:ErrorDetails.Add($line)
    }
    Write-Host $line
}

function Write-Utf8NoBom {
    param(
        [string]$Path,
        [string]$Content
    )

    [System.IO.File]::WriteAllText($Path, $Content, [System.Text.UTF8Encoding]::new($false))
}

function Update-TextFileWithBackup {
    param(
        [string]$Path,
        [string]$OldValue,
        [string]$NewValue,
        [string]$StepName
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        Add-StepResult -Status 'SKIP' -Step $StepName -Detail "File not found: $Path"
        return
    }

    $content = [System.IO.File]::ReadAllText($Path)
    $updated = $content.Replace($OldValue, $NewValue)
    $updated = $updated.Replace($OldValue.Replace('\', '\\'), $NewValue.Replace('\', '\\'))
    $updated = $updated.Replace($OldValue.Replace('\', '/'), $NewValue.Replace('\', '/'))

    if ($updated -eq $content) {
        Add-StepResult -Status 'SKIP' -Step $StepName -Detail "No old path references in $Path"
        return
    }

    if ($PSCmdlet.ShouldProcess($Path, "Update repository path references and create .bak backup")) {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $backupPath = "$Path.$stamp.bak"
        Copy-Item -LiteralPath $Path -Destination $backupPath -Force
        Write-Utf8NoBom -Path $Path -Content $updated
        Add-StepResult -Status 'OK' -Step $StepName -Detail "Updated $Path (backup: $backupPath)"
    }
    else {
        Add-StepResult -Status 'WHATIF' -Step $StepName -Detail "Would update $Path with .bak backup"
    }
}

# Step 1: Stop running AntigravityQuotaTray and AgentQuotaTray processes
try {
    $running = Get-Process -Name 'AntigravityQuotaTray', 'AgentQuotaTray' -ErrorAction SilentlyContinue
    if ($running) {
        if ($PSCmdlet.ShouldProcess('AntigravityQuotaTray, AgentQuotaTray', 'Stop running tray processes')) {
            $running | Stop-Process -Force
            Start-Sleep -Milliseconds 400
            Add-StepResult -Status 'OK' -Step '1. Stop Processes' -Detail "Stopped $($running.Count) running tray process(es)"
        }
        else {
            Add-StepResult -Status 'WHATIF' -Step '1. Stop Processes' -Detail "Would stop $($running.Count) running tray process(es)"
        }
    }
    else {
        Add-StepResult -Status 'SKIP' -Step '1. Stop Processes' -Detail 'No running tray processes found'
    }
}
catch {
    Add-StepResult -Status 'BLAD' -Step '1. Stop Processes' -Detail $_.Exception.Message
}

# Step 2: Rename local folder AntigravityQuotaTray -> AgentQuotaTray
$effectiveRepoPath = $NewRepoPath
try {
    $oldExists = Test-Path -LiteralPath $OldRepoPath
    $newExists = Test-Path -LiteralPath $NewRepoPath

    if ([string]::Equals($OldRepoPath, $NewRepoPath, [System.StringComparison]::OrdinalIgnoreCase)) {
        Add-StepResult -Status 'SKIP' -Step '2. Rename Folder' -Detail "Folder already named $NewRepoName"
    }
    elseif ($newExists -and -not $oldExists) {
        Add-StepResult -Status 'SKIP' -Step '2. Rename Folder' -Detail "Target folder already exists: $NewRepoPath"
    }
    elseif ($oldExists -and $newExists) {
        $effectiveRepoPath = $OldRepoPath
        Add-StepResult -Status 'BLAD' -Step '2. Rename Folder' -Detail "Both $OldRepoPath and $NewRepoPath exist. Resolve manually before renaming."
    }
    elseif ($oldExists) {
        if ($PSCmdlet.ShouldProcess($OldRepoPath, "Rename directory to $NewRepoName")) {
            try {
                Rename-Item -LiteralPath $OldRepoPath -NewName $NewRepoName -ErrorAction Stop
                Add-StepResult -Status 'OK' -Step '2. Rename Folder' -Detail "$OldRepoPath -> $NewRepoPath"
            }
            catch {
                $effectiveRepoPath = $OldRepoPath
                $lockers = Get-Process | Where-Object {
                    try {
                        $_.Path -and $_.Path.StartsWith($OldRepoPath, [System.StringComparison]::OrdinalIgnoreCase)
                    }
                    catch { $false }
                } | Select-Object -ExpandProperty ProcessName -Unique
                $lockerHint = if ($lockers) {
                    "Locking processes inside folder: $($lockers -join ', '). Close them and any open IDE/terminal tabs in $OldRepoPath."
                }
                else {
                    "Close any open IDE, terminal, File Explorer window, or background process using $OldRepoPath and re-run."
                }
                Add-StepResult -Status 'BLAD' -Step '2. Rename Folder' -Detail "$($_.Exception.Message) $lockerHint"
            }
        }
        else {
            $effectiveRepoPath = $OldRepoPath
            Add-StepResult -Status 'WHATIF' -Step '2. Rename Folder' -Detail "Would rename $OldRepoPath -> $NewRepoPath"
        }
    }
    else {
        Add-StepResult -Status 'SKIP' -Step '2. Rename Folder' -Detail "Source folder not found: $OldRepoPath"
    }
}
catch {
    Add-StepResult -Status 'BLAD' -Step '2. Rename Folder' -Detail $_.Exception.Message
}

# Step 3: Update git remote origin URL
try {
    if (Test-Path -LiteralPath (Join-Path $effectiveRepoPath '.git')) {
        $currentOrigin = (& git -C $effectiveRepoPath remote get-url origin 2>$null)
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($currentOrigin)) {
            $targetOrigin = if (-not [string]::IsNullOrWhiteSpace($RemoteUrl)) {
                $RemoteUrl
            }
            else {
                $currentOrigin.Trim() -replace 'AntigravityQuotaTray(\.git)?$', "$NewRepoName.git"
            }

            if ($targetOrigin -eq $currentOrigin.Trim()) {
                Add-StepResult -Status 'SKIP' -Step '3. Git Remote' -Detail "origin already points to $targetOrigin"
            }
            elseif ($PSCmdlet.ShouldProcess($effectiveRepoPath, "Set git remote origin to $targetOrigin")) {
                & git -C $effectiveRepoPath remote set-url origin $targetOrigin
                if ($LASTEXITCODE -ne 0) {
                    throw "git remote set-url origin failed with exit code $LASTEXITCODE"
                }
                $verified = (& git -C $effectiveRepoPath remote -v) -join ' | '
                Add-StepResult -Status 'OK' -Step '3. Git Remote' -Detail "Updated origin -> $targetOrigin ($verified)"
            }
            else {
                Add-StepResult -Status 'WHATIF' -Step '3. Git Remote' -Detail "Would update origin: $($currentOrigin.Trim()) -> $targetOrigin"
            }
        }
        else {
            Add-StepResult -Status 'SKIP' -Step '3. Git Remote' -Detail 'No origin remote configured'
        }
    }
    else {
        Add-StepResult -Status 'SKIP' -Step '3. Git Remote' -Detail "No .git directory at $effectiveRepoPath"
    }
}
catch {
    Add-StepResult -Status 'BLAD' -Step '3. Git Remote' -Detail $_.Exception.Message
}

# Step 4: Update OpenAI Codex config and worktree pointers
try {
    $codexHome = if (-not [string]::IsNullOrWhiteSpace($env:CODEX_HOME)) {
        $env:CODEX_HOME
    }
    else {
        Join-Path $env:USERPROFILE '.codex'
    }

    if (Test-Path -LiteralPath $codexHome) {
        Update-TextFileWithBackup -Path (Join-Path $codexHome 'config.toml') -OldValue $OldRepoPath -NewValue $NewRepoPath -StepName '4a. Codex config.toml'
        Update-TextFileWithBackup -Path (Join-Path $codexHome '.codex-global-state.json') -OldValue $OldRepoPath -NewValue $NewRepoPath -StepName '4b. Codex global state'

        $worktreesDir = Join-Path $codexHome 'worktrees'
        if (Test-Path -LiteralPath $worktreesDir) {
            $gitPointers = Get-ChildItem -LiteralPath $worktreesDir -Filter '.git' -File -Recurse -Depth 3 -ErrorAction SilentlyContinue
            $updatedPointers = 0
            foreach ($pointer in $gitPointers) {
                $text = [System.IO.File]::ReadAllText($pointer.FullName)
                if ($text.Contains($OldRepoPath)) {
                    $newText = $text.Replace($OldRepoPath, $NewRepoPath)
                    if ($PSCmdlet.ShouldProcess($pointer.FullName, 'Update worktree .git pointer')) {
                        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
                        Copy-Item -LiteralPath $pointer.FullName -Destination "$($pointer.FullName).$stamp.bak" -Force
                        Write-Utf8NoBom -Path $pointer.FullName -Content $newText
                    }
                    $updatedPointers++
                }
            }

            if ($updatedPointers -gt 0) {
                $status = if ($WhatIfPreference) { 'WHATIF' } else { 'OK' }
                Add-StepResult -Status $status -Step '4c. Codex Worktrees' -Detail "Worktree .git pointers processed: $updatedPointers"
            }
            else {
                Add-StepResult -Status 'SKIP' -Step '4c. Codex Worktrees' -Detail 'No worktree .git pointers referenced old repo path'
            }
        }
        else {
            Add-StepResult -Status 'SKIP' -Step '4c. Codex Worktrees' -Detail 'No Codex worktrees directory found'
        }
    }
    else {
        Add-StepResult -Status 'SKIP' -Step '4. Codex Config' -Detail "Codex home not found: $codexHome"
    }
}
catch {
    Add-StepResult -Status 'BLAD' -Step '4. Codex Config' -Detail $_.Exception.Message
}

# Step 5: Ensure %LOCALAPPDATA% migration and HKCU Run autostart update
try {
    $legacyAppData = Join-Path $env:LOCALAPPDATA 'AntigravityQuotaTray'
    $newAppData = Join-Path $env:LOCALAPPDATA 'AgentQuotaTray'

    if (Test-Path -LiteralPath $legacyAppData) {
        $itemsToCopy = @('settings.json', 'history.jsonl')
        $copied = [System.Collections.Generic.List[string]]::new()

        foreach ($item in $itemsToCopy) {
            $src = Join-Path $legacyAppData $item
            $dst = Join-Path $newAppData $item
            if ((Test-Path -LiteralPath $src) -and -not (Test-Path -LiteralPath $dst)) {
                if ($PSCmdlet.ShouldProcess($dst, "Copy $item from legacy AppData")) {
                    New-Item -ItemType Directory -Path $newAppData -Force | Out-Null
                    Copy-Item -LiteralPath $src -Destination $dst -Force
                }
                $copied.Add($item)
            }
        }

        $legacyLinks = Join-Path $legacyAppData 'links'
        if (Test-Path -LiteralPath $legacyLinks) {
            $newLinks = Join-Path $newAppData 'links'
            foreach ($linkFile in (Get-ChildItem -LiteralPath $legacyLinks -Filter '*.json' -File -ErrorAction SilentlyContinue)) {
                $dstLink = Join-Path $newLinks $linkFile.Name
                if (-not (Test-Path -LiteralPath $dstLink)) {
                    if ($PSCmdlet.ShouldProcess($dstLink, "Copy delegation link $($linkFile.Name)")) {
                        New-Item -ItemType Directory -Path $newLinks -Force | Out-Null
                        Copy-Item -LiteralPath $linkFile.FullName -Destination $dstLink -Force
                    }
                    $copied.Add("links\$($linkFile.Name)")
                }
            }
        }

        if ($copied.Count -gt 0) {
            $status = if ($WhatIfPreference) { 'WHATIF' } else { 'OK' }
            Add-StepResult -Status $status -Step '5a. AppData Migration' -Detail "Files: $($copied -join ', ')"
        }
        else {
            Add-StepResult -Status 'SKIP' -Step '5a. AppData Migration' -Detail 'All legacy AppData files already present in target'
        }
    }
    else {
        Add-StepResult -Status 'SKIP' -Step '5a. AppData Migration' -Detail 'Legacy AppData folder not found'
    }

    $runKeyPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    if (Test-Path -LiteralPath $runKeyPath) {
        $props = Get-ItemProperty -LiteralPath $runKeyPath -ErrorAction SilentlyContinue
        $hasOldRun = $null -ne $props.PSObject.Properties['AntigravityQuotaTray']
        $hasNewRun = $null -ne $props.PSObject.Properties['AgentQuotaTray']
        $newExePath = Join-Path $NewRepoPath 'publish\AgentQuotaTray.exe'

        if ($hasOldRun -or $hasNewRun) {
            if ($PSCmdlet.ShouldProcess($runKeyPath, 'Update AgentQuotaTray autostart and remove legacy entry')) {
                Set-ItemProperty -LiteralPath $runKeyPath -Name 'AgentQuotaTray' -Value "`"$newExePath`""
                if ($hasOldRun) {
                    Remove-ItemProperty -LiteralPath $runKeyPath -Name 'AntigravityQuotaTray' -ErrorAction SilentlyContinue
                }
                Add-StepResult -Status 'OK' -Step '5b. Registry Autostart' -Detail "Set AgentQuotaTray -> `"$newExePath`""
            }
            else {
                Add-StepResult -Status 'WHATIF' -Step '5b. Registry Autostart' -Detail "Would set AgentQuotaTray -> `"$newExePath`" and remove legacy entry"
            }
        }
        else {
            Add-StepResult -Status 'SKIP' -Step '5b. Registry Autostart' -Detail 'Autostart registry entry is not enabled'
        }
    }
}
catch {
    Add-StepResult -Status 'BLAD' -Step '5. AppData & Registry' -Detail $_.Exception.Message
}

# Step 6: Update Windows .lnk shortcuts
try {
    $shortcutDirs = @(
        [Environment]::GetFolderPath('Desktop'),
        [Environment]::GetFolderPath('Programs'),
        [Environment]::GetFolderPath('Startup'),
        (Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar')
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_) }

    $shell = New-Object -ComObject WScript.Shell
    $updatedShortcuts = 0

    foreach ($dir in $shortcutDirs) {
        $lnkFiles = Get-ChildItem -LiteralPath $dir -Filter '*.lnk' -Recurse -ErrorAction SilentlyContinue
        foreach ($lnk in $lnkFiles) {
            try {
                $sc = $shell.CreateShortcut($lnk.FullName)
                $targetChanged = $false

                if ($sc.TargetPath -and (
                    $sc.TargetPath.IndexOf($OldRepoPath, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or
                    $sc.TargetPath -match 'AntigravityQuotaTray\.exe$')) {
                    $sc.TargetPath = Join-Path $NewRepoPath 'publish\AgentQuotaTray.exe'
                    $targetChanged = $true
                }

                if ($sc.WorkingDirectory -and $sc.WorkingDirectory.IndexOf($OldRepoPath, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                    $sc.WorkingDirectory = $sc.WorkingDirectory -ireplace [regex]::Escape($OldRepoPath), $NewRepoPath
                    $targetChanged = $true
                }

                if ($sc.IconLocation -and $sc.IconLocation.IndexOf($OldRepoPath, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                    $sc.IconLocation = $sc.IconLocation -ireplace [regex]::Escape($OldRepoPath), $NewRepoPath
                    $sc.IconLocation = $sc.IconLocation -ireplace 'AntigravityQuotaTray\.exe', 'AgentQuotaTray.exe'
                    $targetChanged = $true
                }

                $renameTargetName = $null
                if ($lnk.Name -ieq 'Antigravity Quota Tray.lnk' -or $lnk.Name -ieq 'AntigravityQuotaTray.lnk') {
                    $candidate = Join-Path $lnk.DirectoryName 'Agent Quota Tray.lnk'
                    if (-not (Test-Path -LiteralPath $candidate)) {
                        $renameTargetName = 'Agent Quota Tray.lnk'
                    }
                }

                if ($targetChanged -or $renameTargetName) {
                    if ($PSCmdlet.ShouldProcess($lnk.FullName, 'Update shortcut target and name')) {
                        if ($targetChanged) {
                            $sc.Save()
                        }
                        if ($renameTargetName) {
                            Rename-Item -LiteralPath $lnk.FullName -NewName $renameTargetName
                        }
                    }
                    $updatedShortcuts++
                }
            }
            catch {
                Add-StepResult -Status 'BLAD' -Step '6. Shortcuts' -Detail "Failed shortcut $($lnk.FullName): $($_.Exception.Message)"
            }
        }
    }

    $programsDir = [Environment]::GetFolderPath('Programs')
    $expectedExe = Join-Path $NewRepoPath 'publish\AgentQuotaTray.exe'
    $exeExistsForShortcut = (Test-Path -LiteralPath $expectedExe) -or
        ($WhatIfPreference -and (Test-Path -LiteralPath (Join-Path $OldRepoPath 'publish\AgentQuotaTray.exe')))
    if (-not [string]::IsNullOrWhiteSpace($programsDir) -and (Test-Path -LiteralPath $programsDir) -and $exeExistsForShortcut) {
        $startMenuLnk = Join-Path $programsDir 'Agent Quota Tray.lnk'
        if (-not (Test-Path -LiteralPath $startMenuLnk)) {
            if ($PSCmdlet.ShouldProcess($startMenuLnk, 'Create Start Menu shortcut for Agent Quota Tray')) {
                $newSc = $shell.CreateShortcut($startMenuLnk)
                $newSc.TargetPath = $expectedExe
                $newSc.WorkingDirectory = Split-Path -Parent $expectedExe
                $newSc.IconLocation = "$expectedExe,0"
                $newSc.Description = 'Agent Quota Tray'
                $newSc.Save()
            }
            $updatedShortcuts++
        }
    }

    if ($updatedShortcuts -gt 0) {
        $status = if ($WhatIfPreference) { 'WHATIF' } else { 'OK' }
        Add-StepResult -Status $status -Step '6. Shortcuts' -Detail "Shortcuts processed: $updatedShortcuts"
    }
    else {
        Add-StepResult -Status 'SKIP' -Step '6. Shortcuts' -Detail 'No matching shortcuts found'
    }
}
catch {
    Add-StepResult -Status 'BLAD' -Step '6. Shortcuts' -Detail $_.Exception.Message
}

Write-Host ''
Write-Host '=== SUMMARY ==='
foreach ($entry in $script:Ledger) {
    Write-Host $entry
}

if ($script:HasError -or $ShowDiagnostics) {
    Write-Host ''
    Write-Host '=== DIAGNOSTIC REPORT (COPY & PASTE TO CHAT) ==='
    Write-Host "TimestampUtc: $((Get-Date).ToUniversalTime().ToString('o'))"
    Write-Host "PowerShellVersion: $($PSVersionTable.PSVersion)"
    Write-Host "OldRepoPath: $OldRepoPath (Exists: $(Test-Path -LiteralPath $OldRepoPath))"
    Write-Host "NewRepoPath: $NewRepoPath (Exists: $(Test-Path -LiteralPath $NewRepoPath))"
    Write-Host "WhatIf: $WhatIfPreference"
    Write-Host 'Ledger:'
    foreach ($entry in $script:Ledger) {
        Write-Host "  $entry"
    }
    if ($script:ErrorDetails.Count -gt 0) {
        Write-Host 'Errors:'
        foreach ($err in $script:ErrorDetails) {
            Write-Host "  $err"
        }
    }
    Write-Host '=== END DIAGNOSTIC REPORT ==='
}

if ($script:HasError) {
    exit 1
}
