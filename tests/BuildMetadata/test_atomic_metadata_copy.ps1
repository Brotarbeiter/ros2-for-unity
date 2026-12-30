# Copyright (c) 2026 Jianbin Liu.
#
# Regression tests for Copy-FileAtomically in scripts/build_helpers.ps1 under both Windows PowerShell 5.1
# and PowerShell 7, including replacing an existing destination file without a backup path.

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$buildScript = Join-Path $repoRoot 'scripts\build_helpers.ps1'

$tokens = $null
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($buildScript, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) {
    throw "Failed to parse ${buildScript}: $parseErrors"
}

$funcAst = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Copy-FileAtomically'
}, $true)
if ($null -eq $funcAst) {
    throw "Could not find Copy-FileAtomically definition in $buildScript"
}
. ([scriptblock]::Create($funcAst.Extent.Text))

$tempParent = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
$work = Join-Path $tempParent ("r2fu_atomic_copy_" + [Guid]::NewGuid().ToString('N'))

function Assert-Equal {
    param($Expected, $Actual, [string]$Label)
    if ($Expected -ne $Actual) {
        throw "$Label expected '$Expected', got '$Actual'."
    }
}

try {
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    $src = Join-Path $work 'metadata_ros2cs.xml'
    $dst = Join-Path $work 'target_metadata_ros2cs.xml'

    # Case 1: Destination does not exist yet (Move branch).
    Set-Content -LiteralPath $src -Value '<ros2cs><ros2>jazzy</ros2></ros2cs>' -Encoding UTF8 -NoNewline
    Copy-FileAtomically -Source $src -Destination $dst
    Assert-Equal '<ros2cs><ros2>jazzy</ros2></ros2cs>' (Get-Content -LiteralPath $dst -Raw) 'initial atomic copy'
    $leftovers = @(Get-ChildItem -LiteralPath $work -Filter '*.tmp.*')
    Assert-Equal 0 $leftovers.Count 'temp files after initial copy'
    Write-Host "PASS initial copy when destination does not exist (PowerShell $($PSVersionTable.PSVersion))"

    # Case 2: Destination already exists (File.Replace branch with [NullString]::Value).
    Set-Content -LiteralPath $src -Value '<ros2cs><ros2>lyrical</ros2></ros2cs>' -Encoding UTF8 -NoNewline
    Copy-FileAtomically -Source $src -Destination $dst
    Assert-Equal '<ros2cs><ros2>lyrical</ros2></ros2cs>' (Get-Content -LiteralPath $dst -Raw) 'atomic replace of existing destination'
    $leftovers = @(Get-ChildItem -LiteralPath $work -Filter '*.tmp.*')
    Assert-Equal 0 $leftovers.Count 'temp files after atomic replace'
    Assert-Equal 2 @(Get-ChildItem -LiteralPath $work -File).Count 'no backup files left behind'
    Write-Host "PASS atomic replace of existing destination (PowerShell $($PSVersionTable.PSVersion))"

    # Case 3: Repeated replacement on the same destination.
    Set-Content -LiteralPath $src -Value '<ros2cs><ros2>humble</ros2></ros2cs>' -Encoding UTF8 -NoNewline
    Copy-FileAtomically -Source $src -Destination $dst
    Assert-Equal '<ros2cs><ros2>humble</ros2></ros2cs>' (Get-Content -LiteralPath $dst -Raw) 'repeated atomic replace'
    Write-Host "PASS repeated atomic replace (PowerShell $($PSVersionTable.PSVersion))"
} finally {
    if (Test-Path -LiteralPath $work) {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "All build atomic metadata copy tests passed (PowerShell $($PSVersionTable.PSVersion))"
exit 0
