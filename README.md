# NexaPanel Agent

Aplicativo Windows opcional do NexaPanel. Roda na sessão do usuário e se comunica com o servidor após o pareamento. Com um PC vinculado a um painel, alimenta as telas **Computador** e **Mídia**.

## Recursos

- Uso de CPU e processadores lógicos, memória e ocupação dos discos configurados.
- Métricas de GPU e sensores térmicos quando o hardware, os drivers e as permissões permitem.
- Faixa e estado de reprodução de aplicativos compatíveis com os controles de mídia do Windows.
- Reproduzir ou pausar, avançar, voltar, ajustar o volume e alternar o mudo conforme as permissões locais.
- Ícone na bandeja e opção **Iniciar ao entrar no Windows**.

## Projetos complementares

| Repositório | Função |
| --- | --- |
| [NexaPanel Firmware](https://github.com/antonio-abrantes/nexapanel-firmware) | Painel ESP32 que exibe as métricas e envia os comandos de mídia. |
| [NexaPanel Server](https://github.com/antonio-abrantes/nexapanel-server) | Recebe os dados do agente e administra o pareamento, os vínculos e as permissões dos painéis. |

## Instalar e parear

1. No Windows x64, extraia o ZIP autossuficiente inteiro e abra `NexaPanel.Agent.exe`. O pacote inclui o runtime .NET.
2. Informe a URL do servidor, clique em **Solicitar pareamento** e aprove a solicitação correspondente em **Pareamentos** na administração.
3. Abra **Painéis → detalhes do painel → Computador e Mídia** e selecione o PC. Use as permissões desse vínculo e as do agente para liberar os controles desejados.
4. Para leitura de temperatura da CPU, consulte o [PawnIO](https://pawnio.eu/). Se o driver exigir elevação, encerre o agente pela bandeja e reabra o executável como administrador.

A configuração, os logs e a identidade de pareamento protegida por DPAPI ficam em `%LOCALAPPDATA%\NexaPanel\Agent`. Ao atualizar, encerre pela bandeja, preserve esse diretório e abra o executável do novo pacote. Se usava a inicialização automática, desmarque e marque a opção no novo executável para atualizar o caminho.

## Compilar e empacotar

Use o **SDK .NET 8.0.424** indicado em [global.json](global.json). O agente usa WinForms e tem como destino Windows x64.

```powershell
dotnet build NexaPanel.Agent.sln -c Release
.\scripts\Publish-Windows.ps1 -Destination .\dist
```

O [script de publicação](scripts/Publish-Windows.ps1) gera um ZIP autossuficiente para `win-x64` com um atalho para o instalador oficial do PawnIO. Para incluir um instalador já baixado da versão 2.2.0, informe seu caminho com `-PawnIoInstaller`. O script verifica o SHA-256 do arquivo.
