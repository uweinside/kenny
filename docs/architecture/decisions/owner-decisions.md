# Kenny: owner decisions

These are the existing decisions from the [design](../../design.md) and the
[Paperless architecture review](../../history/paperless-architecture-review.md). Keep their identifiers:
code, tests and earlier handovers refer to them. The original table used **5** twice.
Amendments below distinguish superseded choices from current behaviour.

## Scan app and subsequent decisions

Initial decisions: 2026-12-19. Later dates indicate additions or amendments.

| # | Question | Decision |
| --- | --- | --- |
| 1 | Repository | Moved to GitHub `red-dot-camel/kenny` on 2026-12-20. Forgejo `git.home.arpa/uwe/kenny` stays as `local-backup`. |
| 2 | Review | A person reviews each new scan or upload before acceptance (before Paperless upload until 2026-12-20). See 24 and the import exception in 30. |
| 3 | Language | English and German web UI, selected per account (2026-12-21, formerly English only). Before sign-in follow the browser, falling back to English (2026-12-23). Archive metadata and the OmNom/Mistral contract stay German. |
| 4 | Devices | PC first; phones get a usable simpler layout. Since 2026-12-26, Kenny is also an installable, server-centric PWA. The PWA caches only its public offline shell and branding, not archive data (amends the 2026-12-19 no-PWA choice). |
| 5 | Access | Kenny accounts replaced sign-in with the user's Paperless credentials on 2026-12-20 (25). |
| 5 | Paperless document owner | **Void since 2026-12-20** (24). The former upload set no owner so all Paperless users could see it. This is not Kenny's archive access policy. |
| 6 | Paperless API user | Dedicated `kenny` user for the former integration. Its access is [insufficient for a complete import](../../paperless-import-notes.md#permissions-of-the-user-kenny). |
| 7 | AI passes | One metadata pass over the complete OCR text with `reasoning_effort: "high"`. Tags now have their own request (28). |
| 8 | OCR | Mistral OCR was the intended default, subject to 18. See the [actual defaults and gate](../../design.md#ocr). |
| 9 | Scanners | Generic eSCL; read capabilities at runtime. [HP checked](../../design.md#scanners-and-capabilities) on 2026-12-19; no replacement chosen then. |
| 10 | Scan storage | Since 2026-12-20 (24), keep the accepted job's PDF, OCR texts and reviewed values instead of deleting after upload. Retention never expires it. Since 2026-12-23, garbage collection can remove it with its last linked documents (29). |
| 11 | Presets | A4, 300 dpi, colour. Glass page by page, one-sided feeder and two-sided feeder (expanded 2026-12-20). |
| 12 | Reviewer | Record who accepted the job and when (`ReviewedBy`, `Reviewed`), replacing the uploader in the job log on 2026-12-20 (24). |
| 13 | Paperless full text | **Dropped 2026-12-20** (24). The former per-job choice between Mistral `content` and Paperless's Tesseract layer is in the [import notes](../../paperless-import-notes.md). Keep available texts with the job. |
| 14 | Sign-in group | **Void since 2026-12-20** (25). Paperless group membership no longer controls access. |
| 15 | Page by page | From the glass (platen). |
| 16 | Limits | Default estimated Mistral cost limit 2 USD per day. Only abandoned empty jobs expire after 14 days by default (I1, #19). |
| 17 | Hostname | `kenny.home.arpa`. |
| 18 | Prototype OCR | Compare both engines on test documents only while the owner checks Mistral OCR retention. The `Paperless:TestTargets` constraint went with the upload on 2026-12-20. |
| 19 | HP presets | Glass and one-sided feeder; two-sided scanning needs a duplex scanner (2026-12-20). |
| 20 | Development spending | Live Mistral requests allowed during development on test documents only, up to 5 USD per development day. Production retains 16. Raising the limit requires the owner. |
| 21 | Name and look | *Kenny*, after a friend's fluffy dog, with his portrait as logo. *Kenny – fetch that paper* on sign-in, not Home or main navigation. [Tailwind palette](../../design.md#look-and-feel) complements the portrait. |
| 22 | Settings | Signed-in users can edit general, scanner and archive-context settings. Database values override configuration; export context edits to `context.json` for OmNom. Secrets and OCR gates stay in files. Preset editing was planned; tags changed under 28. |
| 23 | Database · 2026-12-20 | A2 replaces both SQLite files without importing them. One `KennyDb`, one PostgreSQL schema and EF migration history, `snake_case` names. Use migrations, not schema recreation. See [startup and production migration](../../deployment.md#database-migrations). |
| 24 | No Paperless upload · 2026-12-20 | Reverses the interim upload in A1. No dual writes, Paperless catalog, full-text choice or marker settings. *Accept* records the reviewer and keeps the job. Keep Paperless reads for migration; the temporary sign-in dependency ended with 25. |
| 25 | Own accounts · 2026-12-20 | No Paperless fallback. Admins manage accounts; users change their own name and password. Bootstrap and lost-admin recovery use the container command, so nobody on the network can claim an empty Kenny. Brought forward from [handover item 7](../../history/archive-foundation-handover.md#roadmap-after-this-handover). |
| 26 | Shared AI · 2026-12-20 | Mistral first, reusable task chat through `Microsoft.Extensions.AI.IChatClient`, OCR separate. Record source, provider/model, prompt and check versions, safe decisions and cost. Share a concurrent budget; retain local OCR and manual review. |
| 27 | Deployment · 2026-12-22 | GitHub Actions, private GHCR release images, pull-based Doco-CD on the NAS. Migrate before starting the non-root app. Verified stable releases propose the exact digest via a repository-scoped GitHub App; no automatic merge, downgrade or NAS access. [Owner-controlled promotion](../../operations/releases.md#production-promotion-setup). |
| 28 | AI tags · 2026-12-22 | Kenny owns [tag definitions](../../design.md#tags) and decides tags in a [separate request](../../design.md#tagging-task) after metadata (#142). Propose tax tags; `Bezahlt` and `ToDo` stay manual. Since 2026-12-23 new or wiped archives start with English or German household tags. Import OmNom `tagregeln` on request, not on each context edit (changes 7 and 22). |
| 29 | Trash · 2026-12-23 | Only the owner can trash or restore a document. Only an administrator can [empty everyone's trash](../../design.md#trash-and-garbage-collection), with typed confirmation and an exclusive lock. Never refile a permanently removed source key. |
| 30 | Paperless AI refresh · 2026-12-24 | Exact migration by default. Opt-in refresh runs OCR and can file locally valid title, summary, date, correspondent and type automatically, an import-only exception to 2. Preserve original bytes, source metadata, tags and supported fields. No tag request; pause at the shared daily limit. |
| 31 | Portable export · 2026-12-25 | One documented, versioned ZIP with every account's data, readable without Kenny and importable by every later release ([format and rules](../../portable-archive.md), #214). Independent of the schema, so not a `pg_dump`. Administrators only, unencrypted, an explicit exception to "no admin read override". Restore only into an empty Kenny; never transfer credentials or grant the administrator role. |

## Archive decisions

2026-12-20. The [comparison and alternatives](../../history/paperless-architecture-review.md#5-where-kenny-can-do-better)
are historical context. Its proposals are not additional decisions.

| # | Question | Decision |
| --- | --- | --- |
| A1 | Transition | Develop Kenny beside Paperless, import once and retire Paperless after cutover. The original interim upload was reversed the same day by 24. |
| A2 | Database | PostgreSQL with `pgvector` as the only database; exercise it in tests. [Rationale and alternatives](../../history/paperless-architecture-review.md#52-one-database-for-records-full-text-and-vectors). |
| A3 | Users | Personal and household use first; keep permissions extensible to private documents and multiple users. |
| A4 | Providers | Mistral only initially. Leave room for Lumo and local models on the owner's desktop; build only what is needed. |
| A4a | Privacy levels | Only trusted providers for now. Routing by privacy level may come with local models. |
| A5 | Automatic filing | Require review for intake (2); general automatic filing is a future option, not the migration exception in 30. |
| A6 | Paperless compatibility | Import required; a compatible REST API is not a priority. |
| A7 | Repository | Develop the archive in this repository. |
