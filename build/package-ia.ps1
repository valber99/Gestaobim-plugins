<#
.SYNOPSIS
  Compila o GB Cotas e o GB Render para o Revit 2025, 2026 e 2027 e monta a pasta dos plugins de IA com o gateway local
  (CLIProxyAPI ORIGINAL, sem modificacao, de uma versao fixa conferida por SHA-256 do zip E do executavel).
.DESCRIPTION
  So monta a pasta dist\GBIa-<versao> (o instalador unico, package-gestaobim.ps1, junta tudo num exe so). Leva:
    <ano>\GBCotas\GBCotas.dll, <ano>\GBRender\GBRender.dll, GBCotas.addin, GBRender.addin,
    tools\cliproxyapi\cli-proxy-api.exe e o LICENSE (MIT) dele.
  O hash do executavel tem de ser o mesmo de ProxyPin.ExeSha256 (src/GBAi.Shared/GatewayHost.cs): o plugin recusa outro.
#>
param(
    [string]$Configuration = 'Release',
    [int[]]$Years = @(2025, 2026, 2027),
    [string]$ProxyVersion = '8.1.19',
    [string]$ProxyZipSha256 = '5db59b38d7f097e3392080d37176bbaacdfd0d515a6c008319ff4175102932aa',
    [string]$ProxyExeSha256 = '5f6f1fca3a94385874c0d5c19181a4f7531bf3333fbc191ff5d13fa957ea6237'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot

# O pino do script e o do codigo tem de ser o mesmo (senao o plugin recusaria o exe que o instalador levou).
$pin = Get-Content (Join-Path $root 'src\GBAi.Shared\GatewayHost.cs') -Raw
foreach ($expected in "Version = `"$ProxyVersion`"", "ExeSha256 = `"$ProxyExeSha256`"", "ZipSha256 = `"$ProxyZipSha256`"") {
    if (-not $pin.Contains($expected)) { throw "ProxyPin em GatewayHost.cs nao confere com o script ($expected)." }
}

$versions = foreach ($p in 'GBCotas', 'GBRender', 'GBLayout') {
    [xml]$xml = Get-Content (Join-Path $root "src\$p\$p.csproj")
    [string]($xml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
}
if (@($versions | Sort-Object -Unique).Count -ne 1) { throw "GB Cotas, GB Render e GB Layout precisam da mesma versao: $($versions -join ', ')" }
$version = $versions[0]

# 1) O CLIProxyAPI original: baixa uma vez, confere o zip, extrai so o executavel e a licenca, confere o executavel.
$cache = Join-Path $PSScriptRoot 'cache'
New-Item -ItemType Directory -Force $cache | Out-Null
$zipName = "CLIProxyAPI_${ProxyVersion}_windows_amd64.zip"
$proxyZip = Join-Path $cache $zipName
if (-not (Test-Path $proxyZip)) {
    $url = "https://github.com/router-for-me/CLIProxyAPI/releases/download/v$ProxyVersion/$zipName"
    Write-Host "Baixando o CLIProxyAPI $ProxyVersion..."
    Invoke-WebRequest -Uri $url -OutFile $proxyZip -UseBasicParsing
}
$actual = (Get-FileHash $proxyZip -Algorithm SHA256).Hash.ToLower()
if ($actual -ne $ProxyZipSha256.ToLower()) {
    Remove-Item $proxyZip -Force
    throw "Checksum do CLIProxyAPI nao confere (esperado $ProxyZipSha256, obtido $actual)."
}

$name = "GBIa-$version"
$stage = Join-Path $root "dist\$name"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$proxyStage = Join-Path $stage 'tools\cliproxyapi'
New-Item -ItemType Directory -Force $proxyStage | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($proxyZip)
try {
    foreach ($entry in $archive.Entries) {
        if ($entry.Name -in 'cli-proxy-api.exe', 'LICENSE') {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $proxyStage $entry.Name), $true)
        }
    }
} finally { $archive.Dispose() }
foreach ($f in 'cli-proxy-api.exe', 'LICENSE') {
    if (-not (Test-Path (Join-Path $proxyStage $f))) { throw "$f nao esta no zip do CLIProxyAPI." }
}
$exeHash = (Get-FileHash (Join-Path $proxyStage 'cli-proxy-api.exe') -Algorithm SHA256).Hash.ToLower()
if ($exeHash -ne $ProxyExeSha256.ToLower()) { throw "SHA-256 do cli-proxy-api.exe nao confere (esperado $ProxyExeSha256, obtido $exeHash)." }
Copy-Item (Join-Path $proxyStage 'LICENSE') (Join-Path $proxyStage 'LICENSE-CLIProxyAPI.txt')
Remove-Item (Join-Path $proxyStage 'LICENSE')
Write-Host "Gateway de IA: CLIProxyAPI $ProxyVersion (SHA-256 conferido)"

# 1b) ArchLang do GB Layout, com um Node portatil: versoes fixas no instalador (o usuario nao instala Node nem clica
#     em "atualizar"). A versao do ArchLang vem do ArchLangRunner.BundledVersion, para o codigo e o pacote concordarem.
$NodeVersion = '26.15.0'
$NodeZipSha256 = '879421a4c4fc4c77a55c8e12ac1e1dadb3c4d4a52292d89d86a853468ba97f53'   # nodejs.org/dist/v26.15.0/SHASUMS256.txt
$ResvgVersion = '2.6.2'
$ArchLangVersion = (Get-Content (Join-Path $root 'src\GBLayout.Core\ArchLangRunner.cs') | Select-String 'BundledVersion = "([^"]+)"' |
    ForEach-Object { $_.Matches[0].Groups[1].Value } | Select-Object -First 1)
if (-not $ArchLangVersion) { throw 'ArchLangRunner.BundledVersion nao encontrado.' }
$nodeZipName = "node-v$NodeVersion-win-x64.zip"
$nodeZip = Join-Path $cache $nodeZipName
if (-not (Test-Path $nodeZip)) {
    Write-Host "Baixando o Node.js $NodeVersion..."
    Invoke-WebRequest -Uri "https://nodejs.org/dist/v$NodeVersion/$nodeZipName" -OutFile $nodeZip -UseBasicParsing
}
$actual = (Get-FileHash $nodeZip -Algorithm SHA256).Hash.ToLower()
if ($actual -ne $NodeZipSha256) { Remove-Item $nodeZip -Force; throw "Checksum do Node.js nao confere (esperado $NodeZipSha256, obtido $actual)." }
$archStage = Join-Path $stage 'tools\archlang'
New-Item -ItemType Directory -Force $archStage | Out-Null
$archive = [IO.Compression.ZipFile]::OpenRead($nodeZip)
try {
    foreach ($entry in $archive.Entries) {
        if ($entry.FullName -eq "node-v$NodeVersion-win-x64/node.exe") { [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $archStage 'node.exe'), $true) }
        if ($entry.FullName -eq "node-v$NodeVersion-win-x64/LICENSE") { [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $archStage 'LICENSE-Node.txt'), $true) }
    }
} finally { $archive.Dispose() }
if (-not (Test-Path (Join-Path $archStage 'node.exe'))) { throw 'node.exe nao esta no zip do Node.js.' }

# Os pacotes npm, instalados uma vez no cache (com package-lock.json) e copiados para o pacote.
$archCache = Join-Path $cache "archlang-$ArchLangVersion-resvg-$ResvgVersion"
$archCli = Join-Path $archCache 'node_modules\@chanmeng666\archlang\dist\cli.js'
if (-not (Test-Path $archCli)) {
    $npm = (Get-Command npm.cmd -ErrorAction SilentlyContinue).Source
    if (-not $npm) { throw 'Para montar o ArchLang do GB Layout, instale o Node.js (npm) na maquina de build.' }
    New-Item -ItemType Directory -Force $archCache | Out-Null
    [IO.File]::WriteAllText((Join-Path $archCache 'package.json'), '{"name":"gblayout-archlang","private":true}', (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "Instalando o ArchLang $ArchLangVersion (npm)..."
    & $npm install --prefix $archCache --no-audit --no-fund --omit=dev "@chanmeng666/archlang@$ArchLangVersion" "@resvg/resvg-js@$ResvgVersion" | Out-Host
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $archCli)) { throw "npm install do ArchLang falhou (codigo $LASTEXITCODE)." }
}
$installed = (Get-Content (Join-Path $archCache 'node_modules\@chanmeng666\archlang\package.json') -Raw | ConvertFrom-Json).version
if ($installed -ne $ArchLangVersion) { throw "ArchLang no cache e $installed, esperado $ArchLangVersion." }
Copy-Item (Join-Path $archCache 'node_modules') (Join-Path $archStage 'node_modules') -Recurse
foreach ($f in 'package.json', 'package-lock.json') { Copy-Item (Join-Path $archCache $f) $archStage }
$check = & (Join-Path $archStage 'node.exe') (Join-Path $archStage 'node_modules\@chanmeng666\archlang\dist\cli.js') --version
if ($LASTEXITCODE -ne 0 -or "$check" -notmatch [regex]::Escape($ArchLangVersion)) { throw "O ArchLang empacotado nao respondeu: $check" }
Write-Host "GB Layout: ArchLang $ArchLangVersion com Node.js $NodeVersion"

# 2) Os add-ins, uma DLL por versao do Revit (o nucleo, o gateway e a parte compartilhada vao compilados dentro).
foreach ($p in 'GBCotas', 'GBRender', 'GBLayout') {
    $project = Join-Path $root "src\$p\$p.csproj"
    foreach ($year in $Years) {
        Write-Host "Compilando o $p para o Revit $year..."
        dotnet build $project -c $Configuration "-p:RevitVersion=$year" --nologo -v q | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Falha ao compilar o $p para o Revit $year" }
        $payload = Join-Path $stage "$year\$p"
        New-Item -ItemType Directory -Force $payload | Out-Null
        Copy-Item (Join-Path $root "src\$p\bin\$Configuration\$year\$p.dll") $payload
    }
    Copy-Item (Join-Path $root "installer\$p.addin") $stage
}
return $stage
