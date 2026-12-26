# Kenny: product vision

> **Kenny takes the work out of managing documents.**
>
> Capture documents with minimal effort, find information instantly, and improve
> your archive whenever you have time. Kenny does as much of the work as
> possible, while keeping you in control.

Kenny is an AI-first document management application organised around the work
people actually want to do. The archive is the infrastructure, not the user
experience.

This is the direction agreed on 2026-12-20, not a list of shipped features.
See the [current status](../README.md), [design](design.md), [owner decisions](architecture/decisions/owner-decisions.md),
[development roadmap](development-plan.md) and [historical architecture comparison](history/paperless-architecture-review.md).

## 1. Design principles

**Never ask the user to do something Kenny could reasonably do itself.**

| Principle | Consequence |
| --- | --- |
| Workflow first | Design around intentions, not database entities. |
| AI first | Make AI useful in every workflow, not a separate destination. |
| Human in control | Kenny proposes, explains and assists. The user decides. |
| Interruptible by design | Start on one device and finish on another, minutes or days later. |
| Asynchronous by default | Never make someone wait for work Kenny can do in the background. |
| Progressive disclosure | Show what matters now. Keep the details within reach. |
| Exceptions deserve attention | Spend human time on uncertainty rather than routine operations. |
| Local ownership | Documents, metadata, history and decisions belong to the user, independently of AI providers. |

**Let Kenny be a dog, in small doses.** A little of his eagerness to fetch
papers makes the app feel warmer and more playful. Save it for moments like
an empty inbox: *All caught up. Time for a walk!* Keep buttons, errors and
confirmations plain and direct. Nobody should have to decode a dog joke to
know what happened or what to do next.

## 2. Three workflows, one application

| Workspace | Why I opened Kenny | Optimise for |
| --- | --- | --- |
| **Ingest** | Get these documents into Kenny. | Throughput |
| **Research** | Find something or answer a question. | Time to answer |
| **Maintenance** | Improve my archive. | Impact per minute |

```text
Kenny       Home       Inbox       Research       History       Account
------------------------------------------------------------------

                       Current workspace

------------------------------------------------------------------
Inbox       2 processing    5 ready for review    1 needs attention
```

The primary navigation is Home, Inbox, Research and History. The account menu
holds settings, usage and costs, maintenance and sign-out. The three workflows
remain useful ways to organise the product, not navigation labels.
Correspondents, tags, custom fields, scanners and models appear where they help
accomplish a task.

## 3. Ingest: capture now, deal with it later

The flagship experience is the scanner you can walk away from. Scan twenty
documents with a phone beside the scanner, put the phone away, then sit down
at the PC to find the documents prepared for review.

| Capture: user | Understand: Kenny | Review: user |
| --- | --- | --- |
| Scan or upload | Enhance, recognise, split, classify, extract and check | Verify, correct and accept |

These activities are independent in time. Completing one capture must not
depend on reviewing the previous one.

### At the scanner

```text
Office scanner ready                Document feeder / Duplex

                    [ Scan next document ]

Previous scan: 4 pages captured. Analysing in background...
This session: 7 documents, 23 pages               [ Upload PDF ]
```

Load the feeder, tap **Scan**, remove the paper, load the next document and
tap **Scan next document**. Repeat, then walk away. No metadata, OCR waits,
AI results or confirmation dialogs between documents. Remember the scanner,
preset and preferences. Confirm that pages are safely captured separately
from reporting whether analysis succeeded.

- Stay in capture mode until the user finishes. Offer automatic start on
  paper insertion where the scanner supports it.
- Show thumbnails and page counts as pages arrive. Use optional, distinct
  sounds for successful capture and problems. Keep the screen awake where possible.
- Make rescan, append, rotate, reorder, remove and restore quick. Support
  keyboard operation at a desk and large touch targets at the scanner.
- **One document:** everything in the feeder belongs together.
- **Mixed stack:** propose boundaries from text, layout, page numbers, blank
  pages, barcodes and AI. Show a strip of pages with editable dividers.
  Select a gap to split or join; drag to reorder. Never irreversibly discard
  a page on AI judgement alone.

### PDF upload

Drag and drop, select multiple PDFs, paste or share from a phone where
supported. Preserve original bytes, use existing text layers where suitable,
avoid unnecessary rasterisation and flag exact duplicates early. A digital
PDF should not have to pretend to be a scan.

```mermaid
flowchart LR
    S[Scanner] --> J[Ingest job]
    U[PDF upload] --> J
    F[Future sources: mail, folder, API] --> J
    J --> P[Prepare document] --> A[Analyse and check] --> R[Review inbox] --> D[Archive]
```

### Understanding the document

Combine image enhancement, OCR, structured extraction and deterministic
checks with knowledge of the archive. Identify what the document is, who
sent it, who it concerns, which fields matter and which existing records
match. Look for duplicates, superseded versions and related contracts or
transactions.

Accepted examples, corrections and explicit rules should improve future
proposals. Retrieve relevant examples rather than assuming a model needs
retraining. A repeated mistake should become easier to avoid.

### Back at the PC

The inbox separates work ready for review from processing and failures.
Distinguish straightforward proposals, uncertain values and possible
duplicates. Let the user start reviewing without opening each job separately.

```text
Previous                         3 of 12                       Next
-------------------------------------------------------------------
                                  |  Title                Checked
                                  |  Correspondent        Checked
        Document preview          |  Document type        Checked
                                  |  Document date        Check this
                                  |  Amount               Checked
-------------------------------------------------------------------
More              Skip            Save for later    [ Accept & next ]
```

- Keep evidence beside the fields. Select a value to see its source passage
  on the relevant page. Show held-back suggestions inline.
- Distinguish supported, uncertain and missing values. Explain what blocks
  acceptance and take the user directly to the problem.
- Autosave with visible feedback. Skipping or leaving must not lose edits.
- Preload the next document. Support keyboard review and undoing the last acceptance.

For a correct proposal the ideal is a quick visual check and **one keystroke**.
Every new scan or upload requires human acceptance (decision A5).
AI-first does not mean automatic filing.

## 4. Research: find information, not just documents

People want to locate an invoice, discover everything about a renovation,
check a cancellation period, compare premiums, reconstruct a dispute or
collect documents for a tax return. Give them one workspace with two
complementary ways to work.

```text
Research
[ Search documents or ask Kenny...                                ]
[ Search ]   [ Ask Kenny ]                            [ + Filters ]

Recent research                                  Saved searches
Recently opened
```

### Classic search

Make search fast and useful without AI. Combine full text, fuzzy and partial
matches with correspondent, type, tag, date and custom field filters,
including numerical ranges. Support sorting, grouping, saved searches,
instant previews, highlighted passages, multi-selection and export.

### Ask Kenny

For example, ask "How much did I spend on heating over the last three years?"
Show the answer, breakdown by year, calculation, links to documents and
pages, and any missing or ambiguous evidence. Follow up with "Exclude
maintenance costs", "Compare with the previous three years" or "Export
those invoices" without starting over.

Every factual answer should be traceable to evidence. Use structured queries
and deterministic arithmetic for totals. Say when the evidence is insufficient.

### Move freely between search and conversation

Filter conventionally, select documents and **Ask Kenny about these documents**.
Keep the scope visible. Refine the selection and return to search without
losing context. Conversely, turn a request into inspectable filters wherever
possible:

```text
Find all electricity invoices from last year.

[ Type: Invoice x ] [ Topic: Electricity x ] [ Year: 2025 x ]
12 matching documents
[ View documents ]    [ Ask a follow-up ]    [ Save search ]
```

A research job can keep the question, filters, selected documents, conversation,
citations, notes, intermediate results and exports together. A temporary
collection should not require permanent tags. Quick searches need no setup;
pin or name work worth returning to and resume it on another device.

## 5. Maintenance: improve the archive when there is time

An imperfect archive must still be useful. Offer improvements, not a backlog
that demands attention. No alarming counter for thousands of historical
documents with incomplete metadata.

```text
Have a few minutes?
[ Review 5 suggestions ]     [ Continue previous session ]

Possible duplicates          Unclear correspondents
Missing dates                Inconsistent document types
Poor OCR                     Missing relevant fields

Import from Paperless-ngx    Manage correspondents, types, tags and fields
```

### Suggest solutions, not just problems

For example: "These three names may refer to the same company. Merging
would affect 47 documents." Offer **Review examples**, **Merge** and
**Keep separate**. For missing dates, show proposed values and supporting
passages, not just a list of empty fields.

Let the user choose five minutes, five documents, a particular problem or
the previous session. Present one actionable decision at a time, save progress
and allow stopping at any point. Preview the scope of bulk changes.

Prioritise likely errors, usefulness, evidence quality, search relevance,
number of affected documents and effort. One well-supported correspondent
merge may be worth more than hundreds of title corrections.

### Paperless-ngx migration

Make the one-time import a resumable maintenance job, not a hidden script.

```text
Connect -> Inventory -> Map -> Dry run -> Import -> Verify -> Report
                                                               |
                                                    Optional enrichment
```

Read Paperless without modifying it. Preserve originals, metadata and
relationships. Report unsupported fields and unresolved mappings. Detect
duplicates, resume safely and make repeated runs safe. Reconcile counts and
verify file integrity before considering cutover.

**Migration and improvement are separate by default.** Make the existing
archive searchable without requiring paid re-analysis. Decision 30 later
added an explicit [AI-refresh option](design.md#development-paperless)
for import, not for ordinary intake.

## 6. Jobs: the common foundation

A **job** is what the user wants to accomplish. A **task** is one operation
Kenny runs, retries or cancels. A **document** is a long-lived archive item,
independent of the work that created it.

```text
Scanning session
  Ingest job 101    Captured, enhanced, recognised, analysed; awaiting review
  Ingest job 102    Captured; enhancing
  Ingest job 103    Capturing pages

Maintenance job 204
  Document 71       Correction proposed
  Document 93       Correction accepted
  Document 124      Skipped
```

One job can produce several documents. A document can participate in many
later jobs. A user can leave and resume work without keeping a tab open.

Share persistence, progress, ownership, cancellation, recovery and history.
Use a common vocabulary: **Queued**, **Running**, **Needs attention**,
**Paused**, **Completed**, **Failed**, **Cancelled**. Do not force a scan,
a conversation and a migration through one technical state machine.

The Inbox groups **All**, **Ready for review**, **Processing** and **Needs
attention**; History holds accepted work. A contextual **Review next** action
opens the next ready document. Show decisions, not a log of internal tasks.
The application follows the user across devices.

### The trust boundary

The user may no longer have the paper after capture. A review queue is
not temporary storage. Captured documents awaiting review must not silently
disappear. Decision 16 now protects [captured work](design.md#job-lifecycle)
from expiry. Decision 29 introduced [recoverable trash](design.md#trash-and-garbage-collection)
and separate permanent deletion.

## 7. AI as a shared capability

Design around capabilities, not provider names. Start with Mistral. Add
Lumo and local models later, without requiring every provider to do everything.

| Capability | Ingest | Research | Maintenance |
| --- | --- | --- | --- |
| OCR | Yes | | Yes |
| Structured extraction | Yes | Yes | Yes |
| Classification | Yes | | Yes |
| Embeddings and similarity | Yes | Yes | Yes |
| Conversational reasoning | | Yes | Yes |
| Document comparison | Yes | Yes | Yes |

Use shared chat and embedding interfaces where appropriate and specialised
interfaces where needed, notably for OCR. Keep routing, cost limits and
provider details out of the normal user interaction.

**Invisible when possible, accountable when needed.** Show the proposal,
evidence, explanation and action. Keep document, page, provider, model,
prompt version, checks, cost and reviewer decision available for inspection.
Use this history to measure improvement.

**AI-first, not AI-dependent.** If a provider is unavailable, connectivity
fails or the budget is exhausted, keep capture, upload, local OCR, manual
review and classic search usable. Explain deferred work and allow resumption.

## 8. Speed and friction budgets

These are proposed targets, not measurements of today's application.

| Interaction | Target |
| --- | --- |
| Start scanning with remembered settings | 1 action |
| Start the next document | 1 action |
| Wait for AI before scanning again | 0 seconds |
| Accept a correct proposal | 1 keystroke |
| Open the next preloaded review | Under 250 ms |
| Typical indexed search, server-side | Under 200 ms |
| Resume an existing job | 1 action |
| Explicit saves during normal work | 0 |
| Mandatory metadata fields during capture | 0 |
| Lost work after closing a browser | 0 |

Measure clicks, context switches, decisions, waiting, distance between
evidence and action, memory burden and recovery effort. Interactive work
must take priority over background maintenance on the NAS. An import or
embedding run should not make scanning or searching unpleasant.

## 9. Build on what works

Keep the .NET and Blazor application, PostgreSQL with pgvector, server-side
jobs, accounts, scanner integration, OCR, OmNom checks, editable side-by-side
review and visual identity. Evolve open jobs into workflow inboxes. Move
from retained accepted jobs to independent archive documents with immutable
originals. Keep Paperless as a one-time migration source.

The [development roadmap](development-plan.md) tracks these experiences.
The [UI plan](ui-plan.md) describes detailed screen improvements.

## 10. Product choices to confirm before implementation

These were the original recommendations, not approvals. Some are now implemented;
see the [decision record](architecture/decisions/owner-decisions.md) and
[current behaviour](design.md) before treating a choice as open.

| Choice | Recommendation |
| --- | --- |
| Landing page | Task-oriented Home for scanning and uploading, with contextual unfinished work. |
| Scanning session | Group independent ingest jobs. |
| Capture retention | Never expire captured documents awaiting review. |
| Search before acceptance | Offer a clearly separate inbox scope once text is available. |
| Quick searches | Preserve context implicitly without creating visible clutter. |
| Imported documents | Treat as a trusted, verified migration without individual re-review, distinct from new ingestion. |
| Changes to existing metadata | Start with evidence-backed proposals and explicit acceptance. |
| Metadata completeness | Prefer useful retrieval over perfection. |
| Chat | Complement purpose-built controls wherever conversation saves effort. |
| Maintenance | Offer high-impact improvements in small, optional sessions. |

## 11. What makes Kenny special

- **The scanner you can walk away from.** Capture a pile of mail without waiting.
- **The archive you can talk to.** Retrieve, compare, calculate, explain and show the evidence.
- **The archive that improves over time.** Make corrections useful again without forcing a wholesale cleanup.

The test for every feature:

> **Does this reduce the amount of time or attention the user needs to spend
> managing documents?**
