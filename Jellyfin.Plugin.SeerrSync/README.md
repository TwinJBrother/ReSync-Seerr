# Seerr Sync (Jellyfin) v1.4

Quando uma série/filme é apagado no Jellyfin, o plugin acerta o resto sozinho, em tempo real (padrão: ~3 s):

- **Seerr:** limpa o registro "fantasma" (o equivalente ao *Clear Data*), e o botão Request volta.
- **Radarr / Sonarr:** remove o título de **todas** as instâncias configuradas que o tiverem, para não baixar de novo.

Só séries inteiras e filmes. Episódio ou temporada apagado isoladamente não faz nada.

## Compilar (sem instalar .NET: só Docker)

    ./build.sh

Resultado: `dist/SeerrSync_1.4.0.0/Jellyfin.Plugin.SeerrSync.dll`. Copie só essa DLL para:

- Docker: `/config/plugins/SeerrSync_1.4.0.0/`
- Linux (pacote): `/var/lib/jellyfin/plugins/SeerrSync_1.4.0.0/`

Apague a pasta de versões anteriores (`SeerrSync_1.3.0.0` etc.): mesmo GUID, conflitam. Reinicie o Jellyfin.
Depois: Painel > Plugins > Seerr Sync. Preencha o Seerr e/ou adicione instâncias de Radarr/Sonarr (cada uma tem botão **Testar**).

## Primeiro uso (dois modos teste, LIGADOS por padrão)

1. Painel > Logs: procure `Seerr Sync`, `[DRY-RUN] limparia no Seerr` e `[DRY-RUN] removeria de Radarr/Sonarr`.
2. No Seerr, "requests ativos" tem que ser um número. Se aparecer `?`, o plugin se recusa a agir (e avisa no log).
3. Quando as linhas estiverem certas, desligue cada modo teste separadamente. Radarr/Sonarr tem o seu: remover de lá
   perde monitoramento, perfis e histórico do título.

## Como decide (remoção no Jellyfin)

1. Espera `GraceSeconds` (3 s). Se o título voltar (upgrade/renomeação), cancela.
2. Confere de novo na biblioteca por TMDB **e** TVDB. Se existir sob outro id, não faz nada.
3. **Seerr** (se configurado): consulta o título; se houver request pendente/aprovado ou download em andamento,
   **nada é feito em nenhum serviço**. Se o Seerr não informar os requests, também não (fail-closed).
   Senão, limpa o registro (todas as travas da v1.3: status, links ausentes, etc.).
4. **Radarr/Sonarr** (se configurados): para cada instância do tipo certo, procura o título (Radarr por TMDB; Sonarr por TVDB, ou
   TMDB se faltar TVDB) e remove onde existir. Padrão: **sem apagar arquivos** e **sem lista de exclusão**.
   Se os arquivos de vídeo ainda existirem no disco, não remove (o Jellyfin só "perdeu" o item); a leitura do disco
   roda fora do worker e com prazo de 8 s, então um NAS travado não congela o plugin.

Radarr/Sonarr só reagem a **remoção real** (evento). O sensor de 404, a varredura do boot e a diária mexem só no Seerr.
Sem Seerr configurado, o plugin remove do Radarr/Sonarr sem poder conferir requests: use por sua conta e risco.

## Gatilhos (um worker, sem timers nem polling)

1. Remoção no Jellyfin → Seerr + Radarr/Sonarr (acima).
2. App recebe 404 em `/Items/{id}` → resolve o título pelo índice Jellyfin→Seerr e limpa só ele no Seerr, sem varrer.
3. Boot / "Executar agora" / 04:00 diário / disjuntor / falhas → varredura completa do Seerr (Jellyfin e Seerr em paralelo).

## Segurança

- Disjuntor: mais de `StormThreshold` remoções em 10 min pausa tudo por 1 h (eventos dessa janela **não** são reprocessados
  no Radarr/Sonarr; o Seerr é acertado depois por uma varredura com teto).
- Varredura do Seerr aborta com biblioteca vazia ou mais de `MaxDeletesPerRun` candidatas (o log lista as candidatas).
- Erro permanente (API key/URL/resposta que não é JSON): pausa de 10 min do serviço (por instância no Radarr/Sonarr),
  sem martelar. Erro passageiro (429/5xx/rede): tenta de novo com intervalos crescentes e respeita `Retry-After`.
- Tudo é idempotente: repetir um trabalho que falhou no meio não causa dano.
- Conexão HTTP persistente (keep-alive) por serviço; recriada só se URL/API key mudarem.

## Custo

Ocioso: zero. Por requisição ao Jellyfin: uma comparação de status. Por 404: no máximo um lookup (mesmo id ignorado por 10 min).
Por remoção: 1 consulta local + 2 chamadas ao Seerr + 2 por instância que tiver o título.

## Limites conhecidos

- **NÃO foi compilado nem testado em servidor real.** Use os modos teste e leia o log. Feito para Jellyfin 12 (.NET 10).
- Clear Data apaga também os requests CONCLUÍDOS daquela mídia (histórico).
- Remover do Radarr/Sonarr é irreversível para o monitoramento/histórico (o título pode ser readicionado manualmente).
- Séries só com TMDB e sem TVDB são achadas no Sonarr listando todas as séries (uma chamada maior, só nesse caso).
- Remoção em massa legítima (acima do disjuntor ou do teto) é bloqueada de propósito.
- O sensor de 404 depende do Jellyfin aceitar um `IStartupFilter` de plugin; se não aceitar, só ele para.

## O que mudou da v1.3

Integração com Radarr/Sonarr (várias instâncias, modo teste próprio, trava de arquivos no disco, painel e botão Testar por instância) ·
Seerr agora opcional · requests em andamento bloqueiam também o Radarr/Sonarr · camada HTTP única para os três serviços ·
conferência da biblioteca por TMDB e TVDB juntos · remoção sem TMDB resolvida pelo índice.
