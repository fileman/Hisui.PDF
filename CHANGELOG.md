# Changelog

Changes that users of Hisui PDF will notice, newest first. The release workflow writes a fixed text for each GitHub
Release; copy the notes of the version being released from here into it.

## Unreleased

### New

- **Acquire from scanner (Windows).** Tools → Scan and optimise → "Acquire from scanner" (also in the File menu) scans
  one or more pages from the flatbed or the document feeder, in colour, greyscale or black and white at 75–600 DPI,
  previews them, and makes a new PDF or appends them to the open document, optionally with text recognition (OCR).
  It uses Windows Image Acquisition (WIA), so the scanner needs a WIA driver. On Linux and macOS the command is
  disabled and says so.
- **AI assistants can use Hisui PDF (MCP server).** Started with `--mcp`, the app is a Model Context Protocol server
  for assistants such as Claude Desktop or Claude Code: they can read, search, compare and render PDF files, and make
  new ones (merge, split, extract and rotate pages, fill forms, add comments, compress, OCR, convert to Word, HTML,
  text or images). A tool never changes the file it reads and never overwrites an existing file. Password-protected
  files, signing, encryption and redaction stay in the app's window. With the app open, an assistant can also see
  which documents are open, show a file or a page, run a search and read the open document; it cannot edit, save,
  close or print. *Preferences › AI assistants (MCP)* turns that off and copies the connection settings.

### Behaviour changes

- **Marks on cropped or offset pages now show where other viewers show them.** Every tool (markup, form fields, text
  edit, redaction, signature box, flatten) now reads the page geometry the same way: the visible box is the CropBox
  inside the MediaBox, and the page origin and `/Rotate` are applied consistently. Marks that earlier versions stored on
  pages with a CropBox, an offset MediaBox or a rotation may appear in a different place than they did in those
  versions. Their new position is the one other PDF viewers show. The file itself is not changed.
- **Find and replace leaves a page alone if it can't safely remove the old text.** This happens when the text uses a
  standard font that the file stores without glyph widths, or when the page has an inline image whose end can't be
  found the way PDFium finds it (for example, CCITT or other filtered image data). Earlier versions covered such text
  with a white box, so the text could still be copied and searched. Now the page stays as it was, and the status bar
  lists the pages that were not changed. Text on all other pages is replaced as usual.

### Fixes

- **Comments panel: the list could go back to an older state.** After two comment edits in quick succession, the
  slower read of the first could end after the read of the second and put the earlier comments back in the panel
  (the document itself was right). The list now always keeps the latest read.
- A pending crop on a page that redaction turns into an image (an offset or rotated page) now still shows the same part
  of the page. Before this fix, the crop window moved on such pages.
- Redaction keeps the form fields on the other pages fillable (`/AcroForm` is kept).
