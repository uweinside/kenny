# Paperless-ngx: architecture review and lessons for Kenny as an archive

**Historical comparison, 2026-12-20.** The owner answered all eight questions on the same day
([archive decisions](../architecture/decisions/owner-decisions.md#archive-decisions)).
The proposals and sketch below describe options at that point, not the [current architecture](../architecture/overview.md).

Kenny began as a scan and ingestion front end for Paperless-ngx. The new goal is a document archive of its own, built around AI: Mistral first, with other providers (Lumo, local models) behind the same interface, and high-quality ingestion with reviewed metadata at the centre rather than at the edge. This document looks at how Paperless-ngx is built, what it stores where and why, and where a new design can do better. Kenny should learn from Paperless, not copy it.

**Basis.** Paperless-ngx **v3.6.2** (17 December 2026), read from the source at the tag `v3.6.2` (settings, models, container services and dependencies). Paths in this document are relative to that repository's `src/`. Paperless is GPL-3.0: Kenny takes ideas from it, never code or prompts.

## 1. Paperless-ngx at a glance

A Django application with an Angular front end, packaged as one Docker image that runs five services under s6-overlay, plus Redis and, optionally, PostgreSQL or MariaDB, Apache Tika and Gotenberg as separate containers.

```mermaid
flowchart LR
    B["Browser<br/>(Angular SPA)"] <-->|"REST + WebSocket"| WEB["webserver<br/>granian, ASGI"]
    WEB <--> DB[("SQL database<br/>SQLite / PostgreSQL / MariaDB")]
    WEB <-->|"cache, read cache,<br/>channel layer"| R[("Redis")]
    CONS["consumer<br/>watches consume/"] -->|"queues tasks"| R
    BEAT["scheduler<br/>celery beat"] -->|"cron tasks"| R
    R -->|"broker"| WK["worker<br/>celery"]
    WK --> DB
    WK -->|"status messages"| R
    WK --> FS[("media/: originals,<br/>archive, thumbnails")]
    WK --> IDX[("data/: Tantivy index,<br/>LLM index, classifier")]
    WK -.->|"office files"| TG["Tika + Gotenberg"]
    WK -.->|"AI, optional"| LLM["Ollama or an<br/>OpenAI-compatible API"]
    WK -.->|"remote OCR, optional"| AZ["Azure Document<br/>Intelligence"]
```

| Service | What it runs | Role |
| --- | --- | --- |
| `svc-webserver` | `granian --interface asginl --ws` on `paperless.asgi` | REST API (Django REST Framework), WebSockets (Django Channels), the SPA's static files |
| `svc-consumer` | `manage.py document_consumer` | Watches the consume folder (`watchfiles`) and queues one task per file |
| `svc-worker` | `celery worker` | All heavy work: consumption, OCR, thumbnails, indexing, mail, workflows, AI indexing |
| `svc-scheduler` | `celery beat` | Cron-style tasks (below) |
| `svc-flower` | Flower | Optional Celery monitoring |

Scheduled tasks (`paperless/settings/custom.py`, each overridable by a `PAPERLESS_*_CRON` variable):

| Task | Default schedule |
| --- | --- |
| Fetch mail | every 10 minutes |
| Train the scikit-learn classifier | hourly |
| Check scheduled workflows | hourly |
| Optimise the full-text index | daily |
| Empty the trash | daily |
| Rebuild the LLM (vector) index | daily, 02:10 |
| Clean up share-link bundles, expired sessions | daily |
| Sanity check (files against database) | weekly |

## 2. What Paperless stores where

Paperless keeps its state in **six places**. This is the most instructive part of its architecture.

### 2.1 The SQL database: the system of record

`PAPERLESS_DBENGINE` chooses `sqlite` (default), `postgresql` (default when `PAPERLESS_DBHOST` is set) or `mariadb` (`paperless/settings/custom.py`). The schema is plain Django ORM, so it must work on all three; no engine-specific feature (PostgreSQL full text, JSONB indexes, vectors) is used.

Main tables (`documents/models.py`, `paperless/models.py`):

| Area | Models |
| --- | --- |
| Documents | `Document` (soft delete, owner, `content` as one text field, `checksum`, `archive_checksum`, `filename`, `archive_filename`, `original_filename`, ASN), `Note`, `DocumentBarcode` |
| Taxonomy | `Correspondent`, `Tag` (nested), `DocumentType`, `StoragePath`; all inherit `MatchingModel` (match text and algorithm: any, all, literal, regex, fuzzy, auto) |
| Custom fields | `CustomField` (typed: string, date, monetary, select, document link, …), `CustomFieldInstance` |
| Automation | `Workflow`, `WorkflowTrigger` (consumption started, added, updated, scheduled, manual), `WorkflowAction` (assign, remove, email, webhook, password removal, trash, remote OCR, **apply AI suggestions**), `WorkflowRun` |
| OCR | `OcrTemplate`, `OcrTemplateZone` (zone OCR, new in 3.6) |
| UI and sharing | `SavedView`, `SavedViewFilterRule`, `UiSettings`, `ShareLink`, `ShareLinkBundle` |
| Operations | `PaperlessTask` (task history for the UI), `ApplicationConfiguration` (a singleton holding settings editable in the UI, including the AI settings) |
| Cross-cutting | Object permissions (`django-guardian`), change history (`django-auditlog`), accounts, MFA and OIDC (`django-allauth`), sessions (`cached_db`) |

### 2.2 Redis: four jobs in one

Redis is required. One URL (`PAPERLESS_REDIS`) serves four separate roles (`paperless/settings/__init__.py`):

| Role | Setting | What goes through it | Needed because… |
| --- | --- | --- | --- |
| Task broker | `CELERY_BROKER_URL` | Every consumption, mail, index and AI task | Celery needs a broker; the web server, consumer and worker are separate processes |
| Task results | `CELERY_RESULT_BACKEND` | Results, expiring after one hour (`CELERY_RESULT_EXPIRES = 3600`, to keep Redis memory in check) | The web server polls task outcomes from another process |
| WebSocket fan-out | `CHANNEL_LAYERS` (`RedisPubSubChannelLayer`) | Live status ("document consumed", progress) from the worker to the browser | The worker cannot reach the browser's WebSocket in the web process |
| Cache | `CACHES["default"]` | Classifier and AI suggestions per document (50 minutes), file metadata, the classifier's version; sessions (`cached_db`) | Several web workers share one cache |
| DB read cache (optional) | `CACHES["read-cache"]` with `django-cachalot`, off by default (`PAPERLESS_DB_READ_CACHE_ENABLED`) | Results of ORM queries, invalidated per table on any write | Lists and filters are slow on large archives |

Two details show what this costs. Task results and cache entries are pickled, so 3.x signs them with an HMAC (`signed-pickle`, `SignedRedisSerializer`) after it became clear that anyone who can write to Redis could otherwise run code in Paperless. And `cachalot` clears every cached query on a table whenever any row in it changes, so it helps read-heavy archives and does little during ingestion.

**Every role exists because Paperless is several processes.** Redis is the glue between them, not a store of record.

### 2.3 The file system: `media/`

- `originals/`: the files as received, never changed.
- `archive/`: a PDF/A copy with a text layer, made by OCRmyPDF, for files that are not already searchable PDFs.
- `thumbnails/`: WebP, made with poppler since 3.4 (ImageMagick dropped).
- File names follow a Jinja2 template (`PAPERLESS_FILENAME_FORMAT`) built from metadata, so **changing a document's metadata renames and moves its files**. A lock file (`media.lock`) serialises this across processes. The database stores the paths; checksums detect corruption; the weekly sanity check finds files and rows that have drifted apart.

### 2.4 Full-text search: Tantivy (new in 3.0)

3.0 replaced the pure-Python Whoosh with **Tantivy** (Rust, Lucene-like; `tantivy` and `whoosh-compat[tantivy]` in the dependencies). The index is a folder, `data/index/`, kept in step by the worker after each change and optimised nightly. 3.6 upgraded Tantivy and had to rebuild every index: the index is derived data that can be thrown away and rebuilt from the database.

### 2.5 The vector index: sqlite-vec (new in 3.0)

The AI features keep embeddings in a **separate SQLite file** with the `sqlite-vec` extension (`data/llm_index/llmindex.db`, `paperless_ai/vector_store.py`), wrapped as a LlamaIndex vector store. It has its own schema versions and migrations, its own cross-process read/write lock (another SQLite file), and its own compaction, because deleting rows from `vec0` tables never frees space. It is rebuilt by a daily task, so new documents are not in the AI chat until the next run.

### 2.6 Other files in `data/`

- `classification_model.pickle`: the scikit-learn classifier (bag of words with a neural network) for the *auto* matching, retrained hourly from all documents.
- `celerybeat-schedule.db`: the scheduler's state.
- Logs.

### 2.7 What this means

| Store | Truth or derived | Backup must include it? |
| --- | --- | --- |
| SQL database | Truth | Yes |
| `media/originals` | Truth | Yes |
| `media/archive`, thumbnails | Derived (expensive: OCR) | Better yes |
| Tantivy index | Derived | No, rebuilt |
| Vector index | Derived (costs money with paid embeddings) | Better yes |
| Classifier pickle | Derived | No, retrained |
| Redis | Transient | No |

The design is sound in one important way: **the database and the originals are the only truth**; everything else can be rebuilt. The cost is that a consistent backup, a restore and an upgrade touch five or six stores in different formats, and each derived store needs its own lock, migration, rebuild task and health check.

## 3. Ingestion in Paperless

A file arrives (consume folder, upload, mail, the API) → a Celery task → pre-checks (duplicate by checksum) → barcodes (split pages, ASN) → a parser chosen by MIME type (Tesseract through OCRmyPDF; Tika and Gotenberg for office files; Azure for remote OCR) → thumbnail → dates from the text → matching and classifier → workflows → files written, index updated → a WebSocket message to the browser.

What stands out for Kenny:

- **Fire and forget.** Consumption is automatic: the document is in the archive with whatever metadata matching produced. Review happens afterwards, if at all, through the *Inbox* tag. There is no staging state where a person checks a proposal before the document counts as filed. This is the gap Kenny was written to fill.
- **Metadata comes from rules.** Matching (keywords, regex) and a classifier trained on the archive's own past. Both need a well-kept archive to start from and cannot read a document the way a model can.
- **AI is added on top.** It runs only on request (a button in the document view) or through the *Apply AI suggestions* workflow action, after the document is already stored.
- **OCR quality is fixed early.** The text layer from OCRmyPDF becomes `content`; a better text later means reprocessing.

## 4. AI in Paperless 3.x

Since 3.0 (`paperless_ai/`), off by default (`PAPERLESS_AI_ENABLED`):

| Feature | How |
| --- | --- |
| Suggestions | One LLM call with the document text and, with an index, similar documents (RAG) and the existing taxonomy as candidates. Proposes title, tags, correspondent, document type, storage path and up to three dates. Names are matched to existing objects by ID or by normalised name |
| Apply automatically | Workflow action *Apply AI suggestions*, per field |
| Chat | RAG over the vector index, streamed, with links to the documents it drew on; respects permissions |
| Providers | LLM: `ollama` or `openai-like`. Embeddings: `huggingface` (local, which pulls in PyTorch and sentence-transformers), `ollama` or `openai-like`. Everything goes through LlamaIndex. No provider is named for Mistral; it would go through `openai-like` |
| Remote OCR | Azure Document Intelligence only (`paperless/parsers/remote.py`) |
| Output language | One setting (`PAPERLESS_AI_LLM_OUTPUT_LANGUAGE`) or per user |

Its limits, compared with what Kenny already does:

- **Fixed fields.** Suggestions cover the built-in fields only: no custom fields, no summary, no amounts or reference numbers, no structured extraction of any kind.
- **No review model.** A suggestion is either shown in the UI or applied by a workflow. Nothing records which model proposed what, with which prompt, at what cost, or what the person changed.
- **No cost control.** No budget, no ledger, no per-document estimate.
- **No privacy policy per document.** One backend for all documents; a sensitive document cannot be kept on a local model while ordinary ones go to a cloud API.
- **Generic prompt.** One prompt (`paperless_ai/prompts/classification.j2`) for every archive; there is nothing like Kenny's archive context (`context.json`) with the owner's own correspondents, rules and conventions.
- **Remote OCR from one vendor**, and it replaces the local text rather than letting two engines be compared, as Kenny does.
- **The vector index lags** by up to a day and lives in its own file next to the main database.

## 5. Where Kenny can do better

Each point names what Paperless does, what Kenny could do instead, and why. These are proposals for discussion.

### 5.1 One process, so most of Redis disappears

Paperless needs Redis because it is five processes. Kenny is one ASP.NET Core process: the job runner is a hosted service, and Blazor Server already pushes changes to the browser over SignalR.

| Paperless role of Redis | Kenny |
| --- | --- |
| Task broker | A job table in the database (state machine, as now); `SELECT … FOR UPDATE SKIP LOCKED` on PostgreSQL if several workers are ever needed |
| Task results | Results are the job's state in the database, which Kenny already does |
| WebSocket fan-out | In-process events to the Blazor circuits; PostgreSQL `LISTEN/NOTIFY` only if Kenny is ever split into processes |
| Cache | `IMemoryCache` / `HybridCache` in the process |
| DB read cache | Not needed: proper indexes and the database's own cache |

**Proposal:** no Redis. One container for Kenny, one for the database. Revisit only if Kenny is scaled out, which a household archive will not need.

### 5.2 One database for records, full text and vectors

Paperless supports three database engines and therefore uses none of their strengths, then adds Tantivy and sqlite-vec beside them. **PostgreSQL can do all three jobs** in one transactional store with one backup:

| Job | PostgreSQL feature |
| --- | --- |
| Records | Tables, with `jsonb` for flexible extracted fields |
| Full text | `tsvector` with the `german` and `english` configurations, GIN index; `pg_trgm` for fuzzy and partial matches |
| Vectors | `pgvector` (HNSW index) |
| Hybrid search | Full-text rank and vector distance merged in one query (reciprocal rank fusion) |
| Job queue | `SKIP LOCKED` |

The gain: a new document is searchable by keyword and by meaning in the same transaction that stores it, instead of a day later; a backup is one `pg_dump` plus the files; there is no second migration system, lock file or compaction job. The cost: PostgreSQL becomes required, SQLite is no longer enough, and tests need a real PostgreSQL (Testcontainers) or a split between unit tests on an abstraction and integration tests on the database. Kenny's current SQLite job and settings databases would move.

The alternatives, for the record: SQLite with FTS5 and sqlite-vec keeps one file and no extra container, but has weaker German stemming and a single writer; Lucene.NET is the closest thing to Tantivy in .NET but has been a beta (4.8) for years and is a second store again.

**Decided (A2):** PostgreSQL with `pgvector` as the only database, using its features directly (EF Core with Npgsql), no attempt to stay portable across engines. SQLite goes, and tests that need the database run against a real PostgreSQL.

### 5.3 Files: content-addressed and never renamed

Paperless names files after their metadata, so every metadata change moves files, which needs a lock and a sanity check.

**Proposal:** store each original once under its SHA-256 (`originals/ab/cd/abcd….pdf`), immutable; derived files (archive PDF, thumbnails, OCR results per engine) under the same hash with a suffix. The database maps documents to blobs. Duplicates are found by hash at once, a metadata change never touches the disk, and a readable folder structure, if wanted, is an export or a read-only view, not the storage layout. Writes keep Kenny's rule: temp file, then rename.

### 5.4 Ingestion as the core, with a reviewed inbox

The existing Kenny job lifecycle generalises into the archive's front door:

- **Every source is a job.** Scanner (now), upload, mail, consume folder, API. Same pipeline: enhance → OCR (one or more engines) → AI proposal → **review** → file.
- **Review is the normal state, not an afterthought.** A document is *proposed* until a person accepts it. Review is required for every document for now (A5). Automatic filing per rule, once the proposals for a kind of document have proven reliable (with a confidence threshold), comes later; the design keeps room for it, so review effort can fall over time.
- **AI-assisted splitting and dedupe.** A stack of pages from the feeder becomes several documents by proposal (page boundaries, blank pages, barcodes as a hint), checked in the review.
- **Corrections teach.** Instead of an hourly retrained classifier, every accepted or corrected proposal becomes an example: similar past documents and their final metadata go into the prompt (few-shot through the vector index). The archive context stays the explicit, editable rule set.

### 5.5 An AI layer that is part of the domain

- **Provider abstraction:** `Microsoft.Extensions.AI` (`IChatClient`, `IEmbeddingGenerator`) with Mistral as the only implementation in the first version (A4). Lumo, which now has an API, and local models on the owner's desktop (Ollama, llama.cpp, vLLM: all OpenAI-compatible) follow later. Modular, but no second provider is built before it is needed.
- **Routing per task:** OCR, extraction, embeddings and chat can use different providers and models. Routing by privacy level per document or source (for example *local only* for medical or tax papers) is not planned for now (A4a: only trusted providers are used), but nothing in the design should prevent it.
- **Structured extraction:** the JSON schema Kenny already uses (title, summary, type, tags, typed fields) grows into custom field definitions that the schema is generated from, so every custom field can be proposed, not only the built-in ones.
- **Provenance:** every proposed value records its source (model, prompt version, OCR engine, person) and the reviewer's decision. This answers "where did this come from?" and gives the data for judging models against each other.
- **Costs and limits:** Kenny's daily limit becomes a ledger per provider, per task and per document.
- **Several OCR engines** side by side, as Kenny does now, with the better text kept per document; zones and handwriting are for later.

### 5.6 Smaller lessons

- **Keep from Paperless:** original plus PDF/A archive copy; OCRmyPDF; typed custom fields; nested tags; saved views; share links; mail rules; trash with a retention period; the sanity check (simpler with content-addressed files); a documented export format; Gotenberg/Tika as optional helpers for office files rather than reinventing conversion.
- **Permissions:** Paperless has object-level permissions for every object (`django-guardian`). Kenny starts with the household case and keeps it simple (A3), but every document carries an owner and the permission checks go through one service, so private documents and real multi-user access can be added later without changing the data model.
- **Settings:** Paperless has settings in environment variables and a second set in the database (`ApplicationConfiguration`). Kenny already has one clear precedence rule (decision 22); keep it.
- **Background schedule:** Celery beat becomes hosted services driven by `TimeProvider`, which tests can control.
- **Image size:** Paperless's local embeddings bring PyTorch into the image. Kenny should call local models as a separate service (Ollama or similar), not embed them.

## 6. A first sketch of the target

```mermaid
flowchart LR
    U["Browser"] <-->|"Blazor Server, SignalR"| K["kenny container<br/>UI, job runner,<br/>scheduler, API"]
    K <--> PG[("PostgreSQL + pgvector<br/>records, full text,<br/>vectors, jobs")]
    K <--> BL[("Blob volume<br/>content-addressed files")]
    K -->|"eSCL"| S["Scanners"]
    K -->|"IMAP"| M["Mail"]
    K -->|"OCR, extraction,<br/>embeddings, chat"| AI["AI providers<br/>Mistral · local (Ollama, …) · others"]
    K -.->|"office files, optional"| TG["Gotenberg / Tika"]
    K -.->|"one-time import"| P["Paperless-ngx<br/>(until the import)"]
```

Two containers on the NAS (Kenny, PostgreSQL). Local models, when they come, run on the owner's desktop and are called over the network.

## Sources

Paperless-ngx source at the tag `v3.6.2` (github.com/paperless-ngx/paperless-ngx):

- `pyproject.toml`: dependencies (Celery with Redis, Channels, cachalot, Tantivy, LlamaIndex, sqlite-vec, scikit-learn, PyTorch).
- `src/paperless/settings/__init__.py`, `src/paperless/settings/custom.py`: database engines, Redis roles, caches, scheduled tasks, AI and remote OCR settings, data folders.
- `src/documents/models.py`, `src/paperless/models.py`: the data model, workflow triggers and actions.
- `src/paperless_ai/`: suggestions, chat, the sqlite-vec vector store, prompts.
- `src/paperless/parsers/remote.py`: remote OCR (Azure).
- `docker/rootfs/etc/s6-overlay/s6-rc.d/`: the services in the container.
- Release notes on GitHub for 3.4 to 3.6 (Tantivy upgrade, signed cache entries, ImageMagick dropped).
