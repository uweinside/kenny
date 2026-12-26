# Export and import

*Settings → Export & import* saves a complete Kenny in one ZIP file and restores it into a new, empty one.
Use it to move to another installation or to keep a copy for years. The file needs no database, no matching
Kenny version and no particular server, and people can read it without Kenny.

It is not the [NAS backup](operations/nas.md#backup-and-restore). That one is a copy of one installation, with its
keys and passwords, for the same version. Keep both.

- [Moving to another Kenny](#moving-to-another-kenny)
- [What is included](#what-is-included)
- [The archive format](#the-archive-format)
- [Compatibility](#compatibility)
- [How it works](#how-it-works) and [what happens when something fails](#when-something-fails)

## Moving to another Kenny

**Export.** As an administrator open *Settings → Export & import* and choose *Export everything*. Kenny keeps working
meanwhile, and you can leave the page. When the export is ready, choose *Download*. Kenny deletes its copy after three
days or when the next export is ready.

> The file contains the **private documents of every account** and is **not encrypted**. Whoever has it can read
> everything. Store it on an encrypted disk or in an encrypted container, and delete copies you no longer need.

**Restore.**

1. [Install a new Kenny](operations/nas.md#first-installation) and create an administrator. Use **your username from the
   old Kenny**: people are matched by username, and that makes your documents yours again.
2. Sign in, open *Settings → Export & import* and choose the file. Keep the page open until the upload is complete.
   After a lost connection, choose the same file again; the upload continues where it stopped.
3. Kenny checks the whole file and shows what it contains and what to expect. Nothing has changed yet.
4. Confirm and choose *Restore*. You can leave the page, but do not scan or upload anything until it is done.
5. Under *Settings → Accounts*, set a password for everyone else, and give the administrator role again where needed.

A restore needs an **empty** Kenny: no documents, scans, uploads (also discarded ones), correspondents, correction rules
or changed tags. Accounts, settings and the tags every new Kenny starts with do not count. Kenny never merges an archive
into existing data and never replaces documents. To reuse an installation whose data you no longer need, use the
[reset](design.md#development-document-reset); it leaves a finished export and an upload in place.

**Space.** An export needs about the size of all documents, in Kenny's data folder. A restore needs that twice: once for
the upload, which Kenny deletes when the restore is complete, and once for the restored files, plus room in the database.
Kenny checks this first and always leaves 1 GiB free.

## What is included

| Data | In the archive |
| --- | --- |
| Originals | Byte for byte, under their SHA-256 |
| Searchable PDFs, page previews | Yes: making them again would need OCR |
| Documents | ID, owner, visibility, title, summary, date, correspondent, type, tags, custom fields, source key, filing and review times, trash, revision |
| Recognized text | Every page and engine |
| History | Corrections with the values before and after, evidence of the review, sources of permanently deleted documents |
| Tags, fields, types, correspondents | With tag rules, subjects and their order |
| Scans and uploads | Every job with its pages, recognized text, AI reply and unfinished review |
| Paperless import | Plan, state of each item and issues, so nothing is imported twice |
| Rules and saved views | Correction rules, research filters and selections, maintenance sessions |
| AI history and costs | What ran, on which model, at what cost; never prompts or replies |
| Search vectors | With model and size. Without them Kenny would send every text to Mistral again and pay for it |
| Settings | Values changed in Settings, scanners, archive context |
| Accounts | Username, name, language, last scanner, whether disabled, whether administrator |

| Not included | Why |
| --- | --- |
| Password hashes, security stamps, sign-in keys | Credentials of one installation |
| The administrator role | It is recorded, but a restore never grants it: an archive must not decide who controls a Kenny |
| API keys, tokens, database password | Never in the database, and secrets of one installation |
| Configuration files, environment, folder paths | They describe one server. Values never changed in Settings come from there |
| Search indexes, thumbnails | Rebuilt locally |
| Scanner capabilities | Found again when the scanner is checked |
| Spending floor after a reset, pending file removals, work folders of a running Paperless import, logs | State of one installation |

Scans and uploads that were running during the export come back stopped, with their pages. Continue them in the inbox.
A running Paperless import comes back paused.

## The archive format

A standard ZIP file (ZIP64 when needed) named `kenny-export-<UTC time>.zip`. Documents and images are stored, text is
deflated. This section describes **format version 1**. The number belongs to the format alone, not to a Kenny
release, a database migration or a PostgreSQL version.

```text
manifest.json                      what this archive is and contains
checksums.sha256                   SHA-256 of every other file, for sha256sum --check
README.txt                         a short explanation for people
data/*.ndjson                      the records
files/originals/<sha256>.<ext>     original documents and uploads
files/derivatives/<sha256>.<ext>   searchable PDFs and page previews
files/jobs/<job id>/…              files of a scan or upload
```

### Reading it without Kenny

```bash
unzip kenny-export-….zip -d export && cd export
sha256sum --check --quiet checksums.sha256          # prints nothing when everything is intact

# Date, title and file of every document
jq -r '[.documentDate, .title, (.assets[] | select(.kind == "Original") | .file)] | @tsv' data/documents.ndjson

# The recognized text of one document
jq -r 'select(.documentId == "<id>") | .text' data/page-texts.ndjson
```

### Conventions

- Data files are UTF-8 without a byte order mark, one JSON object per line (NDJSON), at most 64 MiB each. Names are camelCase.
- A member that does not apply is left out; there is no `null`. A repeated member is an error.
- Times are ISO 8601 with offset, in UTC. Dates are `YYYY-MM-DD`. Decimals are exact; do not read them as binary floating point.
- Enumerations are English names in PascalCase.
- Numeric IDs (accounts, vocabulary, AI tasks) are valid within one archive. UUIDs and the 32-digit job IDs are global.
- Files are named only in `assets[].file` and `originalFile`, as paths inside the archive.

### `manifest.json`

| Member | Meaning |
| --- | --- |
| `format`, `formatVersion` | `kenny-portable-archive`, `1`. These two keep their place and meaning in every version |
| `exportId`, `createdAt`, `source` | This export, when it was made, and the Kenny release that made it |
| `compatibility.minimumReaderVersion` | The oldest format version whose readers can restore the archive |
| `compatibility.requiredCapabilities` | Features a reader must know. Empty in version 1 |
| `encrypted` | Always `false` in version 1 |
| `data[]` | Path, number of records, size and SHA-256 of each data file |
| `originals`, `derivatives`, `jobFiles` | Number and size of the files |
| `embeddingModels[]` | Models and vector sizes in `embeddings.ndjson` |
| `checksums` | Number of listed files and the SHA-256 of `checksums.sha256` |
| `excluded[]` | What is left out, in words |

The manifest covers the checksum list and the list covers every file, so the manifest's own SHA-256 identifies the whole
content. The checksums find damage. **They do not prove who made an archive**: anyone can write a consistent one.

### Data files

[Records.cs](../src/Kenny.Core/Transfer/V1/Records.cs) defines every member. All files are present, even when empty.

| File in `data/` | Records | References |
| --- | --- | --- |
| `accounts` | People | |
| `settings` | One settings section each: `general`, `scanners` or `archiveContext`. `contextTagsAdded` says that the tags of the context are in `tags`, so a missing one was removed on purpose | |
| `correspondents`, `document-types` | `id`, `name` | |
| `fields` | Custom fields with `kind`: `Text`, `Date`, `WholeNumber`, `Number`, `Boolean`, `Money` | |
| `tags` | Tags with rule, reach, mode and ordered subjects | |
| `jobs` | Scans and uploads. Files are in `files/jobs/<id>/` | `originalFile`, `documentId` |
| `documents` | Documents with `fields`, `pages`, `assets`, `reviewEvidence` and `corrections` inside | `ownerId`, `correspondentId`, `typeId`, `tagIds`, `jobIds`, `assets[].file` |
| `page-texts` | Text of one page by one engine: `Tesseract`, `Mistral` or `Embedded` | `documentId`, `pageId` |
| `deleted-sources` | Source keys that must not be filed again | |
| `correction-rules` | Rules made from corrections | `ownerId` |
| `paperless-imports`, `-import-items`, `-import-issues` | Paperless migration | `ownerId`, `importId`, `documentId` |
| `ai-tasks`, `costs` | AI history and cost ledger | `taskId`, `jobId`, `documentId` |
| `research-workspaces`, `maintenance-sessions` | Saved views and sessions. `state`, `evidence` and `draft` are in Kenny's own shape | `accountId`, `ownerId`, `documentId` |
| `embeddings` | Vectors: Base64 of 32-bit little-endian floats. Those of one document stand together | `documentId`, `pageId` |

An asset's `kind` is `Original`, `ArchivePdf` or `Preview`; `pages` maps document pages to pages in that file. A page's
`number` is its place in the document, `sourceNumber` its place in the original. `documentId` in jobs, AI tasks and
costs can name a document that was permanently deleted since.

## Compatibility

**Every later Kenny must import archives of version 1.** Updating Kenny or its database never makes an existing export
useless, and nobody has to export again to stay compatible.

| Situation | What Kenny does |
| --- | --- |
| Older archive, supported version | Restores it |
| Unknown optional member, file or data file | Restores the rest and names the unknown part before the confirmation |
| Unknown required capability, newer format version | Refuses it before any change and says that Kenny needs an update |
| Vectors of another size, or missing ones | Leaves them out and says for how many documents Kenny will compute new ones |
| Settings that are not valid here | Keeps the current ones and says so |

### Changing the format

The records in `Transfer/V1` are a published contract, separate from the database entities.
[RecordMapping](../src/Kenny.Core/Transfer/V1/RecordMapping.cs) is the only place that knows both, so a schema change
means a change there, not in the archive.

- **New data:** add an *optional* member or a new data file, and add the line to `kenny-archive-v1.members.txt`. The
  version stays 1. If restoring without it would be wrong, not just incomplete, also name a required capability.
- **Never** rename, remove or reinterpret a published member or enum value.
- **A change that old readers would misunderstand** needs version 2: new records in `Transfer/V2`, a mapping from the
  version 1 records to them, and a second case in `ArchiveReader.ReadManifestAsync`. Everything after the reader knows only
  the newest shape. Keep the version 1 fixture and add one for version 2.

[ArchiveCompatibilityTests](../tests/Kenny.Tests/Transfer/ArchiveCompatibilityTests.cs) import an immutable archive made by
Kenny 0.4.0 and compare the members with the published list. **Never regenerate a fixture to make a test pass.**
[ArchiveRoundTripTests](../tests/Kenny.Tests/Transfer/ArchiveRoundTripTests.cs) compare every column of every table after a
round trip and fail when a column is neither exported nor listed as excluded.

## How it works

One operation runs at a time, on the server, for administrators only. [TransferService](../src/Kenny.Core/Transfer/TransferService.cs)
has no dependency on the page, so a command or a schedule can use it later.

**Export.** All rows come from one repeatable-read database snapshot. The files they name never change, and the export holds
the [operation gate](design.md#trash-and-garbage-collection), so garbage collection and reset report *Busy* until it is done.
Everything else goes on; what is added meanwhile belongs to the next export. Only open scans and uploads have files that
change. Kenny copies those aside in the first moments and takes a new snapshot if one of them changed. Every file is
hashed while it is written. A missing or damaged file, also a page or PDF of an open scan or upload, stops the export and
names the document or job: Kenny never writes an archive with a gap. The finished file is read back and checked in full
before it can be downloaded.

**Upload.** The browser sends pieces of 16 MiB, so no request is large or long. The proxy must accept bodies of that size.
A download supports range requests, so browsers can resume it.

**Check.** Kenny treats an archive as untrusted. It checks entry names, types and declared sizes before reading any
content, then every checksum, then every record: values, lengths, uniqueness and references. No name from an archive ever
becomes a path: files are stored under their computed SHA-256, or under a job ID and file name that match a strict
pattern. Links, repeated names, absolute paths and `..` are refused.

**Restore.** The check and the restore read records through the same code, and the restore accepts only the archive that
was checked.

1. Record each file and job folder as a [pending removal](design.md#trash-and-garbage-collection), then write it. Nothing
   refers to these files yet, so nobody sees them.
2. Insert all rows in one transaction. Rebuild the vector index once at its end. People can sign in and look around
   meanwhile; only the tag settings wait.
3. For the last seconds, exclude all other work: compare the row counts with the archive, restore settings and saved views,
   forget the pending removals and commit. The whole collection appears at once.

A restore starts no OCR, no AI request and no Paperless access. While it builds the vector index, search finds words only,
not meaning.

### When something fails

| Interruption | Result |
| --- | --- |
| Export cancelled, failed, disk full, Kenny stopped | No archive. The previous export stays. Partial files go at once or at the next start |
| Upload interrupted | What arrived stays for three days; choose the same file again |
| Archive damaged, unsafe or unsupported | Refused before any change |
| Restore cancelled or failed, disk full, database lost | The transaction is rolled back and the recorded files are removed. The upload stays, so *Restore* can be repeated |
| Kenny or the server stopped during a restore | The next start finds the unfinished restore, starts normally and removes the files in the background |
| Something was scanned or uploaded during a restore | It is kept and the restore gives way |
| Connection lost during the commit | PostgreSQL's own record decides whether the restore is complete |

So a Kenny is always either as empty as before or completely restored. Files that cannot be removed stay recorded; the
next restore or garbage collection removes them. Files that were there before the restore are never removed. If the data
folder already has files of a scan or upload in the archive, for example because only the database was replaced, Kenny
refuses the restore.

### Limits

`Transfer:MaxArchiveGb` and `Transfer:MaxFiles` limit what an uploaded archive may contain ([configuration](design.md#configuration)).
Memory grows with the number of documents and files, not with their size, so `MaxFiles` also protects the memory: an
archive may have ten times as many IDs and names to check as files.

Measured once, on 25 December 2026, with synthetic data on a development VM (4 cores, SSD): 10,000 documents, 26,000 pages,
50,000 files with 9.5 GB and 36,000 vectors. Kenny was limited to 2 GiB of memory and PostgreSQL to 1 GiB, as in production.

| Step | Time |
| --- | --- |
| Export to a 9.7 GB archive, with reading it back | 2 min 26 s |
| Check | 41 s |
| Restore | 4 min 38 s |

All rows and files were identical afterwards. No step needed more than 110 MB on top of what the process used before. The
list of files takes about 0.8 KB for each file: 0.8 GB for the default `MaxFiles`. The NAS has slower disks and processors;
nothing has been measured there.

Not supported: merging, partial or incremental exports, schedules, cloud storage and encryption.
