[CmdletBinding()]
param(
    [string] $Workspace = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string] $ExpectedAuthRevision,
    [string] $ExpectedLauncherRevision,
    [string] $ExpectedGameServerRevision
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$revisions = [ordered]@{
    'lumora-auth' = $ExpectedAuthRevision
    'lumora-launcher' = $ExpectedLauncherRevision
    'lumora-gameserver' = $ExpectedGameServerRevision
}
$issues = [Collections.Generic.List[string]]::new()
$repositories = [Collections.Generic.List[object]]::new()
$references = [Collections.Generic.List[object]]::new()
$separator = [IO.Path]::DirectorySeparatorChar
$comparison = if ($separator -eq '\') { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }

function Get-NormalPath([string] $Path) {
    return [IO.Path]::GetFullPath($Path.Replace('\', $separator).Replace('/', $separator)).TrimEnd($separator)
}

$Workspace = Get-NormalPath $Workspace
foreach ($name in $revisions.Keys) {
    $expected = $revisions[$name]
    $hasExplicitRevision = $expected -match '^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$'
    if (-not $hasExplicitRevision) { $issues.Add("$name expected revision must be an explicit full Git object ID") }

    $checkout = Join-Path $Workspace $name
    $head = $null
    $dirtyCount = $null
    $matched = $false
    try {
        $top = @(git --no-optional-locks -C $checkout rev-parse --show-toplevel 2>$null)
        if ($LASTEXITCODE -ne 0 -or $top.Count -ne 1 -or
            -not [string]::Equals((Get-NormalPath $top[0]), (Get-NormalPath $checkout), $comparison)) {
            throw 'Unexpected checkout root'
        }
        $result = @(git --no-optional-locks -C $checkout rev-parse --verify HEAD 2>$null)
        if ($LASTEXITCODE -ne 0 -or $result.Count -ne 1 -or $result[0] -notmatch '^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$') {
            throw 'Could not resolve committed revision'
        }
        $head = $result[0]
        $status = @(git --no-optional-locks -C $checkout status --porcelain=v1 --untracked-files=all --ignore-submodules=none 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'Could not check Git status' }
        $dirtyCount = $status.Count
        if ($dirtyCount -ne 0) { $issues.Add("$name has $dirtyCount uncommitted status entries") }
        $matched = $hasExplicitRevision -and $head -eq $expected
        if ($hasExplicitRevision -and -not $matched) { $issues.Add("$name HEAD does not match the expected revision") }
    } catch {
        $issues.Add("$name Git state could not be verified")
    }
    $repositories.Add([ordered]@{
        repository = $name
        head = $head
        exactRevisionMatches = $matched
        uncommittedEntries = $dirtyCount
    })
}

$dependents = @(
    [ordered]@{
        repository = 'lumora-launcher'
        project = 'src/Lumora.Launcher.Core/Lumora.Launcher.Core.csproj'
        variables = @('LumoraContractsProject','LumoraSharedProject')
        links = @(
            [ordered]@{ include = '$(LumoraContractsProject)'; target = 'Lumora.Contracts/Lumora.Contracts.csproj' }
            [ordered]@{ include = '$(LumoraSharedProject)'; target = 'Lumora.Shared/Lumora.Shared.csproj' }
        )
    }
    [ordered]@{
        repository = 'lumora-gameserver'
        project = 'src/Lumora.Agent/Lumora.Agent.csproj'
        variables = @('LumoraAuthSrc')
        links = @(
            [ordered]@{ include = '$(LumoraAuthSrc)Lumora.Contracts\Lumora.Contracts.csproj'; target = 'Lumora.Contracts/Lumora.Contracts.csproj' }
            [ordered]@{ include = '$(LumoraAuthSrc)Lumora.Shared\Lumora.Shared.csproj'; target = 'Lumora.Shared/Lumora.Shared.csproj' }
        )
    }
)
foreach ($dependent in $dependents) {
    $source = Join-Path (Join-Path $Workspace $dependent.repository) $dependent.project
    try {
        # Only inspect XML defaults; do not evaluate MSBuild or run anything from the checkout.
        $xml = [xml](Get-Content -LiteralPath $source -Raw)
        $variables = [ordered]@{
            'MSBuildThisFileDirectory' = (Split-Path -Parent (Get-NormalPath $source)) + $separator
        }
        foreach ($variable in $dependent.variables) {
            $node = @($xml.SelectNodes("/Project/PropertyGroup/$variable"))
            if ($node.Count -ne 1) { throw 'Unexpected project reference default' }
            $variables[$variable] = $node[0].InnerText.Replace('$(MSBuildThisFileDirectory)', $variables['MSBuildThisFileDirectory'])
        }

        foreach ($link in $dependent.links) {
            $nodes = @($xml.SelectNodes('/Project/ItemGroup/ProjectReference') |
                Where-Object { $_.GetAttribute('Include') -ceq $link.include })
            $ok = $false
            if ($nodes.Count -eq 1) {
                $uri = $link.include
                foreach ($variable in $variables.Keys) { $uri = $uri.Replace(('$(' + $variable + ')'), $variables[$variable]) }
                $target = Get-NormalPath (Join-Path (Join-Path $Workspace 'lumora-auth/src') $link.target)
                $ok = [string]::Equals((Get-NormalPath $uri), $target, $comparison) -and
                    (Test-Path -LiteralPath $target -PathType Leaf)
            }
            $references.Add([ordered]@{
                repository = $dependent.repository
                target = $link.target
                checked = $ok
            })
            if (-not $ok) { $issues.Add("$($dependent.repository) default reference to $($link.target) does not resolve as expected") }
        }
    } catch {
        $issues.Add("$($dependent.repository) project references could not be verified")
    }
}
if ($references.Count -ne 4) { $issues.Add('All four project references must be verified') }

[ordered]@{
    schemaVersion = 1
    status = if ($issues.Count -eq 0) { 'ready_for_integration_tests' } else { 'blocked' }
    repositories = $repositories.ToArray()
    defaultProjectReferences = $references.ToArray()
    blockers = $issues.ToArray()
    scope = 'Local Git and default ProjectReference inspection only; not a CI, dependency, release, or runtime result.'
} | ConvertTo-Json -Depth 5
if ($issues.Count -ne 0) { exit 2 }
exit 0
