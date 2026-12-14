[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$specRoot = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $specRoot "../..")).Path
$tokens = $null
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $specRoot "run-external-acceptance.ps1"),
    [ref]$tokens,
    [ref]$parseErrors)
if ($parseErrors.Count -ne 0) { throw "Acceptance script parsing failed." }

function Import-AcceptanceFunction([string]$Name) {
    $definition = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $Name
    }, $true)
    if ($null -eq $definition) { throw "Required acceptance metadata function '$Name' is missing." }
    Set-Item -Path "Function:global:$Name" -Value $definition.Body.GetScriptBlock()
}

Import-AcceptanceFunction -Name "Get-PreservedStageStatus"
Import-AcceptanceFunction -Name "Update-AcceptanceGenerationMetadata"

$prior = [pscustomobject]@{
    gitHead = "stale-head"
    finalAcceptanceCommitCreated = $false
    stages = [pscustomobject]@{
        network = [pscustomobject]@{ status = "needs-validation" }
    }
}
$preserved = Get-PreservedStageStatus -Verification $prior -StageName "network"
if ($preserved -ne "needs-validation") {
    throw "Prior needs-validation stage was not preserved: '$preserved'."
}

Update-AcceptanceGenerationMetadata -Verification $prior -RepoRoot $repoRoot
$expectedHead = (& git -C $repoRoot rev-parse HEAD).Trim()
if ($prior.gitHead -ne $expectedHead) { throw "gitHead was not refreshed on staged regeneration." }
if (-not $prior.acceptanceCommitPendingAtGeneration) {
    throw "acceptanceCommitPendingAtGeneration must be true before the acceptance commit exists."
}
if ($prior.PSObject.Properties["finalAcceptanceCommitCreated"]) {
    throw "Legacy finalAcceptanceCommitCreated survived regeneration."
}

Write-Output "Acceptance metadata staged-rerun check: pass"
