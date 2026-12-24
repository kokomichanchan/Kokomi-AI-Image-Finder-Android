param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug', [switch]$Install, [switch]$Test, [string[]]$Props = @(), [string]$Tools = 'W:\Android')
# Build the Android app (KokomiViewer). Needs: .NET 10 SDK with the android workload, JDK 17, Android SDK.
# -Tools: a folder with dotnet\ (portable .NET SDK), jdk\ and sdk\ (Android SDK) inside.
# The Android resource compiler (aapt2) cannot handle non-ASCII paths, so the build goes through an ASCII
# directory junction (<Tools>\src\...) that points at this checkout (every checkout has its own). Nothing is moved or copied.
# Works in both layouts:
#   - inside the Windows project (android\KokomiViewer, shared code in ..\..\src, ..\..\web, ..\..\assets)
#   - the standalone Android repository (KokomiViewer, shared code in shared\src, shared\web, shared\assets)
# -Install: also install the APK on the phone connected by USB (needs USB debugging).
# -Props: extra MSBuild properties, e.g. -Props 'KokomiWebDebug=true'
# -Test: test build (Release unless -Configuration is given): package com.kokomichan.imagefinder.test, named "Kokomi test" on the phone,
#   installs next to the real app with its own data, signed with the local debug key, no update check.
#   It uses the normal bin\<Configuration> / obj\<Configuration> folders and cleans them first (publish_android.ps1 cleans them too).
# Release builds made by this script are signed with the local debug key (for testing). Use publish_android.ps1 for the real release.
$ErrorActionPreference = 'Stop'
$env:DOTNET_ROOT = "$Tools\dotnet"
$env:JAVA_HOME = "$Tools\jdk"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$here = (Resolve-Path $PSScriptRoot).Path
if (Test-Path -LiteralPath (Join-Path $here '..\src\Models.cs')) {
  $root = (Resolve-Path (Join-Path $here '..')).Path; $rel = 'android\KokomiViewer'; $linkName = 'kokomi'
} else {
  $root = $here; $rel = 'KokomiViewer'; $linkName = 'kokomi-android'
}
# Where an existing junction points ('' = it is not a junction).
function Get-JunctionTarget([string]$Path) {
  $t = [string](@((Get-Item -LiteralPath $Path -Force).Target)[0])
  return ($t -replace '^\\\\\?\\', '').TrimEnd('\')
}
$link = "$Tools\src\$linkName"
# The junction may already be there for another checkout (this one is a copy of the project): building through it would compile
# the other checkout and write into its bin / obj. Use a junction of our own then, named after this path.
# Junctions that already exist are never changed or removed.
if ((Test-Path -LiteralPath $link) -and ((Get-JunctionTarget $link) -ne $root.TrimEnd('\'))) {
  $sha = [System.Security.Cryptography.SHA256]::Create()
  $hash = [BitConverter]::ToString($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($root.TrimEnd('\').ToLowerInvariant()))).Replace('-', '').Substring(0, 8).ToLowerInvariant()
  $link = "$Tools\src\$linkName-$hash"
}
if (-not (Test-Path -LiteralPath $link)) {
  New-Item -ItemType Directory -Force -Path "$Tools\src" | Out-Null
  cmd /c mklink /J "$link" "$root" | Out-Null
  if (-not (Test-Path -LiteralPath $link)) { throw "could not create junction $link" }
}
if ((Get-JunctionTarget $link) -ne $root.TrimEnd('\')) { throw "junction $link points at another folder, not at $root" }
"Building: $root (through $link)"
$proj = "$link\$rel\KokomiViewer.csproj"
$appId = 'com.kokomichan.imagefinder'
if ($Test) {
  if (-not $PSBoundParameters.ContainsKey('Configuration')) { $Configuration = 'Release' }
  $appId = 'com.kokomichan.imagefinder.test'
  $Props = @($Props) + @('KokomiTest=true')
}
$extra = @($Props | Where-Object { $_ } | ForEach-Object { "-p:$_" })
if ($Test) { foreach ($d in @("$here\KokomiViewer\bin\$Configuration", "$here\KokomiViewer\obj\$Configuration", "$here\KokomiViewer\bin\Test", "$here\KokomiViewer\obj\Test")) { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force } } }
& "$Tools\dotnet\dotnet.exe" build $proj -f net10.0-android -c $Configuration "-p:AndroidSdkDirectory=$Tools\sdk" "-p:JavaSdkDirectory=$Tools\jdk" @extra -nologo -v:minimal
if ($LASTEXITCODE -ne 0) { throw "build failed ($LASTEXITCODE)" }
$apk = Get-ChildItem -Path "$link\$rel\bin\$Configuration\net10.0-android" -Filter "$appId-Signed.apk" | Select-Object -First 1
"APK: $($apk.FullName) ($([math]::Round($apk.Length / 1MB, 1)) MB)"
if ($Install) {
  & "$Tools\sdk\platform-tools\adb.exe" install -r --no-incremental $apk.FullName
}
