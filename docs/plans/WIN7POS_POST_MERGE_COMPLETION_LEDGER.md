# Win7POS post-merge completion ledger

## Qualifica della latenza del carrello — 15 dicembre 2026

Il pacchetto ufficiale di main 21d55011 ha completato due Integrated12 valide con p95 sopra 250 ms in entrambe le viste. Il candidato pre-merge 66f0865 aveva superato Integrated12 e Final60 con lo stesso albero. Le qualifiche appartengono ai pacchetti misurati.

Sul carico diagnostico da 100.000 prodotti e 500 righe, la sola rimozione dell'animazione dal pannello di attesa ha ridotto il p95 da 193,220/209,345 ms a 136,997/150,718 ms in lista/griglia. Il controllo finale con animazione ha misurato 253,989/254,678 ms. Con il messaggio statico il p95 è 147,203/150,052 ms su 60 scansioni warm per vista. La prova funzionale verifica che il pannello blocchi ancora i clic e si chiuda al termine dell'operazione. Le due qualifiche lunghe richiedono il pacchetto ufficiale del merge e i relativi receipt.

## Recovery checkpoint — 14 dicembre 2026

Il riferimento remoto iniziale è `c00e0481b086c4adce23fe289f0dde83f177a506`. Il checkout ASUS è stato aggiornato di 109 commit tramite fast-forward dopo il backup locale dei due file untracked. Inventariati 162 branch locali, 124 remoti, 99 worktree, sei cloni indipendenti e uno stash. Le 147 PR iniziali comprendevano 131 merge, 12 chiusure senza merge e quattro PR aperte. Gli originali dei lavori locali con contenuto storico rimangono recuperabili.

| Attività | Evidenza datata | Stato del candidato |
| --- | --- | --- |
| Supply chain | La schedulata 48098836998 rilevava 14 occorrenze deprecate in due progetti di test. Le PR 143/144 lasciavano lock dei consumer incoerenti. | La PR 148 comprende le versioni proposte, i lock e il pin CodeQL della PR 134. Restore locked, 49 licenze su otto lock e 20 vettori negativi superati su ASUS. |
| Apertura importazione | La PR 146 legge lo stato all'apertura con i controlli di autorizzazione e di durata della vista esistenti. | Commit 5d10520 incluso nel candidato composto. Il 14 dicembre Integrated12 del pacchetto 5d si è interrotto per perdita del primo piano a 348,632 s. Il risultato parziale resta FAIL; Final60 su 5d non eseguito. |
| Registro e riepilogo | Gli operatori vedevano le sorgenti tecniche, anche nell'export. Con policy oraria assente il registro poteva perdere i movimenti carta già disponibili. | e35d7cf e c6e7d97 compongono i dati visibili, mantengono lo scope e preservano il contratto diagnostico. Sul candidato composto 6f590f6 la build harness net48/x86 e HISTORY_IMPORT_GUIDED_UX sono PASS. |
| Riconciliazione giugno | Ricontrollati i sette hash degli originali contro il confronto OOXML precedente. Giugno corrisponde a 4.954 movimenti in sorgente, ledger e proiezione. Sono osservate le date 1–23. | Copertura del 24–30 giugno da attestare. La policy temporale dei tre file moderni richiede ancora evidenza del provider. |
| Consegna operativa | Al checkpoint del 2 dicembre la baseline reale era a revisione 0; la consegna della successiva migrazione Admin si era arrestata prima della mutazione. | La cassa c401 resta il rollback documentato. Un nuovo pacchetto richiede propri receipt, backup e qualificazione. |
| Win7 e staging | L'host ASUS è Windows 11. La matrice Win7 SP1 richiede target e periferiche; la readiness staging è legata a shop, run, client e deployment. | Evidenze esterne aperte. Le prove sintetiche e le precedenti deroghe restano attribuite alla campagna di origine. |

L'esito di CI, Release Pack e delle qualifiche successive è legato allo SHA riportato dalle rispettive ricevute e nel report consolidato di questa recovery.

## Final stability closeout — 2026-08-11

- Repository closeout classification:
  `STABLE_MAIN_COMPLETE_WITH_OWNER_ACCEPTED_EXTERNAL_DEFERRALS`.
- Storefront release train Admin `#67` then Win7POS `#88`: merged normally with
  production/storefront defaults OFF and independently green CI.
- Grouped NuGet PR `#86`: `DONE_MERGED` at
  `7ad851cfe2e768770341a594ac68106a4629f4f0`; single-package PRs `#18` and
  `#19`: `DONE_SUPERSEDED_CLOSED` by that tested group.
- GitHub Actions PRs `#14`, `#15`, and `#16`: `DONE_MERGED` serially at
  `97331fd2bfcc2563740d6d17433cc9db4f248d54`,
  `9781ec39608d64c59a386b257446f6f8b2cdd350`, and
  `e6597209e682b6b93a523687189029935f4ad1b5`; each branch was updated from
  then-current `main` and passed fresh CI, Supply Chain, and CodeQL.
- Concurrent owner PR `#95` (product-image sync reliability): `DONE_MERGED` at
  `3f12f7d15d46706528145515c289e427370e0473`, with independently green CI,
  Supply Chain, and CodeQL; the final documentation PR revalidates the combined
  exact main.
- Canonical 25-row physical matrix: `25/25` terminal
  `DONE_OWNER_ACCEPTED_DEFERRED` for the exact final candidate because a Windows
  7 target and required peripherals were unavailable. Historical PASS evidence
  is retained but is not relabelled as final-SHA PASS.
- TASK-150 fresh staging acceptance and cleanup are canonical in the Admin
  repository; that evidence records the exact final Win7POS SHA after this PR
  merges.
- Release disposition: `RELEASE_CANDIDATE_UNSIGNED`; no production tag, no
  production deployment, and no production qualification.
- This section supersedes older `OPEN`, `PARTIAL`, `BLOCKED_EXTERNAL`, and
  `PENDING` status language only for the bounded final-stability closeout. Older
  sections remain immutable historical evidence for their original executions.

## Source and status rules

- Previous software baseline: `f3e779bd537d62ed0f3ddb5333149e9213e2c13f`;
  PR `#4` remains already merged and must not be merged again.
- PR-A software merge: `DONE_MERGED`; PR `#5` was integrated by fast-forward at
  `607e1f15fce64fed48e84e5fe680d40741ef6031`, without force push.
- PR-A main CI: run `29600645459`, `completed/success` on exact `607e1f1`.
- PR-A main Release Pack: run `29600645440`, `completed/success` on exact
  `607e1f1`; installer and release ZIP were downloaded and matched the embedded
  clean-main provenance.
- PR #7 receipt/recovery/hardware work: `DONE_MERGED` by normal merge commit
  `db623a5bf61c026662fe967b905b62940bec52e9`; exact-head and post-merge CI and
  Release Pack completed successfully.
- PR #6 versioned migrations: `DONE_MERGED` by normal merge commit
  `ea85d91b018ae90f81bead531bcca42253dd64ff`; exact-head CI and release evidence
  are recorded in the worklog and PR body.
- SYNC-1 correctness: `DONE_MERGED` through PR #8 at
  `6d9a9e0a863e3cb8310960ca08d395897b23c36c`.
- SYNC-2 supervisor: `DONE_MERGED` through PR #9 at normal merge commit
  `1be70172cab56895f66389a99b4a6fa92352c7e2`; exact-head and post-merge CI and
  Release Pack completed successfully.
- PERF-1 transport/apply optimization: `DONE_MERGED` through PR #10 at normal
  merge commit `0ad16bd2c40454c07d0ffb6e4908e23b89b4a5a1`, without force push.
  Exact-head CI run `29874926694` and Catalog Performance run `29874958148`
  completed successfully on `92e1c323d55ea7b00f3f8bfa35f32fe2fb28e391`;
  post-merge CI run `29875846523` and Release Pack run `29875846496` completed
  successfully on the final main SHA.
- RELEASE1-A: `DONE_MERGED` through PR #13 at normal merge commit
  `1832dcca8cc95054590b776c1741c61cc3821a7a`. RELEASE1-B repository-local
  supply-chain work is `DONE_MERGED` through PR #20 at normal merge commit
  `5313ff36365fc021fa323338eac6523049debebe`. Real production certificate,
  protected-tag signing and RFC3161 timestamp verification remain
  `BLOCKED_EXTERNAL`, so composite `P1-REL-01` is
  `PARTIAL_EXTERNAL_SIGNING`, not fully done.
- PERF-2: `DONE_MERGED` through three independent normal merges: PR #21
  (`81acd479c187469fe0dc31f9b0fb3a162312c1cc`), PR #22
  (`63152222a5dfcb2d3cce07cf550d928ccbadfd26`) and PR #23
  (`0c5052f3d32ead9a02b35367e554f918d4e44fd2`). The final exact-main CI,
  Security Supply Chain, Release Pack and Catalog Performance runs are
  `29908121321`, `29908121286`, `29908121289` and `29908134313`, all
  `completed/success` on `0c5052f3`.
- 2026-07-23 repo-local residual closure: SQLite durability is `DONE_MERGED`
  through PR #25 (`3887262`), ARCH-005 through PR #26 (`56b3803`), PR-C through
  PR #27 (`d6751576`), ProductRepository/ARCH-003 through PRs #28-#31
  (`6556a85`, `f2175ab`, `bc52904`, `38cf284`), and SaleRepository/PR-F through
  PRs #32-#38 (`0918437`, `0c95204`, `e2d8e24`, `93100e2`, `8bcbaea`,
  `f20030c`, `cc9f02c`). All were normal merges; their individual linked PR
  records retain the exact-head and post-merge evidence. Post-merge CI on PR #33
  merge `0c952047` failed in run `29985031154`; PR #34 remediated that failure
  and completed its post-merge workflows successfully.
- PERF-05 is `DONE_MERGED` through PR #39 at normal merge commit
  `93a5e4afa819f0de14513ddb7603091433d917ba` from exact head
  `777931aba66727779480fd6774d8c5c2548d5a3a`. Exact-head CI, Security Supply
  Chain and Release Pack runs `30005059126`, `30005059146` and `30005117027`,
  and post-merge runs `30005966795`, `30005966771` and `30005966770`, all
  completed successfully on their respective exact SHAs.
- This closeout's derived production-certification disposition is
  `BLOCKED_EXTERNAL`. The authoritative 25-row backlog status remains `OPEN` and
  its evidence lives only in `docs/QA/WIN7POS_EXTERNAL_VALIDATION_BACKLOG.md`;
  no external backlog row was changed by this repository-local closure.
- The Admin backend repository is available at
  `XNIW/merchandise-control-admin-web`, branch `main`, SHA `9406da338691e70e627c26867122499f944de897`.
  Its catalog-v2 change is not deployed to the configured staging environment,
  and no synthetic authenticated Win7POS session/fixture run exists; staging
  validation therefore remains `BLOCKED_EXTERNAL`.
- Supabase staging reconciliation is `BLOCKED_EXTERNAL` in this closeout: the
  source has 72 migration IDs, staging history has 79 and 71 are common. No
  authoritative source-provenance/recovery reconciliation manifest and verified
  backup for the eight remote-only Supabase staging migrations was supplied:
  `20260707183000`, `20260707200500`, `20260708003000`, `20260713010000`,
  `20260713020000`, `20260718120000`, `20260718235345`, `20260719090000`.
  Source-only `20260719170600` is recorded as observed evidence, not a repair
  instruction. No migration was repaired, rebased, baselined, reverted or
  deployed in this execution.
- Physical Windows 7 is `DEFERRED_BY_USER`. Real release signing/timestamp and
  production/hardware certification remain `BLOCKED_EXTERNAL`.
- A structural item becomes `DONE_MERGED` only after an explicit later merge.
  Publishing a green PR leaves it `READY_FOR_REVIEW`.

## A. External certification

This closeout's derived disposition: `BLOCKED_EXTERNAL`; authoritative backlog
status: `OPEN`; historical PASS count: `10/25` (rows 15 and 17–25).
The Windows 11 Epson evidence closes only those tested receipt/drawer scenarios;
physical Windows 7 remains open. Static checks, tests, synthetic databases, CI
and packaging cannot promote any external row. Do not duplicate the row matrix
here; use `docs/QA/WIN7POS_EXTERNAL_VALIDATION_BACKLOG.md`.

## B-H. Structural hardening sequence

| Order | Structural item | PR | Status | Evidence / next action |
| --- | --- | --- | --- | --- |
| B | Persistence foundation | PR-A / GitHub `#5` | `DONE_MERGED` | Fast-forward head `607e1f1`; PR/main CI and Release Pack green on the exact SHA. |
| C | Versioned migrations | PR-B / GitHub `#6` | `DONE_MERGED` | Normal merge `ea85d91`; seven immutable checksummed migrations, verified legacy bootstrap/backup/rollback and seven sanitized fixtures. |
| D | Startup coordinator | PR-C / GitHub `#27` | `DONE_MERGED` | Normal merge `d6751576`; the startup orchestration responsibility was extracted behind its existing façade and post-merge acceptance workflows passed. |
| E | Catalog state-machine/performance split | PR-D / GitHub `#10`, `#21`–`#23`, `#39` | `DONE_MERGED` | PERF-1/PERF-2 plus PERF-05 post-commit remote-price diagnostics passed exact-head and post-merge specialist workflows. PERF-05 is observational, not a set-based rewrite or timing threshold. |
| F | ProductRepository split | PR-E / GitHub `#28`–`#31` | `DONE_MERGED` | Façade-preserving query, remote-price-history, local-writer and remote-product-writer extractions were normally merged and validated post-merge. |
| G | SaleRepository split | PR-F / GitHub `#32`–`#38` | `DONE_MERGED` | Façade-preserving read, line, stock, outbox, reversal and transaction writer extractions were normally merged. PR #33 post-merge CI `29985031154` failed; PR #34 remediated it, and final integration evidence is green in PR #39. |
| H | Reproducible/signable release chain | PR-G / GitHub `#13`, `#20` | `PARTIAL_EXTERNAL_SIGNING` | Actions/toolchain/locks/version, SBOM/security gates, reproducibility, checksums, provenance and unsigned attestation are merged. A real protected-tag certificate plus RFC3161 timestamp remains external. |

PR-A, PR-B, SYNC-1, SYNC-2, PERF-1, RELEASE1-A, the repository-local portion of
RELEASE1-B, PERF2-A/B/C, PR-C, PR-E, PR-F, ARCH-005, PERF-05 and
SQLITE-DURABILITY-001 are normally merged. No completed structural item is
mislabelled as superseded.
The historical nine-P2 reassessment is now nine `DONE_MERGED`, zero `OPEN`,
zero `PARTIAL` and zero `SUPERSEDED`.
The authoritative external-certification backlog remains `OPEN` at the
historical 10/25 snapshot. This closeout's derived disposition is
`BLOCKED_EXTERNAL`: authenticated staging reconciliation, production signing and
physical Windows 7 remain unverified.

## 2026-08-09 physical/final-release acceptance attempt

- Acceptance code SHA:
  `b6a92b0d8f6d26ceee4f78a29f39d5862e8ef3ef`; delivery branch
  `codex/win7-physical-hardware-final-release-20260809`.
- Repository-local status: required gates `47/47`, dialog standards `34/34`,
  solution/WPF net48-x86 build 0 warning/error, clean x86 release candidate and
  focused diff review complete. Exact modified MSTest and post-remediation
  benchmark execution are delegated to clean CI because local Windows
  Application Control blocks freshly generated test/benchmark binaries with
  `0x800711C7`; the policy was not disabled or bypassed.
- Evidence-backed fixes: isolated UI evidence/data roots (`6709096`), bounded
  protected-product lookup, SQLite-compatible barcode cache, transitive
  fallback guard, and exact CI performance counters (`b6a92b0`).
- External certification remains `BLOCKED_EXTERNAL`: no new physical or
  authenticated-staging row was closed, production endpoint is unverified, the
  installer is unsigned, RFC3161/protected tag are absent, and installer
  lifecycle smoke has not run on Win7.
- Authoritative external backlog remains 10/25 historical PASS and 15
  open/partial. Detailed report:
  `docs/QA/WIN7POS_PHYSICAL_WIN7_HARDWARE_ACCEPTANCE_2026-08-09.md`.

## 2026-10-03 functional, sync and operations closeout

- Canonical report and machine evidence:
  [Functional closeout](../reports/2026-10-03_FUNCTIONAL_SYNC_OPERATIONS_CLOSEOUT.md).
  This dated execution preserves historical owner-accepted dispositions;
  it creates no new deferral or external PASS for the current candidate.
- Packages B/A/C are normally merged through PRs #114/#115/#116. Candidate
  `508ba21` completes H1/H2/H3 using W7-F07 and OPERATIONS-1; its exact-head
  CI/Security pass. Qualified software main is
  `8a25bd217362b3143ff1045b110b3fc9c9c6f7fc`.
- Final local Core/Data suite: 1201/1201, zero failures/skips; corrected
  net48/x86 builds have zero warnings/errors. Canonical hosted WPF passes.
  Causal failures and rejected setup attempts remain preserved separately.
  The subsequent identical-source main CI37145182291 fails the existing PERF
  Background-progress assertion after the other twelve WPF scenarios pass.
  This is preserved as a separate failure; final exact-main green checks remain
  required and no documentation update is represented as its runtime fix.
- Synthetic catalog gates and finite concurrent load integrity pass.
  Diagnostic measurement completed with ENVIRONMENT_VALID=false and
  STABILITY_PASS=false; it does not qualify Asus Integrated12/Final60.
  The user subsequently confirmed the Asus desktop is available and
  Win7/share TEST are unavailable. Interactive/Limited execution resolves
  the desktop mismatch, but three short runs fail scan1's visual probe;
  execution capture observes a 528.877ms WPF TextEditor callback.
  This is measured blocking work without a proven underlying source cause.
  Exact-release qualification remains open and is tracked by the report.
- Supported authenticated C01–C12 acceptance remains blocked by fresh
  readiness, compatible scope and installed-client/release receipts.
  NOT_APPLICABLE cells express checked source-contract boundaries only.
- Physical Win7/peripherals, real SMB and real signing remain separate.
  The report records owners, prerequisites and executable next actions.
  Production is not activated.
- Package D changes docs/evidence and prints existing synthetic phase/stack
  files in the canonical runner's failure branch before its unchanged throw;
  this fixes diagnostic loss, not dispatcher behavior. Product src/tests and
  workflows stay unchanged. Its normal merge, final checkout,
  same-SHA CI/Security/ReleasePack and downloaded-artifact verification are
  recorded in the report's post-merge machine receipt; a workflow PASS alone
  is insufficient.
