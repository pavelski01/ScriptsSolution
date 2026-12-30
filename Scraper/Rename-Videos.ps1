<#
.SYNOPSIS
    Extracts video and subtitle files from a single lesson folder and numbers them.

.DESCRIPTION
    Takes a folder named like "123 - Test _ ACME Tech".
    Moves video.mp4 and video.<lang>.vtt to its parent folder and renames them
    to "001 Test.mp4", "001 Test.en.vtt", etc.
    All other files stay untouched.

.PARAMETER Path
    The lesson folder.

.PARAMETER Number
    Lesson number used as the file name prefix. If omitted, the highest number
    found in the parent folder plus one is used (1 if there is none).

.EXAMPLE
    .\Rename-Videos.ps1 -Path "D:\course\123 - Test _ ACME Tech"

    Uses the next free number.

.EXAMPLE
    .\Rename-Videos.ps1 -Path "D:\course\123 - Test _ ACME Tech" -Number 7 -WhatIf

    Previews the changes with number 007.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string]$Path,

    [int]$Number
)

$folder = Get-Item -LiteralPath $Path -ErrorAction Stop
$destination = $folder.Parent.FullName

if (-not $PSBoundParameters.ContainsKey('Number')) {
    $max = Get-ChildItem -LiteralPath $destination -File |
        Where-Object Name -match '^\d{3,} .*\.(mp4|vtt)$' |
        ForEach-Object { [int]($_.Name -replace ' .*$') } |
        Measure-Object -Maximum

    $Number = [int]$max.Maximum + 1
}

$title = $folder.Name -replace '^\d+\s*-\s*(?:\d+(?:\.\d+)+\s+)?' -replace '\s+_\s+[^_]*$'
Get-ChildItem -LiteralPath $folder.FullName -File |
    Where-Object Name -match '^video(\.mp4|\.[a-z-]+\.vtt)$' |
    ForEach-Object {
        $suffix = $_.Name.Substring('video'.Length)
        $target = Join-Path $destination ('{0:D3} {1}{2}' -f $Number, $title, $suffix)

        if (Test-Path -LiteralPath $target) {
            Write-Warning "Target already exists, skipping: $target"
        }
        else {
            Move-Item -LiteralPath $_.FullName -Destination $target
        }
    }