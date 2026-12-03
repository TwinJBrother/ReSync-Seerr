# Seerr Sync (Jellyfin 12) v2.0

Quando uma série/filme é removido do Jellyfin, o plugin acerta o resto (padrão: ~3 s depois):

- **Seerr:** limpa o registro (equivalente ao *Clear Data*); o botão Request volta.
- **Radarr / Sonarr:** remove o título de **todas** as instâncias configuradas que o tiverem.

Só séries inteiras e filmes (episódio/temporada isolados são ignorados).

## Instalar

Pelo repositório do GitHub: o workflow `Release` (Actions > Release > Run workflow, versão `2.0.0.0`) compila, publica o zip e atualiza o
`manifest.json`. No Jellyfin: Painel > Plugins > Repositórios > adicionar a URL raw do `manifest.json`; depois Catálogo > Seerr Sync > Instalar e reiniciar.

## Novidades da 2.0 (quebra compatibilidade com a 1.x)

Reescrita enxuta: sem *dry run*, sem sensor de 404/índice, sem painel de status, configuração simplificada (campos antigos são ignorados),
um único cliente HTTP, instâncias do Radarr/Sonarr recolhíveis, e novas travas (não segue redirecionamentos, checa a pasta no upgrade do Radarr,
nada é feito se o título ainda existe de outra forma, varredura respeita a pausa do disjuntor).

## Atenção: não existe mais modo teste

O plugin age de verdade desde a primeira remoção. Para testar com segurança, deixe as instâncias Radarr/Sonarr
**desmarcadas ("Ativa")** no início, ou use um título descartável. Remover do Radarr/Sonarr perde monitoramento e histórico.

## Como decide

1. Espera `GraceSeconds`, confere de novo na biblioteca (TMDB **e** TVDB). Se o título existe, não faz nada.
2. Seerr: se houver request pendente/aprovado, download em andamento, ou o Seerr não informar os requests, **nada é feito
   em nenhum serviço**. Senão limpa o registro (só se o status já foi "disponível" e todos os links apontam para itens inexistentes).
3. Radarr/Sonarr: se os vídeos ainda existem no disco (padrão), não remove. Senão remove onde o título existir
   (Radarr por TMDB; Sonarr por TVDB, ou TMDB se faltar). Padrão: sem apagar arquivos, sem lista de exclusão.

Varredura do Seerr (tarefa agendada: boot + 04:00, ou "Executar agora"): limpa registros órfãos; aborta com biblioteca vazia
ou mais de `MaxDeletesPerRun` candidatas. Disjuntor: mais de `StormThreshold` remoções em 10 min cancela o que estava na espera e pausa 1 h.
Erro passageiro (429/5xx/rede): repete com intervalos crescentes. Erro permanente (API key/URL): não repete.

## Custo

Ocioso: zero (sem timers, polling ou middleware). Por remoção: 1 consulta local + 2 chamadas ao Seerr + 2 por instância que tiver o título.
Uma única conexão HTTP persistente é compartilhada pelos três serviços.

## Limites

- **Não foi compilado nem testado em servidor real** (sem .NET SDK no ambiente de criação). Se `./build.sh` acusar erro, envie a mensagem.
- Séries só com TMDB e sem TVDB são achadas no Sonarr listando todas as séries (uma chamada maior).
- Remoção sem TMDB com Seerr configurado é resolvida pela varredura, não pelo evento.
- Clear Data apaga também os requests concluídos daquela mídia.
