# #83 — Find and redact beyond the page text: options and cost

Issue #83 asks either to extend the pattern search used by **Find and redact** to comments, form field values and
link addresses (and attachments), or at least to say in the confirmation what is not searched — and to write the
options and their cost before implementing.

## Where it stands (main, 2026-12-18)

- `MainViewModel.RedactPatternsAsync` (`MainViewModel.Review.cs`) searches each pattern with
  `ITextExtractor.SearchPatternAsync` — the text the pages *show*, as PdfPig reads it — then burns the hits in with
  `IPdfRedactionService.RedactAsync` (affected pages become images).
- The **minimum** is already shipped (36ff18c): `Redact.Confirm` (en and it) says that only the visible page text was
  searched and lists what was not — comments, form field values, link addresses, attached files, and text the file
  declares differently from what it shows.
- Related tools that exist: **Sanitize** (`IPdfSanitizer`, `HiddenInfoCategory`: Metadata, Comments, FormFields, Links,
  attachments …) removes whole categories; the comment, form and navigation services read each of those places.

## Options

| | What | Changes the file? | Cost | Main risks |
|---|---|---|---|---|
| A | Keep today's warning only | no | 0 (done) | The user has to check those places by hand. |
| B | **Search and report**: also run the patterns over comment text (`/Contents`, `/RC`, `/T`, replies), form field values (`/V`, also choice options), link URIs and launch targets, attachment names and descriptions; the confirmation says "also found in 2 comments, 1 field value, 1 link — not redacted", with a button to open the Comments/Fields panels or Sanitize | no | ~1.5 days: one Core reader (`FindPatternOutsidePageTextAsync`, PDFsharp, read-only, cancellable, with the budgets the sanitizer already uses for huge files), a result type, two strings, ~15 tests | Low. Only false negatives inside compressed attachments (not opened). |
| C | **Search and remove**: B, then delete matching comments and links, clear matching field values, drop matching attachments | yes | ~4–5 days on top of B | A field's appearance stream keeps showing the old value unless it is regenerated or flattened; XFA keeps its own copy of values; calculations and signatures are affected; clearing a whole field for a substring hit; comment replies (`/IRT`) orphaned. Each needs its own tests. |
| D | Also catch text the file *declares* differently from what it shows (`/ActualText`, a lying `ToUnicode`) by comparing with OCR | no | several days, slow on long documents | OCR errors make both false hits and misses. Out of scope. |

## Recommendation

Do **B** now: it removes the blind spot without the risks of rewriting forms, and it reuses readers that exist.
Leave removal to **Sanitize**, which already deletes those categories as a whole, and point to it from the
confirmation when something was found. Revisit **C** for comments and links only (the easy, low-risk part) if users
ask for it; field values stay with Sanitize/flatten.

## Status

**B implemented**: `PatternsOutsidePageText` (Core) counts the comments, form fields, links and attached files that
hold a match, per source; the confirmation (and, with no match on the pages, a notice) says where, that they are not
redacted, and points to Remove hidden information. C and D are not implemented.
