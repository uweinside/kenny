# Kenny: plan for a friendlier UI

This plan separates the original redesign goals from the remaining proposals. The
[design](design.md#review-screen) describes current behaviour. The owner chooses the order
of further changes; proposals below are not approvals.

The redesign ([decision 21](architecture/decisions/owner-decisions.md)) gave Kenny his
[visual identity](design.md#look-and-feel). The largest gain was in review, because every
new scan and upload passes through it.

## Starting point

Checking a date or amount used to require scrolling between fields and pages. Held-back values
lacked context, background saves were hard to see, and validation did not point to the repair.
The original flow ended at acceptance, without an independent archive view.

## Steps

### 1. Review side by side (largest gain) — done

The [review screen](design.md#review-screen) keeps the document beside the fields on a PC,
with text and AI checks in tabs. Narrow screens put fields first.

### 2. Suggestions where they belong

- **Implemented for held-back evidence:** a held-back value appears under its field as a suggestion with its quotation and reason, and a *Use* action. The separate table is gone.
- **Proposed:** mark filled values found in the text and show the quotation on hover.
- **Proposed:** show the correspondent match (*existing*, *new*, *unclear*) in the field and offer existing names for unclear matches.

### 3. Feedback and validation

- **Implemented:** save progress, recovery from stale drafts, validation links and
  [keyboard review](design.md#review-queue). Invalid fields use `aria-invalid` and
  `aria-describedby`. The title counter appears in honey above 110 characters and brick above 128.
- **Proposed:** show results of *Retry* and *Analyse again* briefly without shifting the page.

### 4. Hands-free scanning

- **Implemented:** on the platen, <kbd>Space</kbd> or <kbd>N</kbd> for *Next page*, <kbd>R</kbd> for *Rescan*, and <kbd>D</kbd> for *Done*. The buttons show the shortcuts and have at least 44 px high touch targets.
- **Implemented:** the saved page count updates as each page arrives. The newest image is shown large, earlier images are in a scrolling thumbnail strip, and a capture with no image preview has a link to the original.
- **Implemented:** the saved capture has its own receipt, separate from processing, and offers *Scan next document*. Home offers the remembered scanner and preset with an action named for its source; all supported choices remain in *Scan options*.
- Later: a soft sound and a short highlight when a page arrives (sound can be turned off), so the user can turn the next page without looking.

### 5. Clear progress while waiting

- **Implemented:** the job stepper and current processing step.
- **Proposed:** a processing timeline (enhance, Tesseract, Mistral OCR, analyse) with ticks and elapsed times, and the job state in the browser tab title.

### 6. After *Accept*

- **Implemented:** [independent archive documents and correction history](design.md#archive-document-view-and-correction).
  Scanning the next document does not depend on finishing review.
- **Proposed:** a *Recently filed* section on Home. The old Paperless link is obsolete (decision 24).

### 7. Smaller polish

- **Implemented:** Home offers the only supported scanner/preset pair directly. Tag chips support
  autocomplete and <kbd>Enter</kbd> to add. Removing the last chip from an empty input with
  <kbd>Backspace</kbd> remains a proposal.
- Empty states with Kenny. **Implemented:** the empty inbox, Research without matches and page not found
  ([design.md](design.md#look-and-feel)). Open: no scanners configured, an empty history.
- Dark mode: the palette already has the tones for it. Only if the owner wants it.

## Owner decisions needed

1. Which remaining improvements to prioritise.
2. Step 6: what *Recently filed* shows (title and date are available since decision 10).
3. Step 4: is a sound on page arrival wanted?

## Redesign history

The redesign introduced clickable job rows with state badges, scanner status cards, a cost bar,
inline confirmations and reduced-motion support for the animated portrait. The owner removed
the prototype banner on 2026-12-19, not the [OCR retention gate](design.md#ocr).
