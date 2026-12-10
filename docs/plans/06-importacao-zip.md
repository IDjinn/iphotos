# 06 — Importação de fotos por ZIP

> Fase 2 · Depende de: 03A (inventário/hashes p/ dedupe) · Alimenta: 07 (settings)
> Objetivo: permitir importar para a galeria do dispositivo um arquivo `.zip`
> contendo fotos/vídeos, com validação, extração segura, deduplicação, progresso
> cancelável e relatório final.

> **Revisão 2026-10-02 — abordagem server-side implementada.** A decisão do usuário
> foi por extração no **backend** (não no dispositivo): o zip é enviado via
> `POST /api/imports/zip` e processado pelo worker (contrato em 09 §3.4). HEIC é
> transcrito no servidor (Magick.NET/libheif); vídeos e sidecars do Takeout são
> ignorados e contados; dedupe idempotente por hash; sem álbuns. Este documento
> descreve o fluxo **device-side** original, mantido como fase futura (útil p/
> modo offline e para salvar vídeos na galeria) — as seções §3/§4 (validação,
> zip-slip, ignorados) continuam como referência de regras.

> **Revisão 2026-10-04 — import Takeout-aware (server-side).** O worker agora
> entende o formato Google Takeout e preserva metadados:
> - **Sidecars JSON** ao lado da mídia, nos dois layouts — `<arquivo>.json` (legado)
>   e `<arquivo>.supplemental-metadata.json` (atual), casados por caminho no mesmo
>   diretório (case-insensitive). Fornecem `photoTakenTime`→`takenAt` (fallback
>   `creationTime`), `geoDataExif`/`geoData`→GPS (`0,0` = sem local), `title` e
>   `description` (colunas novas em `photos`; contrato 09 §3.2).
> - **Pastas de data**: `YYYY-MM-DD` no caminho semeia `takenAt` ausente; pastas
>   só-ano (ex. "Fotos de 2025") não semeiam — o EXIF do worker de variantes
>   preenche lacunas depois (fill-if-missing; seed é autoritativo, nunca
>   sobrescrito).
> - **Vídeos**: ✅ importados desde 2026-10-05 (doc 15) — `mp4 m4v mov webm avi 3gp`
>   entram pelo mesmo `PhotoService` (poster/duração via ffmpeg no worker) e o
>   sidecar do Takeout os semeia igual às fotos; contador novo `videosImported`
>   no job. O contador `videosIgnored` (2026-10-04, legado) foi removido do
>   contrato em 2026-10-09. Parte real analisada na época (part 005,
>   8,6 GiB): 1.672 imagens (5,19 GiB), 394 vídeos (2,84 GiB), 1.502 sidecars.
> - **Multi-parte**: cada parte (`takeout-…-1-00N.zip`) é um job independente —
>   importar todas as partes; duplicadas entre partes viram `duplicated`.
> - **Limites server-side vigentes** (nota: a tabela §3 abaixo descreve a fase
>   device-side futura e está desatualizada vs. o server-side): zip até
>   `ZipImport:MaxZipBytes` (100 GiB), máx. 50.000 entradas (`ZipImport:MaxEntries`),
>   ingresso grande apenas via LAN (túnel Cloudflare corta em ~100 MB — 09 §3.4).
> - **Fila**: worker acorda via Postgres LISTEN/NOTIFY (sem polling quente;
>   fallback 30 s) — 09 §3.4.

> **Revisão 2026-10-05b — progresso sobrevive ao reload (estado `Uploading`).** Duas
> correções para "reabrir a página mostra como se nada estivesse sendo importado":
> - **Novo estado `JobState.Uploading`** (antes de `Queued`): `POST /api/imports/zip`
>   cria o registro do job **antes** do primeiro byte do corpo (client manda
>   `jobId` próprio na query; duplicado → 409). Ao fim do staging o job faz
>   `MarkQueued` + `pg_notify` explícito (o trigger só dispara em INSERT, e o
>   INSERT inicial ainda não era executável pelo worker). Erro/desconexão no meio
>   do stream apaga o blob parcial e marca o job como **falha permanente**
>   ("upload interrupted") — bytes não são retomáveis. Na inicialização o worker
>   falha permanentemente jobs `Uploading` com mais de 30 min (`FailStaleUploadsAsync`,
>   cobre crash/restart da API no meio do upload).
> - **Restore do painel web consertado (StrictMode)**: o efeito de montagem
>   guardava `restoredRef` sincronamente; no double-mount do dev o segundo setup
>   saía cedo e a resposta de `GET /api/imports` era descartada como "cancelled" —
>   em `next dev` o painel nunca restaurava nada. Agora a promise é memoizada em
>   ref (`restorePromiseRef ??=`): ambos os mounts aguardam a mesma resposta e o
>   dedupe por `job.id` evita linhas duplicadas. Painel mapeia `Uploading` → linha
>   "Receiving on server…" (badge + spinner, sem % — o servidor não conhece os
>   bytes recebidos) e retoma o polling também nesse estado.

> **Revisão 2026-10-04b — staging local (o zip não vai mais ao S3).** Até então o
> zip bruto era replicado ao provider de blobs principal (S3) antes do 202: para
> uma parte de 8,6 GiB o upload ao S3 levava dezenas de minutos com a UI presa em
> "100%" (o 202 só voltava após o PUT completo ao S3 e o worker baixava o zip de
> volta de lá). Agora o arquivamento bruto vai para um **provider de staging em
> disco local**: `POST /api/imports/zip` grava em `StorageService:StagingProvider`
> (compose: provider `filesystem` do storage host, volume `storage-data`) e responde
> 202 assim que o zip está staged (segundos, escrita local). O worker lê o zip do
> staging local e só as **fotos processadas** sobem ao provider principal (S3).
> Fluxo vigente: **client → API → staging local → unzip → processamento → S3**.
> Endpoints/handler usam o `IBlobStorage` com chave `"staging"`; sem
> `StagingProvider` configurado, o staging aliasa o backend principal
> (retrocompatível). Web: após 100% dos bytes a UI mostra "Storing archive on
> server…" e um watchdog de 15 min converte travamento do servidor em erro claro.

> **Revisão 2026-10-10 — cleanup de blobs de staging (orphan sweep).** Encontrados
> ~16 GB de zips órfãos no staging: quando a API morre no meio do upload (restart
> do Docker, deploy), ninguém marca o job `Uploading` nem apaga o blob parcial — o
> sweep antigo só rodava no startup do worker e **nunca removia o arquivo** (o
> handler só apaga no caminho feliz). Agora o `ZipImportCleanupWorker` roda no
> startup **e a cada 15 min** (`ZipImportCleanup:IntervalMinutes`), em duas etapas
> (`ZipImportCleanupService`):
> 1. **Falha uploads abandonados**: passe de startup usa 30 min
>    (`StartupStaleUploadMinutes`, semântica do sweep antigo, que foi movido para
>    cá); passes periódicos usam 24 h (`StaleUploadHours`) — um upload legítimo
>    pode streamar por horas, então só idade grande prova que morreu.
> 2. **Apaga o arquivo staged** de todo job terminal (`Failed`/`Done`) ainda não
>    limpo, marcando `blob_deleted_at` (coluna nova, migration
>    `AddZipImportBlobDeletedAt`) para não reescanear histórico antigo para sempre.
>    Delete é idempotente (arquivo já ido ⇒ sucesso) e falha só loga — a próxima
>    passada tenta de novo.

> **Revisão 2026-12-10 — casamento de sidecars robusto + reimport aplica metadata.**
> Auditoria do import Takeout achou três buracos que perdiam metadata já suportada:
> - **Nomes de sidecar fora do padrão** — `TakeoutMetadata.SidecarIndex` (por diretório,
>   case-insensitive, NFC) agora decodifica: sufixo `.supplemental-metadata` truncado pelo
>   teto de ~51 chars (`.supplemental-metad.json`, `.suppl.json`, `.s.json`); nome de mídia
>   truncado (casado por prefixo, **só** quando o nome do sidecar tem ≥ 40 chars — evita
>   `IMG_12.json` casar com `IMG_123.jpg`); duplicadas numeradas (`a(1).jpg` ↔
>   `a.jpg(1).json` / `a.jpg.supplemental-metadata(1).json`); sidecar sem extensão
>   (`IMG_1.json`). Nome exato sempre vence (`party(1).jpg` com sidecar literal).
> - **Cópias editadas** — `a-edited.jpg` (e variantes localizadas `-editado`, `-bearbeitet`,
>   `-modifié`, `-編集済み`…) não têm sidecar próprio e herdam o da original. Ambas são importadas.
> - **Reimport de foto já salva** — antes só promovia live photo. Agora a duplicata recebe a
>   metadata do import (`Photo.ApplyReimportMetadata`): valores do **sidecar** atualizam a
>   linha (mesma precedência do 1º import, sidecar > EXIF); a **data de pasta** só preenche
>   lacuna; valores ausentes nunca apagam nada; GPS move em par. Não há endpoint de edição
>   de título/descrição, então nenhum valor do usuário é sobrescrito. Reimportar um Takeout
>   antigo corrige a biblioteca sem re-upload.
>
> **Avaliação — export de dados do iCloud (privacy.apple.com → "Obter uma cópia dos seus
> dados" → Fotos do iCloud)**: viável como **parser separado**, não reaproveita os sidecars
> JSON. Formato (fontes comunitárias — PhotoMigrator, immich-go `from-icloud`; Apple não
> documenta o layout): zips em partes (`iCloud Photos Part X of Y.zip`) com mídia original
> em `Photos/`, metadados em `Photo Details.csv` / `Photo Details-N.csv` (colunas relatadas:
> `imgName, fileChecksum, favorite, hidden, deleted, originalCreationDate, viewCount,
> importDate`) e um CSV por álbum em `Albums/` (coluna `imgName`/`imageName`/`Images`).
> Sem título/descrição, sem nomes de pessoas; GPS só via EXIF do arquivo. Aproveitável hoje:
> `originalCreationDate` → `takenAt`, e `deleted` → pular itens apagados. `favorite`,
> `hidden` e álbuns dependem de suporte no backend (inexistente — ver doc 09). Riscos: CSV
> e arquivo podem cair em partes diferentes (precisa de índice persistido entre jobs ou
> import multi-parte), formato/fuso de data não documentado, e relatos de export só com CSVs
> (contas com Proteção Avançada de Dados). **Pré-requisito**: inspecionar um export real
> antes de implementar.

## 1. Contexto atual

- Library tab (`src/app/(tabs)/library.tsx`) já tem o padrão de "utility cards"
  (Favorites, Locked Folder) — o card "Import from ZIP" segue esse padrão. Hoje há
  um placeholder "Coming soon" nas Settings apontando para esta fase.
- Salvamento na galeria: `expo-media-library` (`saveToLibraryAsync`) — encapsular
  em `src/data/media-repository.ts` (regra do projeto).
- Deleção/compartilhamento já usam padrões em `src/utils/share.ts`.
- Inventário do doc 03A fornece `content_hash` para dedupe.

## 2. Fluxo do usuário

```
[Card "Import from ZIP" na Library]  ou  [Settings → Backup → Import ZIP]
   → seleção do arquivo (document picker)
   → tela de resumo: nome, tamanho, nº de entradas válidas, botão Import
      [x] Criar álbum "Imported — <nome do zip>"   (default: on)
   → progresso (extração → hashing → salvando) com Cancel
   → relatório: importadas X · duplicadas Y · ignoradas Z · falhas W (+ detalhes)
```

- Entradas duplicadas são **puladas e contabilizadas** (não perguntar por item).
- Cancelamento: interrompe entre itens; itens já salvos permanecem; limpa cache.

## 3. Validação do ZIP

| Regra | Valor / comportamento |
|---|---|
| Extensões aceitas | `jpg jpeg png heic heif webp gif mp4 mov m4v` [ABERTO: webm/avi] |
| Ignorados silenciosamente | `__MACOSX/**`, arquivos ocultos (`.*`), Thumbs.db, `.DS_Store` |
| ZIP criptografado | Erro claro: "protected/encrypted ZIPs are not supported" |
| ZIP aninhado | Ignorado com aviso no relatório (sem recursão na Fase 2) |
| Tamanho máximo do zip | 4 GB (depende da lib — §5) |
| Máx. de entradas | 10.000 (falha rápida com aviso antes de extrair) |
| Entrada individual | ≤ 4 GB; nome de saída sanitizado |
| Espaço livre | Checar antes de extrair: tamanho do zip × 1.2 disponível em cache |
| Zip vazio/sem mídia | Erro "no supported files found in this ZIP" |

## 4. Segurança

- **Zip-slip**: ao extrair, normalizar cada caminho e rejeitar entradas com `..`
  ou caminho absoluto. Extração **aplanada** para o cache (sem subdiretórios —
  nomes renomeados `import-<n>.<ext>` se colidirem), eliminando o risco por design.
- Memória: **nunca** carregar o zip inteiro em RAM — extração item a item para
  `FileSystem.cacheDirectory/import-zip/`.
- Limpeza do cache em `finally` (sucesso, erro ou cancel).
- Zips são somente-leitura como fonte: nada é sobrescrito no local original.

## 5. Biblioteca (decisão D7)

| Opção | Prós | Contras |
|---|---|---|
| **A. `react-native-zip-archive` (nativa)** — recomendada | Extração nativa streaming p/ disco, zips gigantes, zip64 | Exige dev build (já é o fluxo do app) |
| B. `fflate`/`jszip` (JS) | Compatível com Expo Go | Memória limita a ~100–200 MB; sem streaming prático |

- Wrapper `src/utils/zip.ts` esconde a lib do resto do app:
  `inspectZip(uri) → { entries, encrypted, totalSize }` e
  `extractNext(entry) → { filePath }` (iterador arquivo a arquivo).
- A escolha não afeta o restante do fluxo — trocar depois é local.

## 6. Dedupe e salvamento

1. Extrair entrada → `SHA-256` do arquivo (mesma rotina do inventário).
2. Hash já presente em `backup_inventory` (ou em `asset_hashes` de imports
   anteriores) → marcar duplicada, **não salvar**.
3. Senão → `MediaLibrary.saveToLibraryAsync(path)` (lote com pausa p/ cancelar);
   registrar hash no inventário como `pending` (entra no backup conforme regras
   de pastas — cairá na pasta de destino padrão do sistema, ex. Pictures).
4. Álbum opcional: `albums-repository.createAlbum('Imported — <nome>')` e
   `addAssets` com os ids salvos (se ≥1 salvo).

## 7. Progresso e estado

- `src/stores/import-zip.ts`: `{ phase: 'validating'|'extracting'|'hashing'|'saving'|'done'|'error',
  current, total, lastReport, cancel() }` — UI lê daqui; única importação por vez.
- Relatório persiste até a próxima importação (revisível da tela de origem).
- Notificação local opcional ao concluir em background [ABERTO futuro].

## 8. Tarefas

- [ ] 6.1 Adicionar lib (D7) + wrapper `src/utils/zip.ts` (inspect/extract iterativo)
- [ ] 6.2 Validações do §3 (incl. zip-slip, espaço livre, falha rápida 10k entradas)
- [ ] 6.3 Store `import-zip.ts` com fases e cancelamento
- [ ] 6.4 Pipeline: extrair → hash → dedupe → save em lote
- [ ] 6.5 Álbum opcional "Imported — <nome>"
- [ ] 6.6 Card na Library + entrada em Settings (doc 07)
- [ ] 6.7 Tela de progresso + relatório detalhado (expandir falhas/duplicadas)
- [ ] 6.8 Testes: zip com 1k fotos; zip corrompido; zip criptografado; cancel no meio;
      dedupe real (importar 2x o mesmo zip → 2ª vez 100% duplicadas)

## 9. Critérios de aceite

1. Importar um zip de 500 MB com 300 fotos em dispositivo médio sem estourar
   memória (perfil de RAM verificado).
2. Reimportar o mesmo zip → "300 duplicated, 0 imported" e nenhuma cópia nova na galeria.
3. Zip com `__MACOSX` e arquivos ocultos importa só a mídia válida.
4. Cancelar no meio preserva os itens já salvos e limpa o cache por completo.
5. Zip criptografado/corrompido gera mensagem clara, sem crash.
6. Fotos importadas aparecem na galeria, entram no inventário e respeitam as regras
   de backup (doc 04) sem passos extras.
