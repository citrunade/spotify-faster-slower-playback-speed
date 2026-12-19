# Builds dist\SpotifyStretchSetup-<version>.exe: one file that installs the Spotify Stretch app
# window (its own Chrome profile + the Faster / Slower extension + Start menu / desktop shortcuts)
# for the current Windows user, and adds an uninstaller to Installed apps.
#
# The installed extension copy gets the public key in installer\extension-key.txt, so Chrome gives
# it the same ID on every PC wherever it is installed. Compiled with the C# compiler that ships
# with Windows; nothing to download.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$inst = Join-Path $root 'installer'
$files = @(
  'service-worker.js', 'offscreen.html', 'offscreen.js', 'audio-chain.js', 'drum-tail-worklet.js',
  'page-rate.js', 'content.js', 'history.js', 'history-render.js',
  'popup.html', 'popup.js', 'popup.css',
  'lib\SignalsmithStretch.mjs', 'lib\LICENSE-SignalsmithStretch.txt',
  'icons\16.png', 'icons\32.png', 'icons\48.png', 'icons\128.png'
)

$manifestRaw = Get-Content (Join-Path $root 'manifest.json') -Raw
$manifest = $manifestRaw | ConvertFrom-Json
$version = $manifest.version
$key = (Get-Content (Join-Path $inst 'extension-key.txt') -Raw).Trim()

# Extension ID = first 16 bytes of SHA-256 of the key, written with the letters a-p.
$hash = (New-Object System.Security.Cryptography.SHA256Managed).ComputeHash([Convert]::FromBase64String($key))
$extId = -join ($hash[0..15] | ForEach-Object { [char](97 + ($_ -shr 4)); [char](97 + ($_ -band 15)) })

$work = Join-Path $env:TEMP "spotify-stretch-build-$PID"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null
try {
  # --- icon: the extension's PNGs packed into one .ico ---
  $ico = Join-Path $work 'app.ico'
  $pngs = 16, 32, 48, 128 | ForEach-Object { , [IO.File]::ReadAllBytes((Join-Path $root "icons\$_.png")) }
  $sizes = 16, 32, 48, 128
  $ms = New-Object IO.MemoryStream
  $bw = New-Object IO.BinaryWriter $ms
  $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$pngs.Count)
  $offset = 6 + 16 * $pngs.Count
  for ($i = 0; $i -lt $pngs.Count; $i++) {
    $bw.Write([byte]$sizes[$i]); $bw.Write([byte]$sizes[$i]); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
  }
  foreach ($p in $pngs) { $bw.Write($p) }
  $bw.Flush(); [IO.File]::WriteAllBytes($ico, $ms.ToArray())

  # --- payload.zip ---
  $zipPath = Join-Path $work 'payload.zip'
  Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
  $zip = [IO.Compression.ZipFile]::Open($zipPath, 'Create')
  try {
    foreach ($f in $files) {
      $src = Join-Path $root $f
      if (-not (Test-Path $src)) { throw "Missing file: $f" }
      [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $src, 'extension/' + ($f -replace '\\', '/'), 'Optimal') | Out-Null
    }
    # manifest.json with the key added right after the version line, rest untouched.
    $m = $manifestRaw -replace '("version"\s*:\s*"[^"]*",)', "`$1`r`n  `"key`": `"$key`","
    if ($m -eq $manifestRaw) { throw 'Could not add the key to manifest.json' }
    $e = $zip.CreateEntry('extension/manifest.json'); $w = New-Object IO.StreamWriter($e.Open(), (New-Object Text.UTF8Encoding $false)); $w.Write($m); $w.Dispose()
    $cfg = @{ extensionId = $extId; profileDir = '%LOCALAPPDATA%\Spotify Stretch\Profile'; version = $version } | ConvertTo-Json
    $e = $zip.CreateEntry('config.json'); $w = New-Object IO.StreamWriter($e.Open(), (New-Object Text.UTF8Encoding $false)); $w.Write($cfg); $w.Dispose()
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $inst 'launch.ps1'), 'launch.ps1', 'Optimal') | Out-Null
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $ico, 'app.ico', 'Optimal') | Out-Null
  } finally { $zip.Dispose() }

  # --- compile ---
  $info = Join-Path $work 'AssemblyInfo.cs'
  @"
[assembly: System.Reflection.AssemblyTitle("Spotify Stretch Setup")]
[assembly: System.Reflection.AssemblyProduct("Spotify Stretch")]
[assembly: System.Reflection.AssemblyVersion("$version.0")]
[assembly: System.Reflection.AssemblyFileVersion("$version.0")]
"@ | Set-Content $info -Encoding UTF8
  $mf = Join-Path $work 'app.manifest'
  @'
<?xml version="1.0" encoding="utf-8"?>
<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1">
  <assemblyIdentity version="1.0.0.0" name="SpotifyStretch.Setup"/>
  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v2"><security><requestedPrivileges xmlns="urn:schemas-microsoft-com:asm.v3">
    <requestedExecutionLevel level="asInvoker" uiAccess="false"/></requestedPrivileges></security></trustInfo>
  <application xmlns="urn:schemas-microsoft-com:asm.v3"><windowsSettings>
    <dpiAware xmlns="http://schemas.microsoft.com/SMI/2005/WindowsSettings">true</dpiAware></windowsSettings></application>
</assembly>
'@ | Set-Content $mf -Encoding UTF8

  $dist = Join-Path $root 'dist'
  New-Item -ItemType Directory -Force $dist | Out-Null
  $out = Join-Path $dist "SpotifyStretchSetup-$version.exe"
  $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
  $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
  & $csc /nologo /target:winexe /optimize+ "/out:$out" "/win32icon:$ico" "/win32manifest:$mf" `
    "/resource:$zipPath,payload.zip" /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Management.dll `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll "/lib:$fw" (Join-Path $inst 'Setup.cs') $info
  if ($LASTEXITCODE -ne 0) { throw "C# compiler failed ($LASTEXITCODE)" }
  Write-Host "Built $out ($([math]::Round((Get-Item $out).Length / 1KB)) KB), extension ID $extId"
} finally { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
