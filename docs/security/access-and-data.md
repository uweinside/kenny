# Access and private data

Kenny is a household service behind the [NAS HTTPS proxy](../operations/nas.md#reverse-proxy-and-https).
Keep it on the home network, not the public internet.
Authentication protects the shared inbox. Filed documents have a separate, narrower access policy.

## Sign-in and sessions

- **Accounts.** [AccountService](../../src/Kenny.Core/Access/AccountService.cs) uses Kenny's PostgreSQL
  accounts, not Paperless (decision 25). Usernames are unique ignoring case and retain the entered spelling:
  1–64 letters, digits or `._-@`. Jobs retain the initiating and reviewing usernames as text, including
  jobs that predate Kenny accounts.
- **Passwords.** ASP.NET Core Identity's `PasswordHasher` stores a salted PBKDF2 hash and supports
  rehashing on sign-in, without adopting Identity's full schema or UI. Passwords must be 12–256
  characters, not the username. Do not log, return or render passwords or hashes.
- **Sign-in.** Wrong password, unknown user and disabled account yield the same refusal. An unknown
  user still incurs a dummy hash check. [Throttling](../../src/Kenny.Core/Access/SignInThrottle.cs)
  blocks further attempts after 5 failures per username or 20 per client address in a rolling 15 minutes.
  Success clears only that username's count. Restarting clears the in-memory counters.
- **Session.** `kenny.session` is an ASP.NET Core Data Protection cookie with sliding expiry
  (`SignIn:SessionDays`, default 30), HttpOnly, SameSite=Lax and Secure for HTTPS requests.
  It carries account ID, username, display name, language, role and security stamp. Protect the
  [persistent key ring](../operations/nas.md#aspnet-core-data-protection-keys); persistence does not encrypt it at rest.
- **Revalidation.** [Cookie validation](../../src/Kenny.Web/Access/KennyClaims.cs) checks the current
  enabled account and stamp on requests. Password changes, resets, role changes and disabling invalidate
  earlier cookies. This does not immediately disconnect an open Blazor circuit. Changing one's own password
  requires the current password and renews this device's cookie. Display name and language changes do not
  end sessions.
- **Routes.** [The host](../../src/Kenny.Web/Program.cs) requires authentication by default. Sign-in,
  error pages, static assets, the PWA manifest/worker/offline shell and `/healthz` and `/readyz` are public.
  Sign-in returns only to local paths.
  The sign-out POST accepts expired sessions but requires antiforgery validation, as do scan creation
  and PDF upload.

## Progressive web app storage

The optional service worker has a public, explicit allowlist of four static resources: the branded
offline page and three PWA icons. It has no broad cache, no app-shell cache and no cache rule for
authenticated responses. Document and job endpoints continue to require authorization and their
private `no-store` policies are unchanged. Signing out therefore cannot leave document HTML, images,
thumbnails, OCR, search answers or account metadata in the PWA cache. The worker forwards navigation
to the server; only a failed network navigation or 502/503/504 gateway response receives the public
offline page.

The service-worker response is `no-cache, no-store`, JavaScript with `nosniff`, and scoped to the
origin root. Its build-specific cache name changes on a new release, and activation removes only
obsolete Kenny PWA caches. Existing tabs are not reloaded, including during uploads or editing.

## Administration

Bootstrap the first administrator or recover a lost admin password from the trusted command line,
not an anonymous web route. `accounts add <username> [--admin] [--name "…"] [--language en|de]`,
`accounts set-password <username>` and `accounts list` run after the database startup check and exit.
Supply passwords twice through the hidden prompt or redirected input, never as arguments. See the
[workstation](../development.md#sign-in) and [container](../operations/nas.md#first-installation) commands.

*Settings → Accounts* checks the admin role on the page and in the service. Admins can create accounts,
reset passwords and change other users' roles or enabled state, not disable or demote themselves.
General, scanner, tag and archive-context settings are shared. **Export & import, Garbage collection and Development
are admin-only**, including the [irreversible reset](../design.md#development-document-reset).
The name *Development* does not restrict that reset to a development environment.

## Archive access

The inbox and job files require sign-in but are shared. For filed content,
[DocumentReader](../../src/Kenny.Core/Documents/DocumentReader.cs) checks the current enabled
account, security stamp and owner or household visibility. Documents default to private.
Being an administrator grants no read override in Kenny, with one deliberate exception:
an [export](#exports) contains the documents of every account. Missing, inaccessible and trashed documents
are indistinguishable to the reader. Apply this scope to assets, search, research selections
and evidence, and maintenance. Knowing an ID or SHA-256 is not authorization.

Private job folders contain source pages, working text, provider replies and review drafts.
Acceptance retains the job and stores reviewed metadata, text and evidence in PostgreSQL with
references to [immutable archive assets](../design.md#archive-blob-storage). Discarding a job
does not delete an uploaded original from the blob store. Only document owners can trash or
restore; [permanent collection](../design.md#trash-and-garbage-collection) is separate.
Copies may remain in other jobs, shared blobs, exports and backups.

## Exports

A [portable export](../portable-archive.md) holds every private document, its text and its history, **unencrypted**. Like the
[NAS backup](../operations/nas.md#backup-and-restore), it is therefore as sensitive as the whole archive. Only administrators
can create, download, upload or restore one; every step checks the current account, not only the session. The page says what
the file contains. Kenny keeps it in a private folder outside the web root, logs the account ID and export ID of each
download, and deletes the file after three days.

An export never contains password hashes, security stamps, keys or tokens. A restore creates missing accounts without a
usable password and never grants the administrator role, so an archive cannot give anyone access. Uploaded archives are
[untrusted input](../portable-archive.md#how-it-works). Matching checksums show that an archive is undamaged, not who made it:
restore only files you trust, because their documents, rules and settings take effect. An original that could run scripts,
such as a web page, is offered as a download and never opened inside Kenny.

## External requests

| Integration | Data and boundary |
| --- | --- |
| Scanner | eSCL over the configured HTTP or HTTPS connection. Kenny disables redirects and checks the returned job location. |
| Mistral OCR | The enhanced PDF when the configured [OCR policy](../design.md#ocr) permits it. Chat retention assurances do not establish OCR retention. |
| Task chat | Metadata and tagging use document text and relevant context, rules or examples. Tag trials can send sampled content. Ask Kenny sends the question, conversation and scoped page evidence. |
| Embeddings | [Background indexing](../design.md#hybrid-archive-retrieval) can send titles, summaries and page text without a user opening search. Hybrid retrieval can also send query text. Selecting local OCR does not disable these requests or chat. |
| Paperless | Optional read-only [development import](../design.md#development-paperless) against an independent export. No upload or authentication fallback. Exports can contain credentials as well as documents. |

## Secrets and diagnostics

Configure paths, not secret values. Keep keys, passwords, tokens, the real context and exports
outside Git and images. Use [private development files](../development.md#private-files) or
[production mounts](../operations/nas.md#storage-and-secrets). The database context and its
mode-600 export both contain private names and rules. Tests use synthetic data only.

Log job/account IDs, counts, durations, status codes, usage and estimated costs. Report unexpected
failures by exception type, not potentially sensitive messages. Never include usernames, document
content, OCR, prompts, quotations, reasoning, provider replies or credentials. AI task records
keep IDs, versions, models, target names and decisions, not the request or answer. EF sensitive-data
logging is off; SQL, exceptions and framework diagnostics can still expose private data. Treat
[production logs](../operations/nas.md#logs), development traces and dumps as private.
