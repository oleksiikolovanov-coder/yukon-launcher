param(
    [string]$Version = "",
    [string]$Notes = "Launcher update"
)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

# 1. Optionally bump version in version.json and UpdaterEngine.cs
$verObj = Get-Content "version.json" -Raw -Encoding UTF8 | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($Version)) {
    $parts = $verObj.version.Split('.')
    $parts[2] = ([int]$parts[2] + 1).ToString()
    $Version = $parts -join '.'
}
Write-Host "=== Publishing YukonRP Launcher v$Version ===" -ForegroundColor Cyan

# Update version constant in src\UpdaterEngine.cs
$ue = Get-Content "src\UpdaterEngine.cs" -Raw -Encoding UTF8
$ue = $ue -replace 'CurrentLauncherVersion = "[^"]+";', "CurrentLauncherVersion = `"$Version`";"
Set-Content "src\UpdaterEngine.cs" $ue -Encoding UTF8 -NoNewline

# Update version.json
$verObj.version = $Version
$verObj.notes = $Notes
$verObj | ConvertTo-Json -Depth 4 | Set-Content "version.json" -Encoding UTF8

# 2. Build YukonRPLauncher.exe + dist\YukonRPLauncher_Setup.exe
cmd /c build.bat
if ($LASTEXITCODE -ne 0) { throw "build.bat failed!" }

# 3. Commit and push to GitHub (oleksiikolovanov-coder/yukon-launcher)
git add -A
$status = git status --porcelain
if ($status) {
    git commit -m "Release launcher v$Version - $Notes"
}
git push origin main

# 4. Create GitHub Release and upload YukonRPLauncher.exe + YukonRPLauncher_Setup.exe
$tag = "v$Version"
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
gh release view $tag --repo oleksiikolovanov-coder/yukon-launcher 2>$null | Out-Null
$hasRelease = ($LASTEXITCODE -eq 0)
$ErrorActionPreference = $prevEap
if ($hasRelease) {
    gh release upload $tag "YukonRPLauncher.exe" "dist\YukonRPLauncher_Setup.exe" --clobber --repo oleksiikolovanov-coder/yukon-launcher
} else {
    gh release create $tag "YukonRPLauncher.exe" "dist\YukonRPLauncher_Setup.exe" --title "YukonRP Launcher $tag" --notes $Notes --repo oleksiikolovanov-coder/yukon-launcher
}

Write-Host "`n[OK] Published YukonRP Launcher $tag to GitHub!" -ForegroundColor Green
Write-Host "Players' launchers will auto-update on next launch." -ForegroundColor Green
