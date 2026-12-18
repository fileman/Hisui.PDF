# Changelog

Changes that users of Hisui PDF will notice, newest first. The release workflow writes a fixed text for each GitHub
Release; copy the notes of the version being released from here into it.

## Unreleased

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

- A pending crop on a page that redaction turns into an image (an offset or rotated page) now still shows the same part
  of the page. Before this fix, the crop window moved on such pages.
- Redaction keeps the form fields on the other pages fillable (`/AcroForm` is kept).
