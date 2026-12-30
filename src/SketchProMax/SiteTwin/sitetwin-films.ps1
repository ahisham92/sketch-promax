# Sketch ProMax > SiteTwin films: sets up and runs SiteTwin's film renderer on this PC, outside Revit.
# Sketch ProMax starts it hidden (SiteTwin/SiteTwinFilms.cs) with the website's address in SITETWIN_SITE and this PC's
# own token in SITETWIN_WORKER_TOKEN. Everything stays in this folder (%LOCALAPPDATA%\SketchProMax\SiteTwin); no admin
# rights are needed. The first time it downloads about 1 GB: uv, Python 3.13, Blender (bpy), IfcOpenShell, ffmpeg and
# SiteTwin's code. Then it asks the website for free films and makes them, at low priority so Revit stays quick.
# It keeps running when Revit closes (a long film can take hours). Progress: status.txt (stage TAB text); log: renderer.log.
# To stop it: the file "stop" in this folder, or end the process.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$Dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Site = $env:SITETWIN_SITE
$SetupVersion = '1'

$created = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\SketchProMax.SiteTwin', [ref]$created)
if (-not $created) { exit }
try { (Get-Process -Id $PID).PriorityClass = 'BelowNormal' } catch { }
Remove-Item (Join-Path $Dir 'stop') -ErrorAction SilentlyContinue

function Say($stage, $text) {
    try {
        Set-Content (Join-Path $Dir 'status.txt') "$stage`t$text" -Encoding UTF8
        Add-Content (Join-Path $Dir 'renderer.log') "$(Get-Date -Format s)  $text" -Encoding UTF8
    } catch { }
}
# A program's own messages go to the log. (Windows PowerShell treats a program's stderr lines as errors when they are
# redirected, so errors only count by the exit code here.)
function Invoke-Logged($exe, [string[]]$arguments) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $exe @arguments *>> (Join-Path $Dir 'renderer.log') } finally { $ErrorActionPreference = $old }
    return $LASTEXITCODE
}
function Stopped { Test-Path (Join-Path $Dir 'stop') }

function Get-Zip($url, $dest) {
    $zip = Join-Path $Dir ([IO.Path]::GetRandomFileName() + '.zip')
    Invoke-WebRequest $url -OutFile $zip -UseBasicParsing
    if (Test-Path $dest) { Remove-Item -Recurse -Force $dest }
    Expand-Archive $zip $dest
    Remove-Item $zip
}

function Update-Code {
    $tmp = Join-Path $Dir 'code-dl'
    Get-Zip 'https://github.com/ahisham92/SiteTwin/archive/refs/heads/main.zip' $tmp
    $inner = Get-ChildItem $tmp -Directory | Select-Object -First 1
    $code = Join-Path $Dir 'code'
    if (Test-Path $code) { Remove-Item -Recurse -Force $code }
    Move-Item $inner.FullName $code
    Remove-Item -Recurse -Force $tmp
}

if (-not $Site -or -not $env:SITETWIN_WORKER_TOKEN) { Say 'error' 'Not connected to the SiteTwin website yet.'; exit 1 }

$python = Join-Path $Dir 'venv\Scripts\python.exe'
$ff = Join-Path $Dir 'ffmpeg'
$done = Join-Path $Dir 'setup.done'
try {
    if (-not (Test-Path $done) -or (Get-Content $done) -ne $SetupVersion) {
        Say 'setup' 'Setting up (1 of 4): the Python installer'
        Get-Zip 'https://github.com/astral-sh/uv/releases/latest/download/uv-x86_64-pc-windows-msvc.zip' (Join-Path $Dir 'uv')
        $uv = Get-ChildItem (Join-Path $Dir 'uv') -Recurse -Filter uv.exe | Select-Object -First 1 -ExpandProperty FullName
        $env:UV_PYTHON_INSTALL_DIR = Join-Path $Dir 'python'
        $env:UV_CACHE_DIR = Join-Path $Dir 'cache'
        if (Stopped) { exit }

        Say 'setup' 'Setting up (2 of 4): Python and Blender, the biggest step (a few minutes)'
        if (-not (Test-Path $python)) {
            if (Invoke-Logged $uv @('venv', '--python', '3.13', (Join-Path $Dir 'venv'))) { throw 'Python could not be installed.' }
        }
        if (Invoke-Logged $uv @('pip', 'install', '--python', $python, 'bpy==5.2.3', 'ifcopenshell>=0.8', 'numpy', 'pillow', 'flask')) { throw 'Blender could not be installed.' }
        if (Stopped) { exit }

        Say 'setup' 'Setting up (3 of 4): ffmpeg, which joins the frames into the film'
        if (-not (Test-Path (Join-Path $ff 'ffmpeg.exe'))) {
            Get-Zip 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip' (Join-Path $Dir 'ffmpeg-dl')
            New-Item -ItemType Directory -Force $ff | Out-Null
            Get-ChildItem (Join-Path $Dir 'ffmpeg-dl') -Recurse -Filter *.exe | Where-Object { $_.Name -in 'ffmpeg.exe', 'ffprobe.exe' } | Copy-Item -Destination $ff
            Remove-Item -Recurse -Force (Join-Path $Dir 'ffmpeg-dl')
        }

        Say 'setup' 'Setting up (4 of 4): SiteTwin itself'
        Update-Code
        Set-Content $done $SetupVersion
    }
} catch {
    Say 'error' "The setup stopped: $($_.Exception.Message) Press Start to try again."
    exit 1
}

$env:PATH = $ff + ';' + $env:PATH
$env:PYTHONPATH = Join-Path $Dir 'code'
$env:SITETWIN_WORK_DIR = Join-Path $Dir 'work'
$env:SITETWIN_ASSET_CACHE = Join-Path $Dir 'assets'
$env:PYTHONUNBUFFERED = '1'
$first = $true
while (-not (Stopped)) {
    # the newest SiteTwin each time the renderer starts again (the copy here is kept when GitHub can't be reached)
    if (-not $first) { try { Update-Code } catch { } }
    $first = $false
    Say 'running' 'Waiting for films from the SiteTwin website'
    $p = Start-Process -FilePath $python -ArgumentList @('-m', 'sitetwin_worker', 'serve', '--site', $Site, '--engine', 'free') `
        -WorkingDirectory $Dir -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $Dir 'worker.log') -RedirectStandardError (Join-Path $Dir 'worker-errors.log')
    try { $p.PriorityClass = 'BelowNormal' } catch { }
    Set-Content (Join-Path $Dir 'worker.pid') $p.Id
    while (-not $p.HasExited) {
        if (Stopped) { try { $p.Kill() } catch { }; break }
        Start-Sleep 3
    }
    if (Stopped) { break }
    Say 'running' 'The renderer stopped; it starts again in 30 seconds'
    Start-Sleep 30
}
Say 'off' 'Stopped'
