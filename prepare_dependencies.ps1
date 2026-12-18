$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$Lib = Join-Path $ProjectRoot "lib"
$Temp = Join-Path $env:TEMP "terrablind-nuget-deps"

New-Item -ItemType Directory -Force -Path $Lib, $Temp | Out-Null

function Install-NuGetDll {
    param(
        [string]$Package,
        [string]$Version,
        [string]$DllName
    )

    $id = $Package.ToLowerInvariant()
    $pkgDir = Join-Path $Temp "$id.$Version"
    $nupkg = Join-Path $Temp "$id.$Version.nupkg"
    $url = "https://api.nuget.org/v3-flatcontainer/$id/$Version/$id.$Version.nupkg"

    Write-Host "Downloading $Package $Version ..."
    Invoke-WebRequest -Uri $url -OutFile $nupkg
    if (Test-Path $pkgDir) { Remove-Item $pkgDir -Recurse -Force }
    # NuGet packages are ZIP archives, but Expand-Archive requires a .zip extension.
    $zipCopy = Join-Path $Temp "$id.$Version.zip"
    Copy-Item $nupkg $zipCopy -Force
    Expand-Archive -LiteralPath $zipCopy -DestinationPath $pkgDir -Force
    Remove-Item $zipCopy -Force

    $dll = Get-ChildItem -Path (Join-Path $pkgDir "lib") -Filter $DllName -Recurse |
        Where-Object { $_.FullName -match '\\(net8\.0|netstandard2\.0)\\' } |
        Sort-Object { if ($_.FullName -match '\\net8\.0\\') { 0 } else { 1 } } |
        Select-Object -First 1

    if (-not $dll) {
        throw "Could not find compatible $DllName inside NuGet package $Package $Version."
    }

    Copy-Item $dll.FullName (Join-Path $Lib $DllName) -Force
    Write-Host "Installed $DllName"
}

Install-NuGetDll -Package "Jint" -Version "4.17.0" -DllName "Jint.dll"
Install-NuGetDll -Package "Acornima" -Version "1.7.0" -DllName "Acornima.dll"

Write-Host ""
Write-Host "TerraBlind dependencies are ready:"
Get-ChildItem $Lib -Filter "*.dll" | Select-Object Name, Length
Write-Host ""
Write-Host "Now return to tModLoader and press Build + Reload."
