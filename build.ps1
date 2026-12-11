# Builds every utility with the C# compiler that ships with Windows (.NET Framework 4.x). No SDK needed.
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc" }

$refs = '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Core.dll', '/r:System.Web.Extensions.dll'
$targets = @(
    @{ Src = 'side-blackout\SideBlackout.cs'; Out = 'side-blackout\SideBlackout.exe' },
    @{ Src = 'game-affinity\GameAffinity.cs'; Out = 'game-affinity\GameAffinity.exe' }
)
foreach ($t in $targets) {
    & $csc /nologo /target:winexe /optimize+ "/out:$PSScriptRoot\$($t.Out)" @refs "$PSScriptRoot\$($t.Src)"
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $($t.Src)" }
    "Built $($t.Out)"
}
