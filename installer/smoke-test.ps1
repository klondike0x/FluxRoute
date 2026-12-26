#Requires -Version 5.1
<#
    Дымовой тест installer'а FluxRoute: реальная сборка Inno Setup и проверка сценариев
    «свежая установка» и «обновление поверх пользовательских данных».

    Зачем: static-проверки .iss не ловят поведение самого Inno Setup (например, что Check для
    записи [Files] вызывается на каждый файл, а пустой каталог источника роняет компиляцию).
    Тест выполняется в CI и локально; требует установленный Inno Setup 6 и доступ к сети для
    фиксации движка (можно отключить флагами).

    Примеры:
        pwsh -File installer\smoke-test.ps1
        pwsh -File installer\smoke-test.ps1 -SkipPublish -SkipEngineBundle -Version 1.7.2
#>
param(
    [string]$RepoRoot,
    [string]$Version,
    [switch]$SkipPublish,
    [switch]$SkipEngineBundle,
    [string]$WorkRoot
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $csproj = Get-Content -LiteralPath (Join-Path $RepoRoot 'FluxRoute\FluxRoute.csproj') -Raw
    $match = [regex]::Match($csproj, '<Version>([^<]+)</Version>')
    if (-not $match.Success) { throw 'Не удалось определить версию из FluxRoute.csproj.' }
    $Version = $match.Groups[1].Value.Trim()
}

if ([string]::IsNullOrWhiteSpace($WorkRoot)) {
    $WorkRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('fluxroute-smoke-' + [guid]::NewGuid().ToString('N'))
}

$publishDir = Join-Path $RepoRoot 'publish'
$installerOutput = Join-Path $RepoRoot 'installer-output'
$installerPath = Join-Path $installerOutput "FluxRoute-v$Version-installer.exe"

function Write-Step([string]$message) { Write-Host "== $message" }
function Fail([string]$message) { Write-Error $message; exit 1 }

function Find-Iscc {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) { return $candidate }
    }

    return $null
}

function Install-FluxRoute([string]$targetDirectory, [string]$label) {
    $log = Join-Path $WorkRoot "$label-install.log"
    $process = Start-Process -FilePath $installerPath -PassThru -Wait -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOCANCEL',
        "/LOG=`"$log`"", "/DIR=`"$targetDirectory`""
    )

    if ($process.ExitCode -ne 0) {
        Fail "Установка ($label) завершилась с кодом $($process.ExitCode). Журнал: $log"
    }
}

function Uninstall-FluxRoute([string]$targetDirectory) {
    $uninstaller = Join-Path $targetDirectory 'unins000.exe'
    if (-not (Test-Path -LiteralPath $uninstaller)) {
        Fail "Деинсталлятор не найден в $targetDirectory — установка неполная."
    }

    # ═══ Ревью 4: проверяем код возврата деинсталлятора и НЕ удаляем каталог молча —
    # иначе ошибка удаления маскировалась бы успешным тестом. ═══
    $process = Start-Process -FilePath $uninstaller -Wait -PassThru -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
    if ($process.ExitCode -ne 0) {
        Fail "Деинсталляция ($targetDirectory) завершилась с кодом $($process.ExitCode)."
    }

    # ═══ Ревью 4: проверяем, что деинсталлятор удалил именно ФАЙЛЫ ПРОГРАММЫ.
    # Пользовательские engine/, mods/ и fluxroute-settings.json Inno оставляет намеренно —
    # их наличие ошибкой не считается, но оставшиеся файлы программы — считаются. ═══
    $programFiles = @('FluxRoute.exe', 'FluxRoute.dll', 'unins000.exe')
    $deadline = (Get-Date).AddSeconds(20)
    do {
        $remaining = @($programFiles | Where-Object { Test-Path -LiteralPath (Join-Path $targetDirectory $_) })
        if ($remaining.Count -eq 0) { break }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)

    if ($remaining.Count -gt 0) {
        Fail "После деинсталляции остались файлы программы: $($remaining -join ', ') в $targetDirectory"
    }

    $userData = @('engine', 'mods', 'fluxroute-settings.json') |
        Where-Object { Test-Path -LiteralPath (Join-Path $targetDirectory $_) }
    if ($userData.Count -gt 0) {
        Write-Step "Пользовательские данные сохранены деинсталлятором: $($userData -join ', ')"
    }

    # Каталог больше не нужен — убираем, чтобы не мешал следующим прогонам.
    if (Test-Path -LiteralPath $targetDirectory) {
        Remove-Item -LiteralPath $targetDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
}

try {
    New-Item -ItemType Directory -Path $WorkRoot -Force | Out-Null

    if (-not $SkipPublish) {
        Write-Step "Публикация Release win-x64 в $publishDir"
        & dotnet publish (Join-Path $RepoRoot 'FluxRoute\FluxRoute.csproj') -c Release -r win-x64 `
            --self-contained true -p:PublishSingleFile=true -o $publishDir --nologo -v q
        if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish завершился с ошибкой.' }
    }

    if (-not $SkipEngineBundle) {
        Write-Step 'Фиксация движка Flowseal (проверка SHA-256 из installer/flowseal-pin.json)'
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'prepare-flowseal.ps1') -PublishDir $publishDir
        if ($LASTEXITCODE -ne 0) { Fail 'prepare-flowseal.ps1 завершился с ошибкой (хеш движка не подтверждён).' }
    }

    $iscc = Find-Iscc
    if (-not $iscc) { Fail 'Inno Setup (ISCC.exe) не найден: установите Inno Setup 6.' }

    Write-Step "Сборка installer'а через $iscc"
    & $iscc "/DAppVersion=$Version" (Join-Path $RepoRoot 'installer\FluxRoute.iss') | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "ISCC завершился с кодом $LASTEXITCODE." }
    if (-not (Test-Path -LiteralPath $installerPath)) { Fail "Installer не найден: $installerPath" }
    Write-Host "   installer: $installerPath"

    # ── Сценарий 1: свежая установка ──────────────────────────────────────────
    Write-Step 'Сценарий 1: свежая установка в пустой каталог'
    $freshDir = Join-Path $WorkRoot 'fresh'
    Install-FluxRoute -targetDirectory $freshDir -label 'fresh'

    if (-not (Test-Path -LiteralPath (Join-Path $freshDir 'FluxRoute.exe'))) { Fail 'Свежая установка: нет FluxRoute.exe.' }
    if (-not $SkipEngineBundle) {
        $driver = Join-Path $freshDir 'engine\bin\WinDivert64.sys'
        if (-not (Test-Path -LiteralPath $driver)) { Fail 'Свежая установка: движок не установлен (нет engine\bin\WinDivert64.sys).' }
        if (-not (Test-Path -LiteralPath (Join-Path $freshDir 'engine\flowseal-pin.txt'))) { Fail 'Свежая установка: нет трассировки версии движка.' }
        Write-Host '   движок и драйвер установлены из пакета'
    }

    if (-not (Test-Path -LiteralPath (Join-Path $freshDir 'mods'))) { Write-Host '   (в пакете нет mods — допустимо)' }
    Uninstall-FluxRoute -targetDirectory $freshDir

    # ── Сценарий 2: обновление поверх пользовательских данных ────────────────
    Write-Step 'Сценарий 2: обновление поверх пользовательской установки'
    $upgradeDir = Join-Path $WorkRoot 'upgrade'
    New-Item -ItemType Directory -Path (Join-Path $upgradeDir 'engine\bin'), (Join-Path $upgradeDir 'mods\user-mod') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $upgradeDir 'engine\bin\WinDivert64.sys') -Value 'USER-DRIVER' -NoNewline
    Set-Content -LiteralPath (Join-Path $upgradeDir 'engine\user-note.txt') -Value 'USER' -NoNewline
    Set-Content -LiteralPath (Join-Path $upgradeDir 'engine\flowseal-pin.txt') -Value 'OLD-ENGINE-PIN' -NoNewline
    Set-Content -LiteralPath (Join-Path $upgradeDir 'mods\user-mod\start.bat') -Value 'rem USER' -NoNewline
    Set-Content -LiteralPath (Join-Path $upgradeDir 'fluxroute-settings.json') -Value '{"userSettings":true}' -NoNewline
    Set-Content -LiteralPath (Join-Path $upgradeDir 'FluxRoute.exe') -Value 'OLD-APP' -NoNewline
    $driverHashBefore = (Get-FileHash -LiteralPath (Join-Path $upgradeDir 'engine\bin\WinDivert64.sys') -Algorithm SHA256).Hash

    Install-FluxRoute -targetDirectory $upgradeDir -label 'upgrade'

    $driverHashAfter = (Get-FileHash -LiteralPath (Join-Path $upgradeDir 'engine\bin\WinDivert64.sys') -Algorithm SHA256).Hash
    if ($driverHashBefore -ne $driverHashAfter) { Fail 'Обновление перезаписало пользовательский engine\bin\WinDivert64.sys.' }
    if (-not (Test-Path -LiteralPath (Join-Path $upgradeDir 'engine\user-note.txt'))) { Fail 'Обновление потеряло пользовательские файлы движка.' }
    if (-not (Test-Path -LiteralPath (Join-Path $upgradeDir 'mods\user-mod\start.bat'))) { Fail 'Обновление потеряло пользовательский мод.' }
    if (-not (Test-Path -LiteralPath (Join-Path $upgradeDir 'fluxroute-settings.json'))) { Fail 'Обновление потеряло настройки пользователя.' }
    $bundledEnginePin = Join-Path $publishDir 'engine\flowseal-pin.txt'
    if (Test-Path -LiteralPath $bundledEnginePin) {
        $expectedPin = (Get-Content -LiteralPath $bundledEnginePin -Raw).Trim()
        $actualPin = (Get-Content -LiteralPath (Join-Path $upgradeDir 'engine\flowseal-pin.txt') -Raw).Trim()
        if ($actualPin -ne $expectedPin) { Fail 'Обновление не установило bundled engine pin или перезаписало его некорректно.' }
    }
    if (Test-Path -LiteralPath (Join-Path $upgradeDir 'mods\test-mod')) { Fail 'Обновление подмешало моды из пакета в существующий mods/.' }

    $appExe = Get-Item -LiteralPath (Join-Path $upgradeDir 'FluxRoute.exe')
    if ($appExe.Length -lt 1000000) { Fail 'Обновление не заменило FluxRoute.exe.' }

    Write-Host '   пользовательские engine/, mods/ и настройки сохранены, файлы приложения обновлены'
    Uninstall-FluxRoute -targetDirectory $upgradeDir

    Write-Host '✅ Дымовой тест installer''а пройден.'
    exit 0
}
catch {
    Write-Error $_
    exit 1
}
finally {
    if (Test-Path -LiteralPath $WorkRoot) {
        Remove-Item -LiteralPath $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
