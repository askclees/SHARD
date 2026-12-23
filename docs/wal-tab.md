# WAL Tab

SQLite's Write-Ahead Log (WAL) is a file written alongside the main database (typically named `<database>.db-wal`) that holds committed but not yet checkpointed changes.

## Loading a WAL file

SHARD detects a WAL file automatically when you open a database or create a project. If one is found, you are offered the option to load it. You can also load one manually via **File → Load WAL File**.

When a WAL file is loaded a **WAL** tab appears. If a project is open, any records present in the WAL but absent from the main database are automatically inserted into the shadow database's live tables.

## WAL Header

A collapsible section at the top of the tab shows the parsed WAL file header:

| Field | Description |
|---|---|
| Magic Number | Identifies the WAL format (big-endian or little-endian checksums) |
| File Format Version | WAL format version number |
| Database Page Size | Page size used when the WAL was written |
| Checkpoint Sequence | Increments with each checkpoint |
| Salt-1 / Salt-2 | Salts used for checksum verification |
| Checksum-1 / Checksum-2 | Cumulative checksums for the WAL header |
| Frame Count | Total number of frames in the file |
| Header Checksum | Whether the header's checksum is correct. If it isn't, SQLite ignores every frame. |
| Committed Frames | How many frames SQLite actually reads: those up to the last commit frame before the first invalid frame. |
| SQLite Stops | Shown when SQLite would stop reading before the last frame, and why (a bad checksum, page number 0, or frames from an earlier generation of the WAL). |
| Trailing Bytes | Shown only when the file ends partway through a frame (typically a copy taken while the frame was being written). SQLite ignores these bytes, and so does SHARD: every whole frame before them is still read and used for recovery. The status bar and the recovery warnings note how many bytes were ignored. |

## Frame list (left panel)

Lists every frame in the WAL. Each entry shows:
- Frame index and the database page number it covers.
- Page type (where parseable).
- The name of the table or index that owns the page (e.g. `messages`, `sqlite_master`). Pages not reachable from any known B-tree root show no label.
- A **COMMIT** label on frames that carry a non-zero database size in their header, indicating a transaction boundary.
- A status label on every frame SQLite would not read, with the reason in its tooltip. These frames are dimmed:
  - **UNCOMMITTED**: valid, but no commit frame follows it, so its transaction never committed.
  - **BAD CHECKSUM**: its checksum doesn't continue the chain from the previous frame. SQLite stops reading the WAL here.
  - **BAD PAGE**: page number 0. SQLite stops reading here.
  - **IGNORED**: after the point where SQLite stopped reading.
  - **OLD**: from an earlier generation of the WAL (before it was last reset after a checkpoint). This is normal history.

Only committed frames are treated as live data: the shadow database's live tables are the database file with each page's latest committed frame applied, which is what SQLite returns.

Every frame is searched for history, including committed frames that a later committed frame replaced. A row inserted and then deleted within the WAL may survive only there. From each frame SHARD recovers into `_shard_recovered_<table>`:
- records that are no longer live (`wal_frame`), or older versions of rows that are (`wal_previous_version`);
- deleted data inside the frame's page image: deleted cells, free space and freeblocks (`deleted_cell`, `carving`, `freeblock`). Copies of rows that are still live are left out (the frame view labels them **copy of live row N**).

Rows the committed frames deleted or changed are also recovered from the database file's own version of the page (`db_file_deleted_in_wal`, `db_file_previous_version`), along with that page's deleted data.

The `_wal_frame` column says which frame a recovered record came from (NULL when it came from the database file). Each record is listed once: copies of a live row are skipped, and a copy that kept its rowid replaces copies of the same record that didn't.

Select a frame to view its contents on the right.

### Frames not matched to a table

To recover a frame's records, SHARD has to work out which table its page belonged to. It uses the table that owns that page number now, checked against the frame's rowids. That fails when the page number isn't part of any table now, or now belongs to a different table: for example, the page was beyond the end of the database file, or was freed and reused. Such a frame's records aren't recovered automatically.

These frames are marked **NO TABLE**, and the status bar says how many there are. Above the list:

1. Tick **No table only** to list just those frames.
2. Select the frames whose records belong to one table (Ctrl/Shift-click, or Ctrl+A for all of them). Only unmatched frames in the selection are used.
3. Choose the table and click **Add records**.

Only tables that every record in the selected frames fits are offered:
- a record can't have more fields than the table has columns. It can have fewer, since a column added later with `ALTER TABLE ADD COLUMN` leaves older records shorter;
- where the table has an `INTEGER PRIMARY KEY` (rowid) column, the record must hold NULL in that column's place, as SQLite always stores it there.

A value of a type the column wouldn't normally hold (e.g. text in an `INTEGER` column), or a NULL in a `NOT NULL` column, doesn't rule a table out, because SQLite allows it, but the list shows how many such values each table would get, e.g. `messages  (124 values of unexpected type)`. A table that fits with many of them is probably the wrong one. The same check runs again when the records are added: a frame that doesn't fit isn't added, and the status bar says why.

Their records are recovered into `_shard_recovered_<table>` the same way as automatic WAL recovery: rows that are live or already recovered aren't added again. They're tagged `wal_frame_assigned` (or `wal_previous_version_assigned` for an older version of a live row), with the frame in `_wal_frame`, so a report can always tell them from records SHARD attributed itself. Deleted data inside those frames is tagged `wal_frame_assigned` too, since its table is also the analyst's choice.

An assigned frame shows **→ table** instead of **NO TABLE**, even if all its records had already come from another frame, and drops out of the **No table only** list. Once every frame is assigned, the filter turns itself off. Each assignment is kept in the project's `_shard_wal_frame_assignments` table (frame, table, time and records added), so it's still shown when the project is reopened.

## Frame detail (centre panel)

### Page Information, Cells and Free Space tabs

Show the parsed structure of the page carried by the selected frame, with the same tabs and sub-tabs as the Pages tab's [detail panel](pages-tab.md#detail-panel-centre): **Page Information**, **Cells** (**Live**, **Recovered**) and **Free Space** (**Freeblocks**, **Fragmented Bytes**, **Unallocated**). Expanding an entry scrolls the WAL hex view to it; for a cell or record, the cursor is placed on its first byte. The Journal tab shows a journal record's page the same way, with the journal record's details at the top of Page Information.

### Changes tab

Compares the selected frame's page against a baseline:
- If an earlier frame in the WAL covers the same page number, the comparison is against that frame.
- Otherwise, the comparison is against the corresponding page in the main database.

For table leaf pages, changes are grouped into **Added records**, **Removed records**, and **Updated records** (with a field-by-field diff). For table interior pages, changes are grouped into **Added/removed child pointers** and **key range changes** (a child pointer whose divider key changed), plus a note if the page's rightmost pointer changed.

If the page type does not support comparison (index leaf/interior, overflow, or freelist pages), a placeholder message is shown.

#### Show whole transaction

By default the Changes tab shows only the selected frame's own page. Checking **Show whole
transaction** instead shows every page touched between the previous COMMIT frame (exclusive)
and the selected frame's own transaction's COMMIT frame (inclusive) — one expandable section
per page, each showing the same Added/Removed/Updated breakdown. This gives a single view of
everything one transaction changed, rather than clicking through its frames one page at a time.
Each page's baseline is the state immediately before the transaction began, even if that page
happens to have been written more than once within the same transaction.

## Hex view (right panel)

Displays the raw bytes of the frame's page, with the same highlights, offset toggle, and data inspector as the Pages tab hex view.
