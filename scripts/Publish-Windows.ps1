[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Destination,
    [string]$PawnIoInstaller,
    [switch]$SemInstaladorPawnIO
)

$ErrorActionPreference = 'Stop'
$pawnIoUrl = 'https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe'
$pawnIoSha256 = '1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032'
$project = Join-Path $PSScriptRoot '..\src\NexaPanel.Agent\NexaPanel.Agent.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$archiveName = "NexaPanel-Agent-$version-win-x64"

if ($PawnIoInstaller -and $SemInstaladorPawnIO) {
    throw 'Informe o instalador local ou publique com o link de download.'
}
if ($SemInstaladorPawnIO) { $archiveName += '-com-link-PawnIO' }
$archive = Join-Path $destinationPath "$archiveName.zip"
if (Test-Path -LiteralPath $archive) { throw "O pacote ja existe em $archive." }

New-Item -ItemType Directory -Force -Path $destinationPath | Out-Null
$resolvedDestination = (Resolve-Path -LiteralPath $destinationPath).ProviderPath
$stage = Join-Path $resolvedDestination ('nexapanel-publish-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $app = Join-Path $stage 'NexaPanel-Agent'
    if (!$SemInstaladorPawnIO) {
        if (!$PawnIoInstaller) {
            $PawnIoInstaller = Join-Path $stage 'PawnIO_setup.exe'
            Invoke-WebRequest -Uri $pawnIoUrl -OutFile $PawnIoInstaller -UseBasicParsing -TimeoutSec 60
        }
        if ((Get-FileHash -LiteralPath $PawnIoInstaller -Algorithm SHA256).Hash -ne $pawnIoSha256) {
            throw 'O SHA-256 do instalador oficial do PawnIO 2.2.0 nao confere.'
        }
    }

    $publishLock = Join-Path $stage 'packages.lock.json'
    dotnet publish $project -c Release -r win-x64 --self-contained -o $app "-p:NuGetLockFilePath=$publishLock"
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish retornou $LASTEXITCODE." }
    if ($SemInstaladorPawnIO) {
        @('[InternetShortcut]', "URL=$pawnIoUrl") |
            Set-Content -LiteralPath (Join-Path $app 'Baixar PawnIO.url') -Encoding ascii
    } else {
        Copy-Item -LiteralPath $PawnIoInstaller -Destination (Join-Path $app 'PawnIO_setup.exe')
    }

    @'
Extraia todo o ZIP antes de abrir o NexaPanel Agent.
Para a temperatura da CPU, instale o PawnIO oficial se ele ainda nao estiver instalado.
O PawnIO exige permissao de administrador para a leitura padrao dos sensores da CPU.
Abra NexaPanel.Agent.exe como administrador para ler esses sensores.

LibreHardwareMonitorLib 0.9.6, Mozilla Public License 2.0
https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/v0.9.6
https://www.mozilla.org/MPL/2.0/

Instalador oficial do PawnIO 2.2.0
https://github.com/namazso/PawnIO.Setup/releases/tag/2.2.0
'@ | Set-Content -LiteralPath (Join-Path $app 'Como executar.txt') -Encoding ascii

    $temporaryArchive = Join-Path $stage 'package.zip'
    Compress-Archive -LiteralPath $app -DestinationPath $temporaryArchive
    Copy-Item -LiteralPath $temporaryArchive -Destination $archive
    Get-Item -LiteralPath $archive
} finally {
    $resolvedStage = (Resolve-Path -LiteralPath $stage).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolvedStage) -eq $resolvedDestination -and
        [IO.Path]::GetFileName($resolvedStage) -like 'nexapanel-publish-*') {
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
