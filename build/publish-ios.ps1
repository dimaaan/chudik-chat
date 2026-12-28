<#
.SYNOPSIS
    Собирает .ipa Чудика под iPhone.

.DESCRIPTION
    Результат — один файл artifacts/Chudik-<версия>-arm64.ipa.

    Пакет не подписан, и сам по себе на iPhone не встанет: iOS запускает только
    подписанное. Сертификата Apple у проекта нет, поэтому подписывает пакет тот,
    кто ставит его себе, своим Apple ID. Это делает, например, Sideloadly на Windows
    или Mac: iPhone подключается кабелем, дальше .ipa и Apple ID. С бесплатным
    Apple ID подпись живёт семь дней, потом пакет ставится заново поверх прежнего.
    На самом iPhone нужен включённый «Режим разработчика»: Настройки →
    Конфиденциальность и безопасность.

    Появится сертификат — убрать EnableCodeSigning из ChudikChat.App.csproj
    и задать там же CodesignKey и CodesignProvision.

    Собирается только на самом Mac: Xcode на других платформах нет. На Windows
    dotnet build -f net11.0-ios проверяет код, но пакета не даёт.

.EXAMPLE
    ./build/publish-ios.ps1
    ./build/publish-ios.ps1 -Version 2.3.42 -VersionCode 42
#>
[CmdletBinding()]
param(
    [string]$Version = '2.3.0',
    [int]$VersionCode = 1
)

$ErrorActionPreference = 'Stop'

if (-not $IsMacOS) {
    throw 'Пакет для iPhone собирается только на macOS: нужен Xcode'
}

$repo      = Split-Path -Parent $PSScriptRoot
$tfm       = 'net11.0-ios'
$project   = [IO.Path]::Combine($repo, 'src', 'ChudikChat.App', 'ChudikChat.App.csproj')
$outputDir = [IO.Path]::Combine($repo, 'src', 'ChudikChat.App', 'bin', 'Release', $tfm)
$artifacts = [IO.Path]::Combine($repo, 'artifacts')
$ipa       = [IO.Path]::Combine($artifacts, "Chudik-$Version-arm64.ipa")

function Step($text) { Write-Host "`n=== $text ===" -ForegroundColor Cyan }

Step 'Публикация приложения'

# Пакет от прошлой сборки убирается до публикации, иначе поиск ниже мог бы
# подобрать устаревший.
if (Test-Path $outputDir) {
    Get-ChildItem $outputDir -Recurse -File -Filter '*.ipa' -ErrorAction SilentlyContinue |
        Remove-Item -Force
}

# Ни -r, ни -p:RuntimeIdentifier, ни -p:TargetFrameworks: всё это глобальные
# свойства, они протекают во все цели и во все проекты — подробности
# в build/publish-windows.ps1. Архитектура и отказ от подписи заданы в csproj
# под условием ios, где протекать некуда.
dotnet publish $project -f $tfm -c Release `
    -p:ApplicationDisplayVersion=$Version `
    -p:ApplicationVersion=$VersionCode `
    -v minimal -nologo
if ($LASTEXITCODE -ne 0) { throw "публикация не удалась (код $LASTEXITCODE)" }

$found = @(Get-ChildItem $outputDir -Recurse -File -Filter '*.ipa' -ErrorAction SilentlyContinue)
if ($found.Count -eq 0) { throw "публикация прошла, но .ipa нет в $outputDir" }
if ($found.Count -gt 1) {
    $names = ($found | ForEach-Object { $_.FullName }) -join "`n  "
    throw "пакетов несколько, неясно какой брать:`n  $names"
}

Step 'Проверка пакета'

# Смотрим внутрь, а не верим имени файла: .ipa — это zip, и в нём обязан лежать
# ровно один Payload/<имя>.app. Подписывать и ставить будут именно его.
$unpacked = [IO.Path]::Combine([IO.Path]::GetTempPath(), "chudik-ipa-$PID")
if (Test-Path $unpacked) { Remove-Item $unpacked -Recurse -Force }

try {
    # ditto, а не Expand-Archive: тот не сохраняет ни симлинков, ни прав.
    ditto -x -k $found[0].FullName $unpacked
    if ($LASTEXITCODE -ne 0) { throw "ditto не справился (код $LASTEXITCODE)" }

    $app = @(Get-ChildItem ([IO.Path]::Combine($unpacked, 'Payload')) -Directory -Filter '*.app' -ErrorAction SilentlyContinue)
    if ($app.Count -ne 1) { throw "в пакете бандлов .app: $($app.Count), а нужен один" }

    $plist = [IO.Path]::Combine($app[0].FullName, 'Info.plist')
    function Read-Key($key) {
        $value = plutil -extract $key raw -o - $plist
        if ($LASTEXITCODE -ne 0) { throw "в Info.plist нет $key" }
        return $value
    }

    $shown = Read-Key 'CFBundleShortVersionString'
    if ($shown -ne $Version) { throw "в пакете версия $shown, а собирали $Version" }

    # Без него iOS не спросит про локальную сеть, и Чудик молча никого не найдёт.
    Read-Key 'NSLocalNetworkUsageDescription' | Out-Null

    $exe = [IO.Path]::Combine($app[0].FullName, (Read-Key 'CFBundleExecutable'))
    $archs = (lipo -archs $exe).Trim()
    if ($LASTEXITCODE -ne 0) { throw "lipo не смог прочитать $exe (код $LASTEXITCODE)" }
    if ($archs -ne 'arm64') { throw "в пакете архитектуры [$archs], а ожидалась одна arm64" }

    $minimum = Read-Key 'MinimumOSVersion'
    Write-Host "  $($app[0].Name): $archs, iOS $minimum и новее"
} finally {
    if (Test-Path $unpacked) { Remove-Item $unpacked -Recurse -Force }
}

if (-not (Test-Path $artifacts)) { New-Item -ItemType Directory -Path $artifacts | Out-Null }
Copy-Item $found[0].FullName $ipa -Force

$size = (Get-Item $ipa).Length / 1MB
Write-Host ("`nГотово: {0} ({1:N0} МБ, {2})" -f $ipa, $size, $archs) -ForegroundColor Green
Write-Host "CFBundleShortVersionString $Version, CFBundleVersion $VersionCode, без подписи."
Write-Host 'На iPhone пакет встанет, только когда его подпишут: своим Apple ID, например через Sideloadly.'
