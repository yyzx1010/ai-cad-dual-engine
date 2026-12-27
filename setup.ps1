param(
    [string]$SwRedist = "",
    [string]$AcadDir = "",
    [switch]$OnlySw,
    [switch]$OnlyAcad,
    [switch]$InstallAntigravity,
    [switch]$InstallClaudeCode,
    [switch]$InstallCursor
)

$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot
$buildScript = Join-Path $repoRoot "engines\build_all.ps1"
$binDir = Join-Path $repoRoot "engines\bin"

Write-Host "=== AI CAD Dual Engine v3.1 Setup ===" -ForegroundColor Cyan

# 1. Compile local engines (auto-detects installed SolidWorks & AutoCAD)
$buildArgs = @{}
if ($SwRedist) { $buildArgs["SwRedist"] = $SwRedist }
if ($AcadDir) { $buildArgs["AcadDir"] = $AcadDir }
if ($OnlySw) { $buildArgs["OnlySw"] = $true }
if ($OnlyAcad) { $buildArgs["OnlyAcad"] = $true }

& $buildScript @buildArgs

$swExe = Join-Path $binDir "SwEngine.exe"
$acadExe = Join-Path $binDir "AcadEngine.exe"

# 2. Build portable MCP config object for this machine's exact path
$mcpServers = [ordered]@{}
if (Test-Path $swExe) {
    $mcpServers["sw-3d-engine"] = [ordered]@{
        command = $swExe
        args    = @("--mcp")
    }
}
if (Test-Path $acadExe) {
    $mcpServers["autocad-2d-engine"] = [ordered]@{
        command = $acadExe
        args    = @("--mcp")
    }
}

$genConfigPath = Join-Path $repoRoot "mcp_config.generated.json"
$configObj = [ordered]@{ mcpServers = $mcpServers }
$configJson = $configObj | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($genConfigPath, $configJson, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "[OK] Generated local MCP config -> $genConfigPath" -ForegroundColor Green

function Merge-McpJson {
    param([string]$TargetJsonPath, [System.Collections.IDictionary]$Servers)
    $parent = Split-Path -Parent $TargetJsonPath
    if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }

    $rootObj = @{}
    if (Test-Path $TargetJsonPath) {
        try {
            $parsed = Get-Content $TargetJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($prop in $parsed.PSObject.Properties) {
                $rootObj[$prop.Name] = $prop.Value
            }
        } catch {
            Write-Warning "Existing JSON at $TargetJsonPath could not be parsed cleanly; skipping auto-merge."
            return
        }
    }

    $existingServers = [ordered]@{}
    if ($rootObj.ContainsKey("mcpServers") -and $rootObj["mcpServers"]) {
        foreach ($prop in $rootObj["mcpServers"].PSObject.Properties) {
            $existingServers[$prop.Name] = $prop.Value
        }
    }
    foreach ($k in $Servers.Keys) {
        $existingServers[$k] = $Servers[$k]
    }
    $rootObj["mcpServers"] = $existingServers

    $outJson = $rootObj | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText($TargetJsonPath, $outJson, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "[OK] Registered MCP servers into -> $TargetJsonPath" -ForegroundColor Green
}

# 3. Optional one-click registration into popular AI clients
if ($InstallAntigravity) {
    $agyMcp = Join-Path $env:USERPROFILE ".gemini\config\mcp_config.json"
    Merge-McpJson -TargetJsonPath $agyMcp -Servers $mcpServers

    $agySkillRoot = Join-Path $env:USERPROFILE ".gemini\config\skills"
    foreach ($sk in @("sw-3d-modeling", "acad-2d-drafting")) {
        $src = Join-Path $repoRoot ".agents\skills\$sk\SKILL.md"
        $dstDir = Join-Path $agySkillRoot $sk
        New-Item -ItemType Directory -Path $dstDir -Force | Out-Null
        Copy-Item $src (Join-Path $dstDir "SKILL.md") -Force
    }
    Write-Host "[OK] Synced Antigravity global skills -> $agySkillRoot" -ForegroundColor Green
    Write-Host "     (Restart or click '...' -> MCP Servers -> Refresh in Antigravity)" -ForegroundColor Yellow
}

if ($InstallClaudeCode) {
    $claudeJson = Join-Path $env:USERPROFILE ".claude.json"
    Merge-McpJson -TargetJsonPath $claudeJson -Servers $mcpServers
}

if ($InstallCursor) {
    $cursorJson = Join-Path $env:USERPROFILE ".cursor\mcp.json"
    Merge-McpJson -TargetJsonPath $cursorJson -Servers $mcpServers
}

Write-Host ""
Write-Host "Quick Verification Commands:" -ForegroundColor Cyan
if (Test-Path $swExe) {
    Write-Host "  SolidWorks CLI: `"$swExe`" status"
    Write-Host "  SolidWorks Demo: `"$swExe`" exec `"$repoRoot\examples\sw_flange_bracket.cs`" --inspect"
}
if (Test-Path $acadExe) {
    Write-Host "  AutoCAD CLI:    `"$acadExe`" status"
    Write-Host "  AutoCAD Demo:   `"$acadExe`" exec `"$repoRoot\examples\acad_stepped_bushing.cs`" --inspect"
}
