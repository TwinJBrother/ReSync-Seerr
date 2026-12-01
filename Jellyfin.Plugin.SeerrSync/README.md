# Seerr Sync (Jellyfin) v1.2

Quando uma serie/filme some do Jellyfin, limpa o registro "fantasma" no Seerr (o equivalente ao Clear Data),
para o botao Request voltar sem ninguem abrir o Seerr.

## Compilar (sem instalar .NET: so Docker)

    docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet publish -c Release -o out

Com o .NET 10 SDK instalado, e so `dotnet publish -c Release -o out`.
O resultado e `out/Jellyfin.Plugin.SeerrSync.dll`. Copie so essa DLL para:

- Docker: `/config/plugins/SeerrSync_1.2.0.0/`
- Linux (pacote): `/var/lib/jellyfin/plugins/SeerrSync_1.2.0.0/`

Se ja havia a v1.1, APAGUE a pasta `SeerrSync_1.1.0.0` (duas versoes com o mesmo GUID conflitam). Reinicie o Jellyfin.
Depois: Painel > Plugins > Seerr Sync > URL e API key do Seerr.

## Primeiro uso (modo teste LIGADO por padrao)

1. Reinicie: a tarefa "Sincronizar Seerr com a biblioteca" roda sozinha no boot.
2. Painel > Logs: procure `Seerr Sync` e `[DRY-RUN]`. Cada linha mostra status, jellyfinMediaId e requests ativos.
3. Se a lista estiver certa, desmarque "Modo teste". Dai em diante e automatico.

Se o Infinity Train NAO aparecer, antes de culpar o plugin abra o link "mediaUrl" dele (o mesmo que o Seerr usa em "Play on Jellyfin"):
se a pagina abrir, o item EXISTE no Jellyfin e o plugin esta certo em nao tocar nele; o problema ali e outro.

## Gatilhos (um unico worker, sem timers nem polling)

1. Remocao no Jellyfin -> limpa so aquele titulo apos GraceSeconds (15s). "Adicionado" de volta cancela.
2. Cliente (Moonfin/Wholphin/web) recebe 404 em `/Items/{id}` -> o worker confere se o item morreu e, se sim, varre em ~2s.
   Cooldown adaptativo (1 a 10 min).
3. Boot, botao "Executar agora", 04:00 diario (rede de seguranca; editavel/removivel em Tarefas Agendadas),
   falha do Seerr e fim do disjuntor -> varredura completa.

## Seguranca (todas precisam valer para limpar)

- Status no Seerr ja "disponivel/parcial/deletado" e SEM Pending/Processing/Blocklisted (HD ou 4K).
- Todo link do Jellyfin guardado no Seerr aponta para item que nao existe (conferido no conjunto vivo e item a item).
- O titulo nao existe na biblioteca sob outro id (renomeacao pelo Sonarr/Radarr), conferido por TMDB e TVDB.
- Sem request pendente/aprovado: o DELETE do Seerr apaga requests em cascata, entao request vivo bloqueia a limpeza.
- Disjuntor: mais de StormThreshold remocoes em 10 min pausa a limpeza por evento por 1h.
- Varredura aborta se a biblioteca vier vazia ou se achar mais candidatas que MaxDeletesPerRun (padrao 10).
- API key recusada / URL errada: erro claro no log, sem ficar repetindo. Seerr fora do ar: tenta de novo com intervalos crescentes.

## Limites conhecidos

- NAO foi compilado nem testado em servidor real. Use o modo teste e leia o log antes de ativar.
- Clear Data apaga tambem os requests CONCLUIDOS daquela midia (historico). Nao ha caminho mais suave confirmado na API.
- Se a serie continuar no Sonarr/Radarr, o scan do Seerr pode recriar o registro depois.
- Link antigo com o titulo ja re-adicionado sob outro id: o plugin nao mexe; quem religa e o scan do proprio Seerr.
- O sensor de 404 depende do Jellyfin aceitar um IStartupFilter de plugin; se nao aceitar, so ele para.
