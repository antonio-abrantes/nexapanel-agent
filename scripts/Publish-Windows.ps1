[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Destination,
    [string]$PawnIoInstaller,
    [switch]$SemInstaladorPawnIO,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$pawnIoUrl = 'https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe'
$pawnIoSha256 = '1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032'
$project = Join-Path $PSScriptRoot '..\src\NexaPanel.Agent\NexaPanel.Agent.csproj'
$publishLock = Join-Path (Split-Path -Parent $project) 'packages.win-x64.lock.json'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$archiveName = "NexaPanel-Agent-$version-win-x64"

if ($PawnIoInstaller -and $SemInstaladorPawnIO) {
    throw 'Informe o instalador local ou publique com o link de download.'
}
if (!$PawnIoInstaller) { $archiveName += '-com-link-PawnIO' }
$archive = Join-Path $destinationPath "$archiveName.zip"
if (Test-Path -LiteralPath $archive) { throw "O pacote ja existe em $archive." }

New-Item -ItemType Directory -Force -Path $destinationPath | Out-Null
$resolvedDestination = (Resolve-Path -LiteralPath $destinationPath).ProviderPath
$stage = Join-Path $resolvedDestination ('nexapanel-publish-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $app = Join-Path $stage 'NexaPanel-Agent'
    if ($PawnIoInstaller) {
        if ((Get-FileHash -LiteralPath $PawnIoInstaller -Algorithm SHA256).Hash -ne $pawnIoSha256) {
            throw 'O SHA-256 do instalador oficial do PawnIO 2.2.0 nao confere.'
        }
    }

    $publishArgs = @($project, '-c', 'Release', '-r', 'win-x64', '--self-contained', '-o', $app,
        "-p:NuGetLockFilePath=$publishLock", '-p:RestoreLockedMode=true')
    if ($NoRestore) { $publishArgs += '--no-restore' }
    dotnet publish @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish retornou $LASTEXITCODE." }
    if (!$PawnIoInstaller) {
        @('[InternetShortcut]', "URL=$pawnIoUrl") |
            Set-Content -LiteralPath (Join-Path $app 'Baixar PawnIO.url') -Encoding ascii
    } else {
        Copy-Item -LiteralPath $PawnIoInstaller -Destination (Join-Path $app 'PawnIO_setup.exe')
    }

    @'
Extraia todo o ZIP antes de abrir NexaPanel.Agent.exe. O pacote inclui o runtime .NET.
Informe a URL do servidor, solicite o pareamento e aprove o código na administração web.
O agente roda na sessão do seu usuário. Use "Iniciar ao entrar no Windows" se desejar.
Para atualizar, feche o agente pela bandeja e abra o executável da nova pasta.
Para remover, desmarque a inicialização automática, saia pela bandeja e exclua a pasta extraída.
Configuração, logs e identidade DPAPI ficam em %LOCALAPPDATA%\NexaPanel\Agent.
Para cancelar o acesso ao servidor, revogue o computador na administração web.
Para temperatura da CPU, use o PawnIO oficial e execute com elevação se o driver exigir.

LibreHardwareMonitorLib 0.9.6, Mozilla Public License 2.0
https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/v0.9.6
https://www.mozilla.org/MPL/2.0/

Instalador oficial do PawnIO 2.2.0
https://github.com/namazso/PawnIO.Setup/releases/tag/2.2.0
'@ | Set-Content -LiteralPath (Join-Path $app 'Como executar.txt') -Encoding utf8

    $temporaryArchive = Join-Path $stage 'package.zip'
    Compress-Archive -LiteralPath $app -DestinationPath $temporaryArchive
    Move-Item -LiteralPath $temporaryArchive -Destination $archive
    Get-Item -LiteralPath $archive
    Get-FileHash -LiteralPath $archive -Algorithm SHA256
} finally {
    $resolvedStage = (Resolve-Path -LiteralPath $stage).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolvedStage) -eq $resolvedDestination -and
        [IO.Path]::GetFileName($resolvedStage) -like 'nexapanel-publish-*') {
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
