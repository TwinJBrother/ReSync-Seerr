# Seerr Sync 2.0 — plugin para Jellyfin 12

Quando você **remove uma série ou um filme do Jellyfin**, o plugin acerta o resto sozinho (padrão: cerca de 3 segundos depois):

- **Seerr:** limpa o registro da mídia (equivale ao *Clear Data*). O botão **Request** volta a aparecer.
- **Radarr / Sonarr:** remove o título de **todas** as instâncias configuradas que o tiverem (filmes no Radarr, séries no Sonarr). Você pode ter quantas instâncias quiser.

Só séries inteiras e filmes são tratados. Episódio ou temporada isolados são ignorados.

> **Status:** esta versão foi escrita e revisada por leitura e por simulações da lógica, mas **ainda não foi compilada nem testada em um servidor real**. Veja [Antes de usar](#antes-de-usar).

---

## Sumário

1. [Antes de usar](#antes-de-usar)
2. [Requisitos](#requisitos)
3. [Instalação](#instalação)
4. [Configuração](#configuração)
5. [Como funciona](#como-funciona)
6. [Travas de segurança](#travas-de-segurança)
7. [Varredura do Seerr](#varredura-do-seerr)
8. [Isolamento](#isolamento)
9. [Custo e desempenho](#custo-e-desempenho)
10. [Cenários comuns](#cenários-comuns)
11. [Limitações conhecidas](#limitações-conhecidas)
12. [Solução de problemas](#solução-de-problemas)
13. [Compilar e publicar](#compilar-e-publicar)
14. [Novidades da 2.0](#novidades-da-20)
15. [Estrutura do código](#estrutura-do-código)

---

## Antes de usar

- **Não existe modo teste (dry run).** O plugin age de verdade desde a primeira remoção. Remover do Radarr/Sonarr perde monitoramento e histórico daquele título.
- **Primeira rodada segura:** deixe as instâncias do Radarr/Sonarr **desmarcadas em "Ativa"** (só o Seerr age), ou teste com um título descartável.
- **Reorganizando a biblioteca à mão** (mover ou renomear pastas, trocar caminhos)? Desmarque "Ativa" nas instâncias antes, ou aumente a espera em *Avançado*. Veja [Limitações](#limitações-conhecidas).
- **Sem compilação testada:** se o build no GitHub acusar erro `error CS...`, o problema é de código, não de configuração. Copie as linhas do erro para corrigir.

## Requisitos

| Item | Versão |
|---|---|
| Jellyfin | 12.x (ABI `12.0.1.0`) |
| .NET (para compilar) | 10.0 |
| Seerr | opcional; precisa de API key de administrador ou com permissão de gerenciar requests |
| Radarr / Sonarr | opcional; API v3, uma API key por instância |

O Seerr é opcional. Sem ele, o plugin só remove do Radarr/Sonarr, e **sem** a checagem de requests pendentes. Se você usa Seerr, configure-o.

## Instalação

### Pelo repositório do Jellyfin (recomendado)

1. No Jellyfin: **Painel > Plugins > Repositórios > Adicionar**.
2. URL do repositório:
   `https://raw.githubusercontent.com/TwinJBrother/ReSync-Seerr/main/manifest.json`
3. Vá em **Catálogo**, instale o **Seerr Sync** e **reinicie o Jellyfin**.
4. Configure em **Painel > Plugins > Seerr Sync**.

### Manual

Copie `Jellyfin.Plugin.SeerrSync.dll` para a pasta de plugins (`plugins/SeerrSync_2.0.1.0/`; no Docker, `/config/plugins/`; no Linux, `/var/lib/jellyfin/plugins/`), **apague as pastas de versões anteriores** (mesmo GUID) e reinicie.

## Configuração

Em **Painel > Plugins > Seerr Sync**:

### Geral
- **Ativado:** liga/desliga o plugin inteiro.

### Seerr
- **URL:** ex. `http://localhost:5055`. Aceita caminho base (`http://host/seerr`). Redirecionamentos (até 3) são seguidos **só dentro do mesmo servidor** (por exemplo caminho base ou http→https); para outro servidor, o erro mostra o destino e você informa essa URL.
- **API key:** a do administrador (Seerr > Configurações > Geral).
- **Testar conexão:** valida a URL, a key e a permissão (administrador ou gerenciar requests).

### Radarr e Sonarr
- **+ Adicionar instância:** cada instância aparece como uma linha **fechada** (nome, tipo e host). Clique na linha (setinha) para abrir e editar. Instâncias novas já nascem abertas; as salvas voltam fechadas.
- Cada instância tem: **Tipo** (Radarr = filmes, Sonarr = séries), **Nome** (só para identificar), **URL**, **API key**, **Ativa** e os botões **Testar** e **Remover**.
- Instâncias desmarcadas em "Ativa" são ignoradas (e aparecem como "desativada" no título da linha).

### Avançado (recolhido)

| Opção | Padrão | O que faz |
|---|---|---|
| Não remover do Radarr/Sonarr se os vídeos ainda existirem | **ligado** | Protege contra o Jellyfin ter só "perdido" o item (falha de scan, NAS desmontado, upgrade do Radarr). |
| Apagar também os arquivos no disco | desligado | Passa `deleteFiles=true` ao Radarr/Sonarr. É a **única** forma de arquivos serem apagados, e quem apaga é o Radarr/Sonarr. |
| Adicionar à lista de exclusão | desligado | Impede listas de importação de readicionarem o título. |
| Espera após remoção (s) | 3 (0 a 300) | Tempo antes de agir; o título é conferido de novo na biblioteca. |
| Máximo de limpezas por varredura | 10 | Acima disso a varredura do Seerr **aborta** por segurança. |
| Disjuntor (remoções em 10 min) | 25 | Mais que isso pausa tudo por 1 hora. |

## Como funciona

Fluxo de uma remoção, em ordem:

1. O Jellyfin avisa que uma série/filme foi removido. Outros tipos são ignorados na hora.
2. O plugin espera **a espera configurada** (3 s). Remoções repetidas do mesmo título dentro desse tempo contam como uma só (a mais recente vence).
3. **Confere a biblioteca de novo** por TMDB e TVDB. Se o título existe (renomeação, upgrade, outra cópia), não faz nada.
4. **Seerr** (se configurado): consulta o título.
   - Request pendente/aprovado, download em andamento, ou Seerr sem informar os requests → **nada é feito em nenhum serviço**.
   - O título ainda existe por outro link ou id → **nada em nenhum serviço**.
   - Status já foi "disponível" e todos os links apontam para itens inexistentes → **limpa o registro** e segue para o Radarr/Sonarr.
   - Seerr não conhece o título, ou não há o que limpar → segue só para o Radarr/Sonarr.
5. **Radarr/Sonarr** (se houver instância ativa do tipo certo):
   - Com a opção de proteção ligada, confere o disco: se o arquivo sumiu, olha a **pasta** (upgrades do Radarr trocam o arquivo). Havendo vídeo, mantém. Sem caminho, erro de E/S ou disco lento (mais de 8 s), **mantém**.
   - Senão, procura o título em cada instância e o remove: Radarr por **TMDB**; Sonarr por **TVDB** (ou, sem TVDB, lista as séries e casa pelo TMDB).
   - Erro em uma instância não impede as outras.

**Retentativas:** erros passageiros (rede, 408, 429, 5xx) repetem com intervalos de 10 s, 30 s, 2 min, 5 min, 15 min e 30 min. Erros permanentes (API key recusada, URL errada, resposta que não é JSON) **não** repetem. Esgotadas as tentativas, o plugin agenda uma varredura.

**Sem TMDB:** se o título removido não tem TMDB e há Seerr configurado, o plugin não consegue consultá-lo (o Seerr só é consultado por TMDB). Nesse caso agenda uma varredura em vez de agir direto.

Todas as ações são **idempotentes**: repetir um trabalho que falhou no meio não causa dano.

## Travas de segurança

| Trava | Efeito |
|---|---|
| Nova conferência na biblioteca após a espera | Renomeações e upgrades não disparam nada. |
| Request vivo no Seerr | Nada é tocado em nenhum serviço. |
| Seerr sem informar os requests | Mantém tudo (na dúvida, não age). |
| Título ainda existe sob outro link/id | Mantém tudo. |
| Status do Seerr em andamento/bloqueio | Não limpa o Seerr. |
| Vídeos ainda no disco (ou pasta com vídeo) | Não remove do Radarr/Sonarr. |
| Sem caminho / disco lento / erro de E/S | Não remove do Radarr/Sonarr. |
| Biblioteca vazia na varredura | Varredura aborta. |
| Candidatas acima do máximo | Varredura aborta e lista até 20 delas no log. |
| **Disjuntor** (mais de 25 remoções em 10 min) | Cancela o que estava na espera, ignora novas remoções por 1 h e adia varreduras até o fim da pausa. |
| Redirecionamentos | Seguidos (até 3) só no mesmo host. Outro host nunca recebe a API key nem o `DELETE`; o erro mostra o destino. |
| 404 em HTML | Tratado como URL errada, não como "já removido". Só 404 em JSON conta como "já removido". |

## Varredura do Seerr

Limpa registros do Seerr cujos itens **não existem mais** no Jellyfin. Funciona como rede de segurança para o que aconteceu com o servidor desligado ou para eventos perdidos.

- **Quando roda:** na inicialização do Jellyfin e todo dia às **04:00**. Também manualmente em **Painel > Tarefas Agendadas > "Sincronizar Seerr com a biblioteca" > Executar agora**. Falhas ou o disjuntor também a agendam.
- **Como decide:** lista as mídias do Seerr (250 por página), compara os links do Jellyfin com os itens que existem e reavalia **cada candidata** com o detalhe atualizado (que traz os requests) antes de limpar. As mesmas regras de segurança da remoção valem aqui.
- **Só mexe no Seerr.** A varredura nunca remove nada do Radarr/Sonarr.
- Se o Seerr estiver fora do ar (por exemplo, ainda subindo no boot), ela repete com intervalos crescentes.

## Isolamento

O plugin se liga ao Jellyfin em **quatro pontos**:

1. Um evento: **remoção** de item (`ItemRemoved`).
2. Uma tarefa agendada: a varredura.
3. Um endpoint, `SeerrSync/Test` (só administradores), usado pelos botões "Testar".
4. Um serviço próprio (o motor), registrado sem substituir nenhum serviço do Jellyfin.

**Não** escuta itens adicionados ou atualizados, reprodução, sessões nem dados de usuário, e não adiciona middleware ou filtros. Portanto:

- série nova, scan automático da biblioteca e refresh de metadados passam sem o plugin ver nada;
- reprodução em TVs, desktops e transcodificação não passa pelo plugin.

**O que ele altera:** só faz `DELETE` no Seerr e no Radarr/Sonarr, e só do título removido. No Jellyfin ele **apenas lê** (consulta ids na biblioteca). Não escreve, não apaga, não move arquivos e não dispara scan.

**Segredos:** as API keys ficam na configuração do plugin (acessível a administradores) e **nunca** vão para o log.

## Custo e desempenho

- **Ocioso: zero.** Sem timers, sem polling, sem handler por item adicionado, sem middleware.
- **Por remoção:** uma tarefa curta, uma consulta local à biblioteca e poucas chamadas HTTP (2 ao Seerr + 2 por instância que tiver o título).
- **Um único `HttpClient`** compartilhado pelos três serviços, com conexão persistente. Conexão com limite de 5 s e total de 20 s por chamada.
- O manipulador do evento, que roda na thread do Jellyfin, só confere o tipo, valida e agenda; todo o trabalho pesado (rede e disco) acontece fora dela. A checagem de disco usa uma thread dedicada, para que um NAS travado não consuma threads do Jellyfin.
- A velocidade percebida é a da rede e dos 3 s de espera, que existem de propósito.

## Cenários comuns

| Situação | O que acontece |
|---|---|
| Você apaga um filme/série pela interface do Jellyfin (arquivos somem) | Em ~3 s: Seerr limpo e removido do Radarr/Sonarr (sem apagar arquivos, salvo opção). |
| Há request pendente ou em download | Nada é tocado. |
| Você renomeia/move um título e o Jellyfin o reencontra em até 3 s | Nada acontece. |
| Radarr troca o arquivo (upgrade) | A trava da pasta mantém o filme no Radarr. |
| Mesmo título em duas bibliotecas e você remove uma cópia | Nada acontece (a outra cópia é encontrada). |
| Você remove uma biblioteca inteira | Se passar de 25 remoções em 10 min, o disjuntor pausa tudo. Os arquivos continuam no disco, então a proteção de disco também mantém o Radarr/Sonarr. |
| NAS cai e o Jellyfin "perde" muitos itens | Disjuntor pausa por 1 h e cancela o que estava na espera. |
| Seerr/Radarr/Sonarr fora do ar | Repete com intervalos crescentes; depois agenda varredura. |
| API key errada | Erro claro no log; não repete. |
| Série adicionada / scan automático / reprodução | Nenhum efeito. |
| Jellyfin reinicia durante a espera de 3 s | O Radarr/Sonarr daquele título não é acertado; o Seerr é acertado na varredura do boot. |

## Limitações conhecidas

- **Reorganização manual:** mover ou renomear pastas pode ser lido como remoção se o Jellyfin demorar mais que a espera para reencontrar o título. O plugin não distingue isso de uma exclusão. Desmarque "Ativa" antes de reorganizar ou aumente a espera.
- **Remoção em massa legítima** (mais de 25 em 10 min) aciona o disjuntor; o Seerr é acertado depois pela varredura, mas o Radarr/Sonarr **não**.
- **Filmes soltos numa pasta com outros filmes:** a trava de pasta (para upgrades do Radarr) os mantém no Radarr. É conservador, não perigoso.
- **Cópia sem TMDB/TVDB identificado** na biblioteca não é vista pelo plugin.
- **Séries só com TMDB (sem TVDB)** são achadas no Sonarr listando todas as séries (uma chamada maior).
- **Seerr antigo:** requests aprovados que nunca viram "concluídos" contam como ativos e impedem a limpeza. Versões atuais do Seerr marcam como concluídos.
- **HTTPS com certificado autoassinado** falha na conexão; o plugin repetiria por cerca de 55 minutos. Na rede local, prefira `http`.
- **Clear Data** apaga também o histórico de requests concluídos daquela mídia.

## Solução de problemas

Os logs do plugin ficam no log do Jellyfin (Painel > Logs). Mensagens úteis:

| Mensagem | Significado |
|---|---|
| `Seerr limpo: '...'` | Registro limpo no Seerr. |
| `Removido de Radarr '...': '...'` | Título removido dessa instância. |
| `... mantido em todos os servicos` | Uma trava impediu qualquer ação (o motivo vem na mesma linha). |
| `os arquivos ainda existem no disco` | A proteção de disco manteve o Radarr/Sonarr. |
| `DISJUNTOR: mais de N remocoes...` | Remoções em massa; plugin pausado por 1 h. |
| `Varredura abortada: ...` | Biblioteca vazia ou candidatas acima do máximo. |
| `... respondeu 401/403` | API key recusada ou sem permissão. |
| `... redirecionou para <URL>; use essa URL` | O redirecionamento era para outro host (ou passou de 3 saltos); informe a URL indicada, com o caminho base se houver. |
| `a resposta nao e JSON` | URL errada ou proxy no meio. |
| `... (tentarei de novo)` | Erro passageiro; haverá nova tentativa. |

**Nada acontece ao remover um título:**
1. O plugin está **Ativado** e o Seerr ou ao menos uma instância está configurado e válido? (O log de inicialização avisa se estiver inativo.)
2. Use os botões **Testar**.
3. Procure no log a linha do título: provavelmente uma trava o manteve.
4. O título tinha TMDB? Sem TMDB, com Seerr configurado, quem resolve é a varredura.

**O botão de teste dá erro após instalar:** reinicie o Jellyfin.

## Compilar e publicar

### Pelo GitHub (sem instalar nada)

O repositório tem dois workflows em `.github/workflows/`:

- **Build:** roda a cada envio e compila o plugin. Check verde = compila; se aparecer X vermelho, abra a execução e leia as linhas `error CS...`.
- **Release:** em **Actions > Release > Run workflow**, informe a versão (ex.: `2.0.1.0`). Ele compila, cria o release com `SeerrSync_<versão>.zip` e atualiza o `manifest.json` (a versão nova entra na frente, as anteriores permanecem).

Se o Release falhar ao atualizar o manifesto por permissão: **Settings > Actions > General > Workflow permissions > Read and write permissions** e rode de novo.

### Localmente

```
./build.sh        # só Docker; gera dist/SeerrSync_2.0.1.0/Jellyfin.Plugin.SeerrSync.dll
```

Ou, com o SDK .NET 10: `dotnet publish Jellyfin.Plugin.SeerrSync.csproj -c Release`.

## Novidades da 2.0

Reescrita enxuta, com mudanças que quebram compatibilidade com a 1.x:

**Removido:** dry run (Seerr e Radarr/Sonarr), sensor de 404 e índice, painel e endpoint de status, migração de configuração, cache de clientes HTTP e bloqueio por instância. Campos antigos da configuração são ignorados.

**Novo / melhor:**
- código ~3x menor (cerca de 700 linhas de C#, contra ~2.100);
- instâncias do Radarr/Sonarr recolhíveis e organizadas;
- um único cliente HTTP, uma única rotina de tentativas e uma única decisão de segurança (`Judge`) para remoção e varredura;
- nada é feito em nenhum serviço se o título ainda existe de outra forma;
- a checagem de disco olha a pasta (upgrade do Radarr) e mantém quando não dá para conferir;
- redirecionamentos só são seguidos dentro do mesmo host (a API key nunca vai para outro servidor);
- 404 em HTML tratado como URL errada;
- o disjuntor cancela o que estava na espera, e a varredura respeita a pausa;
- verificação em disco em thread dedicada, fora do pool do Jellyfin.

## Estrutura do código

```
.github/workflows/
  build.yml                  compila a cada envio
  release.yml                publica o release e atualiza o manifest.json
Jellyfin.Plugin.SeerrSync/
  Plugin.cs                  plugin, configuração, registro de serviços, endpoint de teste
  Clients.cs                 HTTP comum + clientes do Seerr, Radarr e Sonarr
  SyncEngine.cs              motor: evento, fila com tentativas, regras de decisão, varredura, tarefa agendada
  Configuration/configPage.html   página de configuração
  Jellyfin.Plugin.SeerrSync.csproj, build.yaml, build.sh
```

Decisões de projeto, em uma linha cada:

- **`Enqueue`:** única rotina de "depois de um atraso, com tentativas". Mesma chave = a mais recente vence (debounce e coalescência).
- **`Judge`:** única decisão (manter tudo / só Radarr-Sonarr / limpar o Seerr), usada pela remoção e pela varredura.
- **`Review`:** consulta o Seerr, decide e limpa; compartilhada pelos dois fluxos.
- **`Fail`:** único tratamento de erro (repetir ou abortar).
- **`Endpoint`:** o serviço alvo (nome, URL, key) viaja como um objeto em toda chamada HTTP.
