# The patch notes between two points of history, one line per change, for the release's "What's new" list and the
# notes built into the app.
#
# A change that added a note file under docs/release-notes/ (see the README there) gives that note's lines, written as
# "New: Title. What it does | Where: Game Rules > What NPCs Give | Test: how to try it". Any other merged change gives
# its pull request's title, as before. Merges of a branch into another (not a pull request) give nothing.
#
#   pwsh tools/release-notes.ps1 -From v0.10.741 -To HEAD

#
# Bot updates: a change that only touches the bots folder is left out of the app's notes; -Bots lists only changes that touch
# it, from the notes in bots/bot-notes/, for the Publish bot update release.
#
#   pwsh tools/release-notes.ps1 -From bots-v3 -To HEAD -Bots

param(
    [Parameter(Mandatory = $true)][string]$From,
    [Parameter(Mandatory = $true)][string]$To,
    [switch]$Bots
)

$ErrorActionPreference = 'Stop'
# git writes UTF-8; read it as that on Windows too (› and accented names).
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8
# Notes are read from both folders: a bot fix that put its note in docs/release-notes still goes with the bot update.
$notesFolders = @('docs/release-notes', 'bots/bot-notes')

# One note file's notes: blocks split by empty lines; a block's first line is "New: Title", then lines of what it does,
# a "Where:" line and a "Test:" (or "How to test:") line (see docs/release-notes/README.md). Notes written another way
# still read cleanly: "# Heading" lines are left out, **bold** loses its stars, a "Where:" or "Test:" block on its own
# belongs to the note above it, steps under "Test:" (1. 2. 3.) are joined into one line, a "New:" with nothing after it
# gives each of its "- " lines as its own note, and any other block carries on the note above it.
function Read-NoteFile([string]$text) {
    $notes = [System.Collections.Generic.List[object]]::new()
    $kinds = '^(New|Fixed|Changed):\s*(.*)$'
    foreach ($block in (($text -replace "`r", '') -split "`n\s*`n")) {
        $lines = @($block -split "`n" | ForEach-Object { ($_ -replace '\*\*', '').Trim() } |
            Where-Object { $_ -and -not $_.StartsWith('#') -and -not $_.StartsWith('<!--') })
        if ($lines.Count -eq 0) { continue }

        # Which notes this block's lines go to.
        $targets = @()
        $rest = $lines
        if ($lines[0] -match $kinds -and -not $Matches[2]) {
            # "New:" alone, then "- " lines: one note each.
            $kind = $Matches[1]
            $rest = @(); $made = @()
            foreach ($line in ($lines | Select-Object -Skip 1)) {
                if ($line -match '^[-*]\s+(.+)$' -or $line -match '^\d+[.)]\s+(.+)$') {
                    $note = [pscustomobject]@{ Title = "${kind}: $($Matches[1])"; More = @(); Where = ''; Test = '' }
                    $notes.Add($note); $targets = @($note); $made += $note
                }
                elseif ($targets.Count -gt 0 -and $line -notmatch '^(Where|How to test|Test):') { $targets[0].More += $line }
                else { $rest += $line }
            }
            if ($rest.Count -eq 0) { continue }
            $targets = $made
        }
        elseif ($lines[0] -match $kinds) {
            $note = [pscustomobject]@{ Title = ($lines[0] -replace '^[-*]\s+', ''); More = @(); Where = ''; Test = '' }
            $notes.Add($note); $targets = @($note)
            $rest = @($lines | Select-Object -Skip 1)
        }
        elseif ($notes.Count -gt 0) {
            # "Where:", "Test:" or more words for the note above.
            $targets = @($notes[$notes.Count - 1])
        }
        else {
            $note = [pscustomobject]@{ Title = ($lines[0] -replace '^[-*]\s+', ''); More = @(); Where = ''; Test = '' }
            $notes.Add($note); $targets = @($note)
            $rest = @($lines | Select-Object -Skip 1)
        }

        $field = 'More'
        foreach ($line in $rest) {
            $text = $line -replace '^[-*]\s+', ''
            if ($line -match '^Where:\s*(.*)$') { $field = 'Where'; $text = $Matches[1] }
            elseif ($line -match '^(How to test|Test):\s*(.*)$') { $field = 'Test'; $text = $Matches[2] }
            elseif ($field -eq 'Where') { $field = 'More' }
            if (-not $text) { continue }
            foreach ($t in $targets) {
                if ($field -eq 'More') { $t.More += $text }
                elseif ($field -eq 'Where') { if (-not $t.Where) { $t.Where = $text } }
                else { $t.Test = (($t.Test, $text) | Where-Object { $_ }) -join ' ' }
            }
        }
    }

    $out = @()
    foreach ($n in $notes) {
        $note = $n.Title.Trim().TrimEnd('.', ':')
        if ($n.More.Count -gt 0) { $note += '. ' + ($n.More -join ' ') }
        $note = $note -replace '\s\|\s', ' / '
        if ($n.Where) { $note += " | Where: $($n.Where.TrimEnd('.') -replace '\s\|\s', ' / ')" }
        if ($n.Test) { $note += " | Test: $($n.Test -replace '\s\|\s', ' / ')" }
        $out += $note
    }
    return $out
}

# Which changes on the main line added note files, and which files.
$added = @{}
$current = $null
foreach ($line in @(git log --first-parent --diff-merges=first-parent --diff-filter=A --name-only --pretty=format:'@%H' "$From..$To" -- $notesFolders)) {
    if ($line.StartsWith('@')) { $current = $line.Substring(1); continue }
    if ($line -and $current -and $line -notmatch 'README\.md$' -and $line.EndsWith('.md')) {
        if (-not $added.ContainsKey($current)) { $added[$current] = @() }
        $added[$current] += $line
    }
}

# Pull requests left out of every patch note, on the owner's word (tools/release-notes-skip.txt: one number per line).
$skip = @{}
$skipFile = Join-Path $PSScriptRoot 'release-notes-skip.txt'
if (Test-Path $skipFile) {
    foreach ($line in Get-Content -Encoding utf8 $skipFile) {
        if ($line -match '^\s*#?(\d+)\s*$') { $skip[$Matches[1]] = $true }
    }
}

$result = @()
$log = (@(git log --first-parent --reverse --pretty=format:'%H%x1f%s%x1f%b%x1e' "$From..$To") -join "`n")
foreach ($record in ($log -split [char]0x1e)) {
    $fields = $record.Trim("`n") -split [char]0x1f
    if ($fields.Count -lt 2 -or -not $fields[0]) { continue }
    $hash = $fields[0].Trim(); $subject = $fields[1].Trim(); $body = if ($fields.Count -gt 2) { $fields[2] } else { '' }
    if ($subject -match '\(#(\d+)\)\s*$' -and $skip.ContainsKey($Matches[1])) { continue }
    if ($subject -match '^Merge pull request #(\d+)' -and $skip.ContainsKey($Matches[1])) { continue }

    # Bot changes go in the bot update's notes, everything else in the app's. Which code a change touched: note files, tools
    # and the generated message list do not count.
    $files = @(git diff-tree --no-commit-id --name-only -r -m --first-parent $hash | Where-Object { $_ })
    $code = @($files | Where-Object {
        -not $_.StartsWith('docs/release-notes/') -and -not $_.StartsWith('bots/bot-notes/') -and -not $_.StartsWith('tools/') -and
        -not $_.EndsWith('ServerMessageCatalog.Generated.cs') })
    $botFiles = @($code | Where-Object { $_.StartsWith('bots/') })
    $botNotesOnly = $code.Count -eq 0 -and @($files | Where-Object { $_.StartsWith('bots/bot-notes/') }).Count -gt 0
    $botOnly = ($code.Count -gt 0 -and $botFiles.Count -eq $code.Count) -or $botNotesOnly
    if ($Bots -and $botFiles.Count -eq 0 -and -not $botNotesOnly) { continue }
    if (-not $Bots -and $botOnly) { continue }

    # Kept out of the app's notes: Hellhound, the bots' own app (src/Hellhound, with the build files that only build it),
    # and any change whose message has a "No app notes" line.
    $notApp = @($code | Where-Object { -not $_.StartsWith('src/Hellhound/') -and $_ -notmatch '^src/Imlight\.Setup/(ManagerWindow\.)?Hellhound' -and -not $_.StartsWith('bots/') -and
        $_ -ne 'src/Imlight.sln' -and -not $_.StartsWith('.github/') })
    $hellhound = @($code | Where-Object { $_.StartsWith('src/Hellhound/') -or $_ -match '^src/Imlight\.Setup/(ManagerWindow\.)?Hellhound' }).Count -gt 0
    if (-not $Bots -and $hellhound -and $notApp.Count -eq 0) { continue }
    # And out of the bot updates' public notes too (2026-11-22: bots-v165's notes named the bots' app): Hellhound and
    # anything marked "No app notes" stay out of every changelog.
    if ($body -match '(?im)^\s*No app notes\s*$') { continue }
    if ($Bots -and $hellhound) { continue }

    if ($added.ContainsKey($hash)) {
        foreach ($file in $added[$hash]) {
            # The note as it reads now when the file is still there, so a note rewritten later reads that way for its
            # own version too (the app's What's New lists every version); else as it was added.
            $text = if (Test-Path $file) { Get-Content -Raw -Encoding utf8 $file } else { (@(git show "${hash}:$file") -join "`n") }
            $result += Read-NoteFile $text
        }
        continue
    }

    if ($subject -match '^Merge pull request') {
        $title = @($body -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ }) | Select-Object -First 1
    }
    elseif ($subject -match '^Merge ') { continue }
    else { $title = $subject }

    if ($title) { $result += ($title.Trim() -replace '\s*\(#\d+\)\s*$', '') }
}

# Private changes never appear in any notes Ahziael shows: the bot lock, Ahziael's signal, the signed Hive Mind, the kill
# switches, Hellhound and the deprecation. Their notes stay in the repository; they are only left out here.
$privateTopics = '(?i)kill ?switch|killswitch|signed hive mind|hive mind file|hive-mind\.ahzhive|hive-mind-check|hive mind (ok|not valid)|' +
    'ahziael''?s signal|ahziael signal|ahziael-signal|home-guard|homeguard|bots locked|bot lock|lock the bots|lock out|' +
    'only ever play on your own|official game|hellhound|deprecat'
$result | Where-Object { $_ -notmatch $privateTopics }
