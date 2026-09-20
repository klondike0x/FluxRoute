<#
    Подготовка официального движка Flowseal для релизного пакета.

    Движок фиксируется по хешу: installer/flowseal-pin.json содержит версию, имя архива и
    SHA-256 официального релиза Flowseal. Скачанный архив обязательно сверяется с этим хешем,
    иначе сборка релиза падает (ревью 1.7.2, пункт о безопасности обновлений).

    Локальная сборка с непроверенным движком возможна только осознанно: -AllowUnpinned.
#>
param(
    [Parameter(Mandatory = $false)]
    [string]$PublishDir,

    [string]$PinFile,

    [switch]$AllowUnpinned,

    # Режим проверки без сети: сверяет хеш файла -ZipPath с -ExpectedSha256 (используется тестами).
    [switch]$VerifyOnly,

    [string]$ZipPath,

    [string]$ExpectedSha256,

    [string]$Version
)

$ErrorActionPreference = 'Stop'

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($PinFile)) {
    $PinFile = Join-Path $scriptDir 'flowseal-pin.json'
}

function Read-FlowsealPin {
    param([string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) {
        throw "Файл фиксации движка не найден: $Path. Движок Flowseal обязан быть зафиксирован по хешу."
    }

    $pin = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    if ($null -eq $pin) {
        throw "Не удалось разобрать $Path."
    }

    return $pin
}

function Assert-FlowsealArchiveHash {
    param(
        [Parameter(Mandatory = $true)][string]$ArchivePath,
        [string]$ExpectedSha256,
        [string]$Version,
        [switch]$AllowUnpinned
    )

    if (-not (Test-Path -LiteralPath $ArchivePath)) {
        throw "Архив Flowseal не найден: $ArchivePath"
    }

    $actual = (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()

    if ([string]::IsNullOrWhiteSpace($ExpectedSha256)) {
        if ($AllowUnpinned) {
            Write-Warning "Движок Flowseal не зафиксирован (-AllowUnpinned). SHA-256 архива $Version : $actual"
            return $actual
        }

        throw "Движок Flowseal не зафиксирован: в файле фиксации нет sha256. " +
              "Добавьте хеш (получен: $actual) или запустите сборку с -AllowUnpinned, если это осознанное решение."
    }

    $expected = $ExpectedSha256.Trim().ToLowerInvariant()
    if ($actual -ne $expected) {
        throw "Хеш архива Flowseal не совпал: ожидался $expected, получен $actual. Движок не распакован и не включён в пакет."
    }

    Write-Host "SHA-256 архива Flowseal подтверждён: $actual"
    return $actual
}

if ($VerifyOnly) {
    $null = Assert-FlowsealArchiveHash -ArchivePath $ZipPath -ExpectedSha256 $ExpectedSha256 -Version $Version -AllowUnpinned:$AllowUnpinned
    Write-Host 'Проверка режима -VerifyOnly завершена.'
    exit 0
}

if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    throw 'Параметр -PublishDir обязателен (кроме режима -VerifyOnly).'
}

$versionUrl = 'https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/.service/version.txt'
$zipTemplate = 'https://github.com/Flowseal/zapret-discord-youtube/releases/download/{0}/zapret-discord-youtube-{0}.zip'
$publishPath = (Resolve-Path -LiteralPath $PublishDir).Path
$enginePath = Join-Path $publishPath 'engine'
$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('fluxroute-flowseal-' + [guid]::NewGuid().ToString('N'))
$zipPath = Join-Path $tempRoot 'flowseal.zip'
$extractPath = Join-Path $tempRoot 'extract'

try {
    New-Item -ItemType Directory -Path $tempRoot, $extractPath -Force | Out-Null

    $pin = Read-FlowsealPin -Path $PinFile

    # Версию берём из фиксации: сборка релиза обязана быть воспроизводимой.
    $version = $pin.version
    if ([string]::IsNullOrWhiteSpace($version)) {
        if (-not $AllowUnpinned) {
            throw "В файле фиксации $PinFile не указана версия движка. Укажите version или запустите с -AllowUnpinned."
        }

        $version = (Invoke-RestMethod -Uri $versionUrl -TimeoutSec 60).ToString().Trim()
        if ([string]::IsNullOrWhiteSpace($version)) {
            throw 'Flowseal version.txt is empty.'
        }

        Write-Warning "Версия движка не зафиксирована — берём последнюю с upstream: $version"
    }

    $assetName = "zapret-discord-youtube-$version.zip"
    if (-not [string]::IsNullOrWhiteSpace($pin.assetName) -and $pin.assetName -ne $assetName) {
        throw "Имя архива в фиксации ($($pin.assetName)) не совпадает с версией $version ($assetName). Обновите $PinFile."
    }

    $zipUrl = $zipTemplate -f $version
    Write-Host "Downloading official Flowseal build $version..."
    Invoke-WebRequest -Uri $zipUrl -OutFile $zipPath -UseBasicParsing

    # ═══ Проверка целостности скачанного архива (ревью 1.7.2) ═══
    $actualHash = Assert-FlowsealArchiveHash -ArchivePath $zipPath -ExpectedSha256 $pin.sha256 -Version $version -AllowUnpinned:$AllowUnpinned

    if ($pin.sizeBytes -and ((Get-Item -LiteralPath $zipPath).Length -ne [int64]$pin.sizeBytes)) {
        throw "Размер архива Flowseal не совпал: ожидался $($pin.sizeBytes) байт, получен $((Get-Item -LiteralPath $zipPath).Length)."
    }

    Expand-Archive -LiteralPath $zipPath -DestinationPath $extractPath -Force

    $serviceBat = Get-ChildItem -LiteralPath $extractPath -Filter 'service.bat' -File -Recurse | Select-Object -First 1
    if ($null -eq $serviceBat) {
        throw 'The downloaded Flowseal archive does not contain service.bat.'
    }

    $sourceEngine = $serviceBat.Directory.FullName
    if (Test-Path -LiteralPath $enginePath) {
        Remove-Item -LiteralPath $enginePath -Recurse -Force
    }

    New-Item -ItemType Directory -Path $enginePath -Force | Out-Null
    Copy-Item -Path (Join-Path $sourceEngine '*') -Destination $enginePath -Recurse -Force
    Set-Content -LiteralPath (Join-Path $enginePath 'version.txt') -Value $version -Encoding utf8

    # Трассируемость: какие версия и хеш попали в релиз.
    Set-Content -LiteralPath (Join-Path $enginePath 'flowseal-pin.txt') -Value @(
        "version=$version",
        "sha256=$actualHash",
        "source=$zipUrl"
    ) -Encoding utf8

    Write-Host "Bundled Flowseal $version into $enginePath (sha256 $actualHash)"
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}