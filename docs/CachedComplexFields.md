# Word complex field results

Complex fields are read as a stream within each document story. Cached content
between `fldChar separate` and `fldChar end` keeps its original runs, formatting,
tabs, line breaks, pictures and paragraph structure. Nested fields in an outer
instruction do not display their inner results. Nested fields in a displayed result
keep their own content. Body, table, header/footer, note and textbox stories do not
share instruction state with one another.

TOC, REF, HYPERLINK, DATE and SEQ use their cached results; conversion does not fetch
external data, evaluate arbitrary field instructions, rebuild a TOC, or replace a
cached date with the server date. Unknown field opcodes with a usable cached result
also display that result. Explicitly empty separated results remain empty. Cached
HYPERLINK results produce PDF URI/bookmark links, and REF/PAGEREF with `\h` produce
bookmark links. An enclosing OOXML hyperlink retains ownership of its existing link.

PAGE and NUMPAGES retain the existing dynamic page-counter behavior, so they follow the
output pagination, when every switch keeps the default decimal display: `\* Arabic`,
`\* MERGEFORMAT` and `\* CHARFORMAT` in any order or case (Word's "Page X of Y" writes
`PAGE \* Arabic \* MERGEFORMAT`). Complex counters with other presentation switches,
such as `PAGE \* ROMAN`, use their cached display text instead of replacing it with an
unformatted decimal. Multi-paragraph complex field results
retain their cached display and field ownership in subsequent paragraphs.

Uncached unsupported fields, orphan separators/end markers/instructions, unsupported
nested instruction structures without an outer result, and uncached numeric picture
switches retain `DOCX_UNSUPPORTED_COMPLEX_FIELD`. Fields crossing explicit page or
column breaks also retain it: the manual-break splitter does not yet preserve complete
field ownership. Cached fields with an omitted final end marker retain the reader's
existing tolerant behavior. Other unsupported content inside a cached result still
has its own diagnostics; field support does not suppress image, math or layout risks.

Tests cover stored text and formatting for the common fields, hidden nested
instruction text, multi-paragraph results, nested/empty results, real PDF text and
link annotations, tabs/line breaks, dynamic counters, table/header content, and
retained diagnostics. Existing field tests and the broader `docx-text` group are
included in local regression validation. Windows/Office font geometry checks are
reported as skipped on macOS, not as visual qualification.
