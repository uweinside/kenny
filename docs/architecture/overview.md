# Kenny architecture

Kenny captures household documents, keeps the reviewed archive and lets people search, question
and correct it. The archive is independent of scan jobs, AI availability and Paperless-ngx.
This describes the running application, not the [product vision](../vision.md).

```mermaid
flowchart LR
    B["Browser or installed PWA"] <-->|HTTPS / SignalR| W["Kenny.Web<br/>Blazor interactive server"]
    subgraph Kenny["One ASP.NET Core process"]
        W <--> K["Kenny.Core<br/>services and background work"]
    end
    K -->|eSCL| S["Scanner"]
    K -->|local OCR and PDF| O["OCRmyPDF, Tesseract, Poppler"]
    K -.->|OCR, chat, embeddings| M["Mistral"]
    K -.->|development import only| P["Paperless export + read-only API"]
    K <--> DB[("PostgreSQL<br/>pg_trgm + pgvector")]
    K <--> F[("Private job folders,<br/>archive blobs and context export")]
```

## Process boundaries

- [Kenny.Web](../../src/Kenny.Web/Program.cs) hosts .NET 10, cookie authentication, localized
  Blazor components, file endpoints, health checks and maintenance commands. Rendering on the server
  keeps provider credentials out of the browser. MSBuild runs the pinned standalone Tailwind CLI, not Node.
  The optional PWA shell uses the same origin, routes and cookie session. It supplies a public
  manifest, install action and branded offline fallback, but does not move archive state into the browser.
- [Kenny.Core](../../src/Kenny.Core/KennyServices.cs) owns the rules, persistence, HTTP clients and
  hosted workers. A closed tab drops a circuit, not the jobs. One scan runs per scanner; the runner
  releases the scanner before queued processing, with one heavy processing slot. Thumbnail and
  embedding workers yield to exclusive maintenance.

## From capture to archive

1. **Capture.** eSCL saves incoming pages. Each PDF upload starts an independent job and preserves
   the exact file. The page manifest connects source pages to previews, the archive PDF and text.
2. **Read.** Magick.NET enhances scans. For PDFs, reuse a usable embedded text layer or process
   the rendered pages. When OCR is needed, OCRmyPDF with Tesseract produces local text and a
   searchable PDF. [Mistral OCR](../design.md#ocr) is
   separately gated. Task chat and embeddings use `Microsoft.Extensions.AI`; all paid capabilities
   share a [daily ledger](../design.md#costs). A missing provider leaves manual review available.
3. **Review.** Local OmNom checks assess metadata proposals. A separate tag task evaluates eligible
   definitions. A person edits a revision-checked draft and accepts it. [Filing](../design.md#retry-safe-archive-filing)
   publishes immutable assets before committing the document, then marks the job `Done`.
   Retries use source namespace, item and part, not a content hash. Identical bytes need not mean one document.
4. **Migration.** The [development import](../design.md#development-paperless) verifies a separate
   export against Paperless reads and checkpoints filings through the same writer. Exact mapping
   is the default. Opt-in AI refresh is an import exception, not automatic acceptance of new scans.

## State and retrieval

PostgreSQL is the system of record for accounts, jobs, settings, costs, documents, page text,
history and saved workspaces. EF Core uses one `KennyDb` via Npgsql and one migration history.
Job changes lock their row from read to save. Private folders retain working files and drafts;
the [archive store](../design.md#archive-blob-storage) keeps SHA-256-addressed originals and derivatives
separately. One process writes an archive root. The database and files must be recovered together.

[Classic search](../design.md#classic-archive-search) uses German and English full text, `pg_trgm`
and structured filters. Background indexing adds `pgvector` similarity when available; missing
vectors do not block classic search. Retrieval applies [document access](../security/access-and-data.md#archive-access)
before ranking. *Ask Kenny* scopes evidence to the saved workspace, checks page citations and computes
arithmetic locally. Maintenance ranks suggestions and applies confirmed corrections through the same
revision checks as the document editor, without rewriting originals.

A [portable export](../portable-archive.md) is the third form of this state, next to the database and the files: explicit,
versioned records and the original files in one ZIP, independent of the schema. Export and restore run in the same process.

## Deployment

On the NAS, the DSM reverse proxy terminates HTTPS and forwards WebSockets to the loopback-bound
app. [Compose](../../deploy/docker-compose.yml) starts PostgreSQL on an internal network, runs a
one-shot migrator, then starts the non-root app against the matching schema. Doco-CD pulls the
owner-approved image digest. See [operations](../operations/nas.md), the [decision record](decisions/owner-decisions.md)
and the [detailed design](../design.md).
