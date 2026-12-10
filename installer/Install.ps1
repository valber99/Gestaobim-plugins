<#
.SYNOPSIS
  Instala os plugins Gestao BIM deste pacote no Revit. Nao precisa de pyRevit nem de Python.
  Serve a todos os plugins: instala cada arquivo .addin que estiver ao lado deste script.
.PARAMETER Versions
  Anos do Revit (2025, 2026, 2027). Sem o parametro, instala em todas as versoes encontradas.
.PARAMETER KeepPyRevitEdition
  Nao mover a edicao antiga em pyRevit do GB Material Studio (ela duplicaria a aba Gestao BIM).
#>
param(
    [string[]]$Versions,
    [switch]$KeepPyRevitEdition
)
$ErrorActionPreference = 'Stop'

$here = $PSScriptRoot
$addins = Join-Path $env:APPDATA 'Autodesk\Revit\Addins'
$supported = 2025, 2026, 2027
if ($Versions) {
    $Versions = @($Versions | ForEach-Object { $_ -split ',' } | Where-Object { $_ -and $_.Trim() } | ForEach-Object { [int]$_.Trim() })
}

function Test-RevitInstalled([int]$year) {
    return (Test-Path "HKLM:\SOFTWARE\Autodesk\Revit\Autodesk Revit $year") -or (Test-Path (Join-Path $addins $year))
}

$manifests = @(Get-ChildItem $here -Filter '*.addin' -File)
$catalogDir = Join-Path $here 'catalog'
# Um pacote so de catalogo (sem .addin) e valido: atualiza o banco do GB Familias sem reinstalar o plugin.
if (-not $manifests -and -not (Test-Path $catalogDir)) { throw 'Nenhum arquivo .addin encontrado ao lado do instalador.' }

if ($manifests) {
    if (-not $Versions) { $Versions = $supported | Where-Object { Test-RevitInstalled $_ } }
    if (-not $Versions) { throw 'Nenhum Revit 2025, 2026 ou 2027 encontrado. Use -Versions 2027 para forcar.' }
}

foreach ($manifest in $manifests) {
    # A pasta do plugin e a do <Assembly>, por exemplo "GBDwgExport\GBDwgExport.dll" -> "GBDwgExport".
    [xml]$xml = Get-Content $manifest.FullName
    $folderName = Split-Path ($xml.RevitAddIns.AddIn.Assembly) -Parent
    $product = [IO.Path]::GetFileNameWithoutExtension($manifest.Name)
    foreach ($year in $Versions) {
        $payload = Join-Path $here "$year\$folderName"
        if (-not (Test-Path $payload)) { Write-Warning "Sem arquivos de $product para o Revit $year neste pacote. Pulando."; continue }
        $target = Join-Path $addins "$year\$folderName"
        $destManifest = Join-Path $addins "$year\$($manifest.Name)"
        New-Item -ItemType Directory -Force $target | Out-Null
        Copy-Item (Join-Path $payload '*') $target -Recurse -Force
        Copy-Item $manifest.FullName $destManifest -Force
        Unblock-File $destManifest
        Get-ChildItem $target -Recurse -File | Unblock-File
        Write-Host "$product - Revit $year : instalado em $target"
    }
}

# Catalogo do GB Familias (banco de dados com previews e dados de busca): fica no computador, vem junto do instalador.
# So substitui o que ja esta instalado se o do pacote for mais novo (o numero da versao esta em catalog.version).
if (Test-Path $catalogDir) {
    $catalogTarget = Join-Path $env:LOCALAPPDATA 'GestaoBIM\Familias'
    New-Item -ItemType Directory -Force $catalogTarget | Out-Null
    $packedVersion = [int](Get-Content (Join-Path $catalogDir 'catalog.version') -Raw).Trim()
    $installedFile = Join-Path $catalogTarget 'catalog.version'
    $installedVersion = 0
    if ((Test-Path $installedFile) -and (Test-Path (Join-Path $catalogTarget 'catalog.sqlite'))) {
        $rawVer = Get-Content $installedFile -Raw -ErrorAction SilentlyContinue
        if ($rawVer) { [void][int]::TryParse($rawVer.Trim(), [ref]$installedVersion) }
    }
    if ($installedVersion -ge $packedVersion) {
        Write-Host "Catalogo: a versao $installedVersion ja instalada e igual ou mais nova que a do pacote ($packedVersion). Mantida."
    } else {
        $db = Join-Path $catalogTarget 'catalog.sqlite'
        $dbTmp = Join-Path $catalogTarget 'catalog.sqlite.tmp'
        try {
            foreach ($suffix in '-wal', '-shm', '-journal') { Remove-Item ($db + $suffix) -Force -ErrorAction SilentlyContinue }
            Copy-Item (Join-Path $catalogDir 'catalog.sqlite') $dbTmp -Force
            Move-Item $dbTmp $db -Force
            Copy-Item (Join-Path $catalogDir 'catalog.version') $installedFile -Force
            Write-Host "Catalogo versao $packedVersion instalado em $catalogTarget (antes: $installedVersion)."
        } catch {
            Remove-Item $dbTmp -Force -ErrorAction SilentlyContinue
            throw "Nao consegui instalar o catalogo (o Revit ou o gbfam esta aberto?). Feche o Revit e rode de novo. $($_.Exception.Message)"
        }
    }
}

# Ferramentas compartilhadas (por exemplo o cadcraft-cli do GB DWG Export): uma copia so, para todos os anos do Revit.
$tools = Join-Path $here 'tools'
if (Test-Path $tools) {
    $toolsTarget = Join-Path $env:APPDATA 'GestaoBIM\Tools'
    New-Item -ItemType Directory -Force $toolsTarget | Out-Null
    # O ArchLang (GB Layout) vem com o Node e os pacotes npm: troca a pasta inteira para nao sobrar arquivo de versao antiga.
    $archLangTarget = Join-Path $toolsTarget 'archlang'
    if ((Test-Path (Join-Path $tools 'archlang')) -and (Test-Path $archLangTarget)) {
        try { Remove-Item $archLangTarget -Recurse -Force -ErrorAction Stop }
        catch { Write-Warning "Nao consegui limpar $archLangTarget (algum node.exe aberto?): $($_.Exception.Message)" }
    }
    Copy-Item (Join-Path $tools '*') $toolsTarget -Recurse -Force
    Get-ChildItem $toolsTarget -Recurse -File | Unblock-File
    Write-Host "Ferramentas instaladas em $toolsTarget"
}

if (-not $KeepPyRevitEdition -and ($manifests | Where-Object Name -eq 'GBMaterialStudio.addin')) {
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    foreach ($old in 'GBMaterialStudio.extension', 'ValberMaterialStudio.extension') {
        $folder = Join-Path $env:APPDATA "pyRevit\Extensions\$old"
        if (Test-Path $folder) {
            $backup = Join-Path $env:APPDATA "pyRevit\$old-backup-$stamp"
            try {
                Move-Item $folder $backup
                Write-Host "Edicao antiga em pyRevit movida para $backup (evita aba duplicada)."
            } catch {
                Write-Warning "Nao consegui mover $folder (o Revit esta aberto?). Feche o Revit e rode de novo."
            }
        }
    }
}

# Copia o desinstalador para %APPDATA%\GestaoBIM para quem instalou pelo .exe poder remover depois.
if ($manifests) {
    $uninstallTarget = Join-Path $env:APPDATA 'GestaoBIM'
    if ([IO.Path]::GetFullPath($here).TrimEnd('\') -ne [IO.Path]::GetFullPath($uninstallTarget).TrimEnd('\')) {
        New-Item -ItemType Directory -Force $uninstallTarget | Out-Null
        foreach ($uFile in 'Desinstalar.bat', 'Uninstall.ps1') {
            $src = Join-Path $here $uFile
            if (Test-Path $src) {
                $dst = Join-Path $uninstallTarget $uFile
                Copy-Item $src $dst -Force
                Unblock-File $dst
            }
        }
        foreach ($manifest in $manifests) {
            $dst = Join-Path $uninstallTarget $manifest.Name
            Copy-Item $manifest.FullName $dst -Force
            Unblock-File $dst
        }
    }
}

Write-Host ''
Write-Host 'Pronto. Abra o Revit: a aba "Gestao BIM" aparece sozinha.'
Write-Host 'Na primeira vez o Revit pergunta se confia no add-in: escolha "Sempre carregar".'
