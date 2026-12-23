# Pages Tab

The Pages tab is the primary workspace for forensic analysis. It is divided into three panels.

## Page list (left panel)

Lists every page in the database. Each entry shows:
- A colour swatch indicating the page type.
- The page number.
- The page type (e.g. `BTreeLeafTable`, `Overflow`).
- The associated table name, where known.

Click a page to load its detail in the centre and right panels.

### Page type colours

| Colour | Type |
|---|---|
| Light blue | B-tree leaf table page |
| Blue | B-tree interior table page |
| Light green | B-tree leaf index page |
| Green | B-tree interior index page |
| Red | Freelist trunk page |
| Dark red | Freelist leaf page |
| Orange | Overflow page |
| Violet | Pointer-map page (auto-vacuum databases) |
| Dark grey | Lock-byte page (databases over 1 GiB) |
| Grey | Unknown / unclassified |

Pointer-map and lock-byte pages are identified by their page number, not their contents. A pointer-map page's first byte can be 0x02 or 0x05, the same as a B-tree interior page's type byte, so reading it by content alone would misclassify it.

- **Pointer-map pages** exist only when auto-vacuum is on. Page 2 is the first, and each one is followed by the pages it describes: one 5-byte entry per page, giving the page's type (root, free, overflow or B-tree page) and the page that points to it.
- **The lock-byte page** is the page holding file offset 1 GiB. SQLite uses it only for file locks and never writes to it.

## Filter bar

The filter bar sits above the page list and is split into two rows.

**Row 1 — Type toggles:** Click any page type button to show only pages of that type. Multiple types can be active simultaneously.

**Row 2 — Additional filters:**

| Filter | Effect |
|---|---|
| Table | Restricts the list to pages belonging to a specific table |
| Has free space ▾ | Pages with any of the ticked kinds of free space: **Freeblocks**, **Fragmented bytes**, **Unaccounted gaps**, **Unallocated space** (see [Free Space](#free-space)), and **Whole unused page**: freelist, orphaned and unknown pages, counted as a whole |
| Free space ≥ N bytes | Pages with at least N bytes of free space, summed over the ticked kinds, or over every kind on a table leaf page when none is ticked (a whole unused page counts only when ticked). Two options change what is counted: **excluding recovered** leaves out bytes that recovered records, or SQLite structure such as freeblock headers, account for (see [Page Information](#page-information)); **non-zero only** counts only non-zero bytes. With both on and N set to 1, the list shows every page with non-zero data recovery couldn't explain |
| Has recovered records ▾ | Pages with any of the ticked kinds of recovered record, as grouped under [Cells → Recovered](#recovered): **Deleted pointer**, **Freeblock**, **Carved (from free space)**, **Carved (from the whole page)** and **Annotated** |
| Has deleted pointers | Pages with leftover cell pointer values in the gap after the pointer array, whether or not they lead to a valid record |
| AND / OR toggle | Whether a page must pass all of the free space, size, recovered record and deleted pointer filters that are on (AND), or any one of them (OR). Ticked options within a drop-down always match any of them. Page type and table always narrow the list |

Some filters need recovery to have run on every page: **Whole unused page**, **excluding recovered**, and every recovered record kind except **Deleted pointer**. The first time one of them is used, SHARD runs the same recovery as selecting a page does over every page in the background, so on a large database this can take a moment. The results are kept until the database is reopened. A record annotated by hand counts for **Annotated** the next time the filters change; removing a record with ✕ doesn't change the filters, since the record comes back the next time the page is read.

The filters only choose which pages are listed. A listed page's tabs always show everything on it.

The page count label at the right of the filter bar updates to reflect how many pages pass the current filters.

## Detail panel (centre)

When a page is selected the detail panel shows three tabs: **Page Information**, **Cells** and **Free Space**. Cells and Free Space each have sub-tabs. The tab and sub-tab you select stay selected when you move to another page. The WAL and Journal tabs show a frame's or journal record's page with the same tabs.

### Page Information

Displays parsed header fields for the selected page — page type, size, cell count, first freeblock offset, cell content area start, and fragmented free byte count. On a table leaf page, **Located** under the fragmented byte count shows how many fragmented bytes SHARD found on the page, and in how many places, noting the header's count if the two differ. It also shows how many freeblocks the page has, and any **unaccounted gaps** (see [Fragmented Bytes](#fragmented-bytes)).

Below them, when there is anything to explain, is a count of the non-zero bytes recovery has accounted for:

- **Free space after recovery** (table leaf pages): of the non-zero bytes outside the page's live cells (unallocated space, freeblocks, fragments and unaccounted gaps), how many are **explained** and how many are **unexplained**. `shard-cli residual` and the Python `page_residuals()` report the same count, with `area` `"free_space"`.
- **Whole page (no B-tree uses it)** (freelist, unknown and orphaned pages — the ones [Carve Unknown Pages](carve-unknown-pages.md) scans): the same count over the whole page, with any records carved from it explained.
- **Whole page after carving** (another page records were carved from as a whole, such as a dropped table's freed root page): the same.

A byte is explained if a recovered record covers it (deleted, carved, freeblock, annotated or carved from the whole page), or if it is part of SQLite's own structure: the page header and cell-pointer array, stale pointer slots after the array, freeblock headers, a freelist trunk's header and leaf list, the reserved bytes at the end of each page, or (on a carved page) a surviving cell pointer to a carved record. Unexplained bytes are data recovery couldn't read — a damaged or partly overwritten record, a record from a table it wasn't given, or something that isn't a record. The count updates when you remove a recovered record or annotate a new one. A collapsible **Cell Pointers** section lists the raw offset values from the pointer array. For a pointer-map page, the same section is titled **Pointer Map Entries** and lists each page the map describes, with its type and parent page.

### Cells

The tab's count is the number of live cells plus every record recovered from the page.

#### Live

One collapsible expander per live cell on the page. Each expander shows:
- Payload size, row ID, and record header bytes (highlighted in the hex view when expanded).
- Each field's serial type and decoded value.

Expanding a cell scrolls the hex view to the cell's first byte and places the cursor there.

#### Recovered

Every record recovered from the page, grouped by how it was found:

- **Deleted pointer**: located through leftover cell pointers in the unallocated gap after the live pointer array, which SQLite doesn't clear when a row is deleted. Each pointer is followed to its cell, and only cells that pass structural validation are shown.
- **Freeblock**: recovered from the page's freeblocks.
- **Carved (from free space)**: found by scanning the page's free space.
- **Carved (from the whole page)**: records Carve Unknown Pages found on this page, or carved from a dropped table's freed root page.
- **Annotated**: added by hand.

Expanding a record scrolls the hex view to it and places the cursor there. Records other than deleted pointer ones can be removed with ✕ if they are false positives. Project recovery adds all of them to the recovered rows, except copies of live rows.

A cell labelled **copy of live row N** holds the same rowid and values as live row N. These are left behind when SQLite moves a row to another page, for example when it rebalances the table after a delete. A copy like this isn't a deleted record, so recovery doesn't add it to the recovered rows. A copy that has no rowid (carved) is matched by its values alone. Carved records are labelled the same way. The WAL and Journal tabs label the deleted cells in their page images too.

### Free Space

The space on the page outside its live cells, split so that no byte is listed twice. The tab itself has no count; each sub-tab has its own.

#### Freeblocks

One collapsible expander per freeblock in the page's freeblock chain. Shows the offset, size, and next-freeblock pointer for each block, and buttons for any records recovered from it. Expanding one scrolls the hex view to it.

#### Fragmented Bytes

Space inside the cell content area (from its start to the end of the page, less the reserved bytes) that is neither a live cell nor a freeblock:

- **Fragmented bytes** are runs of 1-3 bytes, too small to be a freeblock (which needs at least 4). SQLite records only their total, in the page header's fragmented byte count, not where they are, so SHARD finds them by looking at the page. Page Information shows how many it found, and notes the header's count if the two differ.
- An **unaccounted gap** is 4 bytes or more. SQLite would have made it a freeblock, so it may mean a damaged freeblock chain or page.

Each entry shows its offset, size, non-zero bytes and how many are unexplained after recovery, and is highlighted in the hex view: fragmented bytes in grey, unaccounted gaps in pink. Expanding one scrolls the hex view to it.

#### Unallocated

The gap between the end of the cell pointer array and the start of the cell content area, where SQLite places new cells. There is normally one region per page. Freeblocks are listed only on the **Freeblocks** sub-tab, and other space in the cell content area on the **Fragmented Bytes** sub-tab, so no byte appears in more than one of them. Reserved bytes at the end of the page are in none of them.

Each region shows its offset, total size, and the number of non-zero bytes it contains — useful for identifying areas that may hold remnants of deleted data. **Unexplained** shows how many of those bytes are still unexplained after recovery (see [Page Information](#page-information)).

Carving still scans all of the page's free space, not just these regions, so records in freeblocks, fragments and gaps are still recovered.

## Hex view (right panel)

Displays the raw bytes of the selected page.

- **Highlights** — coloured regions mark parsed fields (page header, cell pointers, payload sizes, row IDs, record headers, field values). The toggle button turns highlights on or off.
- **Dec Offsets** — switches offset labels from hexadecimal to decimal.
- **Offset / Go** — type a byte offset (decimal, or `0x`-prefixed hex) and press Enter or click **Go** to jump straight there, cursor included — useful when the scrollbar alone is too imprecise, or you already know the offset from elsewhere (a cell/field offset shown in another panel, or `shard-cli`/Python output).
- **Cursor** — the currently selected byte is shown with an amber background. The offset updates the Data Inspector panel.
- **Hover label** — moving the mouse over a highlighted region shows the field name in the toolbar.

### Selecting and copying

Selection works the same in every hex view (Pages, Schema, Search, WAL, Journal and the database header).

- **Click** a byte in the hex or text column to place the cursor there. **Arrow keys** move it: left and right by a byte, up and down by a row.
- **Drag** to select a range. The selection keeps following the mouse when it leaves the column: to the left it stops at the start of that row, to the right at the end, and above or below the bytes at the first or last byte. Dragging past the top or bottom of the panel scrolls it, faster the further out you go.
- **Shift+click**, or **Shift+arrow keys**, extend the selection from where it started.
- The selection's length is shown in the Data Inspector, with the SQLite text and blob serial types for that length. The database header and Schema views, which have no Data Inspector, show the length above the hex view instead.
- **Ctrl+C** copies the selection, or the byte at the cursor. A selection made in the hex column is copied as hex pairs (`53 51 4C`). One made in the text column is copied as the text column shows it, with `.` for bytes that aren't printable ASCII and no line breaks between rows. **Copy as hex** and **Copy as text** on the right-click menu copy it either way, whichever column it was made in.

#### Selecting a block

For an exact range across many rows, without dragging, mark its two ends from the right-click menu:

1. Right-click the first byte and choose **Set block start**. The byte is outlined in green, and the toolbar shows its offset while you find the other end. You can scroll, click bytes or use **Offset / Go** in the meantime.
2. Right-click the last byte and choose **Set block end**. The menu item shows the start's offset.

The block, both end bytes included, becomes the selection, so the Data Inspector's length, Ctrl+C and the copy options work as for a dragged selection. The ends can be set in either order, and are swapped if the end comes before the start. Setting either end again adjusts the block. **Clear block** removes it. Selecting by clicking, dragging or the arrow keys replaces a finished block, but keeps an end that is still waiting for the other. Loading a different page or frame clears the block.

### Data Inspector

A panel to the right of the hex view interprets the bytes at the cursor position as various data types (int8, int16, int32, int64, float, double, text).

### Decoding a deleted record

Right-click any byte in the hex view and choose **Try to decode record at this location**. SHARD will attempt to parse a B-tree leaf cell starting at that offset.

- If the offset falls inside a live record, a warning is shown first.
- A result dialog displays the decoded fields (using column names from the schema if available) or the reasons the decode failed.
- If the result is valid and a project is open, click **Add to project** to save the recovered record to the shadow database.
