# Search Tab

The Search tab lets you scan every byte of every page in the database using a regular expression.

## Running a search

1. Type a pattern in the search box. Patterns follow .NET regular expression syntax.
   - Literal text: `CREATE TABLE`
   - Hex byte sequences: `\x00\xFF`
   - Alternation: `DELETE|UPDATE`
2. Tick **Ignore case** to match letters regardless of case (off by default). Page bytes are read as Latin-1, so this folds ASCII letters and the Latin-1 accented letters (`À`–`Þ` with `à`–`þ`). Letters written as hex escapes fold too: with case ignored, `\x41` matches both `A` and `a`. You can also ignore case for part of a pattern with an inline option, e.g. `(?i:select) FROM`.
3. Press **Enter** or click **Search**.

Results are grouped by page number. The summary line shows the total number of matches found.

## Searching the WAL or journal

When the database has a WAL or rollback journal loaded, **Database**, **WAL** and **Journal** checkboxes appear next to the search box, so you can search the database file, its WAL or journal, or both. All are ticked by default.

- **WAL**: every frame is searched, including frames SQLite wouldn't use (uncommitted, or left over from an earlier checkpoint), since their bytes are still evidence.
- **Journal**: every page record is searched, whatever its status.

A hit in the WAL or journal is grouped under the frame or record it was found in, e.g. `WAL frame 12 · page 5 [messages]` or `Journal record 3 · page 5 [messages]`, numbered as in the WAL and Journal tabs. Each hit also shows where it is in that file (`file 0x1FFC`), so it can be found with any hex editor. **Show frame N in WAL tab** (or **Show record N in Journal tab**) opens the frame or record in its own tab, scrolled to the hit you last clicked.

Bytes outside whole frames or records aren't searched: the WAL and journal headers, frame headers, and a partial frame or record at the end of the file.

## Navigating results

Each page group is a collapsible expander labelled with the page number, the owning table name (e.g. `[messages]`), and the hit count. Expanding it reveals individual hits.

Each hit shows:
- The byte offset and match length.
- A short ASCII preview of the matched bytes.
- Where the match falls within a table record: the row ID and field name (e.g. `Row 42 · display_name`). Falls back to a field index if the schema is unavailable, or `header` if the offset is in the cell header rather than a field value.

Click a hit to scroll the hex view on the right to that offset.

## Hex view

Works the same way as the hex view in the Pages tab — highlights, offset toggle, and data inspector are all available. The view loads the full page containing the selected hit.
