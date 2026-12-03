<#
.SYNOPSIS
  Smoke do cliente da CLI remota do D.A.N.T.E. (#365, AD-88) no PowerShell 5.1 ou 7 (Windows, e PowerShell 7 em
  Linux/macOS).

.DESCRIPTION
  Sem -Url (padrão): só o cliente, sem host. Publica a CLI numa pasta temporária (ou usa -Dante), gera uma credencial de
  teste num cofre em arquivo temporário (DANTE_REMOTO_TOKEN_ARQUIVO) e confere versão, recusa de credencial por
  argumento, gerar sem sobrescrever (só o hash na saída), URL inválida ou sem TLS, porta fechada (6) e --json vazio em
  erro. Não liga serviço, não abre porta, não usa rede externa e não toca no cofre padrão.

  -GerenciadorDeCredenciais (só Windows): também exercita o Gerenciador de Credenciais real (alvo "dante-cli",
  CredWriteW/CredReadW). Se já existir uma credencial "dante-cli", o smoke NÃO a toca e marca a verificação como
  pulada. Se criar a credencial de teste, apaga-a no fim (cmdkey /delete:dante-cli).

  -Url (SÓ depois de uma ativação autorizada do host, ver docs/development/cli-remota-ativacao.md): consulta o host
  com a credencial já cadastrada no cofre do usuário (sem lê-la), confere o contrato v1, que uma credencial
  desconhecida sai 5, que http:// fora de loopback é recusado pelo cliente e, com -UrlNomeErrado, que um nome fora do
  certificado sai 6.

  Saída: uma linha "ok", "FALHA" ou "pulado" por verificação, nunca o conteúdo da credencial. Código 0 só se tudo
  passar.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File deploy\cli-remota\smoke-cliente.ps1 -GerenciadorDeCredenciais
.EXAMPLE
  pwsh -File deploy/cli-remota/smoke-cliente.ps1 -Dante "$env:LOCALAPPDATA\dante\cli\dante.exe"
.EXAMPLE
  pwsh -File deploy/cli-remota/smoke-cliente.ps1 -Url https://<host>/ -Repo dante -Grupo engenharia -Issue 359
#>
[CmdletBinding()]
param(
    [string]$Dante,
    [switch]$GerenciadorDeCredenciais,
    [string]$Url,
    [string]$Repo,
    [string]$Grupo,
    [int]$Issue,
    [string]$UrlNomeErrado
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$noWindows = $env:OS -eq 'Windows_NT'
$raiz = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..'))
$variaveis = @('DANTE_MODO', 'DANTE_REMOTO_URL', 'DANTE_REMOTO_TOKEN_ARQUIVO')
if ($Url -and (-not $Repo -or -not $Grupo)) { throw '-Url exige -Repo e -Grupo.' }

$temporario = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'dante-smoke-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporario | Out-Null
$script:falhas = 0
$script:total = 0
$script:ultimo = $null
$salvas = @{}
foreach ($nome in $variaveis) { $salvas[$nome] = [Environment]::GetEnvironmentVariable($nome, 'Process') }

# Executa a CLI com só as variáveis dadas (as da CLI começam limpas) e devolve código, stdout e stderr.
function Invoke-Dante {
    param([hashtable]$Ambiente, [string[]]$Argumentos)
    foreach ($nome in $variaveis) { [Environment]::SetEnvironmentVariable($nome, $null, 'Process') }
    foreach ($nome in $Ambiente.Keys) { [Environment]::SetEnvironmentVariable($nome, $Ambiente[$nome], 'Process') }
    $saida = Join-Path $temporario 'stdout.txt'
    $erros = Join-Path $temporario 'stderr.txt'
    try {
        $processo = Start-Process -FilePath $script:executavel -ArgumentList $Argumentos -NoNewWindow -Wait -PassThru `
            -RedirectStandardOutput $saida -RedirectStandardError $erros
        $script:ultimo = [pscustomobject]@{
            Codigo = $processo.ExitCode
            Saida  = ([IO.File]::ReadAllText($saida)).Trim()
            Erros  = ([IO.File]::ReadAllText($erros)).Trim()
        }
    }
    finally {
        foreach ($nome in $variaveis) { [Environment]::SetEnvironmentVariable($nome, $null, 'Process') }
    }
    return $script:ultimo
}

function Test-Verificacao {
    param([string]$Nome, [bool]$Passou)
    $script:total++
    if ($Passou) { Write-Output "ok     $Nome" }
    else { Write-Output "FALHA  $Nome (código $($script:ultimo.Codigo))"; $script:falhas++ }
}

function Get-HashDoToken([string]$Token) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Token)) } finally { $sha.Dispose() }
    return 'sha256:' + (($bytes | ForEach-Object { $_.ToString('x2') }) -join '')
}

$criouNoGerenciador = $false
try {
    if ($Dante) {
        $script:executavel = (Resolve-Path $Dante).Path
    }
    else {
        $publicado = Join-Path $temporario 'cli'
        & dotnet publish ([IO.Path]::Combine($raiz, 'src', 'Dante.Cli')) -c Release -o $publicado -m:1 --nologo -v quiet | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou ($LASTEXITCODE)." }
        $script:executavel = Join-Path $publicado ($(if ($noWindows) { 'dante.exe' } else { 'dante' }))
    }
    $plano = @('esteira', 'plano', '--repo', 'dante', '--grupo', 'engenharia', '--modo', 'remoto')
    $fechada = 'https://127.0.0.1:9/'

    if (-not $Url) {
        $r = Invoke-Dante @{} @('--version')
        Test-Verificacao '--version sai 0 com a versão' ($r.Codigo -eq 0 -and $r.Saida -like 'dante *')

        $r = Invoke-Dante @{} @('esteira', 'plano', '--repo', 'dante', '--grupo', 'engenharia', '--token', 'dcli_valorQueNaoPodeVoltar')
        Test-Verificacao 'credencial por argumento é uso inválido (2) sem eco' `
            ($r.Codigo -eq 2 -and $r.Saida -eq '' -and $r.Erros -notlike '*dcli_valor*')

        $r = Invoke-Dante @{ DANTE_MODO = 'talvez' } @('esteira', 'plano', '--repo', 'dante', '--grupo', 'engenharia')
        Test-Verificacao 'DANTE_MODO inválido é uso inválido (2)' ($r.Codigo -eq 2)

        $cofre = [IO.Path]::Combine($temporario, 'cofre', 'token-remoto')
        $r = Invoke-Dante @{ DANTE_REMOTO_TOKEN_ARQUIVO = $cofre } @('remoto', 'credencial', 'gerar')
        $token = if (Test-Path -LiteralPath $cofre) { ([IO.File]::ReadAllText($cofre)).Trim() } else { '' }
        Test-Verificacao 'credencial gerar (arquivo) sai 0 e imprime só o hash do token' `
            ($r.Codigo -eq 0 -and $r.Saida -cmatch '^sha256:[0-9a-f]{64}$' -and $token -ne '' -and $r.Saida -eq (Get-HashDoToken $token))
        Test-Verificacao 'o token não aparece no stdout nem no stderr' `
            ($token -ne '' -and -not $r.Saida.Contains($token) -and -not $r.Erros.Contains($token))

        $r = Invoke-Dante @{ DANTE_REMOTO_TOKEN_ARQUIVO = $cofre } @('remoto', 'credencial', 'gerar')
        Test-Verificacao 'gerar de novo não sobrescreve (4)' `
            ($r.Codigo -eq 4 -and $r.Saida -eq '' -and ([IO.File]::ReadAllText($cofre)).Trim() -eq $token)

        $r = Invoke-Dante @{ DANTE_REMOTO_TOKEN_ARQUIVO = $cofre } $plano
        Test-Verificacao 'remoto sem DANTE_REMOTO_URL é configuração inválida (4)' ($r.Codigo -eq 4 -and $r.Saida -eq '')

        foreach ($invalida in @('http://example.invalid/', 'https://usuario:s3gr3d0@example.invalid/', 'https://example.invalid/?x=1')) {
            $r = Invoke-Dante @{ DANTE_REMOTO_TOKEN_ARQUIVO = $cofre; DANTE_REMOTO_URL = $invalida } $plano
            Test-Verificacao "URL recusada pelo cliente (4): $invalida" ($r.Codigo -eq 4 -and $r.Erros -notlike '*s3gr3d0*')
        }

        $r = Invoke-Dante @{ DANTE_REMOTO_TOKEN_ARQUIVO = $cofre; DANTE_REMOTO_URL = $fechada } ($plano + '--json')
        Test-Verificacao 'porta fechada é falha do transporte (6), stdout vazio, sem cair para o local' `
            ($r.Codigo -eq 6 -and $r.Saida -eq '' -and $r.Erros -like 'erro:*')

        $r = Invoke-Dante @{ DANTE_MODO = 'remoto'; DANTE_REMOTO_TOKEN_ARQUIVO = $cofre; DANTE_REMOTO_URL = $fechada } `
            @('esteira', 'plano', '--repo', 'dante', '--grupo', 'engenharia')
        Test-Verificacao 'DANTE_MODO=remoto vale sem --modo (6)' ($r.Codigo -eq 6)

        $r = Invoke-Dante @{ DANTE_REMOTO_TOKEN_ARQUIVO = (Join-Path $temporario 'nao-existe'); DANTE_REMOTO_URL = $fechada } $plano
        Test-Verificacao 'cofre sem credencial sai 5 sem enviar' ($r.Codigo -eq 5)

        if ($GerenciadorDeCredenciais) {
            if (-not $noWindows) {
                Write-Output 'pulado -GerenciadorDeCredenciais só existe no Windows'
            }
            else {
                # Cofre padrão do Windows: sem DANTE_REMOTO_TOKEN_ARQUIVO.
                $r = Invoke-Dante @{} @('remoto', 'credencial', 'gerar')
                if ($r.Codigo -eq 4) {
                    Write-Output 'pulado já existe uma credencial dante-cli no Gerenciador de Credenciais; o smoke não a toca'
                }
                else {
                    $criouNoGerenciador = $r.Codigo -eq 0
                    Test-Verificacao 'Gerenciador de Credenciais: gerar (CredWriteW) sai 0 e imprime só o hash' `
                        ($r.Codigo -eq 0 -and $r.Saida -cmatch '^sha256:[0-9a-f]{64}$')
                    $r = Invoke-Dante @{} @('remoto', 'credencial', 'gerar')
                    Test-Verificacao 'Gerenciador de Credenciais: gerar de novo não sobrescreve (4)' ($r.Codigo -eq 4 -and $r.Saida -eq '')
                    # Lida (CredReadW) e aceita como token: a consulta chega ao transporte e falha na porta fechada (6),
                    # não na credencial (5).
                    $r = Invoke-Dante @{ DANTE_REMOTO_URL = $fechada } $plano
                    Test-Verificacao 'Gerenciador de Credenciais: a credencial gravada é lida (CredReadW) e usada (6)' ($r.Codigo -eq 6)
                    if ($criouNoGerenciador) {
                        & cmdkey.exe "/delete:dante-cli" | Out-Null
                        $criouNoGerenciador = $LASTEXITCODE -ne 0
                        $r = Invoke-Dante @{ DANTE_REMOTO_URL = $fechada } $plano
                        Test-Verificacao 'Gerenciador de Credenciais: apagada, a consulta sai 5 sem enviar' ($r.Codigo -eq 5)
                    }
                }
            }
        }
    }
    else {
        $consulta = @('esteira', 'plano', '--repo', $Repo, '--grupo', $Grupo, '--modo', 'remoto')
        if ($Issue -gt 0) { $consulta += @('--issue', [string]$Issue) }
        $doUsuario = @{}
        if ($salvas['DANTE_REMOTO_TOKEN_ARQUIVO']) { $doUsuario['DANTE_REMOTO_TOKEN_ARQUIVO'] = $salvas['DANTE_REMOTO_TOKEN_ARQUIVO'] }

        $r = Invoke-Dante ($doUsuario + @{ DANTE_REMOTO_URL = $Url }) ($consulta + '--json')
        $formato = $null
        try { $formato = ($r.Saida | ConvertFrom-Json).formato } catch { $formato = $null }
        Test-Verificacao 'plano remoto sai 0 ou 3 com o contrato dante.esteira.plano/v1' `
            (($r.Codigo -eq 0 -or $r.Codigo -eq 3) -and $formato -eq 'dante.esteira.plano/v1' -and $r.Erros -eq '')

        $desconhecida = Join-Path $temporario 'desconhecida'
        Invoke-Dante @{ DANTE_REMOTO_TOKEN_ARQUIVO = $desconhecida } @('remoto', 'credencial', 'gerar') | Out-Null
        $r = Invoke-Dante @{ DANTE_REMOTO_TOKEN_ARQUIVO = $desconhecida; DANTE_REMOTO_URL = $Url } $consulta
        Test-Verificacao 'credencial não declarada no host sai 5 (401)' ($r.Codigo -eq 5 -and $r.Saida -eq '')

        $inseguro = 'http://' + ($Url -replace '^https://', '')
        $r = Invoke-Dante ($doUsuario + @{ DANTE_REMOTO_URL = $inseguro }) $consulta
        Test-Verificacao 'o cliente não rebaixa para http:// fora de loopback (4)' ($r.Codigo -eq 4)

        if ($UrlNomeErrado) {
            $r = Invoke-Dante ($doUsuario + @{ DANTE_REMOTO_URL = $UrlNomeErrado }) $consulta
            Test-Verificacao 'nome fora do certificado é recusado no TLS (6)' ($r.Codigo -eq 6 -and $r.Erros -like '*TLS*')
        }
    }
}
finally {
    if ($criouNoGerenciador) { & cmdkey.exe "/delete:dante-cli" | Out-Null }
    foreach ($nome in $variaveis) { [Environment]::SetEnvironmentVariable($nome, $salvas[$nome], 'Process') }
    Remove-Item -LiteralPath $temporario -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Output "smoke da CLI remota: $($script:total - $script:falhas)/$($script:total) ok"
if ($script:falhas -gt 0) { exit 1 }
exit 0
