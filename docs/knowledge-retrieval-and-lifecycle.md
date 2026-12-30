# Retrieval, task context and evidence in AgMemory 1.7

The existing `agmemory-agent-v2` and `agmemory-knowledge-v1` envelopes remain unchanged. New tools are additive and must be negotiated from capabilities; a package version never substitutes for discovery. Legacy `memory_recall`, `memory_context`, `working_context` and `working_update` retain their arguments and wire projections. The default ranker remains lexical overlap; BM25 is opt-in.

## Classify a newly remembered result

When `memory_capabilities.Data.SupportsRememberCitation` is true and the live tool schema
advertises `includeCitation`, pass `includeCitation=true` to `memory_remember`. The usual
`Outcome` can then be accompanied by `CitationRef` and `Revision` for the committed
canonical record. The default response still contains only `Outcome`. Enabling this
option leaves the write identity unchanged. A replay cites the current eligible
revision of that same record, which may have been reinforced since the first write.

Use the returned reference directly with `memory_metadata` when classification is
justified. Source revision and metadata revision are independent. The metadata
operation rechecks eligibility and rejects stale references. If the optional pair
is missing or no longer resolves, keep the successful receipt and use a focused
`memory_context` lookup to verify the exact record. Do not retry a successful write
to obtain a citation. Inactive records and unavailable local keys can cause omission.

## Retrieval

`AGMEMORY_QUERY_ALIASES=on` enables the packaged, reviewable `recall-aliases/v1` RU/EN dictionary. It is bounded to three expansions plus the original query. Acronyms such as `AFTER` are case-sensitive and respect ordinary/typographic quotation boundaries. Ordinary `after` is not expanded. Unknown wording remains lexical; this is not semantic search. `off` restores literal queries, including legacy queries longer than1000 characters.

Ranks are fused with bounded reciprocal-rank fusion, preserving canonical text and logical deduplication keys. At most256 provider candidates become a final pool of64, followed by whole-record packing of at most10 sources. The serialized character budget still includes citations and envelopes; required L2 overflow fails explicitly.

`AGMEMORY_RECALL_INDEX=on` enables a derived exact-scope SQLite posting index. The native Lance table generation, tokenizer and scope fence each cached generation. Query-time type/lifecycle/expiry filters also determine BM25 statistics. Rare multi-term queries seek postings before joining document metadata. BM25 still performs metadata aggregate work; the index does not make every query constant-time.

The cache is not an authority boundary: candidate IDs/text are rechecked against a pinned, exact-eligible canonical projection before even legacy recall can return them. Context APIs then read up to64 current source projections in one batch, preserving ranking while avoiding repeated full-record reads. Neither hot path deserializes embeddings or provenance JSON. Current revisions and expiry are used for citations; stale or changed sources are omitted.

Index limits are100,000 rows,16 exact-scope files and256MiB per database, with an8MiB SQLite cache setting. Build streams256 native rows at a time. Capacity or cache I/O failure falls back to the bounded scan; `off` selects scans explicitly. A change anywhere in the native table can invalidate a scope's cache. Cold builds hold the cooperating native lease. Diagnostics count materialized native/posting rows, excluding SQLite internal metadata reads; timings must be measured at the full MCP path too.

An indexed working-context query with one search channel gets citation revisions and expiries from the same canonical batch that verifies rank candidates. This batch uses the pinned native generation, exact eligibility and unchanged text. Packing checks expiry again. Scan fallback and queries that actually expand aliases or facets use the separate current-source read after ranking. Citation resolution always checks the current record independently.

## Task L2 and legacy compatibility

`task_context_compact` is an additive advertised tool using the same task L2, eligibility, citations and whole-record budget as `task_context`. It starts with three cards (`maxCards` accepts 1–10). With a nonblank original query, clients may supply up to three optional `queryFacets` of at most 160 characters. The server deduplicates query strings and interleaves ranked candidates across facets and the original query, with a final pool of 64. Each logical query retains its ordinary bounded lexical alias behavior. Clients generate focused terms in their own model context and can widen the card limit when evidence is incomplete. The existing tools retain their response limits and behavior.

Cards are summaries. If a detail is absent, an agent can check `memory_evidence` for an available locator and use its authorized source reader to confirm it. Source locators do not confer file or network access.

`task_context` and `task_working_update` require a1–100 character ASCII symbolic `taskKey`. Each task has its own24h L2, CAS fence and replay receipts, bound to the existing exact actor/team authority. The label does not authenticate a participant or grant access. Canonical sources and warm residency remain shared within that configured authority.

Task state uses a separate SQLite journal in `.agmemory-working`. Shared L2 uses the knowledge journal in `.agmemory-knowledge`. A task has its own `WorkingSetRevision`, which remains visible after its 24-hour content expires. Active capacity is 128 tasks across the store. Expiry frees a slot immediately for admission purposes. Journal v3 retains revisions and replay receipts separately from active tasks. On first L2 access, the task registry imports the mixed directory in batches of 64, checkpoints each legacy fence and fails closed if the inventory or an archived body is inconsistent. Keep the registry marker and original backups. The default registry budget is 1,000,000 identities. Set `AGMEMORY_TASK_REGISTRY_LIMIT` consistently across clients to change that budget (128 through 10,000,000). Database and request quotas still apply. An active or retained limit returns `capacity_exceeded` with its scope. The optional `knowledge_capabilities(includeUsage=true)` response includes `TaskWorkingCapacity` for the configured store. Reconnect older MCP writers to enforce the active-slot rules consistently.

An exact replay returns the original result without refreshing the expiry or taking a slot. Reactivation with a new request requires the current working revision and a free slot. A new shared or task L2 that cannot fit the maximum serialized read budget returns `required_context_exceeds_budget` before publication. For a previously accepted oversized set, use a nonempty query with `mode=search` to get the revision and replace the set.

The portable `agent-memory`3.2 guidance keeps Markdown and A2A v1 layouts, existing fields and record kinds. Alternate search terms do not establish semantic equivalence; record timestamps do not establish factual validity. Bootstrap updates only unchanged managed copies, preserves extensions and refuses conflicting/legacy copies without explicit adoption. No memory migration or MCP dependency is introduced.

## Claims, time and procedures

`memory_evidence` resolves a current citation and returns structured caller claims when present; otherwise it returns `LegacyUnknown`. Citation validity means current revision eligibility, not truth, observation or approval. Raw evidence has `HasConflict=null` because it has not performed tuple/time conflict analysis.

`memory_claim` appends a caller-reported `UserStatement`, `ToolObservation` or `AgentInference` with an explicit source revision, optional locator/observation time and validity interval. Missing dates remain unknown. `memory_claims` separates half-open valid time from known-at transaction time and preserves conflicting eligible values. Unknown intervals can represent potential conflicts requiring review. Supersession is applied only among eligible sources, so a stale replacement cannot hide a current predecessor. Default queries require a current source; explicit history is flagged and carries no fresh citation. Scope moves/deletions revoke historical projection too.

Annotations use a separate private atomic namespace, bounded to128 profiles,4MiB and1024 entries per collection. Old knowledge writers cannot drop them. It is not an unbounded event archive.

`memory_procedure_facets` attaches immutable declared environment-family/capability/precondition facets to one exact procedure revision. A newer revision does not inherit them. `memory_procedure_discovery` uses lexical RU/EN terms and filters missing capabilities; a family match in another environment remains `TransferCandidateNeedsReview`. Legacy `memory_procedures` keeps its exact applicability behavior. Applications retain their actual procedure revision and caller-reported outcome; no tool grants `VerifiedSuccess`.

### Shared procedure library across projects

Ordinary project connections use `memory_shared_procedure_publish` to share a reusable solution and `memory_shared_procedure_discovery` to find it. Both tools target the built-in library in the connection's existing local store and tenant. Agents in different repositories need no shared `teamId` or additional MCP profile. Project notes, local procedures and task L2 keep their existing scope.

For example, after resolving Kafka consumer lag, an agent publishes a generalized card. Send `goal`, `aliases` (including RU/EN search terms when useful), `applicability` (the exact target environment label, up to 500 characters, such as `dev`), `preconditions`, `steps`, `verification` and a symbolic `requestKey`. Remove repository-specific paths, private URLs, hostnames, secrets and incident payloads. The tool takes the new card's text explicitly. It does not copy an existing note, accept a runbook reference or promote an entire task.

Publication creates revision 1. Use the same request key for retries from the same configured agent/profile. Repeating it with changed content returns a conflict; independent profiles can use the same symbolic key for their own publications. Ordinary project tools cannot edit a shared card with its discovery reference. Existing cards remain discoverable, including cards published through the previous dedicated profile. A later contribution can be published as a separate card using a new key, with applicability and verification describing what changed.

When another project encounters the same problem, it calls `memory_shared_procedure_discovery` with its query, environment and available capabilities. Discovery returns caller-reported, unverified advice. Check applicability, preconditions and current authorization before use. Separate tenants and separate stores have separate libraries.

## Temporary notes and issuance history

When advertised, `memory_temporary_note_create` writes a note with a fixed 48-hour UTC lifetime. Provide a title (up to 160 characters), content (up to 4,000 characters) and a stable `requestKey`. A successful retry preserves the same ID and expiry. Notes live in the configured store and exact tenant/project/workspace/chat/run scope. Different configured actors in that same scope can find and receive them. A note ID or a chat label cannot widen that scope.

`memory_temporary_notes(query, limit)` matches titles and returns up to ten active summaries with author, timestamps and recipient history. It does not return bodies or add a recipient. `memory_temporary_note_read(noteId, conversationId)` commits the issuance before returning the body. The history coalesces repeated issuances by actor, client, chat and run and records the first and last timestamps and count. It describes server issuances, without claiming that the transport reached the model or a human read the content.

The server takes actor, client and run from its configuration. The optional symbolic `conversationId` is labelled `caller_reported` when the configuration supplies no chat. If neither is present the chat is unknown. A supplied ID cannot contradict a configured chat. The scope admits up to 64 active notes and 32 distinct recipients per note. Expired notes and their histories are hidden immediately. Later mutations scrub expired content and identities, with an opaque replay tombstone retained for up to another 48 hours before it is pruned. Up to 128 note scopes have a separate quota from claims and procedure facets. At capacity, a new scope can reclaim one whose notes and replay window have all expired. Notes use the annotation backup lease. Existing backups can retain earlier copies.

## Durable replay journal

MCP and Web use SQLite for knowledge. The shared procedure library uses the same engine with its reserved profile. Task L2 keeps its separate namespace and lease. Construction and capability discovery without usage leave profile data untouched. The first access to an existing v1 profile imports it. An initial write creates a new profile. Lookup of an unknown profile leaves its partition unallocated.

### Indexed classifications and generations

SQLite user version 3 retains the existing filename and v1 document fences. One transaction migrates all knowledge profiles, indexed events and receipt totals before changing the user version. A v2 journal writer rejects this version. Metadata history, current metadata, the version fence and the replay receipt change in the same transaction. The former 1,024 label and 4,096 event limits apply only to the legacy aggregate. A new canonical revision makes the previous label ineligible even before a replacement is written.

Use `knowledge_capabilities(includeUsage=true)` for occupied and current counts. The Web endpoint accepts `offset` and `limit` (1–50), applies authorization and revision checks, and returns per-page utility and all-page counts. Page offsets are stable within an unchanged snapshot. Restart paging after a concurrent change. An explicit overview scans the profile. Use exact source reads for ordinary operations.

After a confirmed L10 write, retain its receipt. Never repeat `memory_remember` to recover a label. If metadata was deferred, keep the original request key. After capacity returns, invoke `memory_metadata_retry` under the original authority. A successful new classification can also retry one explicit pending intent. Old operational errors without a durable intent need manual verification. The queue admits up to 4,096 pending items. A physical storage failure can prevent even a queue write.

G0 tracks changes. G1 uses distinct presentation tasks or a reported application. After 30 days without activity, unguarded rows can leave the partial scheduling index (G2). All generations remain in the same primary tables. This reduces scheduled work without reclaiming SQLite pages. The working L3 view ranks eligible sources before taking ten. No transition changes trust, class, access or receipt expiry.

Use `MaintainAsync(profile, now, batchSize, dryRun: true)` to preview one batch. Web and stdio MCP each start a background service for their configured knowledge identity. It runs while the host is alive, even without tool calls. Store-only integrations can call `TryRunScheduledMaintenance` on their own timer. The scheduler skips missing keys, unfenced profiles and pre-v3 journals. Only regular foreground access or explicit migration activates old data. A busy lease returns null and the worker retries after one second. An unavailable profile or an execution failure triggers a one-minute pause.

The maintenance deadline is committed in SQLite with each batch. Concurrent hosts share that deadline. A foreground knowledge write no longer runs the batch in its transaction. A productive pass doubles the batch up to 128 entries. The next interval is 60 seconds, 15 seconds at 80% pressure and 5 seconds at 90% pressure based on the larger fraction of the receipt and page budgets. An unproductive pass halves the batch down to 16 and doubles the interval up to one hour. The 20 ms target is checked between rows. Disk waits and individual SQLite operations may take longer.

Set `AGMEMORY_MAINTENANCE=off` for both hosts to stop automatic sweeps or `AGMEMORY_REHYDRATION=off` to suspend generation promotion on access. Exact reads, canonical access checks and preservation of expired task bodies on replacement continue.

### Upgrade and recovery

Before upgrading, create and verify an AgMemory backup, then reconnect all AgMemory processes on the new version. Migration holds the existing namespace lease, imports every receipt with its original key, preserves the exact legacy bytes, then atomically publishes a schema fence. Unreadable or malformed legacy data stops migration. A process interrupted between import and fence can repeat the import while v1 remains authoritative. Older writers reject the fence. The new runtime uses the journal regardless of the former storage environment setting.

The installed MCP executable accepts operator-only `--knowledge-migrate`, `--knowledge-status` and `--knowledge-rollback-before-writes` for the configured shared knowledge profile. The status command can report `migration_pending` without importing it. The rollback command restores only a v1 document with no accepted later mutation. It does not downgrade SQLite v3 to v2. For an offline v2 rollback before new writes, restore the matched application and entire verified snapshot at the original path. If any new writes have arrived, preserve the v3 store, repair forward or reconcile a verified export with the snapshot first. Restoring the snapshot alone would lose those writes.

SQLite commits the state, indexes and receipt together. A new profile counts toward capacity when its first transaction commits. If that transaction succeeds but the process stops before writing the compatibility fence, the next access to the same profile completes activation. Replaying the original request returns its stored receipt.

Each namespace retains up to 1,000,000 receipts. A 512 MiB database quota uses 4,096-byte pages. Preserved v1 files and transient rollback journals are separate. Other collections retain their own limits.

Backup acquires canonical, audit, shared-knowledge, task-L2 and annotation leases in order and copies journal data before compression. Restore to the same configured path preserves authority/citations. Moving a store to another path deliberately changes authority identity and needs a separate migration. Process-kill tests do not establish power-loss durability.

## Evidence and conditional research gates

`tools/AgMemory.RoadmapProbe` contains a frozen64-query,21-document repository-derived pilot, split by topic families. It runs scan/index × lexical/BM25 × literal/aliases, with actual unrelated-task L2 controls. It is not an independently sampled real-user benchmark. `tools/AgMemory.PerformanceProbe --indexed-recall` measures cold/warm storage work at1k/10k/100k; full stdio MCP measurements are also needed to catch hydration/IPC regressions.

The controlled25-pair reader experiment uses actual MCP discovery cards and four fresh-context current-Codex readers: no memory, project skill, equivalent L2 facts and procedure cards. It tests advice consumption and safe abstention, not procedure execution or cross-model transfer. L2 and cards carry the same information; absent case facts make baseline abstention appropriate. Exact model-build, billing and token counters are not exposed, so character estimates are not model token measurements.

Semantic embeddings remain excluded by the current user choice. Derived links/evolution stay disabled: this pilot supplies no incremental-benefit evidence for them beyond direct sources/L2/cards. Retain both as conditional research directions rather than claiming general retrieval or transfer success.
