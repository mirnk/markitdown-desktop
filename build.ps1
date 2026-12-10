param(
    [switch]$Development,
    [string]$InnoSetup
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$project = $PSScriptRoot
$source = Join-Path $project 'src'
$program = Get-Content -LiteralPath (Join-Path $source 'Program.cs') -Raw
if ($program -notmatch 'const string Version = "([0-9]+\.[0-9]+\.[0-9]+)"') {
    throw 'Set the release version in src\Program.cs.'
}
$version = $Matches[1]
$releaseName = "MarkItDown-Desktop-$version"
$portableName = "$releaseName-portable-win-x64.exe"
$setupName = "$releaseName-setup-win-x64"
$workRoot = Join-Path $env:LOCALAPPDATA 'Temp\opencode'
if (-not (Test-Path -LiteralPath $workRoot)) {
    $workRoot = [IO.Path]::GetTempPath()
}
$work = Join-Path $workRoot 'markitdown-desktop-build'
$assets = Join-Path $work 'assets'
New-Item -ItemType Directory -Force -Path $assets | Out-Null

function Get-BuildAsset([string]$Name, [string]$Url, [string]$Sha256) {
    $path = Join-Path $assets $Name
    if ((Test-Path -LiteralPath $path) -and (Get-FileHash -LiteralPath $path).Hash -eq $Sha256) {
        return $path
    }

    $download = "$path.$([Guid]::NewGuid().ToString('N')).download"
    try {
        Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $download -TimeoutSec 120
        if ((Get-FileHash -LiteralPath $download).Hash -ne $Sha256) {
            throw "Unexpected SHA-256 for $Name."
        }
        Move-Item -LiteralPath $download -Destination $path -Force
    }
    finally {
        if (Test-Path -LiteralPath $download) {
            Remove-Item -LiteralPath $download
        }
    }
    return $path
}

$python = Get-BuildAsset 'python-3.13.17-embed-amd64.zip' `
    'https://www.python.org/ftp/python/3.13.17/python-3.13.17-embed-amd64.zip' `
    '9e35319bffedab8b36ad44d8f377cb4f1733bcec257a0b6d04d94f01486ddb38'
$pip = Get-BuildAsset 'pip-26.1.2-py3-none-any.whl' `
    'https://files.pythonhosted.org/packages/5d/95/6b5cb3461ea5673ba0995989746db58eb18b91b54dbf331e72f569540946/pip-26.1.2-py3-none-any.whl' `
    '382ff9f685ee3bc25864f820aa50505825f10f5458ffff07e30a6d96e5715cab'

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    throw 'The Windows .NET Framework 4.x x64 C# compiler was not found.'
}
$outputStage = Join-Path $work ('build-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $outputStage | Out-Null
$installedExe = Join-Path $outputStage 'MarkItDown-Desktop.exe'
$portableExe = Join-Path $outputStage $portableName
$manifest = Join-Path $source 'app.manifest'
$engine = Join-Path $source 'engine.py'
$folderUpdate = Join-Path $source 'folder_update.py'
$icon = Join-Path $source 'app.ico'
$explorerFormats = Join-Path $source 'explorer-formats.txt'
$files = Get-ChildItem -LiteralPath $source -Filter '*.cs' | ForEach-Object FullName
$framework = Split-Path -Parent $csc
$references = @(
    'System.Web.Extensions.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll', 'System.Net.Http.dll',
    'System.Xaml.dll', 'System.Runtime.dll', 'System.Runtime.WindowsRuntime.dll', "$framework\WPF\WindowsBase.dll",
    "$framework\WPF\PresentationCore.dll", "$framework\WPF\PresentationFramework.dll"
) | ForEach-Object { "/reference:$_" }
$winmd = 'Windows.Foundation', 'Windows.Graphics', 'Windows.Media', 'Windows.Storage',
    'Windows.Data', 'Windows.Globalization' | ForEach-Object { "/reference:$env:WINDIR\System32\WinMetadata\$_.winmd" }
$views = Get-ChildItem -LiteralPath $source -Filter '*.xaml' | ForEach-Object { "/resource:$($_.FullName),$($_.Name)" }
function Build-App([string]$Destination, [switch]$Portable) {
    $defines = @()
    if ($Portable) { $defines += '/define:PORTABLE' }
    & $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /utf8output `
        @defines @references @winmd @views "/win32manifest:$manifest" "/win32icon:$icon" "/out:$Destination" `
        "/resource:$python,python.zip" "/resource:$pip,pip.whl" "/resource:$engine,engine.py" `
        "/resource:$folderUpdate,folder_update.py" `
        "/resource:$explorerFormats,explorer-formats.txt" @files
    if ($LASTEXITCODE -ne 0) {
        throw "Compilation failed (exit code $LASTEXITCODE)."
    }
}

Build-App $installedExe
Build-App $portableExe -Portable
if ($Development) {
    Get-Item -LiteralPath $portableExe, $installedExe
    return
}

if (-not $InnoSetup) {
    $discovered = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($discovered) { $InnoSetup = $discovered.Source }
}
if (-not $InnoSetup) {
    $compilerPaths = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe')
    )
    $InnoSetup = $compilerPaths | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $InnoSetup -or -not (Test-Path -LiteralPath $InnoSetup -PathType Leaf)) {
    throw 'Install Inno Setup 6.7 or newer, or pass -InnoSetup <path to ISCC.exe>.'
}

$registryFile = Join-Path $outputStage 'explorer-registry.inc'
$verbs = foreach ($extension in Get-Content -LiteralPath $explorerFormats) {
    if ($extension -notmatch '^\.[a-z0-9]+$') { throw "Invalid shell extension: $extension" }
    "Software\Classes\SystemFileAssociations\$extension\shell\MarkItDownDesktop.Convert"
}
$verbs = @($verbs) + 'Software\Classes\Directory\shell\MarkItDownDesktop.Convert'
$registryEntries = foreach ($verb in $verbs) {
    'Root: HKCU; Subkey: "{0}"; ValueType: string; ValueName: ""; ValueData: "{{cm:ExplorerVerb}}"; Flags: uninsdeletekey' -f $verb
    'Root: HKCU; Subkey: "{0}"; ValueType: string; ValueName: "Icon"; ValueData: """{{app}}\MarkItDown-Desktop.exe"",0"' -f $verb
    'Root: HKCU; Subkey: "{0}"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Single"' -f $verb
    'Root: HKCU; Subkey: "{0}\command"; ValueType: string; ValueName: ""; ValueData: """{{app}}\MarkItDown-Desktop.exe"" --convert-here ""%1"""' -f $verb
}
[IO.File]::WriteAllLines($registryFile, [string[]]$registryEntries, [Text.Encoding]::ASCII)
$setupScript = Join-Path $project 'packaging\setup.iss'
& $InnoSetup /Q "/DAppVersion=$version" "/DProgramFile=$installedExe" "/DRegistryFile=$registryFile" `
    "/O$outputStage" "/F$setupName" $setupScript
if ($LASTEXITCODE -ne 0) {
    throw "Installer compilation failed (exit code $LASTEXITCODE)."
}

# Unicode name of the requested source backup folder; keep the script compatible with Windows PowerShell 5.1.
$backupName = -join [char[]](0x0431, 0x044d, 0x043a, 0x0430, 0x043f)
$backup = Join-Path (Join-Path $project $backupName) "v$version"
$snapshotFiles = @(Get-ChildItem -LiteralPath $source -File | ForEach-Object { "src\$($_.Name)" })
$snapshotFiles += @('build.ps1', 'README.md', 'CHANGELOG.md', 'THIRD_PARTY_NOTICES.md', 'docs\BUILD.md',
    'packaging\setup.iss', '.gitignore', '.gitattributes')
if (Test-Path -LiteralPath $backup) {
    foreach ($relative in $snapshotFiles) {
        $original = Join-Path $project $relative
        $copy = Join-Path $backup $relative
        if (-not (Test-Path -LiteralPath $copy) -or
            (Get-FileHash -LiteralPath $original).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
            $backup = "$backup-$(Get-Date -Format 'yyyyMMdd-HHmmss-fff')"
            break
        }
    }
}
if (-not (Test-Path -LiteralPath $backup)) {
    foreach ($relative in $snapshotFiles) {
        $copy = Join-Path $backup $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $copy) | Out-Null
        Copy-Item -LiteralPath (Join-Path $project $relative) -Destination $copy
    }
}

$destination = Join-Path (Join-Path $project 'release') "v$version"
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$sourceZip = Join-Path $outputStage "$releaseName-source.zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($backup, $sourceZip, [IO.Compression.CompressionLevel]::Optimal, $false)
$artifacts = @($portableExe, (Join-Path $outputStage "$setupName.exe"), $sourceZip)
Copy-Item -LiteralPath $artifacts -Destination $destination -Force
$checksums = foreach ($artifact in $artifacts) {
    $filename = Split-Path -Leaf $artifact
    $hash = (Get-FileHash -LiteralPath (Join-Path $destination $filename)).Hash.ToLowerInvariant()
    "$hash  $filename"
}
[IO.File]::WriteAllLines((Join-Path $destination 'SHA256SUMS.txt'), [string[]]$checksums, [Text.Encoding]::ASCII)
Get-ChildItem -LiteralPath $destination -File
