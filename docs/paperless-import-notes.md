# Paperless: import notes

For current import behaviour see [Development Paperless](design.md#development-paperless);
for the P1–P3 contracts go to [For the import](#for-the-import). The upload below is **history**,
not a setup procedure. Kenny stopped uploading on 2026-12-20 ([decision 24 reversed A1](architecture/decisions/owner-decisions.md)).
The [cutover](development-plan.md#4-maintenance-bring-the-paperless-archive-home) is separate.

This note keeps what the upload taught, so the import and any later export do not have to find it out again. The code is in Git history: the last version with the upload is the merge of pull request #18 (`97022a8`), with `src/Kenny.Core/Paperless/DocumentUploader.cs`, `src/Kenny.Core/Jobs/UploadStep.cs`, `tests/Kenny.Tests/Paperless/UploadTests.cs` and `tests/Kenny.Tests/Live/LivePaperlessTests.cs`.

The read side of `PaperlessClient` and the fake Paperless remain. Sign-in through Paperless
went the same day (decision 25); it checked the password with Basic authentication against
`GET /api/profile/` (wrong credentials answer 401 on 3.5.1) and the group with
`GET /api/users/?username__iexact=…` and `GET /api/groups/?name__iexact=…`, which needed
`view_user` and `view_group`, because a user's own profile lists no groups.

## The API as Kenny used it

- **Version.** Requests used `Accept: application/json; version=10`, as in OmNom. The development instance ran Paperless 3.5.1, API version 10.
- **Token.** `Authorization: Token …` with the token of the dedicated user `kenny` (decision 6), read from a file. The user's own credentials were only ever used for the sign-in check.
- **Host header.** Inside the Docker network Paperless is `http://webserver:8000`, and Kenny sends `Host: localhost`, which Paperless accepts even when `PAPERLESS_URL` limits host names (`Paperless:HostHeader`). Leave it empty for an HTTPS address such as `https://dev.paperless.home.arpa`.
- **Pages.** Lists come as pages (`count`, `next`, `results`); Kenny asks for `page_size=1000`.
- **Retries.** Reads and the `PATCH` were retried six times over about a minute on 5xx and timeouts. Requests that create something (labels, the upload, the note) were sent once, because a lost answer was resolved by the next check.

### Permissions of the user `kenny`

Neither superuser nor staff. Documents view, add and change; correspondents, document types,
tags and custom fields view and add; notes as in OmNom; its own consumption tasks; users and
groups view only for the old sign-in group check. No permissions on existing documents.
The [legacy setup](development.md#legacy-development-account) also created the marker field
and sign-in group. These permissions do not establish [complete read access](development.md#import-the-development-archive).

## The upload, step by step

Each step checked before it acted (an existing label, an existing note, a value already set) and recorded its result in the job before the next began, so a retry or a restart repeated nothing twice.

1. **Duplicate check.** The PDF's MD5 checksum (Paperless stores MD5), looked up with `GET /api/documents/?checksum__iexact=<md5>`. A hit linked the job to that document and went on to step 4. The filter is accepted; that it finds an existing document was never confirmed on the development instance.
2. **Labels.** Missing correspondents, document types and tags were created by name just before the upload (after `match_partners`), with `matching_algorithm: 0` and `owner: null`. Kenny never created custom fields: a missing field definition was a configuration error, shown in the review before anything was sent.
3. **Upload.** `POST /api/documents/post_document/` as multipart form with the file and title, `created` (`YYYY-MM-DD`), correspondent, document type and tags; on 3.5.1 it takes all of these. The answer is a task UUID, which Kenny stored at once, then polled `GET /api/tasks/?task_id=<uuid>` every 2 s.
   - **Version 10's task format** (observed): a page; the status in lower case (`success`, `failure`, `pending`); the new document in `result_data.document_id` and `related_document_ids`. `related_document` stays empty.
   - **The older format:** a list, the status in upper case, the document in `related_document`. Kenny read both, so a Paperless update did not leave a job waiting.
   - About 30 s from upload to a finished task on the development instance, including Paperless's own OCR.
4. **Finish** with one `PATCH /api/documents/<id>/`. A `PATCH` with `tags` or `custom_fields` replaces the whole list, so Kenny sent complete values:
   - title and `created`; correspondent and document type only when the draft had one, so an empty value kept what Paperless had assigned on its own;
   - the tags as the union of the document's tags and Kenny's, because Paperless's own matching may add tags on consumption;
   - the custom fields as the document's other fields plus Kenny's values and the marker;
   - `owner: null` while the document had an owner (decision 5: every Paperless user sees the document). The upload makes `kenny` the owner, so this needed no extra permission (observed);
   - `content` set to Mistral's text when the reviewer chose it as the full text (the former decision 13). The PDF kept Tesseract's text layer either way.

   Then `POST /api/documents/<id>/notes/` with `KI · <summary>`, unless a note with that prefix existed. The same `PATCH` finished a document Paperless already had (step 1 or a refused duplicate), so its values became the reviewed ones.
5. **Verify.** Read the document again and compare title, `created`, correspondent, document type, that Kenny's tags are present, the owner, every custom field Kenny wrote, the note and the content. On a match the job was done and its folder deleted (the former decision 10).

### Values in Paperless's formats

| Kind | Format Paperless takes | Example |
| --- | --- | --- |
| Monetary custom field (`monetary`) | Currency code and amount with a point, no space | `EUR123.45` |
| Date custom field (`date`) and `created` | ISO date | `2026-12-19` |
| String custom field (`string`) | Text, at most 128 characters | |
| Title, label names | At most 128 characters | |

In `context.json` a field of type `Geldbetrag` is monetary, `Datum` is a date and anything else a string; this mapping stays in Kenny's review (`ReviewDrafts.FieldType`).

### The marker and the note, for OmNom

- **Marker:** the custom field `Quelle` (text) with the value `Scan-App` (`Marker:Field` and `Marker:Value`), so that OmNom's `replan`/`start` did not count an uploaded document as new and analyse it again. OmNom would skip documents with that marker; that change in `omnom-intelligence` was never made.
- **Note:** the AI summary as a Paperless note with the prefix `KI · `, as OmNom writes its notes; the prefix is also how Kenny saw that the note already existed.

### Failures and what Kenny did

| Failure | Behaviour |
| --- | --- |
| Paperless unreachable, 5xx, timeout | Retried with backoff for about a minute, then failed with *Retry* |
| Task failed as a duplicate | Found the existing document (step 1) and finished it, telling the user it already existed. The wording of a refused duplicate in version 10 was never confirmed |
| Task failed for another reason (file rejected, consumer error) | Failed with Paperless's message; the job folder was kept, so the user could change pages and retry or discard |
| Task still pending after 10 minutes | Failed with *Paperless is still processing*; a retry asked the task again and never uploaded twice |
| 401/403 | Failed, with a message for the administrator: the token or the permissions of `kenny` |
| A difference after finishing | Failed with the field names that differed; the document stayed in Paperless and the retry repeated step 4 |
| Custom field or marker missing in Paperless | Failed before anything was created or uploaded, naming the field |

The job row kept only IDs, the step, the problem and field names; titles, values and summaries stayed in the job folder.

## For the import

- Read with `GET /api/documents/<id>/` (Kenny's `DocumentAsync`); `content` only when asked for with `fields=…,content`, since it is large. Notes come with the document.
- Correspondents, document types, tags and custom fields come as ID and name; map them by ID, not name, since names are not unique across kinds.
- Documents uploaded by Kenny before 2026-12-20 went only to the development instance and carry the marker `Quelle` = `Scan-App`. The former live test left one synthetic document, correspondent and tag there.
- The token of `kenny` has no permission on documents it did not upload; the import needs a token that can read the whole archive.

### Source read coverage (P1)

`PaperlessClient.CheckCoverageAsync` compares read-only REST with a complete, independent export of the same archive scope. The in-process fake supplies an exporter view directly from its synthetic stored state, separate from the permission-filtered REST handler. This proves the comparison, not compatibility with Paperless's real exporter. A paginated REST `count` is only a count of rows visible to the requesting identity, not proof of completeness.

The check reconciles paginated document IDs and the correspondent, type, tag, storage path and custom field catalogs. For each document it compares full text (including legitimately empty text), title, creation date, note text, owner ID, taxonomy assignments and custom field values. It checks tag parents and document-link targets against the inventory and streams `download/?original=true` to compare SHA-256 with the export's original, not the archived derivative. A read refusal, missing record or field, pagination discrepancy, mismatched value or unresolved covered reference stops the check without returning a verified count. Diagnostics use IDs, operation names and status codes, not values. Repeatability is tested with synthetic data only.

The development import now projects an unsplit directory export into this comparison. It has been tested with synthetic
export records and the fake API, not the real development exporter. Export and REST must cover the same stable scope;
the check is not an atomic snapshot or a production cutover. Permissions, versions, trashed documents and derivatives
remain outside the projection.

### Offline mapping and dry run (P2)

`PaperlessImportDryRun.Map` accepts the P1 export projection and a stable namespace for the source archive (for example `paperless:synthetic`). It produces an in-memory plan keyed by Kenny's `(namespace, source item ID, part)`, with the decimal Paperless document ID and part `1`. Vocabulary and assignments use Paperless kind and ID within that archive, not name or prospective Kenny ID. The plan maps title, date, original SHA-256 and supported metadata. Kenny's text field accepts `string`, `longtext` and `url`; `date`, `integer`, `float`, `boolean` and `monetary` map to native types. Null values do not create a value. Money uses the currency-prefixed decimal form above.

The report contains only counts, source IDs, field identifiers and diagnostic codes. It lists source rows and projected entries by kind, original references and distinct digests, tag assignments and mapped field values. These are projection counts, not counts of records ready to file. Exact duplicates are groups of distinct document IDs with the same original SHA-256 (case-insensitive); separate source keys are retained. Invalid or repeated source IDs are excluded, and links to missing or excluded IDs are flagged. Duplicate tag assignments count once; ambiguous repeated custom-field values are omitted. Names that collide within a target vocabulary kind are reported, not merged. Invalid dates, digests, value shapes and target names are also explicit. Ordering does not depend on export row or assignment order.

The report flags unsupported custom fields, document-wide OCR without page attribution, storage paths, tag parents and the need to assign a Kenny owner. Document links have no target field but are still checked against the source inventory. A resolved source link is not a persisted Kenny link. No page, media type, permission or owner is inferred. The plan itself contains private values; only the report may be shared.

The dry run does not contact REST, prove coverage, parse the real export, read original bytes, inspect an existing Kenny archive or write to either system. P1 remains the separate check for REST/export discrepancies. No job, UI, live run, filing, enrichment or cutover is part of P2.

### Resumable execution and reconciliation (P3)

[`PaperlessImporter`](../src/Kenny.Core/Paperless/PaperlessImporter.cs) combines the P2 plan with a
read-only original-byte source, not a Paperless HTTP client. The administrator's
[development import](design.md#development-paperless) runs the REST coverage check first.

PostgreSQL keeps one job per source namespace. Reopening requires the same Kenny owner, mode
and plan fingerprint. Ordering of tags, custom fields and notes does not change the fingerprint
or reconciliation; the recorded source metadata preserves source order. A continuous run uses
one validated plan; a new run, resume, retry or individual checkpoint validates the source again.

Each mapped `(namespace, Paperless document ID, part 1)` has a checkpoint with the expected
SHA-256, attempts, state, document ID and diagnostic code. No private values or original bytes
go into progress rows. Pause is durable; cancellation leaves pending work. A failed read or
reconciliation fails that checkpoint, not completed ones. Retry opens fresh streams. Restart
and replay do not duplicate documents or vocabulary.

Before [filing](design.md#retry-safe-archive-filing), the importer verifies the seekable stream's
complete digest against the export and rewinds it. The source supplies the media type. Retained
document-wide text and notes never become invented page citations. After commit, P3 checks
the source key, owner, metadata, native fields, tags and original reference before recording
`Filed`. A retry after a lost answer uses the same key.

The result reconciles every projected source document and original reference, distinct blobs, tag and field assignments, and P2's count of checked relationships. Correspondents, document types, custom fields, tags, document links, tag parents and storage paths are all checked against source inventories. Discrepancies, unresolved links and repeated or invalid source IDs stop filing; unsupported target shapes are retained as explicit issues. A resolved document link, tag parent or storage-path link is not falsely presented as a Kenny relationship. Vocabulary is created or reused by kind and exact name, never merged after a collision.

In opt-in AI-refresh mode, private OCR and reply files are reused after interruption and removed
after the checkpoint commits. If filing committed first, replay checks the retained source,
original, tags and fields without repeating paid requests.

A trashed document keeps its source key. [Garbage collection](design.md#trash-and-garbage-collection)
marks removed keys `PermanentlyDeleted`; replay never refiles them. The
[result](../src/Kenny.Core/Paperless/PaperlessImportResult.cs) counts them separately from filed
and pending items. Such a run no longer reconciles.
