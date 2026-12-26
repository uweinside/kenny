# Kenny: development roadmap and acceptance checks

The six stages follow the [product vision][vision]. They are demonstrations, not six consecutive
queues. The IDs below identify work packages in the [design](design.md), code and history.
The tables describe their acceptance criteria, not a backlog of new assignments or a record
that every target has been measured. The plan does not change [owner decisions][decisions]
or turn [open choices][choices] into approvals.

**First demonstration:** capture twenty documents while analysis is deliberately slow, close the browser, then continue reviewing on another device. No document waits for the previous review. No captured work disappears.

## Where the project stands

| Area | Implemented in development and remaining limits |
| --- | --- |
| Ingest | I1–I7: [protected captures](design.md#job-lifecycle), continuous scanning, page identity, PDF intake and the [review queue](design.md#review-queue). Session grouping, richer pause/resume controls, reversible page edits, per-page OCR comparison and mixed-stack splitting remain open. |
| Archive | D1–D8: immutable originals, [retry-safe filing](design.md#retry-safe-archive-filing), acceptance and backfill, PostgreSQL vocabulary, shared AI tasks, [viewer and correction history](design.md#archive-document-view-and-correction). |
| Research | R1–R2, Q1–Q2: [classic search](design.md#classic-archive-search), saved selections, hybrid retrieval and [cited answers](design.md#ask-kenny-with-cited-evidence) with deterministic arithmetic. Comparison on a real archive remains open. |
| Maintenance | M1–M3: deterministic suggestions, [resumable sessions](design.md#resumable-maintenance-sessions) and reuse of accepted corrections. |
| Paperless migration | P1–P3 have [development import support](design.md#development-paperless) with synthetic coverage. P4 has a [local synthetic rehearsal](testing/verification.md#local-recovery-rehearsal). The real export and NAS restore rehearsals and P5 cutover decision remain open. |
| Deployment | The owner confirmed [version 0.2.0 on the NAS through Doco-CD](operations/nas.md) on 2026-12-23. This is independent of the Paperless cutover. |
| Export and backup | The [portable export and import](portable-archive.md) is implemented (#214). It is not a backup of one installation: the `Backup` package foundation, schedules and other destinations remain future work. |

## Reading the dependencies

`Needs` lists direct technical prerequisites for integration; `–` means the
[original baseline][baseline] sufficed. The initial parallel split was capture and filing
(I1 → I4), review and quality (I2 + I3 → I5), workspace and research, and originals and migration.
Consumers can use synthetic examples before integration. Keep import, vector search and new
workflow machinery off the scanner's critical path.

For further work follow the [working agreements][workflow]. Give one integrator the shared job
page, navigation and service registrations, coordinate migrations and recheck combined paths.
Use [affected checks](testing/verification.md), including restart, retries, concurrent edits,
missing providers and exhausted budgets where relevant.

## 1. Ingest: walk away from the scanner

| ID | Needs | Deliverable and acceptance check |
| --- | --- | --- |
| I1 | – | **Protect captured work.** Distinguish disposable output and abandoned empty jobs from captured pages, originals and drafts. Exercise startup and periodic expiry, stale page counts, a jam, failed processing, restart and explicit discard. Keep accepted jobs safe. |
| I2 | – | **Make saves observable.** Show saving, saved and failure states, link validation to fields and show held-back evidence inline. A failed save or stale second browser must not overwrite newer edits or advance review. |
| I3 | – | **Turn open jobs into an inbox.** Separate ready, processing and recovery. Give I5 the next eligible job ID and a resume link. Show pending work on Home, with Inbox, Research and History in navigation. Resume in one action. |
| I4 | I1 | **Scan the next document.** Remember scanner and preset, show page counts and thumbnails, acknowledge durable capture separately from analysis and offer the next scan when the scanner is free. Keep platen controls, keyboard operation and usable touch targets. Test busy, interrupted and duplex cases with the fake scanner. |
| I5 | I2, I3 | **Review a queue.** Skip, resume, preload and accept the next item by keyboard. Commit the latest validated draft before advancing. Show uncertainty and recovery actions; never auto-accept. |
| I6 | – | **Keep source and page identity.** Define the original, ordered source pages and their mapping to preview and OCR pages. Preserve per-engine page references alongside the existing combined text. Test omitted blanks and retain OmNom parity. |
| I7 | I1, I6, D1 | **Upload multiple PDFs.** Give each file its own result and job, not a fake scanner preset. Preserve original bytes, reuse good text layers, OCR where necessary and flag exact duplicates. A bad file must not block its siblings. Use the same review inbox. |

**First demo:** I1–I5. With slow or unavailable AI, measure one action to start or repeat a scan, zero AI wait, zero capture metadata fields, zero explicit saves and zero lost edits. Interrupt and resume in a second browser. A correct proposal should take one keystroke; measure under 250 ms to open the preloaded next review. **Stage exit:** repeat with a mixed PDF batch and verify original bytes. These are [targets][budgets], not measured results.

I1 resolves the expiry part of decision 16; see [Job lifecycle](design.md#job-lifecycle).
Grouping independent jobs into sessions remains a separate product choice.

## 2. Archive: open a document without its job

| ID | Needs | Deliverable and acceptance check |
| --- | --- | --- |
| D1 | – | **Store immutable originals.** Write privately by temporary file and rename, verify SHA-256 and reuse identical bytes. Keep derivatives distinct. A content match is not permission to merge two records. |
| D2 | I6 | **Publish the document model and read contract.** Stable document and page IDs, source links, owner and access checks, originals, derivatives, text per engine, correspondents, types, tags and typed fields. Allow several documents per job and later jobs per document. |
| D3 | D1, D2 | **File once per source item.** Share a retry-safe writer across acceptance, backfill and import. Key retries by source identity and part, not just by hash. Interrupt between file and database writes; never expose a missing original or duplicate a record. |
| D4 | D3, I2 | **File on human acceptance.** Persist the validated values, reviewer, time and evidence. Two attempts produce one filing; a failed write leaves recoverable work. Link recently filed items to documents. |
| D5 | D3 | **Backfill existing `Done` jobs.** Preserve folders, reviewed values, available texts and provenance. Report missing material, never invent page citations. Repeating the backfill creates no extra documents. |
| D6 | D2 | **Move archive context into PostgreSQL.** Import once, edit the vocabulary, export for OmNom after changes and check round-trip parity with synthetic data (decision 22). Refuse an unwritable export mount. |
| D7 | D2 | **Share AI capabilities.** Mistral first, chat through Microsoft.Extensions.AI, OCR separately. Record provider, model, prompt version, checks, per-value decisions and cost per task/document. Preserve local fallback and daily limits across concurrent work. |
| D8 | D3 | **View and correct a document.** Reuse the preview and form with archive permissions and history. Link fields to source pages when available. A confirmed metadata correction leaves original bytes unchanged. |

**Stage exit:** open a backfilled scan and a newly accepted upload independently of the job folders. Compare hashes, reviewer and typed values before and after an edit and retry. [Recoverable trash](design.md#trash-and-garbage-collection) is not undoing acceptance.

**Parallel handoff:** as soon as D2 is stable, search, import mapping and deterministic maintenance can use the same synthetic documents. They need not wait for AI work or a production archive.

## 3. Research: find and export without AI

| ID | Needs | Deliverable and acceptance check |
| --- | --- | --- |
| R1 | D2 | **Index and query PostgreSQL.** German and English full text, fuzzy and partial matching with `pg_trgm`, metadata filters including numeric ranges, sorting and highlighted passages. Verify access, updates and index rebuilds. |
| R2 | R1, D8, I3 | **Keep a research selection.** Preview matches, group results, select, download and export. Restore saved filters and selected document IDs on another device without adding permanent tags. |

**Stage exit:** disconnect AI, find a known synthetic document by text and typed fields, follow
its matching passage, resume and export exactly the selection. Run the
[classic search benchmark](testing/verification.md#classic-search-benchmark) against the
[latency target][budgets]. Do not mix drafts into archive results.

## 4. Maintenance: bring the Paperless archive home

**Backup foundation (21 December 2026).** PR #88 added the internal backup package boundary in
[Kenny.Core/Backup](../src/Kenny.Core/Backup): a versioned manifest, SHA-256 inventory verification, private staging and a
transport-neutral write contract with an atomic local/NAS folder destination. Synthetic tests cover complete
publication, abort, unsafe paths and tampered inventories. This foundation is not registered in the
application, collects no Kenny data and has no UI yet.

The [portable export](portable-archive.md) (#214) has its own open format, because it must outlive the schema and exclude
credentials, which a full backup needs. Its consistency, checks and recovery can be reused here.

Next work on a full backup must build a consistent exporter around that boundary: quiesce writes, run `pg_dump`, copy the job
folders, archive blobs, sign-in keys and context export, persist resumable checkpoints and then publish.
After that, add an administrator-only manual action and adapt P4's synthetic rehearsal to verify this real
package format. One-step restore and an S3-compatible Hetzner destination should reuse the manifest and
destination contracts rather than introduce another archive format.

| ID | Needs | Deliverable and acceptance check |
| --- | --- | --- |
| P1 | – | **Prove read coverage.** Compare exporter and read-only REST against a fake, then development Paperless. Check inventory visibility, originals, text, metadata and relationships. Stop on incomplete access rather than declaring a partial inventory complete. |
| P2 | P1, D2 | **Map and dry-run.** Map by source kind and ID. Report unsupported fields, unresolved links, duplicates and expected counts without filing documents. |
| P3 | P2, D3, I3 | **Run a resumable import.** Checkpoint, pause, retry and reconcile. Verify every original by hash, account for every source ID and relationship and report discrepancies. No writes to Paperless. Exact mapping is the default; check the opt-in [AI refresh](design.md#development-paperless) separately. |
| P4 | D3 | **Rehearse recovery independently.** Restore a matching database, job folders and archive files into a clean environment. Verify hashes, open drafts, history and retrievability. Complete the [owner-run NAS rehearsal](operations/nas.md#restore-rehearsal-before-cutover) before cutover. |
| P5 | P3, P4, R2, D4, D5, D6 | **Make the cutover decision.** Require approved NAS deployment, successful restore, searchable records, a final change reconciliation and a fallback to Paperless. Obtain explicit permission before production access and separately before switching over. |

**Stage exit:** interrupt and repeat an import without increasing document counts. Reconcile files, metadata and exceptions; demonstrate search and export after restore. Keep Paperless available until production verification and owner sign-off. The import-only exception in [decision 30][decisions] does not remove human acceptance for scans or uploads.

## 5. Research: ask about a visible selection

| ID | Needs | Deliverable and acceptance check |
| --- | --- | --- |
| Q1 | R1, D7 | **Retrieve evidence.** Store embeddings in pgvector and combine similarity with classic search. Compare both on known synthetic questions. Respect the same access and scope, and keep classic search available if embeddings are missing. |
| Q2 | Q1, R2 | **Ask Kenny.** Preserve filters, selection and follow-ups, show document/page citations, use structured queries and deterministic arithmetic, and flag ambiguous or insufficient evidence. Return to results without losing scope. |

**Stage exit:** reproduce a comparative total from the cited pages, exclude a subset and recalculate. Remove necessary evidence and verify that Kenny explains the gap rather than guessing. No production import is required for this demonstration.

## 6. Maintenance: make a useful correction in minutes

| ID | Needs | Deliverable and acceptance check |
| --- | --- | --- |
| M1 | D2 | **Rank concrete suggestions.** Start with duplicates, inconsistent correspondents, missing fields and poor OCR. Show evidence, impact and affected counts. Do not depend on chat or demand a complete archive. |
| M2 | M1, D8, I3 | **Resume a small session.** Preview bulk scope, confirm, skip or keep separate. Record decisions and support stopping after any item. Apply only the confirmed changes. |
| M3 | M2, Q1, D4 | **Reuse corrections.** Retrieve accepted examples and explicit rules for later proposals. Compare repeated mistakes on a held-out synthetic set without weakening review or changing parity silently. |

**Stage exit:** start five suggestions, stop after two, resume without repeating decisions, and verify exactly which records changed. Run maintenance alongside capture and search and repeat their latency checks.

## Later work

Reversible page edits and mixed-stack splitting need editable boundaries; never discard a page
on AI judgement. Future mail, folder and API sources should reuse intake. Share ownership,
progress, cancellation, recovery and history, not a universal state machine. Lumo and local
models follow demonstrated need.

[baseline]: https://github.com/red-dot-camel/kenny/tree/b25b327
[vision]: vision.md
[decisions]: architecture/decisions/owner-decisions.md
[choices]: vision.md#10-product-choices-to-confirm-before-implementation
[budgets]: vision.md#8-speed-and-friction-budgets
[workflow]: engineering/working-agreements.md
