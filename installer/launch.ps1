# Spotify Stretch launcher (installed copy).
# Opens the Spotify web player in its own window, in a Chrome profile of its own that has the
# Faster / Slower extension. Chrome drops unpacked extensions from a profile when it restarts
# itself, so before opening the window this checks the profile and, if the extension is missing
# or off, puts it back (developer mode on, load unpacked, Alt+Shift+S).
# Run with -ForceReload to redo that repair even when the profile looks fine.
param([switch]$ForceReload, [string[]]$Extra = @())

$ErrorActionPreference = 'Stop'
$cfg     = Get-Content (Join-Path $PSScriptRoot 'config.json') -Raw | ConvertFrom-Json
$ExtDir  = Join-Path $PSScriptRoot 'extension'
$ExtId   = $cfg.extensionId
$UserDir = [Environment]::ExpandEnvironmentVariables($cfg.profileDir)
$Port    = 9333
$Log     = Join-Path $UserDir '..\launch.log'

function Find-Chrome {
  $c = @((Join-Path ${env:ProgramFiles} 'Google\Chrome\Application\chrome.exe'),
         (Join-Path ${env:ProgramFiles(x86)} 'Google\Chrome\Application\chrome.exe'),
         (Join-Path ${env:LOCALAPPDATA} 'Google\Chrome\Application\chrome.exe'))
  foreach ($p in $c) { if (Test-Path $p) { return $p } }
  try { return (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe').'(default)' } catch {}
  try { return (Get-ItemProperty 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe').'(default)' } catch {}
  return $null
}

New-Item -ItemType Directory -Force $UserDir | Out-Null
function Write-Log($m) { "$(Get-Date -Format s)  $m" | Add-Content $Log }

$Chrome = Find-Chrome
if (-not $Chrome) {
  Add-Type -AssemblyName System.Windows.Forms
  [System.Windows.Forms.MessageBox]::Show('Spotify Stretch needs Google Chrome. Install Chrome, then open Spotify Stretch again.', 'Spotify Stretch') | Out-Null
  exit 1
}

$Base    = @("--user-data-dir=`"$UserDir`"", '--no-first-run', '--no-default-browser-check',
             "--allowlisted-extension-id=$ExtId", '--test-type')
$AppArgs = $Base + @('--start-maximized', '--app=https://open.spotify.com/') + $Extra

function Test-Healthy {
  $f = Join-Path $UserDir 'Default\Secure Preferences'
  if (-not (Test-Path $f)) { return $false }
  try { $j = Get-Content $f -Raw | ConvertFrom-Json } catch { return $false }
  $e = $j.extensions.settings.$ExtId
  if (-not $e -or $e.path -ne $ExtDir) { return $false }
  if ($e.disable_reasons -and $e.disable_reasons -ne 0) { return $false }
  if ($e.state -eq 0) { return $false }
  return [bool]$j.extensions.ui.developer_mode
}

function Get-ProfileProcs {
  Get-CimInstance Win32_Process -Filter "name='chrome.exe'" |
    Where-Object { $_.CommandLine -like "*$UserDir*" }
}

function Stop-ProfileChrome {
  $main = Get-ProfileProcs | Where-Object { $_.CommandLine -notmatch '--type=' }
  for ($i = 0; $i -lt 20 -and (Get-ProfileProcs); $i++) {
    foreach ($p in $main) { try { (Get-Process -Id $p.ProcessId).CloseMainWindow() | Out-Null } catch {} }
    Start-Sleep -Milliseconds 500
  }
  Get-ProfileProcs | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  Start-Sleep 1
}

function Open-Cdp($url) {
  $ws = New-Object System.Net.WebSockets.ClientWebSocket
  $ws.ConnectAsync([Uri]$url, [Threading.CancellationToken]::None).Wait()
  $ws
}
function Send-Cdp($ws, $id, $method, $params) {
  $m = @{ id = $id; method = $method; params = $params } | ConvertTo-Json -Depth 6 -Compress
  $b = [Text.Encoding]::UTF8.GetBytes($m)
  $ws.SendAsync([ArraySegment[byte]]$b, 'Text', $true, [Threading.CancellationToken]::None).Wait()
  $buf = New-Object byte[] 1048576
  do {
    $sb = ''
    do { $r = $ws.ReceiveAsync([ArraySegment[byte]]$buf, [Threading.CancellationToken]::None).Result
         $sb += [Text.Encoding]::UTF8.GetString($buf, 0, $r.Count) } until ($r.EndOfMessage)
    $o = $sb | ConvertFrom-Json
  } until ($o.id -eq $id)
  $o
}
function Invoke-Page($ws, $id, $expr) {
  $o = Send-Cdp $ws $id 'Runtime.evaluate' @{ expression = $expr; awaitPromise = $true; returnByValue = $true; userGesture = $true }
  $o.result.result.value
}

function Repair-Extension {
  Write-Log 'extension missing or disabled - repairing'
  Stop-ProfileChrome
  Start-Process $Chrome -ArgumentList ($Base + @("--remote-debugging-port=$Port", '--remote-allow-origins=http://127.0.0.1', 'about:blank'))
  $ok = $false
  for ($i = 0; $i -lt 60 -and -not $ok; $i++) {
    try { Invoke-RestMethod "http://127.0.0.1:$Port/json/version" -TimeoutSec 1 | Out-Null; $ok = $true } catch { Start-Sleep -Milliseconds 500 }
  }
  if (-not $ok) { throw 'Chrome debug port never came up' }

  $t = Invoke-RestMethod -Method Put "http://127.0.0.1:$Port/json/new?chrome://extensions"
  Start-Sleep 2
  $ws = Open-Cdp $t.webSocketDebuggerUrl
  try {
    Invoke-Page $ws 1 "new Promise(r=>chrome.developerPrivate.updateProfileConfiguration({inDeveloperMode:true},()=>r(1)))" | Out-Null
    $have = Invoke-Page $ws 2 "new Promise(r=>chrome.developerPrivate.getExtensionsInfo({includeDisabled:true,includeTerminated:true},x=>r(JSON.stringify(x.filter(e=>e.id=='$ExtId').map(e=>e.state)))))"
    Write-Log "before: $have"
    if ($have -notmatch 'ENABLED' -and $have -match '"') {
      Invoke-Page $ws 3 "new Promise(r=>chrome.developerPrivate.updateExtensionConfiguration({extensionId:'$ExtId'},()=>chrome.management.setEnabled('$ExtId',true,()=>r(1))))" | Out-Null
    }
    $have = Invoke-Page $ws 4 "new Promise(r=>chrome.developerPrivate.getExtensionsInfo({includeDisabled:true},x=>r(JSON.stringify(x.filter(e=>e.id=='$ExtId'&&e.state=='ENABLED').length))))"
    if ($have -ne '1' -or $ForceReload) {
      # Load unpacked: Chrome shows a folder picker; a background job fills it in.
      $job = Start-Job -ArgumentList $ExtDir {
        param($dir)
        Add-Type @'
using System; using System.Runtime.InteropServices; using System.Text;
public class W {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr h, int id);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, string l);
  [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, IntPtr l);
  public static IntPtr Find() { IntPtr f = IntPtr.Zero; EnumWindows((h,l)=>{ var s=new StringBuilder(64); GetClassName(h,s,64); if(s.ToString()=="#32770" && IsWindowVisible(h) && GetDlgItem(h,1152)!=IntPtr.Zero){ f=h; return false;} return true; }, IntPtr.Zero); return f; }
}
'@
        for ($i = 0; $i -lt 60; $i++) {
          $h = [W]::Find()
          if ($h -ne [IntPtr]::Zero) {
            Start-Sleep -Milliseconds 500
            [W]::SendMessage([W]::GetDlgItem($h, 1152), 0x000C, [IntPtr]::Zero, $dir) | Out-Null
            Start-Sleep -Milliseconds 300
            [W]::SendMessage([W]::GetDlgItem($h, 1), 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
            Start-Sleep -Milliseconds 800
            $h2 = [W]::Find()
            if ($h2 -ne [IntPtr]::Zero) { [W]::SendMessage([W]::GetDlgItem($h2, 1), 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null }
            return 'dialog handled'
          }
          Start-Sleep -Milliseconds 500
        }
        'no dialog'
      }
      Start-Sleep 1
      Invoke-Page $ws 5 "new Promise(r=>chrome.developerPrivate.loadUnpacked({failQuietly:false},()=>r(1)))" | Out-Null
      Write-Log "load unpacked: $(Receive-Job $job -Wait -AutoRemoveJob)"
    }
    Invoke-Page $ws 6 "new Promise(r=>chrome.developerPrivate.updateExtensionCommand({extensionId:'$ExtId',commandName:'toggle',keybinding:'Alt+Shift+S'},()=>r(1)))" | Out-Null
    $after = Invoke-Page $ws 7 "new Promise(r=>chrome.developerPrivate.getExtensionsInfo({includeDisabled:true},x=>r(JSON.stringify(x.map(e=>[e.id,e.state,e.location])))))"
    Write-Log "after: $after"
  } finally { $ws.Dispose() }

  # Close cleanly so the repaired settings are written to disk.
  $v = Invoke-RestMethod "http://127.0.0.1:$Port/json/version"
  $bw = Open-Cdp $v.webSocketDebuggerUrl
  try { Send-Cdp $bw 1 'Browser.close' @{} | Out-Null } catch {}
  for ($i = 0; $i -lt 20 -and (Get-ProfileProcs); $i++) { Start-Sleep -Milliseconds 500 }
  Stop-ProfileChrome
}

try {
  if ($ForceReload -or -not (Test-Healthy)) { Repair-Extension }
} catch { Write-Log "repair failed: $_" }

if ($env:SPOTIFY_STRETCH_NO_WINDOW) { exit 0 }   # used by tests: repair only
Start-Process $Chrome -ArgumentList $AppArgs
