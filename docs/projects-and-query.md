# Projects & Query Tab

## What is a project?

A project is a folder that SHARD creates alongside your evidence file. It contains:

- **`project.json`** — a manifest recording the evidence file path and creation time.
- **A shadow SQLite database** — a copy of the evidence file's schema and data, rebuilt forensically from parsed page bytes rather than by opening the file with a SQLite library. Each row carries provenance columns (`_page_number`, `_cell_offset`, `_overflow_page`) recording exactly where in the evidence file the data came from. Recovered rows also carry `_recovery_method` (how the row was found) and `_wal_frame` (the WAL frame it came from, or NULL for the database file).

Recovered deleted records are stored in `_shard_recovered_<tablename>` tables inside the shadow database.

## Creating a project

1. Open a database file.
2. Choose **File → Create Project**.
3. Select a folder to store the project in.
4. If a WAL file is detected alongside the evidence file, the shadow database's live tables hold what SQLite itself returns: the database file with the WAL's committed frames applied. Rows the WAL has deleted or changed since the last checkpoint are kept in `_shard_recovered_<tablename>`, taken from the database file's own version of the page:
   - `db_file_deleted_in_wal`: live in the database file, deleted by a committed WAL transaction.
   - `db_file_previous_version`: the database file's version of a row the WAL has since changed.

   A WAL loaded later with **File → Load WAL File…** is applied to an already-built shadow database instead: its committed rows are added to the live tables.

5. If a rollback journal (`-journal` file) is detected instead, each journal record is an earlier image of a database page. Records in those images that no longer exist in the database are added to `_shard_recovered_<tablename>` with `_recovery_method` = `journal_page`; older versions of records that still exist but have since changed are added as `journal_previous_version`.

   **Journals with a zeroed header (experimental, off by default).** In `journal_mode=PERSIST`, SQLite keeps the journal after each transaction commits but zeroes its 28-byte header, so the journal normally can't be read. Turn on **Recovery → Read Journals with a Zeroed Header (Experimental)** to read it anyway. SHARD then infers the header's values:
   - the page size from the database;
   - the sector size from the journal's length (the file is one header sector followed by whole records);
   - which records belong to which transaction, from the nonce each record's checksum implies.

   The records hold the pages as they were before the last transaction, plus any left over from older, larger transactions. They're labelled `ZEROED HDR` in the Journal tab, and the Journal tab header shows how the values were inferred. The setting is saved, and applies the next time a database or journal is opened. In the library and Python it's `RecoveryOptions.InferZeroedJournalHeader` / `infer_zeroed_journal_header=True`.

The status bar shows how many WAL or journal records were recovered after the project is created.

## Opening an existing project

**File → Open Project** — select the project folder. SHARD reopens the evidence file and reloads the shadow database. WAL and journal recovery run automatically if a WAL or journal file is loaded; records already recovered into the project are not added twice.

## Query Tab

The Query tab provides a SQL interface against the shadow database. It is only active when a project is open.

### Table list

The left panel lists all user tables in the shadow database (internal `_shard_*` tables are hidden). Double-click a table name to run `SELECT * FROM <table>` immediately.

### Writing queries

Type any SQL into the query box and press **Ctrl+Enter** or click **Run**. Standard SQLite syntax is supported. The shadow database is read-write, so `INSERT`, `UPDATE`, and `DELETE` are possible, though modifying shadow data is not recommended for evidential integrity.

### Live, recovered, or both

The **Live only**, **Recovered only** and **Live + Recovered** options choose which of a table's rows a query runs against. The query text in the editor isn't changed. Instead, each table the query reads (after `FROM` or `JOIN`) is replaced while it runs by a table of the same name that holds the chosen rows:

- **Recovered only**: the rows of `_shard_recovered_<table>`.
- **Live + Recovered**: the live rows followed by the recovered rows, with every column of either table (NULL where one table lacks a column, e.g. `_recovery_method` for live rows). An `_is_recovered` column is added: 0 for a live row, 1 for a recovered one.

Your query then runs unchanged, so its WHERE clause, computed columns (e.g. `datetime(date_sent, 'unixepoch') AS sent`), joins, aliases, grouping and ordering apply to live and recovered rows alike. `SELECT *` includes `_is_recovered`. A query that lists its columns must add `_is_recovered` to see which rows were recovered.

A query that reads several tables (e.g. a join) gets every one of them scoped the same way. A table with no recovered table is left as it is, and so is anything other than a `SELECT` (or `WITH … SELECT`). Because the replacement isn't a real table, `rowid` can't be selected with recovered rows in scope: select the table's own columns instead.

### Row states

Every row in a live or recovered table has three state columns, describing that exact version of the row (its rowid and values):

| Column | Value | Meaning |
|---|---|---|
| `_db_state` | 1 | Live in the database file with these values |
| | 3 | The same rowid is live in the database file with other values |
| | 2 | Found only in the database file's deleted data |
| | 0 | Not in the database file |
| `_log_state` | NULL | No WAL, or the WAL doesn't cover this row (it appears in no frame and its page was never rewritten) |
| | 1 | Live in the WAL's committed state, and the WAL holds it |
| | 3 | The same rowid is live in the committed state with other values |
| | 2 | In the WAL but not live in its committed state, or live in the database file and deleted by the WAL (whether or not its bytes survive) |
| | 0 | The WAL covers this row's page but the row isn't in it, and wasn't live before |
| `_is_current` | 1 | This is the version SQLite returns now |

A WAL is newer than the database file, so for a row the WAL updated, the new version is `_db_state = 3, _log_state = 1` and the file's old version is `_db_state = 1, _log_state = 3`. `_shard_info` records which transaction log the states describe (`transaction_log`: `wal`, `journal` or `none`). Rollback journal states aren't computed yet: with a journal, `_log_state` is NULL.

The **Row state** list next to the scope buttons filters any query by these columns. It offers: Current, Deleted by the WAL, Added by the WAL, Changed by the WAL (earlier version), Only ever in the WAL, and Deleted in the database file. It wraps the query as `SELECT * FROM (query) WHERE …`, so the query's results must include the state columns, as `SELECT *` does.

### Results

Results are displayed in a grid. Column names are shown in the header row. The row count and execution status appear below the query box.
