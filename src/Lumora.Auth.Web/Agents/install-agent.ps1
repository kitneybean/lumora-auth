param(
    [Parameter(Mandatory = $true)][string]$Token,
    [string]$Name = ""
)

$ErrorActionPreference = "Stop"
$SiteUrl = '__SITE_URL__'
$Repository = '__AGENT_REPO__'
$Asset = "lumora-agent-win-x64.zip"
$ServiceName = "LumoraAgent"

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Откройте PowerShell от имени администратора."
}
if ([string]::IsNullOrWhiteSpace($Token) -or $Token -notmatch '^lmj_[A-Za-z0-9_-]{20,}$') {
    throw "Недействительный одноразовый токен установки. Создайте новый в панели."
}
if ([string]::IsNullOrWhiteSpace($Repository) -or $Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw "В конфигурации сайта некорректно указан репозиторий агента."
}
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    throw "Служба $ServiceName уже существует. Повторная установка поверх неё запрещена."
}
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    throw "Для проверки подписанного пакета установите GitHub CLI и повторите команду. Инструкция: https://cli.github.com/"
}

$temporaryDirectory = Join-Path $env:TEMP ("lumora-agent-install-" + [guid]::NewGuid().ToString("N"))
$installDirectory = Join-Path $env:ProgramFiles "LumoraAgent"
$dataDirectory = Join-Path $env:ProgramData "LumoraAgent"
$configPath = Join-Path $dataDirectory "agent.json"
New-Item -ItemType Directory -Path $temporaryDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $dataDirectory -Force | Out-Null

try {
    $aclResult = & icacls.exe $dataDirectory /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F'
    if ($LASTEXITCODE -ne 0) { throw "Не удалось ограничить доступ к настройкам агента." }

    $headers = @{ Accept = "application/vnd.github+json"; "User-Agent" = "LumoraAgentInstaller/1.0" }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/releases/latest" -Headers $headers -TimeoutSec 20
    $tag = [string]$release.tag_name
    if ($tag -notmatch '^v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$') { throw "Последний релиз агента не имеет стабильного номера версии." }

    $baseUrl = "https://github.com/$Repository/releases/download/$tag"
    $archivePath = Join-Path $temporaryDirectory $Asset
    $checksumsPath = Join-Path $temporaryDirectory "checksums.txt"
    $bundlePath = Join-Path $temporaryDirectory ($Asset + ".attestation.jsonl")
    Invoke-WebRequest -Uri "$baseUrl/$Asset" -OutFile $archivePath -TimeoutSec 180
    Invoke-WebRequest -Uri "$baseUrl/checksums.txt" -OutFile $checksumsPath -TimeoutSec 30
    Invoke-WebRequest -Uri "$baseUrl/$Asset.attestation.jsonl" -OutFile $bundlePath -TimeoutSec 30

    $escapedAsset = [regex]::Escape($Asset)
    $checksumLine = Get-Content -LiteralPath $checksumsPath | Where-Object { $_ -match "^(?<hash>[A-Fa-f0-9]{64})\s+\*?$escapedAsset$" } | Select-Object -First 1
    if (-not $checksumLine) { throw "В checksums.txt нет записи для Windows-пакета." }
    $expectedHash = [regex]::Match($checksumLine, '^[A-Fa-f0-9]{64}').Value.ToLowerInvariant()
    $actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash) { throw "Контрольная сумма Windows-пакета не совпадает." }

    & gh attestation verify $archivePath --repo $Repository --bundle $bundlePath `
        --signer-workflow "$Repository/.github/workflows/release.yml" --source-ref "refs/tags/$tag" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Проверка происхождения Windows-пакета не прошла." }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        $entries = @($archive.Entries | Where-Object { $_.FullName -ceq "lumora-agent.exe" })
        if ($entries.Count -ne 1 -or $entries[0].Length -le 0) { throw "Архив должен содержать один непустой lumora-agent.exe." }
        $source = $entries[0].Open()
        $destination = [System.IO.File]::Open((Join-Path $installDirectory "lumora-agent.exe"), [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try { $source.CopyTo($destination) }
        finally { $destination.Dispose(); $source.Dispose() }
    }
    finally { $archive.Dispose() }

    if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) {
        $arguments = @("register", "--url", $SiteUrl, "--token", $Token, "--config", $configPath, "--data", (Join-Path $dataDirectory "data"))
        if (-not [string]::IsNullOrWhiteSpace($Name)) { $arguments += @("--name", $Name) }
        & (Join-Path $installDirectory "lumora-agent.exe") @arguments
        if ($LASTEXITCODE -ne 0) { throw "Агент не удалось зарегистрировать на сайте." }
    }
    else {
        Write-Host "Использую существующую регистрацию LumoraAgent из $configPath."
    }

    $binaryPath = '"{0}" run --config "{1}"' -f (Join-Path $installDirectory "lumora-agent.exe"), $configPath
    New-Service -Name $ServiceName -DisplayName "Lumora Agent" -Description "Удалённое управление игровыми серверами Lumora" `
        -BinaryPathName $binaryPath -StartupType Automatic | Out-Null
    Start-Service -Name $ServiceName
    Write-Host "Служба LumoraAgent установлена и запускается. Агент появится в панели после подключения."
}
finally {
    Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force -ErrorAction SilentlyContinue
}
