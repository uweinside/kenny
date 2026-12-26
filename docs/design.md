# Kenny: design

Living reference for application behaviour and [configuration](#configuration), based on the
owner's 2026-12-19 draft. Decision numbers refer to the [owner decision record](architecture/decisions/owner-decisions.md);
work package IDs such as I6 and D3 refer to the [development plan](development-plan.md).
See the [original handover](history/scan-app-handover.md) for OmNom background, not current instructions.

## Architecture

See the [overview](architecture/overview.md) for the process boundaries and data flow.
The .NET stack matches the owner's expertise. Magick.NET handles the [enhancement](#enhancement)
steps in one package without OpenCvSharp's heavier native dependencies. The eSCL, Mistral and
Paperless clients use `IHttpClientFactory` so tests can substitute fakes.

### Job store

Before loading saved settings Kenny waits up to 30 seconds for PostgreSQL and
[migrates or checks the schema](deployment.md#database-migrations). Missing configuration, password
or database access and migration failures stop startup. Kenny uses `snake_case`, UTC `timestamptz`,
`jsonb` settings and text job states. `SELECT … FOR UPDATE` protects a job row from read to save so scan,
cancel and processing changes do not overwrite one another.

### Localization

The web UI is resource-backed in English and German (`Kenny.Web/Resources/Messages.resx` and `Messages.de.resx`). Razor markup, generated component labels, page titles, accessibility text and browser-generated status text use that catalog; English is the neutral fallback. Every account stores its UI language in `accounts`, and the authentication cookie carries it into request localization and interactive-server rendering. Pages before sign-in, including sign-in itself, follow the browser's `Accept-Language` header (`de-DE` and `de-AT` count as German) and use English when it names no supported language. After sign-in the account language always wins over the browser. Changing the account language renews the cookie and reloads the page, while account validation observes a change from another device on the next request.

Culture is used for display-only dates, month names, decimal separators and USD presentation. ISO draft values, database values, query parameters and external/API representations stay invariant. User-authored and stored archive metadata remains unchanged and German archive vocabulary, OmNom JSON keys, Mistral prompts and command-line output are not translated.

The three default scanner preset labels are localized wherever shown. A preset with a custom label or ID keeps its configured label unchanged.

## Job lifecycle

```mermaid
stateDiagram-v2
    [*] --> Scanning: eSCL
    [*] --> Processing: accepted PDF upload
    Scanning --> Scanning: next page (manual mode)
    Scanning --> Processing: Done or complete feeder batch
    Scanning --> Cancelled
    Processing --> Review: enhance, OCR, AI done
    Processing --> Failed
    Review --> Processing: re-analyse
    Review --> Done: user accepts
    Review --> Cancelled: user discards
    Failed --> Processing: process again
    Failed --> Cancelled: discard
    Done --> [*]
```

Every step records its result before the next one starts, so a container restart resumes a job where it stopped.

**Scanning.** A job's row (table `jobs`) holds its ID, user, scanner, preset, mode, state, page count, whether a scan is running, and why the last scan ended early. The page images live in the job folder as `page-001.jpg`, … (mode 700, written by temporary file and rename); the files are the record of which pages exist. A scan runs in the background on the server, so a closed tab does not stop it; the job page follows it live. If Kenny restarts during a scan, the job stays open with the pages received so far and the note *interrupted*. *Done* on a platen or partial capture, or the end of a successful feeder batch, moves the job to `Processing`, even if it has to wait in the processing queue.

**Continuous capture.** Opening a capture remembers the configured scanner and preset on the signed-in account, including across devices and after job expiry. Home waits for scanner probes and the saved selection before showing its action cards, and offers that pair again when the current scanner probe says it is supported. A slow or unreachable scanner can therefore delay the entire home page, including upload, until the probe finishes or times out. Page counts follow committed files, and previews are independent of enhancement. The scanner lock is released before processing is queued: *Capture saved* acknowledges the stored originals and *Scan next document* starts a new job with the same pair while OCR or analysis can still be running. An empty, busy, jammed or interrupted capture does not auto-finish; recover it in place or explicitly finish the pages already saved.

**Processing.** One job at a time runs the applicable enhancement, [OCR](#ocr) and analysis steps.
The job page shows the current step. Results in the private job folder (previews, page manifest,
PDF, text and proposals) allow completed steps to be skipped on restart. Missing or failed local
tools and unsupported page formats put the job in `Failed` with *Process again* and *Discard*.
Unavailable AI still permits [manual review](#review-screen). Local checks run again on every
review load against the current archive context.

**PDF intake.** Each accepted PDF gets a persisted job and result. Invalid files, unreadable PDFs
and tool errors do not roll back siblings. Kenny checks the [upload limits](#configuration) and page
count, renders private previews and stores the exact upload in `Archive:Folder/originals/<sha256>`
before queuing the job. The row keeps the filename, digest and `ExactDuplicate` flag. Equal bytes
reuse a blob, not a record. `pages.json` maps each page to `original.pdf` and its 1-based position;
rendered previews are derivatives. Retries preserve the original and manifest. Embedded text or
OCR feeds the same analysis and review queue as a scan.

**Retention.** At startup and every six hours, Kenny expires abandoned empty jobs untouched for `Jobs:RetentionDays`. A committed source page (including a scanner PDF) or saved `review.json` protects the whole job, regardless of the database page count or a jam, interruption or processing failure. Processing products alone do not mark a job as captured. Active scans and processing are not expired; startup treats scan flags left by a previous process as interrupted. `Done` jobs never expire; the [garbage collection](#trash-and-garbage-collection) can remove one only when it removes all linked documents in the same run. Startup removes leftover `.tmp-*` files before resuming work; periodic cleanup removes them from idle jobs past the retention interval, including retained jobs, without touching committed files. Explicit *Discard* still deletes the whole unaccepted job folder.

**Acceptance.** *Accept* validates the saved revision and [files](#retry-safe-archive-filing) one
document under source key `scan`, the job ID and part 1. It includes reviewed values, evidence,
page-linked text, originals, previews and the archive PDF. The document commits before the job
moves to `Done` with its document ID. A filing failure leaves the review and files intact for retry.
Job and document both record reviewer and acceptance time independently of filing time.
Older accepted jobs use the [backfill](#done-job-backfill). `RemovePaperlessUpload` dropped upload
columns and returned uploading, finishing or failed-upload jobs to `Review`.

For PDF intake, acceptance files the retained `original.pdf` once, linking every source page to its position in that PDF, and keeps embedded page text alongside any OCR text. Rendered page images are previews, never substitutes for a missing original; restoring the original allows the same saved review to be accepted again.

**Job inbox.** The main navigation is *Home*, *Inbox*, *Research* and *History*. The account menu holds account settings, application settings, usage and costs, maintenance and sign-out. The Inbox badge counts ready reviews and jobs needing attention, not processing. Inbox views group all unfinished work, ready reviews, scanning and processing, and work needing attention; History shows accepted jobs. The inbox offers *Review next document* when a review is ready, opening the oldest one so a second browser or device can resume without searching the list. Failed processing and interrupted scans stay in attention with their reason; cancelled jobs are not listed. Old inbox links remain usable. The shared inbox reads the persisted job rows, so it follows restarted work and does not depend on a browser session.

**Home.** The *How can Kenny help?* page gives Scan, Upload and Research equal card space, stacking them on narrow screens. Scan offers the signed-in account's last supported scanner and preset, or automatically selects the only supported pair; its one-click action stays visible, and the user can choose another scanner or preset in *Scan options*, which also explains unavailable presets. The selected scanner's status is shown, with feeder state only for a feeder preset. Upload accepts multiple PDFs by dropping or choosing files; *Add to inbox* appears when files are selected, along with *About your PDFs*. Each result remains independent, and failed files stay selected. If an upload cannot be confirmed, Kenny asks the user to check the inbox before retrying. Research links directly to the archive search, and remains in the main navigation. A conditional inbox activity strip appears below the cards while work is pending. The Inbox badge and views refresh when a job changes. The strip shows ready, scanning, processing and attention counts together; it reports an AI limit only when a job records one. Daily estimated costs and the limit are available in *Settings → Usage & costs*.

## Archive blob storage

The archive store (D1 in the [development plan](development-plan.md#2-archive-open-a-document-without-its-job)) is independent of jobs and the database. Its caller supplies the configured `Archive:Folder`, a dedicated local root outside the web root and job folders, under a trusted parent and owned by Kenny's service account. Only one Kenny process may write to a root. On Unix the store creates directories with mode 700 and files with mode 600, and refuses archive directories with group or other permissions. On Windows the root must inherit a private ACL. The store has no public blob route: archive file requests first resolve the document and asset through the authenticated `DocumentReader`. PDF intake and acceptance publish verified originals before their independent archive records exist.

- Exact source bytes go to `originals/<sha256>`; generated PDFs, images and other derivatives go to `derivatives/<sha256>`, using the derivative's own digest. Keys are lowercase SHA-256 with no extension or source filename. Even identical original and derivative bytes are stored separately.
- The store streams into a private `.tmp-*` file in the destination directory, hashes the input, flushes the file and verifies its SHA-256 before renaming it into place. Publication checks for an existing blob under a process-wide lock, so concurrent writers in Kenny never replace one. Reuse requires an exact byte match. A mismatch fails without replacing the stored file, and reads verify SHA-256 before returning a read-only stream.
- An error or cancellation before publication does not publish a file. A process killed during a write may leave private `.tmp-*` files; retries ignore them, and they may be removed when no writer is running. An interruption after publication may leave an unreferenced complete blob, which a retry can reuse. This prevents partial publication on process interruption; it is not a power-loss or filesystem backup guarantee.
- The digest identifies bytes, not a document or a permission. Distinct documents can refer to the same original without merging. The [archive document model](#archive-document-model) owns those references and access checks.
- Research thumbnails are disposable, private files in `thumbnails-v1/<preview-sha256>`, separate from archive derivatives. Their source preview is verified before resizing, and each cached thumbnail carries an integrity check bound to that source digest. A missing thumbnail is regenerated; a corrupt one fails explicitly rather than being served. The cache uses the same private directory and file permissions and temporary-file publication as the archive. It may be removed and rebuilt without changing the database or source assets. A thumbnail read verifies the cached thumbnail, not its source preview again.
- Outside an explicit [archive reset](#development-document-reset), only the administrator's
  [garbage collection](#trash-and-garbage-collection) deletes blobs, and only those it recorded for
  a permanently removed document. A digest is kept while any document asset of its namespace or
  any job's uploaded original (`jobs.original_sha256`) refers to it; a derivative's cached thumbnail
  goes with the derivative. Collection never sweeps the root for unreferenced blobs: after a restore
  of an older database, unreferenced files may well be newer originals.

## Archive document model

D2 defines the PostgreSQL model and internal read contract in `Kenny.Core/Documents`.
`DocumentReader.GetAsync` takes a stable document ID and the authenticated `SignedInUser`.
It checks [archive access](security/access-and-data.md#archive-access) and reads the document and
its collections in one database snapshot, returning detached `DocumentDetails` or `null`.

- **Identity and provenance.** Document and page IDs are UUIDs independent of file names, content hashes and page order. A unique source key is the source namespace, item ID and 1-based part (for example `scan`, the capture job ID, and part 2). A later import can use a separate namespace for each source collection. The many-to-many job links are separate: a capture can yield several documents and later jobs can work on any of them. Deleting a job removes only its job links, not the source key or archive records.
- **Pages and assets.** Pages have a 1-based document order and a separate 1-based source number from the I6 manifest. Original files, archive PDFs and previews are separate references to archive bytes by SHA-256 and media type, never paths into a job folder. Each file can map its own 1-based positions to stable page IDs in the same document. For an omitted blank, the original and preview can still map to that page while the archive PDF does not. Text is stored once per page and engine (Tesseract, Mistral or embedded); an absent result is distinct from an empty one.
- **Metadata.** A document has a title, summary and optional document date, correspondent and type, with shared vocabulary for correspondents, types, tags and custom field definitions. Each field value matches its definition and is stored in a native text, date, integer, decimal, boolean or money column shape (money is decimal plus a three-letter currency code). Missing fields have no value row. D6 synchronizes the fixed document types and custom fields with this vocabulary, and tags carry Kenny's own definitions ([Tags](#tags)); removing a tag or field that a document still uses, or changing such a field's type, is refused. Review acceptance additionally retains the reviewer, acceptance time and the proposal checks with their target, proposed value, quotation, evidence grade, value grade and reason. This is audit evidence, separate from the validated values in the document.

The initial review provenance is copied with a filing: the reviewer's Kenny username and the acceptance time. Later filing sources may leave it null. The source key, job links and immutable asset hashes remain separate from that provenance.

The read contract returns metadata, text and asset references, not bytes or filesystem paths. The asset kind distinguishes the original and derivative namespaces in the [archive blob store](#archive-blob-storage).

## Retry-safe archive filing

`DocumentWriter` (D3) is shared by acceptance, backfill and Paperless import. The caller supplies resolved vocabulary IDs, validated metadata, source and page mappings, and streams positioned at the bytes to file. The writer does not own those streams. A new filing needs at least one original. The filing time is recorded in UTC independently of document date or the time of review; existing records without a known filing time are left unchanged.

- The idempotency key is exactly the source namespace, item ID and 1-based part. The first committed filing wins. A replay returns its document ID without reading the supplied streams, changing its metadata or adding links. Even with identical bytes, a different source key creates its own document and page IDs. The PostgreSQL source-key index arbitrates concurrent attempts; other write errors remain failures.
- The writer publishes and verifies every original and derivative through the blob store before committing the document, pages, texts, asset mappings, metadata and job links in one PostgreSQL transaction. A reader cannot see an uncommitted filing. An interrupted or failed write cannot leave a partial document or expose a reference to an unpublished original.
- A source key that the [garbage collection](#trash-and-garbage-collection) removed has a permanent tombstone. Filing it again is refused with `DocumentSourcePermanentlyDeletedException`; review acceptance reports a filing failure. The same bytes under a new source key, such as a new upload, file normally.
- Retry with the same key and fresh streams if the first attempt consumed them. An interruption before commit may leave unreferenced complete blobs, which the retry can reuse. A lost response after commit does not require opening the inputs again. The writer never deletes blobs on rollback, since other documents or in-flight writes may refer to them. External deletion, storage corruption and power-loss recovery are not part of this guarantee.

## Done-job backfill

The `kenny archive backfill-done` command scans every `Done` row and asks `DocumentWriter` to file exactly `scan/<job-id>/1`. It runs as a local maintenance process after migrations, not through a web endpoint. It uses the same immutable blob store and filing transaction as acceptance.

- Each committed source page is an original asset. `pages.json` maps previews and the archive PDF to those pages, including omitted blank pages where the manifest has an exact source reference. The Tesseract and Mistral page JSON files are copied independently by engine. Flattened text files are never assigned to invented page citations; a missing or invalid page mapping is reported instead.
- `review.json` supplies the reviewed title, summary, date, labels, tags and custom values. Missing vocabulary is created by exact reviewed name; an existing custom field must have a compatible native kind. The Done row supplies the owner, reviewer, acceptance time and job link, which the document retains independently. A missing owner, review, original, page identity or reviewed value skips that job rather than filing a partial interpretation.
- A source key wins idempotently. A rerun reports `AlreadyFiled` and does not open the job's streams through the writer; an interrupted first attempt leaves no visible document, and the next run reuses verified blobs. No backfill operation deletes or rewrites a job folder. A trashed document still owns its source key, so its job reports `AlreadyFiled`; a source key the garbage collection removed reports `PermanentlyDeleted` and is not filed again.
- The JSON report contains only job and document IDs, outcome enums, issue codes and field or artifact names. Missing optional text or derivatives do not block an otherwise exact filing, but required gaps produce `Skipped` and make the command exit with 1. Cancellation and unexpected storage/database failures remain failures, so they can be retried rather than being reported as completed with a success-shaped fallback.

## Archive document view and correction

D8 opens `/archive/{document-id}` independently of a source job. The preview reuses the review page viewer, and the correction form reuses the review metadata fields. The visible document's page previews, OCR texts and original/PDF links resolve only after the archive access predicate has passed. A value is linked to the source page when that exact entered value occurs in an available page text; imports or processors that have no useful mapping simply show no link. *File info* groups the source references, imported content and correction history.

`DocumentEditor` is the only metadata mutation path. The browser submits the revision it opened, while the service rechecks the account and document under a serializable PostgreSQL transaction. A stale revision returns a conflict rather than overwriting another browser. Validation resolves existing vocabulary or adds a newly entered correspondent, type or tag, and writes custom fields in their definition's native type.

*Save changes* (also <kbd>Ctrl</kbd>+<kbd>S</kbd> or <kbd>⌘</kbd>+<kbd>S</kbd>) changes metadata only and is enabled only for actual edits. *Discard* restores the loaded values; leaving with unsaved edits asks for confirmation. A new `document_corrections` row stores the monotonically increasing revision, account and display name, UTC time, and complete before/after metadata snapshots as `jsonb`. The page shows that history. Assets, page text, page mappings, source keys and job links are never part of the correction update; originals remain immutable in the blob store and are read through their exact SHA-256. If the values are unchanged, there is no history row. Deleting is the separate [trash](#trash-and-garbage-collection), and no correction deletes a job or its folder.

## Classic archive search

`DocumentSearch.SearchAsync` searches archive documents with the same access predicate as
`DocumentReader`. Permissions and metadata are checked in the query. Results contain only
visible hits, with no global counts and at most one passage per hit. Jobs and drafts are excluded.
The classic path (R1) requires no provider. [Hybrid retrieval](#hybrid-archive-retrieval) can
supplement it when vectors are available.

- **Text:** title, summary and any retained Paperless document text form one source; each engine's text on each page is another. PostgreSQL indexes each source in both German and English. Plain search terms must match within one source in either configuration; they do not span pages or engines. Case-insensitive literal substrings with at least three consecutive letters/digits and fuzzy single words of at least four letters/digits are additional match paths on the same sources, using `pg_trgm` GIN indexes. Fuzzy search uses PostgreSQL's default strict word-similarity threshold (0.5). A blank query browses by filters alone.
- **Filters:** correspondent, type, every selected tag, and inclusive document-date and custom numeric ranges are combined with AND. Filter by field ID; missing values do not match. Integer bounds retain bigint precision, decimals stay decimal, and money ranges require a specific currency, with no conversion. Labels and custom fields are structured filters, not part of the text index.
- **Order and passages:** relevance sorts stemmed full-text matches above literal substrings, then fuzzy matches, using the best source score rather than counting duplicate engines. Equal-scoring sources prefer title/summary, then page order and engine name. Date sorts put undated documents last; title sorts use the database collation. All sorts break ties by document ID, with offset paging (25 by default, at most 100 per request); an intervening edit can move a result between requests. Highlights are plain-text spans, not HTML, with a stable page ID and current page number for page matches. Render all spans as text. PostgreSQL chooses the full-text fragment; literal and fuzzy fragments center on the substring or best matching word.
- **Updates and rebuilds:** the EF migration installs `pg_trgm`, stored generated vectors, GIN and filter indexes, and the passage function. Existing rows are indexed by the migration; PostgreSQL maintains the generated values and indexes in the same transaction as a write or delete, including bulk imports and corrections. There is no search queue, backfill command or derived table to reconcile. To rebuild the physical search indexes with unchanged dictionaries, use `REINDEX TABLE CONCURRENTLY documents` and `REINDEX TABLE CONCURRENTLY document_page_texts` as separate database maintenance statements outside a transaction. A future dictionary or indexed-text change must regenerate the vectors in a migration; reindexing alone does not change stored vectors.

See [the synthetic benchmark method](testing/verification.md#classic-search-benchmark) for measuring the research latency target.

## Resumable research workspace

R2 adds `/research` on top of the archive-only R1 query. One `research_workspaces` row per account stores the complete search request, grouping choice, grid/list preference and ordered selected document IDs as `jsonb` in PostgreSQL. Search and selection saves replace that account's state atomically, so signing in from another browser resumes the same filters, view and selection. The state is independent of cookies, browser storage and scan jobs; accounts and access still come from the current signed-in session.

Results use the same current-account, enabled-account, security-stamp and owner/household predicate as `DocumentSearch` and D8. Review jobs and unaccepted drafts are never queried, by default or by an optional flag. The compact explorer offers searchable correspondent and match-all tag controls, date presets or a custom inclusive range, removable filter chips and a sticky search toolbar. Choosing a filter immediately updates and saves the results without submitting any pending search text; Search or Enter applies that text. Invalid custom date ranges remain unsaved until corrected. Grid cards and list rows show document metadata and tags; Space previews a focused document, Escape closes the preview and Ctrl+K focuses search. Results default to no grouping; optional document type or document month groups can be collapsed. Older workspaces grouped by correspondent revert to no grouping. A selection may include documents from other result pages and remains present when filters change. IDs that are no longer visible are removed when the workspace is refreshed; export and download refuse to silently continue if the saved selection changes after that refresh.

Grid cards use lazily loaded JPEG thumbnails bounded by 240 × 320 pixels, not full-size previews. The selected preview remains the one with the lowest asset ID; documents without a preview show a placeholder. Each thumbnail request checks the current account and document access with an asset-only database query and responds `private, no-store`. A bounded background worker warms existing previews at startup and new previews after filing; a periodic sweep retries missed work. A request can generate a missing thumbnail without waiting for the sweep, and concurrent generation is limited. The full archive preview and original routes retain their existing content and cache policy.

The page has three actions, all generated from the persisted selection rather than a caller-supplied ID list:

- **Export selection** returns versioned JSON with exactly the selected visible archive records, metadata, typed fields, stable page/text references and asset hashes. It contains the available page text but no private filesystem paths, and the response is private and non-cacheable.
- **Download originals** returns one non-cacheable ZIP containing every original asset for exactly those selected documents. A selected document without an original is an explicit failure rather than a partial archive.
- **Delete…** opens a dialog that names the number of selected documents and moves them to the [trash](#trash-and-garbage-collection), or cancels. It offers no permanent deletion. If the move is refused, the dialog closes, the selection refreshes, and the page explains why. To try again, reopen the dialog and confirm the current selection.

Export and download add no permanent tags and change no document metadata. The generated files stay outside the archive and are not retained by Kenny after the response.

## Trash and garbage collection

Decision 29. Deleting a document is two steps: its owner moves it to a trash, and an administrator later removes the trash permanently.

**Trash.** A document with `trashed_at` set is in the trash. `DocumentReader.VisibleTo` excludes it, so search, Research, the document page and its files, export, download, tags, maintenance and Ask Kenny all treat it as missing. Paths that query `documents` directly decide deliberately: the thumbnail warmer skips trashed documents; `TagStore` still counts them as using a tag, so an assigned tag cannot be removed while it is still used by a trashed document; source-key lookups still find them, so acceptance, backfill and import do not file them again.

- Only the owner can trash or restore a document. A selection that contains a household document of someone else is refused as a whole; an administrator gets no exception. The Research dialog moves exactly the persisted selection in one transaction, checks each document's revision and the saved selection, and clears the selection; anything changed since it was shown refuses the whole request and changes nothing. A stale or disabled account changes nothing.
- *Trash* in the header lists the signed-in account's own trashed documents and restores selected ones in the same all-or-nothing way, without changing their metadata revision. The list refreshes after a restore attempt, and the result remains visible even if the trash is empty. The page offers no permanent deletion and says that an administrator can remove the trash.
- A finished job whose archived document is not visible to the viewer shows a generic unavailable message instead of the document ID, without distinguishing another account's private document from a trashed or permanently removed one.
- A pending maintenance suggestion that names a trashed document cannot be previewed; the only decision available is *Skip*.

**Garbage collection.** *Settings → Garbage collection* is for administrators only; the route checks the role, and the service checks again against the current account. It shows counts only, never titles: documents in the trash over all accounts, accepted scan jobs that go with them, and leftovers of an interrupted run. It also runs when only leftovers exist. A run needs the typed confirmation `EMPTY TRASH` and carries the count and newest trash time the page showed; if the trash changed since, nothing happens and the administrator is asked to look again. The page does not hold the operation gate itself, as for the [reset](#development-document-reset). A run takes the operation gate for maintenance, checks the administrator, and takes the exclusive database lock, releasing it at the end. Busy, refused and changed runs change nothing; a run reports completed, completed with leftovers, or failed.

1. Finish the leftovers of an earlier run.
2. In one transaction: write a permanent tombstone for each trashed document's source key, record every blob and job folder to remove in `pending_removals`, mark filed Paperless import checkpoints of those documents `PermanentlyDeleted`, remove maintenance content that refers to them, delete the documents and the removable job rows, and commit.
3. Only then delete files. For each record, check again that nothing refers to it, delete it, then delete the record. A file that cannot be deleted keeps its record and is reported as a leftover for the next run.

- Only recorded files are deleted; the archive root is never swept ([archive blob storage](#archive-blob-storage)). The records cover assets of removed documents and uploaded originals of removed jobs. A blob stays while a remaining document asset of its namespace or any job's uploaded original refers to it, so an upload still in progress keeps its original.
- A scan job is removed only if it is `Done` and every document linked to it (job links, `jobs.document_id`, or the `scan/<job-id>` source key) is removed in the same run. Its row and whole folder go; a job in any other state, or linked to a remaining document, stays. Job folders accept only valid job IDs and refuse symbolic links, as the reset does.
- Maintenance session items keep evidence and document IDs, and their changes keep drafts, without a foreign key. An item that names a removed document is deleted with its changes; a session whose remaining items are all decided completes. An open session still loads.
- `costs` and `ai_task_runs` stay: they hold no content, and removing costs would let a run bypass the daily spending limit. Correction rules and vocabulary (correspondents, document types, tags and fields) stay.
- Copies can remain in retained job folders, in an original still used by a job, in external Paperless exports and in backups. Retained correction rules can include values or reasons taken from a document. Research workspaces can retain document IDs; import checkpoints retain source IDs and digests, not document content.
- The log holds counts, durations and exception type names only.

The operation gate keeps out work in this process, including uploads, the job runner, filing, import and web requests. Active foreground work makes collection report Busy immediately without interrupting background work. Otherwise the gate blocks new work, asks the thumbnail and embedding warmers to stop their current work and waits up to 10 seconds for them to leave. If they do not leave in time, collection reports Busy and reopens the gate. Interrupted thumbnail work is picked up by a fresh sweep. Every Kenny process holds a shared database lease, so the exclusive database lock also keeps out other current Kenny processes. Older Kenny versions and external tools do not take the lock; stop them first. Never collect between a database dump and the matching [file backup](operations/nas.md#backup-and-restore).

## Export and import

Decision 31. *Settings → Export & import* is for administrators only; the route, the endpoints and the service each check it.
[Export and import](portable-archive.md) owns the behaviour, the archive format, its coverage and its compatibility rules.

An export holds the operation gate as foreground work, so garbage collection and reset report Busy meanwhile. A restore does
the same while it writes files and rows, and takes the gate exclusively only for the final comparison and commit. It records
its files in `pending_removals` before writing them; the collection above removes what an unfinished restore leaves behind.
A download is exempt from the gate, because it reads only the finished file.

## Hybrid archive retrieval

Q1 keeps classic search as the no-embedding and provider-unavailable fallback. `DocumentEmbeddingIndex` may index one visible
document without joining the capture critical path: it sends its title/summary and every engine's nonblank page text through
the replaceable `IEmbeddingGenerator<string, Embedding<float>>`. Requests are capped at 16,000 UTF-16 code units in total.
A longer source is cut at that limit without splitting a surrogate pair; only the document ID and lengths are logged.
That model's sources for the document are replaced in one transaction only after every batch succeeds.
The generated values contain no original text. Each `document_embeddings` row records the stable document/page source, OCR engine,
document revision, provider model and a fixed 1024-element pgvector. A `hnsw` index uses cosine distance. Missing keys, local
providers and an exhausted daily budget do not produce an indexing failure or make classic retrieval unavailable.

`DocumentEmbeddingWarmer` is a hosted service that keeps the vectors current. Every minute it asks `DocumentEmbeddingIndex` for
documents outside the trash that lack a current-model metadata vector for their revision, or that have nonblank page texts
without vectors, and indexes them under the operation gate. This covers new filings, imports, corrections and a changed
embedding model without touching the capture critical path. Provider-wide unavailability (including a missing key or
exhausted budget) stops the sweep until the next interval. A rejected document is deferred in memory for five minutes,
doubling after each rejection up to 24 hours; it does not occupy a place in the pending batch or hold up other documents.
Successful indexing clears the delay, and a restart forgets it. Maintenance cancels the current indexing work; the warmer
queries again after maintenance without counting the interruption as a rejection or deferring the document. Documents removed
or trashed during a sweep are skipped. The spending reservation for an interrupted request stays counted because its outcome is unknown.

`DocumentSearch` first applies `DocumentReader`'s account, current security stamp and owner/household access check plus the exact
same metadata filters and optional selected-document IDs. Only that visible scope may enter classic or similarity ranking, and
metadata embeddings from older document revisions are ignored. The two best-per-document rank lists are combined with reciprocal
rank fusion (constant 60). A classic hit keeps its highlighted R1 passage; a similarity-only hit cites the matching page and a
plain-text excerpt. Missing embeddings never trigger a paid query-embedding request. If no vectors exist, or query generation
is unavailable or rejected, the result is the unchanged classic page, including its explicit date/title sorting and paging.

Mistral embeddings use `/v1/embeddings` and `mistral-embed`.
Embedding token usage and estimated cost use the same atomic daily spending ledger and limit as OCR and chat. An HTTP error
status or missing key releases the reservation; a timeout, lost connection or unreadable or invalid success response leaves
it counted. Content is never stored in the task/cost record or logged.

## Ask Kenny with cited evidence

Q2 adds `/research/ask` to the persisted R2 workspace. Ask Kenny reloads the current account's saved filters and ordered
selection, normalises inaccessible IDs and keeps follow-up turns in the browser circuit. Q2 intersects the saved
selection with the current filters, so a selected ID retained by R2 outside the current filter page is not silently
reintroduced. With no selection, the current filtered R1 result page is the scope. The *Back to results* action returns to
the same persisted workspace.

`IResearchEvidenceRetriever` is the provider boundary. `HybridResearchEvidenceRetriever` calls Q1 `DocumentSearch`, so
classic and vector rank fusion, access checks and the no-embedding fallback remain in one retrieval implementation. It
chooses at most one page-text engine in the order Embedded, Mistral, Tesseract and refuses an over-large evidence set
rather than silently omitting part of a selection. Missing embeddings therefore cannot make classic search unavailable.

The provider receives only visible page evidence and the conversation messages. Its reply is an intermediate proposal:
every claim needs one or more exact page quotations, and every citation must identify a supplied document and stable page
ID. Kenny rejects a quotation outside that page, a model calculation and mixed currencies it cannot verify. For a
calculation proposal, each decimal is parsed locally from an exact cited literal and Kenny computes `sum`, `difference`
or `average`; the provider cannot supply the final total. The UI shows the local result and links each citation to the
archive page.

Ambiguous, missing or inaccessible evidence produces an explicit insufficient-evidence answer, never a guessed claim.
Unavailable chat or an exhausted daily budget reports that classic search still works. D7 records the logical task,
prompt/check versions, provider/model, request usage and safe citation/calculation decisions, but never the question,
follow-up, prompt, evidence, quotation or answer. Ordinary research tests use synthetic documents
and substitute both the embedding generator and chat client. [Paid live checks](testing/verification.md#paid-live-checks)
are opt-in.

## Maintenance suggestions

M1 is the read-only input to [maintenance sessions](#resumable-maintenance-sessions) at `/maintenance`.
`MaintenanceSuggestionService.GetAsync` returns the number of visible documents and a ranked list.
It reads archive rows with `AsNoTracking` in one repeatable-read PostgreSQL snapshot; it does not
open blobs, call a provider, save a record or require a complete archive inventory.

The same D2 access predicate applies to the whole report: a current, enabled account sees its own documents and household-visible documents. A null, disabled or stale session gets an empty report, and the account-admin role grants no exception. The visible count and all evidence come only from that filtered snapshot. A partial archive is therefore useful as-is, and no suggestion claims to account for inaccessible or not-yet-imported records.

The detectors are deliberately conservative and deterministic:

- **Duplicate originals:** two or more distinct visible documents refer to the same original SHA-256. The hash identifies shared bytes only; the suggestion does not merge records or imply that their metadata or access should be combined.
- **Inconsistent correspondents:** distinct vocabulary rows have the same case-, accent- and punctuation-insensitive `Text.Flat` form. Evidence names each variant and its visible document count.
- **Missing typed fields:** a field appears on at least two documents and at least half of a group of at least three visible documents with the same correspondent or type, but it is absent on another member. Missing suggestions are scoped to that correspondent or type and list the observed and group counts.
- **Poor OCR:** on a page with at least eight non-whitespace characters, the best available engine has fewer than 55 percent letters or digits. A result from another engine can therefore suppress a false suggestion. Absent and empty results are not judged, because a partial archive or a blank page may explain them. Evidence contains page and engine IDs plus character measurements, never OCR text.

Each suggestion has a stable ID, kind, impact, numeric impact score, affected document count, sorted document IDs and structured evidence. Suggestions sort by descending impact score, affected document count, kind and stable ID, then receive 1-based ranks. Duplicate originals rank highest, followed by correspondent consistency, missing typed fields and poor OCR; within a kind, a wider visible scope ranks first. Two runs over the same snapshot produce the same order. Human review and all changes are left to M2 and D8.

## Reusing corrections

M3 keeps accepted D8 corrections and explicit rules separate. `CorrectionReuseService` reads one repeatable-read PostgreSQL snapshot and uses the D2 account, security-stamp and owner/household predicate for both sources; an account with no access, a null or stale session, and an inaccessible processing owner receive no support. Correction retrieval ranks only examples whose before or after metadata overlaps the current OCR, returns at most five by relevance and review time, and never reads or returns page text. Explicit rules are structured records with an owner, optional household visibility, target, match, replacement and reason. They are ranked by OCR relevance independently of examples and are limited to ten.

Relevant examples and rules are appended to the D7 metadata prompt as advisory JSON after OmNom's unchanged first-pass prompt, rules and single-pass additions. The prompt version identifies the addition. The support says that neither an example nor a rule is evidence for the current OCR and that Kenny must not apply it automatically. The provider's reply still passes the existing schema and OmNom rule checks; the review still proposes values for explicit human acceptance. AI task checks retain only the support counts, never the examples, rules or document content.

`CorrectionReuseEvaluator` accepts held-out synthetic proposals with and without support plus their expected reviewed metadata. It reports baseline and supported mistake counts, fixed and newly introduced mistakes, and identical mistakes that remain in at least two held-out cases. It compares snapshots in memory only, makes no provider request and does not mutate a proposal. OmNom's rule and request parity fixtures stay unchanged; support is absent for that parity path and all existing rule behavior remains the baseline.

## Resumable maintenance sessions

M2 starts from one persisted M1 snapshot owned by the authenticated account. It stores the visible-document count, ranked suggestion, sorted document IDs and structured evidence; refreshing a later browser never silently expands or changes that scope. The same D2 account and security-stamp predicate gates the session and every document preview. A stopped session is reopened by ID and completed decisions are never offered again.

Each suggestion has one durable decision: *Confirm corrections*, *Skip* or *Keep records separate*. Skip and keep-separate make no archive changes. Confirm requires a `DocumentCorrectionDraft` for every document in the previewed scope and preflights every revision and value through `DocumentEditor` before writing any of them. The drafts then become checkpoints, and each document is applied only by `DocumentEditor.CorrectAsync`; this preserves D8 access, validation, immutable bytes and complete correction history. Vocabulary and metadata are not changed for an item that is only previewed or stopped.

The page can stop before or after any suggestion. A confirmed application is checkpointed per document as pending, attempting, changed, recovered or unchanged. If the process ends after D8 saved a correction but before the checkpoint, resuming compares the stored target with the later D8 read and records it as recovered rather than writing it again. A stale or inaccessible document stops the session instead of being overwritten. The session report lists the exact changed document IDs and separately counts confirmations that left metadata unchanged.

## Scanning (eSCL)

### Scanners and capabilities

Scanners can be configured by address (`http://<ip>` plus the eSCL root, normally `/eSCL`) or managed under *Settings → Scanners*. A signed-in user enters an IPv4 or IPv6 address, an optional port and HTTP or HTTPS, checks the scanner, then saves its suggested or edited name. Kenny probes again before saving; it stores the parsed model, input sources, colour modes, resolutions and document formats as the last-discovered capabilities. They are not live status: Home probes the scanner again and checks presets against the current capabilities. A failed probe does not change the stored scanner. An unavailable preset shows the reason. Automatic mDNS discovery is not part of this flow.

To check capabilities on the home network, replace `<scanner-ip>` with the scanner's address.
Keep the raw capability document private; it can include device identifiers.

```bash
curl -fsS 'http://<scanner-ip>/eSCL/ScannerCapabilities' | xmllint --format - | grep -E 'Platen|Adf|Duplex|ColorMode>|XResolution|DocumentFormatExt'
```

**Checked devices.** HP LaserJet Pro MFP 3102fdw at `192.168.178.152` (mDNS `HP6C0B5EE993F2.local`, eSCL also on port 8080), checked on 2026-12-19: eSCL 2.63; glass 75–1200 dpi, feeder 75–300 dpi, one-sided only (50 sheets, no duplex capabilities and no duplex option); black and white, grey and colour; JPEG and PDF. Its recorded capabilities support the glass and one-sided feeder presets, but not the two-sided feeder preset. The feeder has not yet been tested on the real device through Kenny. A manual test scan on 2026-12-19 (glass, A4, 300 dpi, colour, JPEG) followed the flow below: `POST ScanJobs` answered `201` in 1.4 s with an absolute `Location`; the first `NextDocument` returned the page after 5.7 s (2480 × 3508 px, 300 dpi, sRGB, 0.48 MB), the second `404`. Right after the job the scanner still reported `Processing`, then `Idle`, so the next page-by-page scan waits for `Idle`. Through Kenny itself (2026-12-19, glass, page by page) the first page took 7.1 s from the click to the stored file; a second job started at once waited for `Idle` and took 5.9 s; both pages were identical in format to the manual scan. Tesseract read the test page with a mean word confidence of 88; `ocrmypdf` took 2.2 s on the workstation, so expect several times that on the NAS. The answer, with serial number, UUID and URIs removed, is a test fixture. The HP should keep its address through a DHCP reservation. The workstation and the NAS are both in `192.168.178.0/24`, so the container reaches the HP over the Docker bridge without host networking.

HTTPS scanners need a certificate trusted by Kenny; self-signed certificate pinning is not implemented. Scanner requests do not follow redirects to other addresses.

### Presets

The defaults follow decision 11 and live in the configuration, so they can change without a release:

| Preset | Size | Resolution | Colour | Source | Blank-page removal |
| --- | --- | --- | --- | --- | --- |
| Glass - page by page | A4 | 300 dpi | RGB24 | Platen (glass) | Off |
| Feeder - one-sided | A4 | 300 dpi | RGB24 | ADF simplex | Off |
| Feeder - two-sided | A4 | 300 dpi | RGB24 | ADF duplex | On (empty back sides) |

**Glass - page by page:** each page is its own scan job. After each page the user chooses *Next page*, *Rescan page* (repeat the last page) or *Done*. This also works for stapled or fragile originals. A scanner without a glass (such as a pure sheet-fed replacement) offers this preset as unavailable. **Feeder - one-sided:** one job feeds every sheet and reads one side. **Feeder - two-sided:** one job feeds every sheet and reads both sides. Each feeder preset requires its corresponding ADF capability; a partial batch stays open for recovery.

### Scan flow

1. `GET /eSCL/ScannerStatus`. Refuse to start when the scanner is not `Idle`, or for either feeder mode when `AdfState` is `ScannerAdfEmpty`, `ScannerAdfJam` or `ScannerAdfDoorOpen`, with a clear message.
2. `POST /eSCL/ScanJobs` with `ScanSettings` (A4 region in 1/300 inch, `InputSource`, `Duplex`, `ColorMode`, `XResolution`/`YResolution`, `Intent` `Document`, `DocumentFormatExt` `image/jpeg`). The `Location` header is the job URI.
3. `GET <job>/NextDocument` repeatedly: `200` is one page (stored at once); `404` means the job is finished; `503` means not ready yet, so wait and retry with backoff (0.5 s doubling to 2 s). The HP holds this request open until the page is read, so it gets 90 s; status, capabilities, starting and cancelling get 10 s. A `Location` on another host than the configured scanner is not followed.
4. **PDF-only scanner limitation:** the [capability check](../src/Kenny.Core/Escl/PresetAvailability.cs)
   accepts PDF, but the [runner](../src/Kenny.Core/Jobs/JobRunner.cs) requests JPEG. A returned
   scanner PDF is retained, not rasterised: [processing](../src/Kenny.Core/Jobs/JobProcessor.cs)
   accepts JPEG and PNG pages and reports `UnsupportedPageFormat` otherwise. Uploaded PDFs use
   the separate intake path.

### Error cases

| Situation | Detection | Behaviour |
| --- | --- | --- |
| Scanner unreachable | Connection error or request timeout, including a 90 s `NextDocument` timeout | Report the failure; an open capture keeps its pages |
| Scanner busy | Another job holds the scanner lock, status is `Processing` or `ScanJobs` returns `503` | Separate 30 s waits for the lock, idle state and job start |
| Empty feeder | `AdfState` before start, or `404` on the first `NextDocument` with no pages | Message *Feeder empty*, job stays open for a new attempt |
| Paper jam mid-job | `NextDocument` returns `410 Gone` and status shows `ScannerAdfJam` | Keep received pages. Clear the jam and append the remaining sheets as a new batch or discard |
| Cancelled job | User presses *Cancel* | `DELETE <job>`, pages kept or discarded as the user chooses |
| Job aborted by the device | `410 Gone` without a confirmed jam | Report an aborted scan and keep received pages |
| Page read stalls | `NextDocument` returns `503` after at least 60 s without a page | Cancel the eSCL job, keep received pages, offer retry |
| Unsupported preset | Capabilities | Preset disabled with the reason |

## Enhancement

Per page, with Magick.NET, in this order:

1. **Deskew** (threshold 40 %), only if the detected angle is between 0.3° and 10°; the page keeps its scanned size.
2. **No automatic crop.** The HP's lid is white, so the paper's edge cannot be told from the lid: a trim finds only the text and would cut a short letter down to it, while a receipt and a short letter look alike. A crop by hand in the review may come later.
3. **Blank-page detection** (presets with `RemoveBlankPages`, the duplex preset): a page whose share of dark pixels (below 50 % grey, without a 2 % border) stays below `Enhancement:BlankDarkShare` (0.5 %; a typed letter page has about 4 %) is left out of the PDF and shown struck through in the review. A job whose pages are all blank keeps them all. Restoring a page in the review comes later.
4. **Contrast:** contrast stretch with 0.5 % clipped at both ends. Colour stays colour.
5. **Orientation:** left to `ocrmypdf --rotate-pages` (Tesseract OSD).

Job retention protects the originals. Per-page enhancement controls in review are not implemented.

## OCR

The archive needs a PDF with a text layer. Analysis and local evidence checks need the text itself.
These can come from different sources.

- **Page identity:** `pages.json` is the source manifest: 1-based source order, the exact original file, the enhanced preview and the 1-based page in the PDF used by OCR. A blank page keeps its original and preview identity but has no OCR page; later OCR pages therefore point back across the gap. Tesseract form feeds are decoded into `ocr-tesseract-pages.json`; Mistral's zero-based page indexes are normalised to 1-based `ocr-mistral-pages.json` records. Each record contains page text and its source page. The existing combined text files remain unchanged for the AI, evidence review and OmNom parity.
- **Embedded PDF text:** `pdfinfo` validates the file and page count, `pdftotext` extracts one text result per PDF page and `pdftoppm` renders a private preview. A page is usable when it has at least 20 letters or digits; only when every page is usable does Kenny reuse the embedded layer as `ocr-embedded.txt` and `ocr-embedded-pages.json`. A missing or weak page makes the whole file use OCR fallback, avoiding a hybrid text that silently misses a page.
- **Local OCR:** when there is no usable layer, Magick.NET builds a PDF from the included pages.
  `ocrmypdf` runs Tesseract locally (`-l deu+eng --rotate-pages --output-type pdfa --optimize 1 --sidecar …`,
  ten-minute limit). This supplies the text layer and sidecar even when Mistral is selected.
- **Optional Mistral OCR:** `Mistral` and `Compare` submit that upright PDF as a base64 data URI to
  `POST /v1/ocr`. The Markdown is joined in page order. Rate limits, server errors and timeouts get
  up to three attempts of three minutes each, with doubling waits from two seconds plus jitter or
  `Retry-After` up to 30 seconds. The client reads the key file at use. For intake, missing access,
  a budget refusal, an error or empty text leaves Tesseract's text available. The
  [review](#review-screen) shows the available texts and which one fed analysis.

**Defaults and retention (decisions 8, 18 and 20).** The original preference for Mistral is not
the shipped default. [Base settings](../src/Kenny.Web/appsettings.json) use `Tesseract`;
[development](../src/Kenny.Web/appsettings.Development.json) uses `Compare` on test documents.
The [startup validator](../src/Kenny.Core/Configuration/KennyOptionsValidator.cs) requires
`Ocr:MistralRetentionConfirmed=true` for `Mistral`. `Compare` requires that confirmation **or**
`Ocr:TestDocumentsOnly=true`. The latter is an operator declaration, not document inspection
or an environment check. Invalid settings stop startup rather than changing the selected engine.

The owner's retention confirmation for stateless chat does not cover OCR. Confirmation for
`/v1/ocr` and the choice of engine after comparison remain open. Use only test documents for
the prototype. Local OCR alone does not disable [other provider requests](security/access-and-data.md#external-requests).

## Shared AI tasks

Chat is a reusable task capability behind `Microsoft.Extensions.AI.IChatClient`. The Mistral adapter is registered first, but another
provider or a local client can replace it through dependency injection. `AiTaskChat` is the only application entry point: a task starts
with a job, document or external source identity, sends one or more provider attempts, and completes with an outcome and non-content
checks. OCR is deliberately not part of that interface: `MistralOcrClient` remains a separate PDF/page capability, and Tesseract remains
the local fallback.

An `ai_task_runs` row keeps the task name, source IDs, provider, model, prompt/check versions, state, attempt counts, tokens, estimated
cost and times. `ai_task_checks` keeps only check name, target (a known metadata field/tag name), decision and reason. It never keeps a
prompt, OCR text, proposed value, quotation, reply or reasoning. Chat cost rows link to this run;
OCR costs identify the intake job or Paperless source item and part instead. Chat consumers include
metadata, tagging, tag trials and [Ask Kenny](#ask-kenny-with-cited-evidence).

## AI metadata

### Request

The metadata task uses one pass (decision 7), with separate retries and [tagging](#tagging-task).
It reads usable embedded PDF text first, otherwise Mistral OCR when available, then Tesseract.
`AiTaskChat` and `IChatClient` use OmNom's settings:

- `POST https://api.mistral.ai/v1/chat/completions`, model `mistral-large-4-0`, `temperature: 0`, `response_format: {"type": "json_object"}`, `reasoning_effort: "high"`.
- `max_tokens` 32,768; one extra attempt with 65,536 when `finish_reason` is `length`, independent of the ordinary attempts. Timeout 900 s.
- **System message:** OmNom's first-pass prompt, followed by the rules as JSON (`kontext`, `partner`, `titel`, `typen` and `felder` from the archive context, and an empty `tags` object), then the single-pass additions. Eligible [corrections](#reusing-corrections) can supply additional context.
- **User message:** `{"OCR": "<complete text>"}`, up to 600,000 characters. There is no previous title for a new scan, so `Titel bisher` is left out.

The versioned [first-pass](../src/Kenny.Core/Ai/Prompts/first-pass.txt) and
[single-pass](../src/Kenny.Core/Ai/Prompts/single-pass.txt) resources are the prompt source.
The additions adapt OmNom's second pass without a draft: identify the counterparty, ground
values in the text, distinguish absent fields (`nicht_vorhanden`) from a concrete question
(`entscheidung`) and leave tags empty. Jobs retain `MetadataPrompt.Version`. The `request`
parity group checks the unaugmented request against OmNom, except for the omitted empty
`Titel bisher` and empty `tags` object.

Before each request `AiTaskChat` reserves an estimate against the
daily budget (about three characters per token in, the whole token limit out); afterwards the request's real tokens settle the reservation
at the chat prices. The validated reply is stored as `ai-reply.json` in the job folder; its content never reaches the database task record
or log. The local rule decisions are stored as names/outcomes only. A first live run on a synthetic page (2026-12-19) took 39 s with 1,023
prompt and 4,289 completion tokens, about 0.01 USD, and all five values were found in the text. That measurement predates
the separate tagging request; a document with candidates now has one additional chat task and reservation.

### Reply handling

- `message.content` may be a string or a list of `thinking` and `text` blocks: keep only `text`, never store or log reasoning. Strip a leading `<think>…</think>` and a surrounding ```` ```json ```` fence.
- Validate: a JSON object with all keys; `titel` and `kurz` non-empty strings; `tags` and `felder` arrays of objects; `entscheidung` a string. On a schema or JSON error, retry up to three times with `Korrigiere folgenden Formatfehler beim neuen Versuch: <error> . Halte das JSON-Schema exakt ein.` appended, waiting 5 × attempt seconds plus jitter.
- HTTP: stop at once on 401, 402, 403, 404 (key, billing, model) and show the user that the AI is unavailable; retry 408, 429, 500, 502, 503, 504. A persistent 429 fails the job's analysis step with *Try again later*.
- If analysis fails, intake still reaches review with empty fields for manual filing. Missing or
  invalid [archive context](#configuration) on initial import is a startup error, not an analysis failure.

### Tagging task

Decision 28 for tags, which deliberately departs from decision 7's one request. After the metadata reply is validated and
stored, `TagAnalyzer` makes an `AiTaskChat` task named `tag-proposal`; it has `tagging.txt` and prompt version 1. It can run
again as `RetagAsync` from the stored OCR and metadata reply without repeating OCR or metadata analysis.

- **Candidates.** Every tag with a rule or subjects that is not manual, including a yearly definition such as `Steuer JJJJ`.
  A rule with no subjects is still a candidate. Plain vocabulary and manual tags are not sent.
- **Request.** The system message says that every candidate needs exactly one entry; each object has `name`, concrete `tag`,
  `urteil` (`ja`, `nein`, `unsicher`), `grund` and `beleg`. The user message is the complete OCR (the same 600,000-character
  limit) plus the proposed title, date, correspondent, type and summary as data. Candidate definitions carry rule,
  exclusion, subject names and terms, and reach (`direkt_betroffen` or `erwähnt`).
- **Validation.** A reply that omits or repeats a candidate is a format error and is retried up to three times. A yes needs a
  concrete allowed tag name and a quotation that is present word for word in the OCR. A no or unsure may have no quotation,
  and a supplied quotation must be in the OCR. A yearly yes must contain a year from 1900 to 2099.
- **Safe provenance.** The private provider reply is atomic `ai-tags-reply.json` in the job folder. `ai_task_checks` gets
  only the candidate name, `Yes`/`No`/`Unsure`, and `Passage`/`NoPassage`. The prompt, OCR, reason text and quotations never
  enter the task record or a log.
- **Failure.** A no-key, budget, HTTP or format failure leaves the valid metadata proposal in place, and the previous tag
  reply if there is one. Why the run failed is stored on the job (`tag_problem`). The metadata task is not marked failed.
  Tokens and actual cost are added to the job's totals and to the shared daily limit.
- **In the review.** Below the tags the page says when the check runs, why it failed, that it has not run, or that no tag
  rule applies, and offers *Suggest tags again* (no automatic retry; owner decision, 2026-12-23). That repeats only the
  tagging request, in the job runner, and is cancelled when the job is discarded. The run never writes the draft: the open
  review, or the next one to open it, adds the tags to fill in to the draft as it is on screen. A tag the reviewer removed
  is never filled in again, and the [track record](#tag-review-record) counts only tags that were offered.

Three signals are combined independently:

1. **Model:** a `ja` verdict with checked quotation.
2. **Text:** a subject name or term, normalised and case-folded like the OmNom rules. It matches only at Unicode word
   boundaries, so a person or customer number does not match inside a longer word or number.
3. **Precedent:** a tag carried by up to eight similar accepted documents from the most recent 1,000 visible to the job
   owner's account. Exact typed customer, contract and insurance identifiers score highest, followed by the same
   correspondent and overlap of long title/summary/correspondent words. The query uses `DocumentReader.VisibleTo`;
   inaccessible and disabled accounts contribute no precedent. Page text never leaves PostgreSQL for this decision.

Two positive signals fill the tag into the review draft. One positive signal, or any tag in suggest mode, is held back and
offered as a suggestion. An explicit `nein` from the model holds a tag back however many other signals speak for it
(`ModelDisagrees`; owner decision, 2026-12-23); `unsicher` does not. A `ja` alone never fills in, also for the default topic
tags (same date). Manual tags never become decisions. *Why?* on a tag shows the reason it is only suggested, the signal
names, the model's short reason marked as the model's (for, against or unsure) and the quotation. A tag in one category does not inherit a model's confidence: the signal count, not a self-reported confidence,
controls the grade. The OmNom vehicle, type and inheritance checks still run over the concrete result.

The result is derived again when a review opens, using the same persisted provider reply and current tag definition. A
changed or removed definition contributes nothing; *Suggest tags again* can replace the reply. This keeps a rule edit visible
without trusting old candidates.

### Local checks (port of OmNom)

OmNom's `intelligence.sh` and `tests/test_offline.py` are the specification. Ported to `Kenny.Core/Rules`:

| OmNom function | Purpose in Kenny |
| --- | --- |
| `context` | Select the parts of `context.json` relevant to this OCR text |
| `evidence` | Grade each quotation: `Wörtlich`, `Normalisiert`, `Fragmente`, `Offen` |
| `review`, `date_matches`, `period_matches`, `customer_label_nearby`, `name_in_text` | Domain checks per value; held-back values with their reason |
| `priority` (adapted) | `Prüfen` / `Kurz prüfen` / `Vorschlag`, shown as a hint in the review; there is no previous date to compare |
| `match_partners`, `company` | Reuse existing correspondents by name; legal forms kept apart |
| `without_party`, `same_party` | Drop a last title part that names the correspondent |
| `amount`, `field_value` | Paperless value formats (`EUR123.45`, `YYYY-MM-DD`, 128 characters) |
| `UNREAD` | Titles saying unreadable or unknown are flagged |

Which tags are manual is no longer a fixed list in the checks: it follows each tag's mode ([Tags](#tags)). `Bezahlt` and `ToDo` are always manual; the tax tags `Steuer JJJJ` and `Steuerrelevant`, which OmNom never proposes, are proposed (decision 28).

**Status in Kenny.** One complete pass with `entscheidung` and `nicht_vorhanden` is OmNom's second pass without a draft, so the status follows OmNom's `priority_checked` with no changes: `Prüfen` when correspondent or type is missing (and the model did not say the document lacks it), `entscheidung` is set, or values conflict; `Kurz prüfen` when the date is missing or correspondent or type are shown without a confirmed quotation; otherwise `Vorschlag`. A title flagged as unreadable always gives `Prüfen`. In the code the statuses and reasons are English enums; the comments give OmNom's German wording, and the UI words them.

**Special cases become configuration.** OmNom has three special cases in code that name the owner's vehicles and a vendor. Kenny reads them from optional keys in `context.json`, which OmNom ignores, so the owner's file can carry them for both:

| Key | Replaces in OmNom | Meaning |
| --- | --- | --- |
| `fahrzeuge.<name>.stichworte` | a model word that selects two vehicles in `context` | Words that also point to the vehicle; a word anywhere in the text selects it |
| `fahrzeugkonflikte` | the pair of vehicles in `review` | Lists of vehicles that exclude each other: tagging both, or one while the other's plate is in the text, holds the tags back |
| `korrespondenten.schreibweisen` | the fixed spelling of one vendor | Prefix → spelling: an accepted correspondent that starts with the prefix is written with the spelling |

Without these keys Kenny behaves like OmNom minus those special cases. To keep OmNom's behaviour, the owner adds the three entries to the private file.

**Parity with OmNom.** [Parity fixtures](testing/verification.md#parity-fixtures) compare Kenny
with OmNom's own functions on synthetic cases. Deliberate input-handling differences:

- Dates: `YYYY-MM-DD` and `YYYYMMDD`; Python also reads ISO week dates.
- An address in `context.json` that does not split into exactly street and city at `, ` makes OmNom fail; Kenny treats the whole address as the street.
- Reply values that are lists or objects instead of text count as missing; OmNom would turn some of them into text.
- `str.casefold()` is reproduced for the characters that occur in German text (ß, ligatures, long s), not for every script.

One difference is not at the edges: OmNom's fixed list of manual tax and status tags is data in Kenny (decision 28). The parity tests supply that list as manual tag definitions, so the `review` group still compares every case; Kenny's own definitions propose the tax tags.

### Tags

Decision 28. A tag is a row in `document_tags` with what the user told Kenny about it; *Settings → Tags* edits it (see [Settings](#settings)).

| Part | Meaning |
| --- | --- |
| Rule | When the tag applies, in the user's words, and optionally when it does not |
| Subjects | The persons, families, properties or vehicles the tag covers, each with the terms it appears under in documents: spellings, addresses, customer, contract and policy numbers, plates |
| Reach | Whether a document must directly concern a subject (as recipient, insured person or contract partner) or only mention one. It applies only to a tag with subjects |
| Mode | *Fill in*: the tag goes into the review draft. *Suggest*: it is offered beside the tags field and the reviewer takes it over. *Leave to me*: Kenny never proposes it |

- **Which tags Kenny proposes.** Only a tag with a rule or subjects. Any other tag is vocabulary for people: a tag typed in a review or imported from Paperless is not proposed until it gets a rule.
- **People and things.** Each person, household, community, property and vehicle of the archive context becomes a tag with subjects: a person with their full name, a household with its members, a property with its street and tenants, a vehicle with its plate, model and keywords. The rule is the context's rule for people, properties or vehicles, the reach *directly concerned*, the mode *Fill in*. This happens once per archive, after its first administrator exists, and again after a wipe (owner decision, 2026-12-23). A tag that already has a definition keeps it, a bare name gets one, and a tag removed later stays removed. A name added to the context afterwards needs its tag added on *Settings → Tags*.
- **Yearly tags.** `JJJJ` in a name stands for a year from 1900 to 2099: the definition `Steuer JJJJ` governs `Steuer 2025`. A year with a definition of its own follows that instead. A yearly definition is not offered for assignment.
- **Status tags.** `Bezahlt` and `ToDo`, in English `Paid` and `To do`, record what the owner did with a document, which no text shows, so they are always manual, whatever is stored.
- **Request.** The metadata reply's `tags` array is always empty (decision 28). The definitions are sent only to the separate [tagging task](#tagging-task).
- **Checks.** One positive signal gets `OneTagSignal`; a model `nein` gets `ModelDisagrees`; a *Suggest* definition gets `SuggestOnly`. These reasons hold a proposal back from automatic fill-in. Manual tags are excluded from the task.
- **Default tags.** A new or wiped archive starts with general household tags (`src/Kenny.Core/Tags/Defaults/household-tags.json`; owner decision, 2026-12-23): topics such as health, insurance, home or school, each with a rule and an exclusion that separates it from its neighbours. A document can belong to several topics. The file holds the same set in English and German. Tags are shared by the household, so an archive gets one language: that of the administrator who wipes it, or of the first administrator of a new one. The tax tag starts as a suggestion, the paid and to-do tags are manual, all others fill in. The defaults are ordinary tags afterwards: they can be changed and removed, and neither an update nor a language change touches the tags of an existing archive. They name no document type, because the document type is a field of its own.
- **Import.** `tagregeln` is read on two occasions only. The migration that introduced the definitions copied the rules of the stored context, and *Settings → Tags* imports them on request: it adds a tag for each rule that has none and never changes an existing tag. Both make status tags manual and start `Steuer JJJJ` and `Steuerrelevant` as suggestions; every other rule fills in. No change to the archive context adds, changes or removes a tag. The key stays unchanged in the stored and exported JSON, because OmNom cannot start without it.
- **Limits.** A unique name of up to 128 characters; rule and exclusion up to 2,000 characters each; up to 40 subjects per tag with 40 terms each; subject names and terms up to 128 characters, and subject names unique within the tag. Whitespace is collapsed, and empty subjects and terms are dropped.
- **Privacy.** Rules and terms name people and numbers. They live only in PostgreSQL and in the request to the provider, never in a log, a task record or Git.

### Tag review record

Decision of 2026-12-22. The review record is derived from what acceptance already keeps, rather than being a second
history:

1. `document_review_evidence` says which tags the proposal offered and whether each had grade *Filled in* or *Suggested*.
2. The accepted document's `document_tags` say which tags were actually kept.
3. A final tag with no proposal check was added by hand.

Only accepted documents with a job link take part; a Paperless import is not a human review of Kenny's proposal. The
window is the most recent **100 accepted reviews visible to the caller**. No OCR, quotation or model reason is copied for
the record. The settings page shows counts and up to 20 disagreement links: a document where a proposal was removed or a
tag was added by hand. Both the counts and links use `DocumentReader.VisibleTo`, so another account's private or household
scope cannot appear.

Each tag stores `definition_changed`, the UTC start of its current definition. A change to its name, rule, exclusion,
subject list or reach moves this epoch and starts a fresh record. A mode-only change does not erase history: choosing
*Suggest* already prevents another fill-in, while changing it back to *Fill in* deliberately restores the old record.

A *Fill in* tag is temporarily demoted when the visible record has at least **10 fill-in proposals** and at least
**25 %** of them were removed. It keeps its stored mode, but the next tag task treats it as *Suggest*: one
confirmation therefore cannot make a poor rule return to automatic filling. The Tags page marks it *Demoted to suggest*
and shows the counts and percentage. Changing its name, rule, exclusion, subjects or reach resets the demotion. A window
with fewer than 10 fill-in proposals is never demoted.

The page labels the five counts separately: fill-in kept, fill-in removed, suggested and kept, suggested and removed,
and added by hand. A suggested-but-unused tag is recorded as a suggested removal; it is not silently treated as no
proposal. A yearly definition matches its concrete `JJJJ` years in the record.

### Try a tag rule

*Settings → Tags → Try rule* is a paid-action workflow, not a save. The first click prepares and displays everything that
needs confirmation without contacting the provider:

- a sample of at most **12** accepted documents visible to the caller, using up to 1,000 recent reviewed documents to choose
  six with the tag and six similar without it;
- documents with the same correspondent or type and overlapping title/summary words rank first among the negatives;
- the number with and without the tag and a conservative estimate for the initial request to each document.

If one side has fewer matches, the remaining space goes to the other side. Documents with no usable page text or retained
import content cannot be sampled. Preparing the plan never creates an AI task, reservation or provider request.

*Run paid trial* sends the unsaved definition as the only candidate of the existing `tag-rule-trial` task, one task per
visible document. The prompt version and strict yes/no/unsure schema are those of [Tagging task](#tagging-task), but the
initial output limit is 2,048 tokens (4,096 after a length retry). A tag `yes` for a document that lacks it is *Would gain*;
a `no` for a document that carries it is *Would lose*; the other matches stay *Unchanged*; `unsure` is *Needs a decision*.
The result shows the title, current tag state, reason and supporting passage as a link to the archive document.

The run rechecks access to every sampled document and refuses a definition that changed after the estimate. It stops at the
first daily-limit or provider failure and shows the partial result and actual reserved/settled cost. The *Cancel trial*
button and circuit disposal cancel the active request; an unknown transport outcome keeps the reservation counted, as for
every other paid task. No document, tag assignment, rule or review record is changed by a trial. Its source is the
document ID and safe task checks only; no plan or reply enters archive metadata.

### Costs

Tokens and estimated cost are logged per task: chat at 0.70 USD per million input and 2.10 USD per million output tokens (OmNom's estimate), embeddings at 0.10 USD per million input tokens, and Mistral OCR per page at `Mistral:OcrPricePerPageUsd` (0.004 USD, Mistral's list price of 4 USD per 1000 pages in December 2026). Every paid request goes into the spending ledger (task, job/document/source IDs, kind, provider/model, time, pages or tokens, estimated cost; no content). A PostgreSQL advisory transaction lock makes the check-and-reserve step atomic, including across concurrent OCR, chat and embedding tasks. The estimate counts while the request is in flight and is then replaced with actual reported usage. A crash or an unknown transport outcome leaves the conservative reservation counted; a response that proves no paid work occurred releases it.

One shared **daily limit** covers all paid capabilities per local day. See the
[configured defaults](#configuration) and *Settings → Usage & costs* for the effective limit
and daily estimate. Raising the limit requires the owner. A request that does not fit is not
sent. Intake keeps local text and manual review; the [AI-refresh import](#development-paperless)
pauses. Review shows the job's estimated cost. *Analyse again* asks first because it is paid again.

## Look and feel

Decision 21. Kenny's portrait (master: [assets/kenny-portrait.png](assets/kenny-portrait.png); web sizes in `src/Kenny.Web/wwwroot/img`) appears in the header, on the sign-in page, while Kenny enhances a job's pages and builds its PDF, when the job is done, on the error page, and as the favicon. The inbox activity strip on Home uses a plain inbox icon, because the drawings below are unreadable that small.

Drawings of Kenny show what he is doing (owner decision, 2026-12-23). They are WebP files in `wwwroot/img`, decorative (empty `alt`) and never the only sign of a state; the text beside them says it.

| Drawing | Meaning | Where |
| --- | --- | --- |
| `kenny-scan`, `kenny-upload`, `kenny-research` | The three things to do | The cards on Home, on a sage, coral and lilac panel |
| `kenny-sleep` | Nothing to do | Inbox all caught up; a job waiting for another to finish processing |
| `kenny-ai` | Reading with the AI | A job's Mistral OCR and analysis steps; *Ask Kenny* while it searches |
| `kenny-review` | Puzzled, or needs a person | *Decision needed* in the review; Research without matches; page not found |

The palette complements the cream and tan fur instead of copying it:

| Name | Role | Main tone |
| --- | --- | --- |
| lagoon | Primary actions, links, the circle behind the portrait | `#226d6c` (white text 6:1) |
| cream | Page background, borders, input fields | `#fbf6ef` |
| ink | Text; `ink-500` for secondary text; `ink-950` for the header, with white text | `#1e2a36`, header `#111820` |
| coral | Small, playful highlights (*Ready for review*, new correspondent, the user's initial) | `#a3432c` on `#fde6de` |
| lilac | The panel behind the research drawing; never behind text | `#ece8fb` |
| sage, honey, brick | Success, warning, problem | `#276b43`, `#7a4b00`, `#b42318` on light tints |

The text contrast target is at least 4.5:1. Each screen has one primary (lagoon) action, except
Home's equally prominent scan, upload and research actions; destructive buttons are quiet until
confirmed. The job page shows the steps Scan, Process, Review, Done. See the
[theme](../src/Kenny.Web/Styles/app.css), [web conventions](../.github/instructions/web.instructions.md)
and [UI plan](ui-plan.md).

## Progressive web app

Kenny is optionally installable as a server-centric PWA (decision 4). The stable application identity,
root start URL and scope make the installed app use the existing routes and sign-in session. It opens in
standalone mode where the operating system supports it. The install action is hidden in standalone
mode and in insecure contexts. Browsers that expose `beforeinstallprompt` use their native installation
prompt; otherwise Kenny shows concise menu or, on iOS and iPadOS Safari, Share → Add to Home Screen
instructions. Conventional browser use needs no installation.

The service worker is deliberately not an offline application layer. It caches only
`/offline.html` and the PWA PNG icons. Navigation goes to the network and falls back to the branded
offline page when the server cannot be reached or reports a 502, 503 or 504 gateway failure. It never
intercepts or stores API requests, authenticated HTML, documents, previews, thumbnails, OCR, search,
uploads, metadata or session data.
Application CSS, scripts and framework assets remain network-delivered and retain the existing static
asset versioning and response policies. A service-worker registration failure does not stop Kenny.

The worker's cache identity comes from the release commit (or build time outside a source-labelled
release), and its endpoint is not cached. On update, obsolete Kenny PWA caches are deleted after the
new worker activates. Waiting for existing tabs to close avoids forcing a reload during uploads,
scans or metadata editing. There are no update-triggered page reloads. If the server is unavailable,
the offline page explains that the archive remains on the server and provides a retry link.

## Review screen

Each new scan and PDF upload requires human acceptance (decision 2). Any signed-in user can
resume a shared draft. Review does not consult Paperless.

**Layout.** From 1024 px the document stays in view on the left while the form scrolls on the
right, with actions at the bottom. Narrow screens show the form first. *Fit page* is the default;
*Fit width* or a click enlarges the page. Multipage documents have thumbnails and previous/next
controls; arrow keys and page notes remain available. Tabs show only available embedded, Mistral
and Tesseract texts and identify the text used for analysis. *AI checks* shows the proposed title
and summary, evidence grades, missing values, uncertainties, tokens and estimated cost.

**Fields.** Review and archive editing share title, date, correspondent, tags and summary.
Review takes a free-text correspondent. Populated document type and custom fields appear
automatically, as do fields with held-back suggestions. Searchable *Add field* exposes other
fields. Clearing a value leaves the field visible until explicitly removed. The type list keeps
any current nonstandard value alongside the fixed types; *Other type…* allows a new one.

- On first open, the draft gets locally checked values and the title without a trailing
  correspondent (`without_party`). Held-back values appear with quotation, reason and *Use*.
  The reviewer sees `entscheidung` questions, title warnings and unavailable analysis or OCR.
- Tags autocomplete from the archive and context. Suggested tags are dashed chips: click or
  <kbd>Enter</kbd> adds one, × or <kbd>Delete</kbd> dismisses one, *Add all* takes several.
  Acceptance drops untouched suggestions without asking (owner, 2026-12-23).
- The title counter appears above 110 characters. Links and inline errors explain blockers:
  missing or overlong title, names over 128 characters, invalid date or a value incompatible
  with the context field (`Geldbetrag`: `EUR123.45`; `Datum`: `YYYY-MM-DD`).

**Saves and actions.** Each change saves to `review.json` with progress, success and failure
states. <kbd>Ctrl</kbd>+<kbd>S</kbd> (Mac: <kbd>⌘</kbd>+<kbd>S</kbd>) commits the focused edit
and retries a failed save without accepting. Saves and acceptance share a per-job gate and
increasing revision. A conflict preserves unsaved browser edits and offers *Reload latest saved
version*. *Accept* revalidates exactly the saved revision and [files before ending the job](#job-lifecycle).
Filing failure leaves the review available for retry. *Analyse again* (paid, confirmed) keeps the
text but starts a new draft. *Discard* removes the unaccepted job folder.

**Not implemented:** reversible review page edits (rotate, delete, reorder, restore, change
enhancement, rescan or append) and detailed OCR comparison (page differences, quotation
matches per engine or re-analysis with the other engine). Text tabs are not that comparison.

### Review queue

`ReviewNavigator` orders ready reviews as in the inbox, oldest first. The queue bar shows
position and a link with the number of jobs needing recovery.

- *Accept & next* (<kbd>Ctrl</kbd>+<kbd>Enter</kbd>, Mac: <kbd>⌘</kbd>+<kbd>Enter</kbd>)
  accepts only the current valid revision, then opens the following ready job, wrapping around.
- *Skip* (<kbd>Alt</kbd>+<kbd>N</kbd>) saves even an incomplete draft and leaves the job in
  the queue for later. Outside review the same shortcut or *Review next* resumes the queue.

Both actions commit the focused field and wait for outstanding saves. Failed saves and stale
revisions keep the job and edits on screen with the reason. Once a draft is saved and valid, the
next review's pages, texts, proposal and draft can be read ahead without accepting it. On arrival
Kenny rechecks the job and draft for intervening edits or acceptance and focuses the title field.
Opening it in under 250 ms is a [target](vision.md#8-speed-and-friction-budgets), not a measurement.

## Sign-in and access

Kenny accounts replaced Paperless sign-in (decision 25). Use `/account` to change the display
name, UI language or password. The inbox is shared; filed documents have their own access
policy. See [sign-in, sessions, administration and archive access](security/access-and-data.md).

## Settings

Decision 22. The settings pages (*Settings* in the header) change settings while Kenny runs; changes apply at once, for every user, without a restart.

- **Storage.** The table `settings` in Kenny's PostgreSQL database: one row per section (`general`, `scanners` and the complete `archive-context`), the value as `jsonb`, with who changed it last and when. New general settings go into the JSON of that section.
- **Precedence.** A value saved on a settings page overrides `appsettings*.json` and environment variables. A general value equal to the file's default is stored as unset, so a later change to the files still applies; each general field shows whether it is at its default and offers *Use the default*. Scanners start with the configured list; the first settings change stores the complete list, including any configured scanners. Thereafter the stored list, even when empty, overrides the configured list.
- **Live.** Each save signals the options to rebuild (`IOptionsMonitor`); the sign-in cookie's lifetime follows too. Code that reads an editable setting uses `IOptionsMonitor`, never a snapshot taken at start.
- **Checks.** A change is saved only when every field is valid and the whole configuration with it passes the start-up validation, so a saved setting never keeps Kenny from starting.
- **Scanners.** Every signed-in user may add, edit and remove scanners. A scanner cannot be renamed, moved or removed while an unfinished capture refers to it; finish or discard that capture first. A scanner edit or removal and the creation of a capture are coordinated so the capture does not lose its scanner. Scanner changes take effect without restarting; simultaneous edits based on an outdated list are refused.
- **Not editable.** The safety gates of decision 18 (`Ocr:*`), other service addresses, file paths and secrets stay in the files.
- **Archive context.** The database copy is imported once from `Context:File`, and is then the source of truth. *Settings → Archive context* edits the lossless OmNom JSON. A save validates it, synchronizes D2's fixed document types and custom fields in the same PostgreSQL transaction, and atomically exports it for OmNom with mode 600. Its `tagregeln` key is optional and is kept only for OmNom; a save never adds or removes a tag. If the vocabulary is still used by a document, or the export mount is not writable, nothing is saved and the page gives a specific diagnostic. The file is never reread on an ordinary restart.
- **Tags.** *Settings → Tags* lists every tag with its mode, or *No rule* for a tag Kenny does not propose, and filters the list by name. The editor sits beside the list from 1024 pixels and below it on narrower screens. Choosing a tag moves focus to the editor heading and brings it into view. Every signed-in user may add a tag, edit its [definition](#tags) and remove a tag that no document carries. A save based on a form that somebody else's change has overtaken is refused, as is a name another tag has. The mode of `Bezahlt` and `ToDo` cannot be changed. A change applies to the next proposal and to a review the next time it is opened, because the checks run again on every read.
- **Garbage collection.** *Settings → Garbage collection*, for administrators only, removes the trash of every account permanently; see [Trash and garbage collection](#trash-and-garbage-collection).
- **About.** *Settings → About* shows the web assembly's build date and time in the configured display formats and server time zone, and its full source commit. The build embeds these values; CI passes the checked-out revision into the production image because its build context excludes Git metadata. A commit identifies the checkout, not any uncommitted changes. A value that was not available at build time is shown as unavailable. Local Docker builds can supply the commit with `--build-arg SOURCE_REVISION=<commit>`.
- **Log.** The section, never the user name or values.
- **General.** Date and time format (with a live example), daily Mistral limit, empty job
  retention and session lifetime are editable within the [configuration limits](#configuration).
  Presets stay in configuration.
- **Administration.** See [Accounts](security/access-and-data.md#administration) and the
  Development actions: [Paperless import](#development-paperless) and [reset](#development-document-reset).

Use *Use the default* for an individual field. Only for a deliberate reset of **all general
settings** on a disposable workstation instance, run `delete from settings where key = 'general';`
in the [development database](development.md#database) and restart Kenny. This also resets the
spending limit. Never clear the whole table or reset saved settings during an upgrade.

## Configuration

Paths below are relative to the `Kenny` configuration section. [The host](../src/Kenny.Web/Program.cs)
loads `appsettings.json`, environment-specific settings and, in Development, `appsettings.Local.json`.
Environment variables (e.g. `Kenny__Logging__Level=Warning`) and command-line options override files;
[saved values](#settings) take precedence for editable settings. Configure secret **paths**, never
secret values. See [Compose configuration](operations/nas.md#configuration) for production overrides.

| Setting | Example | Notes |
| --- | --- | --- |
| `Logging:Level` | `Information` | `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical` or `None`. See [production minimum](operations/nas.md#logs) and [development overrides](development.md#logging) |
| `Paperless:Url` / `Paperless:HostHeader` | `http://webserver:8000` / `localhost` | Client defaults, not a permitted [development import](#development-paperless) endpoint. `Host` is overridden only when set |
| `Paperless:TokenFile` | `/run/secrets/paperless_token` | Not required to start. The import needs full read coverage; see [token setup](development.md#import-the-development-archive) |
| `DevSupport:PaperlessExportFolder` | `~/.config/kenny/paperless-export` | Private unsplit export, bound separately from `KennyOptions` under `Kenny:DevSupport` |
| `SignIn:KeyFolder` | `/data/keys` | Data protection keys for the sign-in cookie, on the volume so sessions survive a new container (development: `data/keys`) |
| `SignIn:SessionDays` | `30` | Sliding: counted from the last visit; 1 to 365. Editable on the settings page |
| `Display:DateFormat` | `dd.MM.yyyy` | How the UI shows dates (26.12.2026), a .NET custom format that must show day, month and year. Dates in the review draft stay `YYYY-MM-DD`. Editable on the settings page, as is the time format |
| `Display:TimeFormat` | `HH:mm` | How the UI shows a time after the date |
| `Database:Host` / `Database:Port` | `kenny-postgres` / `5432` | Production Compose target. Workstation: `localhost` / `5433`; dev container: `postgres` / `5432`. [Database tasks](development.md#vs-code) follow the target |
| `Database:Name` / `Database:User` | `kenny` / `kenny` | |
| `Database:MigrateOnStartup` | `true` (production Compose: `false`) | Off: Kenny starts only against a database that matches its migrations, which `kenny database migrate` applies first ([deployment.md](deployment.md#database-migrations)) |
| `Database:PasswordFile` | `/run/secrets/postgres_password` | Password only; never log it. See [NAS permissions](operations/nas.md#storage-and-secrets) and [workstation setup](development.md#database) |
| `Mistral:KeyFile` | `/run/secrets/mistral_key` | A leading `~/` means the home folder (development: `~/.config/kenny/mistral_key`) |
| `Mistral:Model` | `mistral-large-4-0` | |
| `Mistral:OcrModel` | `mistral-ocr-latest` | Separate from the chat model |
| `Mistral:EmbeddingModel` / `Mistral:EmbeddingDimensions` | `mistral-embed` / `1024` | The first embedding model and the fixed pgvector column width; provider implementations can otherwise be replaced through dependency injection |
| `Mistral:DailyLimitUsd` | `2` (development: `5`) | All paid requests, per local day (decisions 16 and 20); 0 to 1,000. Editable on the settings page |
| `Mistral:OcrPricePerPageUsd` | `0.004` | |
| `Mistral:Url` | `https://api.mistral.ai/` | Changed only for tests |
| `Enhancement:BlankDarkShare` | `0.005` | Below this share of dark pixels a page is blank |
| `Ocr:Engine` | `Tesseract` (development: `Compare`) | `Tesseract`, `Mistral` or `Compare`; see the [OCR gate](#ocr) |
| `Ocr:TestDocumentsOnly` / `Ocr:MistralRetentionConfirmed` | `false` / `false` | Development sets the first to `true`. Not editable in the UI |
| `Context:File` | `/config/context.json` | `Kenny__Context__File`, not the historical `Context__Path`. A leading `~/` is the home folder. See [workstation setup](development.md#archive-context) and [production mounts](operations/nas.md#storage-and-secrets) |
| `Mistral:ChatInputPricePerMillionUsd` / `Mistral:ChatOutputPricePerMillionUsd` / `Mistral:EmbeddingPricePerMillionUsd` | `0.70` / `2.10` / `0.10` | OmNom/Mistral estimates; compare with the current provider billing before live use |
| `Scanners` | list of `{ name, url, esclRoot? }` | Initial list; after a settings-page change the saved list takes precedence |
| `Presets` | list as in [Presets](#presets) | |
| `Jobs:Folder` / `Jobs:RetentionDays` | `/data/jobs` / `14` | Relative paths (development: `data/…`) are relative to `src/Kenny.Web`. Empty-job retention and idle temporary file cleanup: 1 to 365 days, editable on the settings page. Captured work and accepted jobs do not expire |
| `Archive:Folder` | `/data/archive` | Private immutable originals and derivatives, separate from job folders and the web root (development: `data/archive`) |
| `Transfer:Folder` / `Transfer:RetentionHours` | `/data/transfer` / `72` | Private folder for [exports and uploaded archives](portable-archive.md), separate from the job and archive folders, and when they are deleted: 1 to 8,760 hours (development: `data/transfer`) |
| `Transfer:MaxArchiveGb` / `Transfer:MaxFiles` | `2048` / `1000000` | Largest accepted archive, as a file and unpacked, in GiB, and most files in it. The list of files is kept in memory |
| `Jobs:PdfMaxFiles` / `Jobs:PdfMaxBytes` / `Jobs:PdfMaxPages` | `25` / `104857600` / `500` | Per-request file count, per-file byte limit and per-file page count. Limits are enforced independently for each result |

**Context check.** Initial import requires a readable, valid file; startup errors name the
path and keys, not values. Context saves use a temporary file and rename, so mount the **parent
directory** read-write, not a single file. Both the [handover example](context.example.json)
and [development example](../examples/context.example.json) are synthetic and tested.

[ArchiveContext](../src/Kenny.Core/Rules/ArchiveContext.cs) requires `eigene_namen` (list of strings);
`personenregel`, `immobilienregel`, `fahrzeugregel` and `korrespondenten.regel` (strings);
`personen` and `zusatzfelder` (maps of strings); `haushalte` and `korrespondenten.bankhinweise`
(maps of string lists); `immobilien` and `fahrzeuge` (maps of objects). `zielbetrieb.titel`
can be a string or an object and goes to the model unchanged. `gemeinschaften` is an object
with arbitrary values because only names are read. Unlike the original handover, `tagregeln`
is optional; when supplied it is a map of strings. See [tag import](#tags).

## Development Paperless

Kenny starts without a Paperless token. It neither writes to Paperless nor uses it for sign-in
(decisions 24 and 25). The [import notes](paperless-import-notes.md#for-the-import) cover the
read-only coverage check (P1), dry run (P2), checkpoint and reconciliation contract (P3).

The Settings → Development page is available to signed-in administrators in every environment for now. Its
import is restricted to `https://dev.paperless.home.arpa`, with an empty `Paperless:HostHeader`; it files documents
from development Paperless into the current Kenny instance, owned by the importing administrator. It reads a complete,
unsplit directory export, excludes trashed documents and deleted notes and field values, and checks its active inventory,
metadata and original hashes against the read-only Paperless API before filing anything. A restricted token or
inconsistent export stops the run. The server continues independently of the browser, and a repeat with the same export
and owner resumes checkpoints without duplicates.

Exact mode is the default: supported metadata is mapped into Kenny, and the covered source metadata, including
document-wide text, notes and unsupported custom-field values, is also retained with each document. The optional AI
mode first reruns Kenny OCR from each PDF, JPEG or PNG original. It then uses the normal metadata prompt and local
checks to replace title, summary, date, correspondent and document type automatically. A reply that is not locally
valid is not filed. Imported tags and supported custom fields are kept exactly; the separate AI tagging task does not
run.

AI mode keeps both the original and Kenny's OCR PDF, with page-attributed text, while the original
Paperless text and notes remain in source metadata. [OCR eligibility](#ocr) and the [shared budget](#costs)
still apply. A budget pause leaves the current item pending without filing stale metadata; resume
with the [same mode and unchanged export](paperless-import-notes.md#resumable-execution-and-reconciliation-p3).

Text is searchable and shown with its notes without inventing page citations for retained Paperless text. Mapping
issues are shown on the support page. Original Paperless permissions, versions, derivatives and relationships
without a Kenny target are not recreated; keep the independent export. The exact and AI modes have synthetic
coverage but not yet a real development-export rehearsal. Setup, permissions and the private export folder are in
[development.md](development.md#development-paperless).

## Development document reset

**Settings → Development can irreversibly wipe data in any environment, including production.**
This is an administrator action with typed confirmation, not an upgrade procedure. Kenny stays
running and confirms completion. It clears the current PostgreSQL schema's application
tables, including settings, correction rules, AI provenance and spending history, as well as job folders and archive
originals, derivatives and thumbnails. Accounts and migration history remain; account sign-in and scanner selection
history are cleared. Database extensions and their own tables are not removed.

The configured context file, credentials, operational configuration, external Paperless exports, backups and a finished
[export or uploaded archive](portable-archive.md) are not deleted. The configured context remains available in memory and its vocabulary is imported again when needed for new
work. Other open browser circuits reload after a successful wipe so they do not retain the old displayed state.
Erasing the `costs` rows also erases request history, but the amount spent on the current local day survives as one
aggregate guard on every account. Paid requests cannot use the reset to exceed the configured daily limit. The floor has
no provider, job or request IDs, is never logged, expires at local midnight, and is removed only with the account.

Kenny refuses a reset immediately while foreground work is active. Otherwise it asks the thumbnail and embedding warmers to
stop and waits up to 10 seconds for them to leave, as for [garbage collection](#trash-and-garbage-collection). A timeout or
another Kenny process holding its shared database lease still makes the reset report Busy; retry after the work finishes and
stop other processes. Older Kenny versions and external tools do not take the lease and must also be stopped.
Changed or unsafe storage paths, links and unexpected entries are refused. File deletion and the database transaction
cannot be atomic: a failed reset may be incomplete and leaves a pending request. Do not add data until the problem is
fixed and the reset is successfully retried. A restart also retries a pending request before serving; if recovery fails,
Kenny refuses to start. A reset requested by an older version retains that version's narrower deletion scope.
The current reset clears tag definitions and seeds [household defaults](#tags) in the administrator's
language. It does not automatically import OmNom's `tagregeln`.

## Development loop

Build and run on the workstation with the [development database](development.md#database).
The [development plan](development-plan.md) owns the roadmap, dependencies and stage checks.
For shipping and running Kenny see the [image contract](deployment.md) and [NAS runbook](operations/nas.md).

### Tests

Use the [fake eSCL scanner](development.md#scanners) and mocked providers first.
See [verification](testing/verification.md) for test selection, integration boundaries, parity
fixtures, search benchmarks and restore rehearsal. [CI](operations/releases.md#github-actions)
selects checks separately.
