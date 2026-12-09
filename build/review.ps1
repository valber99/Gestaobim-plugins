<#
.SYNOPSIS
    Revisao por IA (Codex, via xreview) das mudancas atuais ou dos arquivos indicados.
.DESCRIPTION
    Monta a lista de arquivos alterados (git diff + nao rastreados), chama xreview review e guarda a saida em
    docs/revisoes/<data>.md. A revisao e entrada para a conversa, nao porta de qualidade: vale o que for confirmado
    no codigo. Precisa de "codex login" em dia.
.EXAMPLE
    ./build/review.ps1
.EXAMPLE
    ./build/review.ps1 -Files src/GBRender/UI/RenderWindow.cs -Timeout 5m
#>
[CmdletBinding()]
param(
    [string]$Files = "",
    [string]$Context = "",
    [string]$Timeout = "10m"
)

$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    $comando = Get-Command xreview -ErrorAction SilentlyContinue
    if ($comando -isnot [System.Management.Automation.ApplicationInfo]) {
        Write-Host "xreview nao encontrado no PATH. Veja docs/VERIFICACAO.md para a alternativa manual." -ForegroundColor Yellow
        exit 2
    }

    $lista = $Files
    if (-not $lista) {
        $alterados = @(git diff --name-only HEAD) + @(git ls-files --others --exclude-standard)
        $lista = (@($alterados | Where-Object { $_ -and (Test-Path $_) } | Sort-Object -Unique)) -join ","
    }
    if (-not $lista) {
        Write-Host "Nada alterado para revisar."
        exit 0
    }

    if (-not $Context) {
        $Context = "Revisao das mudancas no repositorio Gestao BIM, plugins do Revit 2025 a 2027 (C#, net8.0/net10.0-windows). Procure erro de logica, uso incorreto da API do Revit, transacao sem rollback, excecao engolida, texto sem acento indevido e teste faltando para o que mudou."
    }

    Write-Host "Revisando: $lista"
    Write-Host "Isto pode levar alguns minutos..."
    $saida = @(xreview review --workdir $repo --timeout $Timeout --context $Context --files $lista 2>&1)
    $codigo = $LASTEXITCODE

    $pasta = Join-Path $repo "docs\revisoes"
    New-Item -ItemType Directory -Force -Path $pasta | Out-Null
    $arquivo = Join-Path $pasta ("revisao-{0:yyyyMMdd-HHmm}.md" -f (Get-Date))
    $linhas = New-Object "System.Collections.Generic.List[string]"
    $linhas.Add("# Revisao por IA")
    $linhas.Add("")
    $linhas.Add("- Data: " + (Get-Date -Format "dd/MM/yyyy HH:mm"))
    $linhas.Add("- Arquivos: " + $lista)
    $linhas.Add("- Codigo de saida: " + $codigo)
    $linhas.Add("")
    $linhas.Add("## Saida")
    $linhas.Add("")
    $linhas.Add("~~~text")
    foreach ($linha in $saida) { $linhas.Add([string]$linha) }
    $linhas.Add("~~~")
    $linhas.Add("")
    Set-Content -Path $arquivo -Value $linhas -Encoding UTF8

    foreach ($linha in $saida) { Write-Host $linha }
    Write-Host ""
    Write-Host "Salvo em $arquivo"
    if ($codigo -ne 0) {
        Write-Host "A revisao nao concluiu (codigo $codigo)." -ForegroundColor Yellow
        Write-Host "Se a saida tiver 401 Unauthorized, rode: codex login"
    }
    exit $codigo
}
finally {
    Pop-Location
}
