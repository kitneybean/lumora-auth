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

function Download-Limited([string]$Uri, [string]$Destination, [long]$MaximumBytes, [int]$TimeoutSeconds) {
    $client = [System.Net.Http.HttpClient]::new()
    $client.Timeout = [TimeSpan]::InfiniteTimeSpan
    $client.DefaultRequestHeaders.UserAgent.ParseAdd("LumoraAgentInstaller/1.0")
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $Uri)
    $timeout = [System.Threading.CancellationTokenSource]::new()
    $timeout.CancelAfter([TimeSpan]::FromSeconds($TimeoutSeconds))
    $response = $null
    $source = $null
    $output = $null
    try {
        $response = $client.SendAsync($request, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead, $timeout.Token).GetAwaiter().GetResult()
        $null = $response.EnsureSuccessStatusCode()
        if ($response.Content.Headers.ContentLength -and $response.Content.Headers.ContentLength -gt $MaximumBytes) {
            throw "Загружаемый файл превышает предел $MaximumBytes байт."
        }
        $source = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $output = [System.IO.File]::Open($Destination, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        $buffer = New-Object byte[] 81920
        [long]$copied = 0
        while (($read = $source.ReadAsync($buffer, 0, $buffer.Length, $timeout.Token).GetAwaiter().GetResult()) -gt 0) {
            if ($read -gt ($MaximumBytes - $copied)) { throw "Загружаемый файл превышает предел $MaximumBytes байт." }
            $output.Write($buffer, 0, $read)
            $copied += $read
        }
        if ($copied -le 0) { throw "Сервер вернул пустой файл." }
    }
    finally {
        if ($output) { $output.Dispose() }
        if ($source) { $source.Dispose() }
        if ($response) { $response.Dispose() }
        $request.Dispose()
        $client.Dispose()
        $timeout.Dispose()
    }
}

$temporaryDirectory = Join-Path $env:TEMP ("lumora-agent-install-" + [guid]::NewGuid().ToString("N"))
$installDirectory = Join-Path $env:ProgramFiles "LumoraAgent"
$dataDirectory = Join-Path $env:ProgramData "LumoraAgent"
$configPath = Join-Path $dataDirectory "agent.json"
$installedExecutable = Join-Path $installDirectory "lumora-agent.exe"
$executableInstalledByThisAttempt = $false
$serviceCreatedByThisAttempt = $false

try {
    New-Item -ItemType Directory -Path $temporaryDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $dataDirectory -Force | Out-Null
    $aclResult = & icacls.exe $dataDirectory /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F'
    if ($LASTEXITCODE -ne 0) { throw "Не удалось ограничить доступ к настройкам агента." }

    $releaseMetadataPath = Join-Path $temporaryDirectory "release.json"
    Download-Limited "https://api.github.com/repos/$Repository/releases/latest" $releaseMetadataPath (4MB) 20
    $release = Get-Content -LiteralPath $releaseMetadataPath -Raw | ConvertFrom-Json
    $tag = [string]$release.tag_name
    if ($tag -notmatch '^v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$') { throw "Последний релиз агента не имеет стабильного номера версии." }

    $baseUrl = "https://github.com/$Repository/releases/download/$tag"
    $archivePath = Join-Path $temporaryDirectory $Asset
    $checksumsPath = Join-Path $temporaryDirectory "checksums.txt"
    $bundlePath = Join-Path $temporaryDirectory ($Asset + ".attestation.jsonl")
    Download-Limited "$baseUrl/$Asset" $archivePath (512MB) 600
    Download-Limited "$baseUrl/checksums.txt" $checksumsPath (64KB) 30
    Download-Limited "$baseUrl/$Asset.attestation.jsonl" $bundlePath (16MB) 30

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
        if ($archive.Entries.Count -ne 1 -or $archive.Entries[0].FullName -cne "lumora-agent.exe") {
            throw "Архив должен содержать только lumora-agent.exe."
        }
        $entry = $archive.Entries[0]
        if ($entry.Length -le 0 -or $entry.Length -gt (256MB)) { throw "Исполняемый файл агента превышает допустимый размер." }
        $source = $entry.Open()
        $extractedExecutable = Join-Path $temporaryDirectory "lumora-agent.exe"
        $destination = [System.IO.File]::Open($extractedExecutable, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try {
            $buffer = New-Object byte[] 81920
            [long]$copied = 0
            while (($read = $source.Read($buffer, 0, $buffer.Length)) -gt 0) {
                if ($read -gt ((256MB) - $copied)) { throw "Исполняемый файл агента превышает допустимый размер." }
                $destination.Write($buffer, 0, $read)
                $copied += $read
            }
            if ($copied -ne $entry.Length) { throw "Размер исполняемого файла не совпадает с ZIP metadata." }
        }
        finally { $destination.Dispose(); $source.Dispose() }
    }
    finally { $archive.Dispose() }
    [System.IO.File]::Move($extractedExecutable, $installedExecutable)
    $executableInstalledByThisAttempt = $true

    if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) {
        $arguments = @("register", "--url", $SiteUrl, "--token", $Token, "--config", $configPath, "--data", (Join-Path $dataDirectory "data"))
        if (-not [string]::IsNullOrWhiteSpace($Name)) { $arguments += @("--name", $Name) }
        & (Join-Path $installDirectory "lumora-agent.exe") @arguments
        if ($LASTEXITCODE -ne 0) { throw "Агент не удалось зарегистрировать на сайте." }
    }
    else {
        Write-Host "Использую существующую регистрацию LumoraAgent из $configPath."
    }

    $binaryPath = '"{0}" run --config "{1}"' -f $installedExecutable, $configPath
    New-Service -Name $ServiceName -DisplayName "Lumora Agent" -Description "Удалённое управление игровыми серверами Lumora" `
        -BinaryPathName $binaryPath -StartupType Automatic | Out-Null
    $serviceCreatedByThisAttempt = $true
    Start-Service -Name $ServiceName
    Write-Host "Служба LumoraAgent установлена и запускается. Агент появится в панели после подключения."
}
finally {
    Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force -ErrorAction SilentlyContinue
    if ($executableInstalledByThisAttempt -and -not $serviceCreatedByThisAttempt
        -and -not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        Remove-Item -LiteralPath $installedExecutable -Force -ErrorAction SilentlyContinue
    }
}
