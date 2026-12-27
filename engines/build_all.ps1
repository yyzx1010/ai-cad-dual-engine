param(
    [string]$SwRedist = "",
    [string]$AcadDir = "",
    [switch]$OnlySw,
    [switch]$OnlyAcad
)

$ErrorActionPreference = "Stop"
$bin = Join-Path $PSScriptRoot "bin"
$swSrc = Join-Path $PSScriptRoot "solidworks"
$acSrc = Join-Path $PSScriptRoot "autocad"

# Locate .NET Framework 4.x C# compiler (built into every Windows 10/11 PC - zero Visual Studio/NuGet needed!)
$cscCandidates = @(
    "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw "Cannot find .NET Framework 4.x csc.exe on this machine." }

function Find-SolidWorksRedist {
    param([string]$Hint)
    if ($Hint -and (Test-Path (Join-Path $Hint "SolidWorks.Interop.sldworks.dll"))) { return $Hint }
    if ($env:SW_API_REDIST -and (Test-Path (Join-Path $env:SW_API_REDIST "SolidWorks.Interop.sldworks.dll"))) { return $env:SW_API_REDIST }

    # 1. Resolve via COM ProgID LocalServer32 in Registry
    try {
        $clsid = (Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\SldWorks.Application\CLSID" -ErrorAction SilentlyContinue)."(default)"
        if ($clsid) {
            $srv = (Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\LocalServer32" -ErrorAction SilentlyContinue)."(default)"
            if ($srv) {
                $exePath = ($srv -replace '"', '' -replace '\s+/.*$', '').Trim()
                if (Test-Path $exePath) {
                    $candidate = Join-Path (Split-Path -Parent $exePath) "api\redist"
                    if (Test-Path (Join-Path $candidate "SolidWorks.Interop.sldworks.dll")) { return $candidate }
                }
            }
        }
    } catch {}

    # 2. Resolve via HKLM SolidWorks Setup keys (newest version first)
    try {
        $keys = Get-ChildItem "HKLM:\SOFTWARE\SolidWorks" -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -like "SOLIDWORKS *" } | Sort-Object PSChildName -Descending
        foreach ($k in $keys) {
            $setup = Get-ItemProperty (Join-Path $k.PSPath "Setup") -ErrorAction SilentlyContinue
            if ($setup."SolidWorks Folder") {
                $candidate = Join-Path $setup."SolidWorks Folder" "api\redist"
                if (Test-Path (Join-Path $candidate "SolidWorks.Interop.sldworks.dll")) { return $candidate }
            }
        }
    } catch {}

    # 3. Scan common install paths across local fixed drives
    $drives = Get-PSDrive -PSProvider FileSystem | Where-Object { $_.Root -match '^[C-Z]:\\$' } | ForEach-Object { $_.Root }
    foreach ($d in $drives) {
        $patterns = @(
            "${d}Program Files\SOLIDWORKS Corp\SOLIDWORKS*\api\redist",
            "${d}SOLIDWORKS Corp\SOLIDWORKS*\api\redist",
            "${d}SW*\SOLIDWORKS*\api\redist",
            "${d}SolidWorks*\SOLIDWORKS*\api\redist"
        )
        foreach ($pat in $patterns) {
            $hit = Get-Item $pat -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
            if ($hit -and (Test-Path (Join-Path $hit.FullName "SolidWorks.Interop.sldworks.dll"))) { return $hit.FullName }
        }
    }
    return $null
}

function Find-AutoCadDir {
    param([string]$Hint)
    if ($Hint -and (Test-Path (Join-Path $Hint "Autodesk.AutoCAD.Interop.dll"))) { return $Hint }
    if ($env:ACAD_DIR -and (Test-Path (Join-Path $env:ACAD_DIR "Autodesk.AutoCAD.Interop.dll"))) { return $env:ACAD_DIR }

    # 1. Resolve via COM ProgID LocalServer32 in Registry
    try {
        $clsid = (Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\AutoCAD.Application\CLSID" -ErrorAction SilentlyContinue)."(default)"
        if ($clsid) {
            $srv = (Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\LocalServer32" -ErrorAction SilentlyContinue)."(default)"
            if ($srv) {
                $exePath = ($srv -replace '"', '' -replace '\s+/.*$', '').Trim()
                if (Test-Path $exePath) {
                    $dir = Split-Path -Parent $exePath
                    if (Test-Path (Join-Path $dir "Autodesk.AutoCAD.Interop.dll")) { return $dir }
                }
            }
        }
    } catch {}

    # 2. Resolve via HKLM Autodesk AutoCAD Registry keys
    try {
        $vers = Get-ChildItem "HKLM:\SOFTWARE\Autodesk\AutoCAD" -ErrorAction SilentlyContinue | Sort-Object PSChildName -Descending
        foreach ($v in $vers) {
            $prods = Get-ChildItem $v.PSPath -ErrorAction SilentlyContinue
            foreach ($p in $prods) {
                $loc = (Get-ItemProperty $p.PSPath -ErrorAction SilentlyContinue).AcadLocation
                if ($loc -and (Test-Path (Join-Path $loc "Autodesk.AutoCAD.Interop.dll"))) { return $loc }
            }
        }
    } catch {}

    # 3. Scan common install paths across local fixed drives
    $drives = Get-PSDrive -PSProvider FileSystem | Where-Object { $_.Root -match '^[C-Z]:\\$' } | ForEach-Object { $_.Root }
    foreach ($d in $drives) {
        $patterns = @(
            "${d}Program Files\Autodesk\AutoCAD *",
            "${d}Autodesk\AutoCAD *",
            "${d}CAD*\AutoCAD *"
        )
        foreach ($pat in $patterns) {
            $hit = Get-Item $pat -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
            if ($hit -and (Test-Path (Join-Path $hit.FullName "Autodesk.AutoCAD.Interop.dll"))) { return $hit.FullName }
        }
    }
    return $null
}

if (-not (Test-Path $bin)) { New-Item -ItemType Directory -Path $bin -Force | Out-Null }

$builtSw = $false
$builtAcad = $false

if (-not $OnlyAcad) {
    $resolvedSw = Find-SolidWorksRedist -Hint $SwRedist
    if ($resolvedSw) {
        Write-Output "[SW] Found SolidWorks Interop -> $resolvedSw"
        Copy-Item "$resolvedSw\SolidWorks.Interop.sldworks.dll", "$resolvedSw\SolidWorks.Interop.swconst.dll" $bin -Force
        Write-Output "[SW] Compiling SwCore.dll + SwEngine.exe..."
        & $csc /nologo /target:library `
            /r:"$bin\SolidWorks.Interop.sldworks.dll" `
            /r:"$bin\SolidWorks.Interop.swconst.dll" `
            /r:"System.Drawing.dll" `
            /out:"$bin\SwCore.dll" `
            "$swSrc\SwCore.cs"
        if ($LASTEXITCODE -ne 0) { throw "SwCore.dll build failed" }

        & $csc /nologo /target:exe `
            /r:"$bin\SolidWorks.Interop.sldworks.dll" `
            /r:"$bin\SolidWorks.Interop.swconst.dll" `
            /r:"$bin\SwCore.dll" `
            /r:"System.Drawing.dll" `
            /r:"System.Web.Extensions.dll" `
            /out:"$bin\SwEngine.exe" `
            "$swSrc\SwEngine.cs"
        if ($LASTEXITCODE -ne 0) { throw "SwEngine.exe build failed" }
        $builtSw = $true
    } else {
        Write-Warning "[SW] SolidWorks Interop not detected automatically. Pass -SwRedist '<path>\api\redist' if SolidWorks is installed."
    }
}

if (-not $OnlySw) {
    $resolvedAcad = Find-AutoCadDir -Hint $AcadDir
    if ($resolvedAcad) {
        Write-Output "[CAD] Found AutoCAD Interop -> $resolvedAcad"
        Copy-Item "$resolvedAcad\Autodesk.AutoCAD.Interop.dll", "$resolvedAcad\Autodesk.AutoCAD.Interop.Common.dll" $bin -Force
        Write-Output "[CAD] Compiling AcadCore.dll + AcadEngine.exe..."
        & $csc /nologo /target:library `
            /r:"Microsoft.CSharp.dll" `
            /r:"System.Core.dll" `
            /r:"System.Drawing.dll" `
            /r:"$bin\Autodesk.AutoCAD.Interop.dll" `
            /r:"$bin\Autodesk.AutoCAD.Interop.Common.dll" `
            /out:"$bin\AcadCore.dll" `
            "$acSrc\AcadCore.cs"
        if ($LASTEXITCODE -ne 0) { throw "AcadCore.dll build failed" }

        & $csc /nologo /target:exe `
            /r:"Microsoft.CSharp.dll" `
            /r:"System.Core.dll" `
            /r:"System.Drawing.dll" `
            /r:"System.Web.Extensions.dll" `
            /r:"$bin\Autodesk.AutoCAD.Interop.dll" `
            /r:"$bin\Autodesk.AutoCAD.Interop.Common.dll" `
            /r:"$bin\AcadCore.dll" `
            /out:"$bin\AcadEngine.exe" `
            "$acSrc\AcadEngine.cs"
        if ($LASTEXITCODE -ne 0) { throw "AcadEngine.exe build failed" }
        $builtAcad = $true
    } else {
        Write-Warning "[CAD] AutoCAD Interop not detected automatically. Pass -AcadDir '<path>\AutoCAD 20xx' if AutoCAD is installed."
    }
}

if (-not $builtSw -and -not $builtAcad) {
    throw "Neither SolidWorks nor AutoCAD was detected. Specify -SwRedist and/or -AcadDir."
}

Write-Output "[DONE] Built -> SolidWorks=$builtSw, AutoCAD=$builtAcad | Output: $bin"
