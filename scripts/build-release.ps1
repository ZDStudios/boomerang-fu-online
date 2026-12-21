<#
  Builds the one-click release:  dist\BoomerangFuOnline-v<version>.zip
    - compiles the plugin (needs the game installed: it references the game's DLLs)
    - compiles the relay server (needs Go) to bfrelay.exe: bundled for Quick Play, and also a release asset
    - fetches a pristine BepInEx 5 (cached in build\cache)
    - packs BepInEx + plugin + server guide into installer\payload.zip, embedded in the setup exe
    - builds BoomerangFuOnline-Setup.exe and zips it with the README and the server source
#>
param([string]$Version = '0.4.0')
$ErrorActionPreference = 'Stop'
$root  = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$build = Join-Path $root 'build'; $stage = Join-Path $build 'stage'; $cache = Join-Path $build 'cache'; $dist = Join-Path $root 'dist'
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage, $cache, $dist | Out-Null

Write-Host '0/5 building relay (bfrelay.exe)'
$relay = Join-Path $build 'bfrelay.exe'
Push-Location (Join-Path $root 'server')
try {
  $env:GOOS = 'windows'; $env:GOARCH = 'amd64'; $env:CGO_ENABLED = '0'
  go build -trimpath -ldflags '-s -w' -o $relay .
  if ($LASTEXITCODE -ne 0) { throw 'relay build failed' }
} finally { Remove-Item Env:GOOS, Env:GOARCH, Env:CGO_ENABLED -ErrorAction SilentlyContinue; Pop-Location }

Write-Host '1/5 building plugin'
dotnet build (Join-Path $root 'plugin') -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'plugin build failed' }

Write-Host '2/5 BepInEx'
$bepZip = Get-ChildItem $cache -Filter 'BepInEx_win_x64_5*.zip' -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $bepZip) {
  $rels = Invoke-RestMethod 'https://api.github.com/repos/BepInEx/BepInEx/releases' -Headers @{ 'User-Agent' = 'bf-online-build' }
  foreach ($r in $rels) {
    if ($r.prerelease -or $r.tag_name -notmatch '^v5\.') { continue }
    $a = $r.assets | Where-Object { $_.name -match '^BepInEx_win_x64_5\..*\.zip$' } | Select-Object -First 1
    if ($a) { Invoke-WebRequest $a.browser_download_url -OutFile (Join-Path $cache $a.name) -Headers @{ 'User-Agent' = 'bf-online-build' }; break }
  }
  $bepZip = Get-ChildItem $cache -Filter 'BepInEx_win_x64_5*.zip' | Select-Object -First 1
}
if (-not $bepZip) { throw 'could not get BepInEx' }
Write-Host "   using $($bepZip.Name)"
Expand-Archive $bepZip.FullName -DestinationPath $stage -Force
Remove-Item (Join-Path $stage 'changelog.txt') -ErrorAction SilentlyContinue

Write-Host '3/5 staging mod files'
$plug = Join-Path $stage 'BepInEx\plugins\BoomerangFuOnline'; New-Item -ItemType Directory -Force $plug | Out-Null
Copy-Item (Join-Path $root 'plugin\bin\Release\netstandard2.1\BoomerangFuOnline.dll') $plug
Copy-Item (Join-Path $root 'SETUP-SERVER.html') $plug
Copy-Item $relay $plug   # Quick Play's local server

Write-Host '4/5 payload.zip'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$payload = Join-Path $root 'installer\payload.zip'; Remove-Item $payload -ErrorAction SilentlyContinue
$zip = [IO.Compression.ZipFile]::Open($payload, 'Create')
try {
  Get-ChildItem $stage -Recurse -File -Force | ForEach-Object {
    $rel = $_.FullName.Substring($stage.Length + 1).Replace('\', '/')
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $rel, 'Optimal') | Out-Null
  }
} finally { $zip.Dispose() }

Write-Host '5/5 installer + release zip'
dotnet build (Join-Path $root 'installer') -c Release --nologo -v q "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) { throw 'installer build failed' }
$exe = Join-Path $root 'installer\bin\Release\net48\BoomerangFuOnline-Setup.exe'
$pkg = Join-Path $build 'pkg'; Remove-Item $pkg -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $pkg | Out-Null
Copy-Item $exe $pkg
Copy-Item (Join-Path $root 'SETUP-SERVER.html') $pkg
Copy-Item (Join-Path $root 'release-README.txt') (Join-Path $pkg 'README.txt')
$srv = Join-Path $pkg 'server-source'; New-Item -ItemType Directory -Force $srv | Out-Null
foreach ($f in 'Dockerfile','docker-compose.yml','.dockerignore','go.mod','main.go','proto.go','server.go','ws.go','transport.go') { Copy-Item (Join-Path $root "server\$f") $srv }
$out = Join-Path $dist "BoomerangFuOnline-v$Version.zip"; Remove-Item $out -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $out
Copy-Item $exe $dist -Force
Copy-Item $relay $dist -Force   # attach to the GitHub release too: Quick Play falls back to downloading it from there
Write-Host "`nDone: $out"
Get-Item $out, (Join-Path $dist 'BoomerangFuOnline-Setup.exe'), (Join-Path $dist 'bfrelay.exe') | ForEach-Object { '{0}  {1:N0} KB' -f $_.Name, ($_.Length/1KB) }
