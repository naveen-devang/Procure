using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Procure.Data
{
    public static class DatabaseConstants
    {
        public const string DatabaseFilename = "procure_tracker.db3";

        /// <summary>
        /// Stamped into PRAGMA user_version once the schema is current. Bump this whenever a table or
        /// column is added to SqlCreateTables or MigrateSchemaAsync, or existing databases will not be
        /// re-checked and the new column will be missing at runtime. Editing the script without
        /// changing its shape - as removing the per-connection PRAGMAs did - needs no bump.
        /// </summary>
        public const int SchemaVersion = 31;

        public static string DefaultDatabaseDirectory => AppPaths.AppData;

        /// <summary>
        /// Reads / writes the saved custom database directory. The host wires these up at startup
        /// (the MAUI app backs them with Preferences; a WinUI build with its own settings file).
        /// Left unset, there is no saved custom directory and <see cref="DefaultDatabaseDirectory"/>
        /// is used - which is also what a fresh install sees.
        /// </summary>
        public static Func<string?>? SavedDirectoryReader { get; set; }
        public static Action<string>? SavedDirectoryWriter { get; set; }

        /// <summary>
        /// PROCURE_DB_DIR points the whole app at another database for the length of one run, without
        /// touching the saved path. That is how the capacity tests in Tools/generate-test-db.py are run
        /// against a 20,000-PR database while your real one stays where it is.
        /// </summary>
        // Resolved once per process: every DB call routes through these.
        private static string? _cachedDirectory;
        private static string? _cachedConnectionString;

        /// <summary>Which folder holds the database: the test override, else the saved one, else the
        /// default. A blank value is "not set", not a folder. An empty PROCURE_DB_DIR (clearing a variable
        /// with "" instead of removing it) used to win over everything and point the app at the working
        /// directory or fail outright, which looked like every requisition having vanished.</summary>
        internal static string ResolveDirectory(string? envOverride, string? saved, string defaultDirectory) =>
            !string.IsNullOrWhiteSpace(envOverride) ? envOverride.Trim()
            : !string.IsNullOrWhiteSpace(saved) ? saved
            : defaultDirectory;

        internal static void SelfCheck()
        {
            static void Check(bool ok, string what)
            {
                if (!ok) throw new InvalidOperationException("DatabaseConstants: " + what);
            }
            Check(ResolveDirectory("/test", "/saved", "/default") == "/test", "the override wins");
            Check(ResolveDirectory(null, "/saved", "/default") == "/saved", "then the saved folder");
            Check(ResolveDirectory(null, null, "/default") == "/default", "then the default");
            Check(ResolveDirectory("", "/saved", "/default") == "/saved", "an empty override is not a folder");
            Check(ResolveDirectory("   ", null, "/default") == "/default", "nor is a blank one");
            Check(ResolveDirectory(null, "", "/default") == "/default", "nor an empty saved folder");
        }

        public static string DatabaseDirectory
        {
            get
            {
                if (_cachedDirectory is null)
                {
                    _cachedDirectory = ResolveDirectory(
                        Environment.GetEnvironmentVariable("PROCURE_DB_DIR"),
                        SavedDirectoryReader?.Invoke(),
                        DefaultDatabaseDirectory);
                    Directory.CreateDirectory(_cachedDirectory); // no-op when it already exists
                }
                return _cachedDirectory;
            }
            set
            {
                SavedDirectoryWriter?.Invoke(value);
                _cachedDirectory = null;
                _cachedConnectionString = null;
            }
        }

        public static string DatabaseFilePath => Path.Combine(DatabaseDirectory, DatabaseFilename);

        /// <summary>
        /// ForeignKeys is set here rather than as a PRAGMA in <see cref="SqlCreateTables"/> because
        /// foreign_keys is per-connection and defaults to OFF: the create script runs only when the
        /// schema version changes, so every launch after the first left ON DELETE CASCADE unenforced.
        /// Microsoft.Data.Sqlite re-applies this on every open, pooled or not.
        /// </summary>
        public static string ConnectionString => _cachedConnectionString ??= new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFilePath,
            ForeignKeys = true
        }.ToString();

        /// <summary>Per-connection settings with no connection-string equivalent, applied on every open
        /// by <see cref="SqliteDatabase.CreateConnection"/>. synchronous=NORMAL is the documented
        /// pairing for WAL; the default FULL fsyncs every commit. busy_timeout defaults to 0 - with
        /// nothing set, a connection that finds the file locked (most commonly a second Procure
        /// process, now blocked by the single-instance guard, but any external contention counts)
        /// throws "database is locked" immediately instead of waiting a moment for the lock to
        /// clear.</summary>
        public const string SqlConnectionPragmas = "PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA busy_timeout=5000;";

        // ---- v18: ranked search ----------------------------------------------------------------
        //
        // The blob above answers "does this PR contain that substring" and nothing else: it cannot
        // be indexed (a leading wildcard scans every row - 148ms at 20,000 PRs and linear from
        // there) and it carries no notion of a better or worse match, so results could only ever be
        // ordered by date. An exact PR number ranked the same as a passing mention in an item note.
        //
        // FTS5 gives both: an index, and bm25() relevance. The columns are separate so they can be
        // weighted - a hit on the PR number means far more than one in a note.
        //
        // Standalone rather than external-content: the text is assembled across four tables, so
        // there is no single content table for FTS5 to point at.
        public const string SqlCreateSearchIndex = @"
CREATE VIRTUAL TABLE IF NOT EXISTS PrSearch USING fts5(
    prno, refs, description, requestor, items, vendors, meta,
    prid UNINDEXED,
    tokenize = 'unicode61 remove_diacritics 2'
);";

        /// <summary>The searchable text, one column per weightable field, in the index's column
        /// order. Named separately from the SELECT below because the staleness check compares these
        /// same seven expressions against what the index currently holds - one definition, so the
        /// check can never drift from the thing it is checking.
        ///
        /// The table is not aliased anywhere these are used: the correlated subqueries say
        /// "WHERE PrId = PurchaseRequisition.Id", which an alias would break.</summary>
        private const string SqlSearchColumns = @"
    lower(COALESCE(PurchaseRequisition.PrNo,'')),
    lower(COALESCE(PurchaseRequisition.ConsolidatedFrom,'') || ' ' ||
        COALESCE((SELECT group_concat(COALESCE(RfqNo,''), ' ') FROM RequestForQuotation WHERE PrId = PurchaseRequisition.Id), '') || ' ' ||
        COALESCE((SELECT group_concat(COALESCE(PoNo,''), ' ') FROM PurchaseOrder WHERE PrId = PurchaseRequisition.Id), '')),
    lower(COALESCE(PurchaseRequisition.Description,'')),
    lower(COALESCE(PurchaseRequisition.Requestor,'')),
    lower(COALESCE((SELECT group_concat(COALESCE(ItemName,'') || ' ' || COALESCE(Notes,''), ' ') FROM PrItem WHERE PrId = PurchaseRequisition.Id), '')),
    lower(COALESCE((SELECT group_concat(COALESCE(Vendor,''), ' ') FROM RequestForQuotation WHERE PrId = PurchaseRequisition.Id), '') || ' ' ||
          COALESCE((SELECT group_concat(COALESCE(Vendor,''), ' ') FROM PurchaseOrder WHERE PrId = PurchaseRequisition.Id), '')),
    lower(COALESCE(PurchaseRequisition.Status,'') || ' ' || COALESCE(PurchaseRequisition.Priority,'') || ' ' || COALESCE(PurchaseRequisition.Plant,'') || ' ' || COALESCE(PurchaseRequisition.PrType,''))";

        /// <summary>One index row: the seven searchable columns, the requisition's Id, and its rowid.
        /// The row is keyed to that rowid - prid is UNINDEXED, stored but not searchable, so deleting
        /// by it scanned all 20,000 rows and made re-indexing one PR cost 28ms on every save. By rowid
        /// it is a primary-key lookup.</summary>
        private const string SqlSearchRowExpression = "SELECT " + SqlSearchColumns + @",
    PurchaseRequisition.Id,
    PurchaseRequisition.rowid
FROM PurchaseRequisition";

        /// <summary>Re-indexes one PR: delete then insert, which is how FTS5 updates a row.
        /// Append " WHERE Id = @Id" to both halves for a single PR.</summary>
        public const string SqlDeleteSearchRow =
            "DELETE FROM PrSearch WHERE rowid = (SELECT rowid FROM PurchaseRequisition WHERE Id = @SearchPrId);";

        public const string SqlInsertSearchRow =
            "INSERT INTO PrSearch (prno, refs, description, requestor, items, vendors, meta, prid, rowid) " +
            SqlSearchRowExpression + " WHERE Id = @SearchPrId;";

        /// <summary>The same pair keyed by rowid, for the bulk path - which finds stale rows by
        /// rowid and never has the Guid in hand.</summary>
        public const string SqlDeleteSearchRowByRowId = "DELETE FROM PrSearch WHERE rowid = @Rowid;";

        public const string SqlInsertSearchRowByRowId =
            "INSERT INTO PrSearch (prno, refs, description, requestor, items, vendors, meta, prid, rowid) " +
            SqlSearchRowExpression + " WHERE PurchaseRequisition.rowid = @Rowid;";

        /// <summary>Used on the version bump and by the restructure operations, which move rows in
        /// bulk. A plain DELETE, not the 'delete-all' command - that one is only accepted on a
        /// contentless or external-content table, and this one is standalone.</summary>
        public const string SqlRebuildSearchIndex =
            "DELETE FROM PrSearch;" +
            "INSERT INTO PrSearch (prno, refs, description, requestor, items, vendors, meta, prid, rowid) " +
            SqlSearchRowExpression + ";";

        /// <summary>Must be 0: one index row per requisition. Catches a write path that changed a PR
        /// without re-indexing it, the same way the blob's staleness count does.</summary>
        public const string SqlSearchIndexDriftCount = @"
SELECT (SELECT COUNT(*) FROM PurchaseRequisition) - (SELECT COUNT(*) FROM PrSearch);";

        /// <summary>Field weights for bm25(), in the column order above. A hit on the PR number or a
        /// document reference outranks one in a description, which outranks one buried in an item
        /// note. bm25 returns lower-is-better, so this sorts ascending.</summary>
        public const string SqlSearchRank = "bm25(PrSearch, 12.0, 8.0, 4.0, 3.0, 1.0, 3.0, 2.0)";

        /// <summary>Requisitions whose index row is missing or no longer matches the text it should
        /// hold, named by rowid. This replaces a denormalised SearchBlob column that did the same job:
        /// the column had to be written on every PR write, stored a second copy of every searchable
        /// word, and the changed-rows rebuild evaluated the whole expression TWICE per row - about
        /// 600ms of pure comparison on every restructure at 20,000 PRs. Comparing against the index
        /// itself evaluates it once and stores nothing.
        ///
        /// Row values ("IS NOT" over a tuple) so one comparison covers all seven columns and treats
        /// NULL as a difference rather than as unknown.</summary>
        private const string SqlStaleSearchRows = @"
FROM PurchaseRequisition
LEFT JOIN PrSearch ON PrSearch.rowid = PurchaseRequisition.rowid
WHERE PrSearch.rowid IS NULL
   OR (PrSearch.prno, PrSearch.refs, PrSearch.description, PrSearch.requestor,
       PrSearch.items, PrSearch.vendors, PrSearch.meta)
      IS NOT (" + SqlSearchColumns + ")";

        /// <summary>The bulk rebuild: name the rows that actually changed so the follow-up work is
        /// proportional to what moved, not to the size of the database. A restructure moves a handful
        /// of PRs; re-indexing all 20,000 afterwards cost 1.7 seconds each.</summary>
        public const string SqlStaleSearchRowIds =
            "SELECT PurchaseRequisition.rowid " + SqlStaleSearchRows + ";";

        /// <summary>Must be 0: every write path that touches a PR, its items, its RFQs or its POs has
        /// to re-index it. Miss one and nothing breaks loudly - that PR just stops being findable.
        /// See DatabaseSelfCheck.</summary>
        public const string SqlStaleSearchRowCount =
            "SELECT COUNT(*) " + SqlStaleSearchRows + ";";

        // journal_mode is the one PRAGMA that persists in the database file, so setting it once at
        // creation is correct. The others that used to live here (synchronous, temp_store, foreign_keys)
        // moved above; cache_size and wal_autocheckpoint were set to their own defaults and are gone.
        public const string SqlCreateTables = @"
PRAGMA journal_mode = WAL;

CREATE TABLE IF NOT EXISTS PurchaseRequisition (
    Id TEXT PRIMARY KEY,
    PrNo TEXT NOT NULL,
    Description TEXT,
    Requestor TEXT,
    RequestedFor TEXT,
    Plant TEXT DEFAULT 'RW01',
    PrType TEXT DEFAULT 'Stores&Spares',
    Priority TEXT NOT NULL DEFAULT 'Normal',
    Status TEXT NOT NULL DEFAULT 'PR Raised',
    Notes TEXT,
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL,
    ParentPrId TEXT,
    ConsolidatedFrom TEXT
);
CREATE INDEX IF NOT EXISTS IX_PR_PrNo ON PurchaseRequisition(PrNo);
CREATE INDEX IF NOT EXISTS IX_PR_Status ON PurchaseRequisition(Status);
CREATE INDEX IF NOT EXISTS IX_PR_ParentPrId ON PurchaseRequisition(ParentPrId);
-- The board's only sort order. Without it every page pays a full scan plus a temp B-tree.
CREATE INDEX IF NOT EXISTS IX_PR_CreatedAt ON PurchaseRequisition(CreatedAt DESC);
-- v12: the Raw & Packing tab filters PrType across two joins. Without this the planner had to
-- scan every PurchaseOrderItem and test the type through the joins on the far side.
CREATE INDEX IF NOT EXISTS IX_PR_PrType ON PurchaseRequisition(PrType);

CREATE TABLE IF NOT EXISTS PrItem (
    Id TEXT PRIMARY KEY,
    PrId TEXT NOT NULL REFERENCES PurchaseRequisition(Id) ON DELETE CASCADE,
    ItemName TEXT NOT NULL,
    Quantity REAL NOT NULL DEFAULT 1,
    Unit TEXT NOT NULL DEFAULT 'pcs',
    EstimatedUnitPrice REAL,
    EstimatedCurrency TEXT,
    Notes TEXT,
    SortOrder INTEGER DEFAULT 0
);
CREATE INDEX IF NOT EXISTS IX_PrItem_PrId ON PrItem(PrId);

CREATE TABLE IF NOT EXISTS RequestForQuotation (
    Id TEXT PRIMARY KEY,
    PrId TEXT NOT NULL REFERENCES PurchaseRequisition(Id) ON DELETE CASCADE,
    RfqNo TEXT,
    Vendor TEXT,
    Status TEXT NOT NULL DEFAULT 'Sent',
    SentDate TEXT,
    QuoteReceivedDate TEXT,
    QuoteAmount REAL,
    PaymentTerms TEXT,
    VatType TEXT,
    Freight REAL,
    OtherCharges REAL,
    Discount REAL,
    Incoterms TEXT,
    DeliveryLeadTime TEXT,
    Currency TEXT NOT NULL DEFAULT 'AED',
    SharedPrs TEXT,
    Warranty TEXT,
    TechnicalApproval TEXT
);
CREATE INDEX IF NOT EXISTS IX_RFQ_PrId ON RequestForQuotation(PrId);

CREATE TABLE IF NOT EXISTS RfqItem (
    Id TEXT PRIMARY KEY,
    RfqId TEXT NOT NULL REFERENCES RequestForQuotation(Id) ON DELETE CASCADE,
    PrItemId TEXT REFERENCES PrItem(Id) ON DELETE SET NULL,
    ItemName TEXT NOT NULL,
    Quantity REAL NOT NULL DEFAULT 1,
    Unit TEXT NOT NULL DEFAULT 'pcs',
    IsQuoted INTEGER NOT NULL DEFAULT 1,
    QuotedUnitPrice REAL,
    Discount REAL,
    LastPrice REAL,
    LastPriceCurrency TEXT,
    PriceNote TEXT,
    Notes TEXT,
    SortOrder INTEGER DEFAULT 0
);
CREATE INDEX IF NOT EXISTS IX_RfqItem_RfqId ON RfqItem(RfqId);
-- With foreign_keys=ON, every PrItem delete scans child tables for referencing rows unless the
-- FK column is indexed. Same for the other child-side FK indexes below.
CREATE INDEX IF NOT EXISTS IX_RfqItem_PrItemId ON RfqItem(PrItemId);

CREATE TABLE IF NOT EXISTS PriceComparisonRequest (
    Id TEXT PRIMARY KEY,
    PrId TEXT NOT NULL UNIQUE REFERENCES PurchaseRequisition(Id) ON DELETE CASCADE,
    PcrNo TEXT,
    CreatedAt TEXT NOT NULL,
    Remarks TEXT
);

CREATE TABLE IF NOT EXISTS Approval (
    Id TEXT PRIMARY KEY,
    PcrId TEXT NOT NULL REFERENCES PriceComparisonRequest(Id) ON DELETE CASCADE,
    Role TEXT NOT NULL,
    SignedByName TEXT,
    Signed INTEGER NOT NULL DEFAULT 0,
    SignedDate TEXT,
    SentDate TEXT,
    ReceivedDate TEXT,
    SortOrder INTEGER DEFAULT 0,
    RequiresMultipleDates INTEGER DEFAULT 1
);
CREATE INDEX IF NOT EXISTS IX_Approval_PcrId ON Approval(PcrId);

CREATE TABLE IF NOT EXISTS PurchaseOrder (
    Id TEXT PRIMARY KEY,
    PrId TEXT NOT NULL REFERENCES PurchaseRequisition(Id) ON DELETE CASCADE,
    PoNo TEXT,
    Vendor TEXT,
    LinkedRfqId TEXT REFERENCES RequestForQuotation(Id) ON DELETE SET NULL,
    Value REAL DEFAULT 0,
    Status TEXT NOT NULL DEFAULT 'Raised',
    Date TEXT,
    CombinedPrs TEXT,
    Currency TEXT DEFAULT 'AED',
    BaseAmount REAL DEFAULT 0,
    Freight REAL DEFAULT 0,
    OtherCharges REAL DEFAULT 0,
    Discount REAL DEFAULT 0,
    VatType TEXT DEFAULT '5%',
    TransportContractNumber TEXT,
    TransporterName TEXT,
    TransportRatePerUnit REAL,
    TransportTotal REAL,
    -- v17: 'Order' (one contract for the whole PO, the four columns above) or 'Line'
    -- (each line carries its own, in PoItemTransport). Existing orders are 'Order'.
    TransportMode TEXT DEFAULT 'Order'
);
CREATE INDEX IF NOT EXISTS IX_PO_PrId ON PurchaseOrder(PrId);
CREATE INDEX IF NOT EXISTS IX_PO_LinkedRfqId ON PurchaseOrder(LinkedRfqId);

CREATE TABLE IF NOT EXISTS PurchaseOrderItem (
    Id TEXT PRIMARY KEY,
    PoId TEXT NOT NULL REFERENCES PurchaseOrder(Id) ON DELETE CASCADE,
    PrItemId TEXT REFERENCES PrItem(Id) ON DELETE SET NULL,
    RfqItemId TEXT REFERENCES RfqItem(Id) ON DELETE SET NULL,
    ItemName TEXT NOT NULL,
    Quantity REAL NOT NULL DEFAULT 1,
    Unit TEXT DEFAULT 'pcs',
    UnitPrice REAL DEFAULT 0,
    Discount REAL DEFAULT 0,
    LineTotal REAL DEFAULT 0,
    SortOrder INTEGER DEFAULT 0,
    -- v24: a copy of the PO's Date, kept by triggers (SqlCreatePoDateSync), so the newest line for
    -- an item is one index step away. See SqlLastPaidPrice.
    PoDate TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS IX_PoItem_PoId ON PurchaseOrderItem(PoId);
-- v12: Raw & Packing groups by material name and fetches one material's lines on expand; both
-- want the name ordered rather than scanned and sorted into a temp B-tree.
CREATE INDEX IF NOT EXISTS IX_PoItem_ItemName ON PurchaseOrderItem(ItemName);

-- v17: transport arranged per PO line. One row per contract a line's quantity moves under -
-- normally one, two when a quantity is split across contracts. Only populated for orders in
-- TransportMode 'Line'; a whole-order PO keeps using PurchaseOrder's four transport columns.
CREATE TABLE IF NOT EXISTS PoItemTransport (
    Id              TEXT PRIMARY KEY,
    PoItemId        TEXT NOT NULL REFERENCES PurchaseOrderItem(Id) ON DELETE CASCADE,
    Quantity        REAL NOT NULL DEFAULT 0,
    ContractNumber  TEXT,
    TransporterName TEXT,
    RatePerUnit     REAL,
    SortOrder       INTEGER DEFAULT 0
);
CREATE INDEX IF NOT EXISTS IX_PoItemTransport_PoItemId ON PoItemTransport(PoItemId);

-- v13: the Raw & Packing tab's collapsed rows, denormalised. Computing them live meant one
-- GROUP BY over every eligible PO item on every open - 244ms at 20,000 PRs and linear from
-- there, so roughly 12 seconds at a million. Reading them from here is O(materials).
-- Kept in sync by MaterialAggregateMaintenance, alongside the search re-index that every
-- PR/PO write path already performs, and asserted never to drift by DatabaseSelfCheck.
CREATE TABLE IF NOT EXISTS MaterialAggregate (
    MaterialKey    TEXT PRIMARY KEY,
    MaterialName   TEXT NOT NULL,
    LineCount      INTEGER NOT NULL,
    TotalOrdered   REAL NOT NULL,
    TotalCalledOff REAL NOT NULL,
    Unit           TEXT NOT NULL DEFAULT 'pcs',
    -- v15: the newest PO date the material appears on, so the tab can order by recency.
    -- Deliberately the PO date and not the last call-off: logging a delivery must not
    -- reshuffle the list under the person logging it.
    LastActivity   TEXT
);
CREATE INDEX IF NOT EXISTS IX_MaterialAggregate_Name ON MaterialAggregate(MaterialName COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_PoItem_PrItemId ON PurchaseOrderItem(PrItemId);
CREATE INDEX IF NOT EXISTS IX_PoItem_RfqItemId ON PurchaseOrderItem(RfqItemId);

CREATE TABLE IF NOT EXISTS CustomColumnDefinition (
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL,
    DataType TEXT NOT NULL DEFAULT 'Text',
    SelectOptions TEXT,
    SortOrder INTEGER DEFAULT 0
);

CREATE TABLE IF NOT EXISTS CustomFieldValue (
    Id TEXT PRIMARY KEY,
    PrId TEXT NOT NULL REFERENCES PurchaseRequisition(Id) ON DELETE CASCADE,
    ColumnId TEXT NOT NULL REFERENCES CustomColumnDefinition(Id) ON DELETE CASCADE,
    Value TEXT
);
CREATE INDEX IF NOT EXISTS IX_CFV_PrId ON CustomFieldValue(PrId);
CREATE INDEX IF NOT EXISTS IX_CFV_ColumnId ON CustomFieldValue(ColumnId);

CREATE TABLE IF NOT EXISTS PoItemCallOff (
    Id TEXT PRIMARY KEY,
    PoItemId TEXT NOT NULL REFERENCES PurchaseOrderItem(Id) ON DELETE CASCADE,
    CallOffDate TEXT NOT NULL,
    Quantity REAL NOT NULL,
    Note TEXT
);
CREATE INDEX IF NOT EXISTS IX_PoItemCallOff_PoItemId ON PoItemCallOff(PoItemId);

-- Personal task list (schema v7). New table only - the whole CREATE script re-runs on a
-- version bump, so existing databases pick this up with no MigrateSchemaAsync branch needed.
-- LinkedEntity* are legacy single-link columns (v7-v8); v9 moved links to TodoTaskLink. They stay
-- for the one-time backfill in MigrateSchemaAsync and are no longer read or written.
CREATE TABLE IF NOT EXISTS TodoTask (
    Id TEXT PRIMARY KEY,
    Title TEXT NOT NULL,
    Notes TEXT,
    Priority INTEGER NOT NULL DEFAULT 0,
    IsDone INTEGER NOT NULL DEFAULT 0,
    DueDate TEXT,
    CompletedAt TEXT,
    SortOrder INTEGER NOT NULL DEFAULT 0,
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL,
    ParentId TEXT REFERENCES TodoTask(Id) ON DELETE CASCADE,
    RecurrenceRule TEXT,
    PlannedForDate TEXT,
    LinkedEntityType TEXT,
    LinkedEntityId TEXT,
    LinkedEntityLabel TEXT
);
CREATE INDEX IF NOT EXISTS IX_TodoTask_Done_Due ON TodoTask(IsDone, DueDate);

-- v9: a task can link many PRs / RFQs / POs. One row per link; cascades when the task is deleted.
CREATE TABLE IF NOT EXISTS TodoTaskLink (
    TaskId TEXT NOT NULL REFERENCES TodoTask(Id) ON DELETE CASCADE,
    EntityType TEXT NOT NULL,
    EntityId TEXT NOT NULL,
    EntityLabel TEXT,
    PRIMARY KEY (TaskId, EntityId)
);
CREATE INDEX IF NOT EXISTS IX_TodoTaskLink_Entity ON TodoTaskLink(EntityId);

-- v29: the Service Entry register (ServiceEntryRepository). Stands alone: PO numbers and vendors
-- are typed in and never looked up in the PR tables. Dates are 'yyyy-MM-dd' text, NULL until done.
-- Stage is derived from which handover dates are set, so it can never disagree with them.
CREATE TABLE IF NOT EXISTS ServiceEntry (
    Id                  TEXT PRIMARY KEY,
    SrNo                INTEGER NOT NULL UNIQUE,
    PoNo                TEXT NOT NULL DEFAULT '',
    PoAmount            REAL,
    Vendor              TEXT NOT NULL DEFAULT '',
    Description         TEXT NOT NULL DEFAULT '',
    InvoiceDate         TEXT NOT NULL,
    InvoiceNo           TEXT NOT NULL DEFAULT '',
    InvoiceAmount       REAL NOT NULL DEFAULT 0,
    TechHandoverDate    TEXT,
    SapSeDate           TEXT,
    ServiceEntryNo      TEXT,
    AccountHandoverDate TEXT,
    CreatedAt           TEXT NOT NULL,
    UpdatedAt           TEXT NOT NULL,
    Stage INTEGER GENERATED ALWAYS AS (CASE
        WHEN AccountHandoverDate IS NOT NULL THEN 3
        WHEN SapSeDate IS NOT NULL THEN 2
        WHEN TechHandoverDate IS NOT NULL THEN 1
        ELSE 0 END) VIRTUAL,
    StageDate TEXT GENERATED ALWAYS AS (COALESCE(AccountHandoverDate, SapSeDate, TechHandoverDate, InvoiceDate)) VIRTUAL
);
CREATE INDEX IF NOT EXISTS IX_ServiceEntry_Stage ON ServiceEntry(Stage, SrNo);
CREATE INDEX IF NOT EXISTS IX_ServiceEntry_Po ON ServiceEntry(PoNo COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS IX_ServiceEntry_Vendor ON ServiceEntry(Vendor COLLATE NOCASE);

-- v10: freeform notes. Body is RTF (see NoteEditorHandler); Snippet is the first plain-text chars,
-- kept for the list so bodies never load until a note is opened. New table only - no migration.
CREATE TABLE IF NOT EXISTS Note (
    Id         TEXT PRIMARY KEY,
    Title      TEXT NOT NULL DEFAULT '',
    Body       TEXT NOT NULL DEFAULT '',
    Format     TEXT NOT NULL DEFAULT 'rtf',
    Snippet    TEXT,
    Pinned     INTEGER NOT NULL DEFAULT 0,
    SortOrder  INTEGER NOT NULL DEFAULT 0,
    CreatedAt  TEXT NOT NULL,
    UpdatedAt  TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_Note_Order ON Note(Pinned, SortOrder);

-- v11: a note can link many PRs / RFQs / POs, same shape as TodoTaskLink.
CREATE TABLE IF NOT EXISTS NoteLink (
    NoteId TEXT NOT NULL REFERENCES Note(Id) ON DELETE CASCADE,
    EntityType TEXT NOT NULL,
    EntityId TEXT NOT NULL,
    EntityLabel TEXT,
    PRIMARY KEY (NoteId, EntityId)
);
CREATE INDEX IF NOT EXISTS IX_NoteLink_Entity ON NoteLink(EntityId);

-- v23: one row per vendor for the Vendor box's suggestions, kept current by the triggers in
-- SqlCreateVendorTriggers. The two expression indexes are what those triggers read: a vendor's
-- most recent RFQ / PO, found without scanning either table.
CREATE TABLE IF NOT EXISTS VendorAggregate (
    VendorKey    TEXT PRIMARY KEY,
    VendorName   TEXT NOT NULL,
    Currency     TEXT NOT NULL,
    PaymentTerms TEXT NOT NULL,
    Incoterms    TEXT NOT NULL,
    VatType      TEXT NOT NULL,
    LastUsed     TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_RFQ_VendorKey ON RequestForQuotation(lower(trim(Vendor)), COALESCE(SentDate, QuoteReceivedDate, ''));
CREATE INDEX IF NOT EXISTS IX_PO_VendorKey ON PurchaseOrder(lower(trim(Vendor)), COALESCE(Date, ''));

-- v25: the Suppliers page. What was spent with each vendor, per currency, kept by the same vendor
-- triggers and read from the covering index below without touching the table. Contact details are
-- typed by the user, so they live apart from the trigger-built rows that are rebuilt on every write.
CREATE TABLE IF NOT EXISTS VendorSpend (
    VendorKey TEXT NOT NULL,
    Currency  TEXT NOT NULL,
    Total     REAL NOT NULL,
    PRIMARY KEY (VendorKey, Currency)
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS VendorContact (
    VendorKey TEXT PRIMARY KEY,
    Email     TEXT NOT NULL DEFAULT '',
    Notes     TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS IX_PO_VendorSpend ON PurchaseOrder(lower(trim(Vendor)), Currency, Value);

-- v26: the Items side of the Suppliers page. One row per item name ever quoted or ordered, kept by
-- the triggers in SqlCreateItemPriceSync. LooseKey drops spaces and punctuation, so ""Gasket 4-core""
-- and ""GASKET 4 CORE"" find each other as likely duplicates.
CREATE TABLE IF NOT EXISTS ItemAggregate (
    ItemKey   TEXT PRIMARY KEY,
    ItemName  TEXT NOT NULL,
    LooseKey  TEXT NOT NULL,
    LineCount INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_ItemAggregate_Loose ON ItemAggregate(LooseKey);
-- ""Treat as one item"": AliasKey's lines count as CanonicalKey's everywhere on the page.
CREATE TABLE IF NOT EXISTS ItemAlias (
    AliasKey     TEXT PRIMARY KEY,
    CanonicalKey TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_ItemAlias_Canonical ON ItemAlias(CanonicalKey);
-- A note on a stretch of months for one item (""Red Sea freight""), shown on its price chart.
CREATE TABLE IF NOT EXISTS ItemNote (
    Id        TEXT PRIMARY KEY,
    ItemKey   TEXT NOT NULL,
    FromMonth TEXT NOT NULL,
    ToMonth   TEXT NOT NULL,
    Text      TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_ItemNote_Item ON ItemNote(ItemKey);
";

        // Every linkable entity - the PR / RFQ / PO rows a task or a note can point at - unordered
        // and unfiltered. Never run on its own: the two queries below wrap it, and both bound their
        // result. Tasks and Notes each used to materialise this whole union and hold it for the
        // app's lifetime - measured at ~48MB per copy on a 20,000-PR database, for a picker that
        // shows a dozen rows at a time.
        private const string SqlLinkTargetUnion = @"
SELECT 'PR' AS T, Id, PrNo || ' — ' || COALESCE(NULLIF(Description,''), 'PR') AS L, CreatedAt AS Ord
FROM PurchaseRequisition WHERE ParentPrId IS NULL
UNION ALL
SELECT 'RFQ', r.Id, COALESCE(NULLIF(r.RfqNo,''), 'RFQ') || ' — ' || COALESCE(NULLIF(r.Vendor,''), 'vendor'),
       (SELECT CreatedAt FROM PurchaseRequisition WHERE Id = r.PrId)
FROM RequestForQuotation r
UNION ALL
SELECT 'PO', p.Id, COALESCE(NULLIF(p.PoNo,''), 'PO') || ' — ' || COALESCE(NULLIF(p.Vendor,''), 'vendor'),
       (SELECT CreatedAt FROM PurchaseRequisition WHERE Id = p.PrId)
FROM PurchaseOrder p";

        /// <summary>What the link picker types against: matches on the label, newest first, capped.</summary>
        public const string SqlLinkTargetSearch = @"
SELECT T, Id, L FROM (" + SqlLinkTargetUnion + @")
WHERE L LIKE @q ESCAPE '\'
ORDER BY Ord DESC
LIMIT @limit;";

        /// <summary>Labels for links a task or note already holds. The id parameters are built by the
        /// caller; never inlined as literals.</summary>
        public const string SqlLinkTargetsByIdsTemplate = @"
SELECT T, Id, L FROM (" + SqlLinkTargetUnion + @")
WHERE Id IN ({0});";
        /// <summary>The eligible-line join every material figure is computed from. Raw and Packing
        /// Material PRs only, matching what the tab shows.</summary>
        private const string SqlEligibleMaterialLines = @"
FROM PurchaseOrderItem poi
JOIN PurchaseOrder po ON poi.PoId = po.Id
JOIN PurchaseRequisition pr ON po.PrId = pr.Id
WHERE pr.PrType IN ('Raw Material', 'Packing Material')";

        /// <summary>One aggregate row per material, computed fresh. Append a key filter to scope it.</summary>
        private const string SqlComputeMaterialAggregates = @"
SELECT lower(TRIM(poi.ItemName)) AS K,
       TRIM(poi.ItemName) AS N,
       COUNT(*) AS C,
       COALESCE(SUM(poi.Quantity), 0) AS O,
       COALESCE(SUM((SELECT COALESCE(SUM(Quantity), 0) FROM PoItemCallOff WHERE PoItemId = poi.Id)), 0) AS CO,
       MIN(COALESCE(NULLIF(poi.Unit, ''), 'pcs')) AS U,
       MAX(COALESCE(po.Date, '')) AS LA
" + SqlEligibleMaterialLines;

        /// <summary>Rebuilds every material's aggregate. Used on first migration and by the
        /// restructure operations, which move POs between PRs in bulk.</summary>
        public const string SqlRebuildAllMaterialAggregates = @"
DELETE FROM MaterialAggregate;
INSERT INTO MaterialAggregate (MaterialKey, MaterialName, LineCount, TotalOrdered, TotalCalledOff, Unit, LastActivity)
" + SqlComputeMaterialAggregates + @"
GROUP BY K
" + SqlMaterialAggregateUpsert + ";";

        /// <summary>Last writer wins, instead of the insert failing.
        ///
        /// The refresh below is a DELETE followed by an INSERT, and most callers run it with no
        /// transaction around the pair. Two of them overlapping - which is all it takes for two
        /// save paths to fire at once - interleaves as delete, delete, insert, insert, and the
        /// second insert hit "UNIQUE constraint failed: MaterialAggregate.MaterialKey" and put an
        /// error dialog in front of the user for nothing. Every writer recomputes the same row from
        /// the same live data, so overwriting is not just safe here, it is the correct answer.</summary>
        private const string SqlMaterialAggregateUpsert = @"
ON CONFLICT(MaterialKey) DO UPDATE SET
    MaterialName   = excluded.MaterialName,
    LineCount      = excluded.LineCount,
    TotalOrdered   = excluded.TotalOrdered,
    TotalCalledOff = excluded.TotalCalledOff,
    Unit           = excluded.Unit,
    LastActivity   = excluded.LastActivity";

        /// <summary>The two halves of the refresh, kept separately so a test can run just the write
        /// half twice and prove the upsert above actually holds. Both take the caller's parameter
        /// list as `{0}`.</summary>
        public const string SqlRefreshMaterialAggregatesDeleteTemplate =
            "DELETE FROM MaterialAggregate WHERE MaterialKey IN ({0});";

        public const string SqlRefreshMaterialAggregatesInsertTemplate = @"
INSERT INTO MaterialAggregate (MaterialKey, MaterialName, LineCount, TotalOrdered, TotalCalledOff, Unit, LastActivity)
" + SqlComputeMaterialAggregates + @"
  AND lower(TRIM(poi.ItemName)) IN ({0})
GROUP BY K
" + SqlMaterialAggregateUpsert + ";";

        /// <summary>Recomputes only the given material keys - `{0}` is the caller's parameter list.
        /// A key with no eligible lines left simply loses its row, which is what the DELETE is for.</summary>
        public const string SqlRefreshMaterialAggregatesTemplate =
            SqlRefreshMaterialAggregatesDeleteTemplate + SqlRefreshMaterialAggregatesInsertTemplate;

        /// <summary>v14 repair: reattach quote lines that were never given a PR line to point at.
        ///
        /// Merging PRs used to copy quote lines without their PrItemId, so every quote on every
        /// merged PR was orphaned and could only be found again by matching its item text. On a
        /// merged PR that is exactly the case that breaks: two source PRs asking for the same item
        /// leave two PR lines with identical names, and the text match returned the first one to
        /// both quote lines - so a 12 NOS line and a 33 NOS line both read 12, and the PO wizard
        /// refused the order as over-allocated.
        ///
        /// The pairing rule matches PrLineMatcher exactly: a PR line already spoken for by a linked
        /// quote line on the same RFQ is off the table, and the rest are handed out one-to-one in
        /// SortOrder. Row numbers on both sides are compared, so the Nth unlinked quote line of a
        /// name takes the Nth free PR line of that name.
        ///
        /// The pairs are materialised into an indexed temp table first, and only then joined back.
        /// Expressing the same thing as a correlated subquery on the UPDATE re-evaluated both window
        /// functions over the whole table for every candidate row: 187 seconds at 20,000 PRs against
        /// 4 seconds this way, for byte-identical results - and that gap grows with the row count.</summary>
        public const string SqlRelinkOrphanedRfqItems = @"
CREATE TEMP TABLE IF NOT EXISTS _relink_rfq (RfqItemId TEXT PRIMARY KEY, PrItemId TEXT NOT NULL);
DELETE FROM _relink_rfq;

INSERT OR IGNORE INTO _relink_rfq (RfqItemId, PrItemId)
WITH free_pr AS (
    SELECT r.Id AS RfqId, p.Id AS PrItemId, lower(TRIM(p.ItemName)) AS Nm,
           ROW_NUMBER() OVER (PARTITION BY r.Id, lower(TRIM(p.ItemName)) ORDER BY p.SortOrder, p.Id) AS Rn
    FROM RequestForQuotation r
    JOIN PrItem p ON p.PrId = r.PrId
    WHERE NOT EXISTS (SELECT 1 FROM RfqItem x WHERE x.RfqId = r.Id AND x.PrItemId = p.Id)
),
loose AS (
    SELECT i.Id AS RfqItemId, i.RfqId, lower(TRIM(i.ItemName)) AS Nm,
           ROW_NUMBER() OVER (PARTITION BY i.RfqId, lower(TRIM(i.ItemName)) ORDER BY i.SortOrder, i.Id) AS Rn
    FROM RfqItem i
    WHERE i.PrItemId IS NULL AND TRIM(i.ItemName) <> ''
)
SELECT l.RfqItemId, f.PrItemId
FROM loose l
JOIN free_pr f ON f.RfqId = l.RfqId AND f.Nm = l.Nm AND f.Rn = l.Rn;

UPDATE RfqItem
SET PrItemId = (SELECT PrItemId FROM _relink_rfq WHERE RfqItemId = RfqItem.Id)
WHERE PrItemId IS NULL AND Id IN (SELECT RfqItemId FROM _relink_rfq);

DROP TABLE _relink_rfq;";

        /// <summary>v14 repair: the same reattachment for PO lines, which lost their link the same
        /// way (a PO raised from an orphaned quote copied the missing link straight through).</summary>
        public const string SqlRelinkOrphanedPoItems = @"
CREATE TEMP TABLE IF NOT EXISTS _relink_po (PoItemId TEXT PRIMARY KEY, PrItemId TEXT NOT NULL);
DELETE FROM _relink_po;

INSERT OR IGNORE INTO _relink_po (PoItemId, PrItemId)
WITH free_pr AS (
    SELECT po.Id AS PoId, p.Id AS PrItemId, lower(TRIM(p.ItemName)) AS Nm,
           ROW_NUMBER() OVER (PARTITION BY po.Id, lower(TRIM(p.ItemName)) ORDER BY p.SortOrder, p.Id) AS Rn
    FROM PurchaseOrder po
    JOIN PrItem p ON p.PrId = po.PrId
    WHERE NOT EXISTS (SELECT 1 FROM PurchaseOrderItem x WHERE x.PoId = po.Id AND x.PrItemId = p.Id)
),
loose AS (
    SELECT i.Id AS PoItemId, i.PoId, lower(TRIM(i.ItemName)) AS Nm,
           ROW_NUMBER() OVER (PARTITION BY i.PoId, lower(TRIM(i.ItemName)) ORDER BY i.SortOrder, i.Id) AS Rn
    FROM PurchaseOrderItem i
    WHERE i.PrItemId IS NULL AND TRIM(i.ItemName) <> ''
)
SELECT l.PoItemId, f.PrItemId
FROM loose l
JOIN free_pr f ON f.PoId = l.PoId AND f.Nm = l.Nm AND f.Rn = l.Rn;

UPDATE PurchaseOrderItem
SET PrItemId = (SELECT PrItemId FROM _relink_po WHERE PoItemId = PurchaseOrderItem.Id)
WHERE PrItemId IS NULL AND Id IN (SELECT PoItemId FROM _relink_po);

DROP TABLE _relink_po;";

        /// <summary>v14 repair: give combined POs the line items they were never written.
        ///
        /// A combined PO stored money and nothing else, so its PRs stayed "Unordered" for ever and
        /// the Raw &amp; Packing tab never saw the quantity. The lines are derived exactly as the
        /// fixed code now derives them - from the quote the PO is linked to - so a repaired PO and a
        /// newly raised one agree. Deliberately narrowed to combined POs (CombinedPrs non-empty)
        /// with no lines at all: a single-PO row with no items is a lump-sum order or one the user
        /// emptied on purpose, and must not have items invented for it.</summary>
        public const string SqlBackfillCombinedPoItems = @"
INSERT INTO PurchaseOrderItem (Id, PoId, PrItemId, RfqItemId, ItemName, Quantity, Unit, UnitPrice, Discount, LineTotal, SortOrder)
SELECT lower(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-4' || substr(hex(randomblob(2)), 2)
            || '-a' || substr(hex(randomblob(2)), 2) || '-' || hex(randomblob(6))),
       po.Id,
       ri.PrItemId,
       ri.Id,
       ri.ItemName,
       ri.Quantity,
       COALESCE(NULLIF(ri.Unit, ''), 'pcs'),
       ri.QuotedUnitPrice,
       ri.Discount,
       ri.Quantity * MAX(0, COALESCE(ri.QuotedUnitPrice, 0) - COALESCE(ri.Discount, 0)),
       ri.SortOrder
FROM PurchaseOrder po
JOIN RfqItem ri ON ri.RfqId = po.LinkedRfqId
WHERE COALESCE(po.CombinedPrs, '') <> ''
  AND po.LinkedRfqId IS NOT NULL
  AND ri.IsQuoted = 1
  AND TRIM(ri.ItemName) <> ''
  AND NOT EXISTS (SELECT 1 FROM PurchaseOrderItem x WHERE x.PoId = po.Id);";

        /// <summary>The material keys a PR's PO items currently name. Captured before a write so the
        /// materials a rename or delete moves rows *away from* are recomputed too.</summary>
        public const string SqlMaterialKeysForPr = @"
SELECT DISTINCT lower(TRIM(poi.ItemName))
FROM PurchaseOrderItem poi
JOIN PurchaseOrder po ON poi.PoId = po.Id
WHERE po.PrId = @PrId;";

        /// <summary>The material key one PO item names.</summary>
        public const string SqlMaterialKeyForPoItem =
            "SELECT lower(TRIM(ItemName)) FROM PurchaseOrderItem WHERE Id = @PoItemId;";

        /// <summary>Rows where the stored aggregate disagrees with a fresh computation, in either
        /// direction - a stale row, a missing one, or one that should no longer exist. Must always be
        /// 0; see DatabaseSelfCheck. This is the same guard SqlStaleSearchRowCount provides for the
        /// search column, and for the same reason: a missed write path is otherwise silent.</summary>
        public const string SqlStaleMaterialAggregateCount = @"
SELECT
    (SELECT COUNT(*) FROM (
        SELECT K, N, C, O, CO FROM (" + SqlComputeMaterialAggregates + @" GROUP BY K)
        EXCEPT
        SELECT MaterialKey, MaterialName, LineCount, TotalOrdered, TotalCalledOff FROM MaterialAggregate
    ))
    +
    (SELECT COUNT(*) FROM (
        SELECT MaterialKey, MaterialName, LineCount, TotalOrdered, TotalCalledOff FROM MaterialAggregate
        EXCEPT
        SELECT K, N, C, O, CO FROM (" + SqlComputeMaterialAggregates + @" GROUP BY K)
    ));";

        // ---- VendorAggregate (v23): one row per vendor, for the Vendor box's suggestions ----------
        //
        // Unlike MaterialAggregate this is kept current by triggers, not by the write paths: a vendor
        // name lives on RequestForQuotation and PurchaseOrder rows, and those are written from a dozen
        // places (single and batch saves, merge, split, shared RFQs, combined POs, cascading deletes).
        // A trigger fires on every one of them, including ones added later.
        //
        // The key is lower(trim(Vendor)), so "DELL " and "Dell" are one vendor. Each row carries the
        // spelling and the terms of that vendor's most recent RFQ (currency and VAT fall back to the
        // most recent PO for a vendor only ever ordered from), and when it was last used.

        private const string VendorKeyOfRfq = "lower(trim(Vendor))";
        private const string RfqDate = "COALESCE(SentDate, QuoteReceivedDate, '')";
        private const string PoDate = "COALESCE(Date, '')";

        private const string VendorAggregateColumns =
            "(VendorKey, VendorName, Currency, PaymentTerms, Incoterms, VatType, LastUsed)";

        /// <summary>The VendorAggregate rows for the keys <paramref name="keysSelect"/> yields (one
        /// column, VendorKey). The "latest row" lookups read the two expression indexes below.</summary>
        private static string SqlComputeVendorRows(string keysSelect) => $@"
SELECT k.VendorKey,
       CASE WHEN r.rowid IS NULL OR COALESCE(p.Date, '') > COALESCE(r.SentDate, r.QuoteReceivedDate, '')
            THEN trim(p.Vendor) ELSE trim(r.Vendor) END,
       COALESCE(NULLIF(r.Currency, ''), NULLIF(p.Currency, ''), 'AED'),
       COALESCE(r.PaymentTerms, ''),
       COALESCE(r.Incoterms, ''),
       COALESCE(NULLIF(r.VatType, ''), NULLIF(p.VatType, ''), '5%'),
       max(COALESCE(r.SentDate, r.QuoteReceivedDate, ''), COALESCE(p.Date, ''))
FROM ({keysSelect}) AS k
LEFT JOIN RequestForQuotation AS r ON r.rowid =
    (SELECT rowid FROM RequestForQuotation WHERE {VendorKeyOfRfq} = k.VendorKey ORDER BY {RfqDate} DESC, rowid DESC LIMIT 1)
LEFT JOIN PurchaseOrder AS p ON p.rowid =
    (SELECT rowid FROM PurchaseOrder WHERE {VendorKeyOfRfq} = k.VendorKey ORDER BY {PoDate} DESC, rowid DESC LIMIT 1)
WHERE k.VendorKey <> '' AND (r.rowid IS NOT NULL OR p.rowid IS NOT NULL)";

        private const string SqlAllVendorKeys =
            "SELECT lower(trim(Vendor)) AS VendorKey FROM RequestForQuotation UNION SELECT lower(trim(Vendor)) FROM PurchaseOrder";

        /// <summary>Trigger body: recompute one vendor's row. <paramref name="condition"/> skips it
        /// (an update that did not change the vendor has no old key to refresh).</summary>
        private static string SqlRefreshVendor(string keyExpr, string condition = "1") => $@"
    DELETE FROM VendorAggregate WHERE VendorKey = {keyExpr} AND {condition};
    INSERT INTO VendorAggregate {VendorAggregateColumns}
    {SqlComputeVendorRows($"SELECT {keyExpr} AS VendorKey WHERE {condition}")};
    DELETE FROM VendorSpend WHERE VendorKey = {keyExpr} AND {condition};
    INSERT INTO VendorSpend (VendorKey, Currency, Total)
    SELECT {keyExpr}, {SpendCurrency}, SUM(COALESCE(Value, 0)) FROM PurchaseOrder
    WHERE lower(trim(Vendor)) = {keyExpr} AND {keyExpr} <> '' AND {condition} GROUP BY 2;";

        private const string SpendCurrency = "COALESCE(NULLIF(Currency, ''), 'AED')";

        /// <summary>Every vendor's spend per currency, from the covering index.</summary>
        private const string SqlComputeAllVendorSpend =
            "SELECT lower(trim(Vendor)) AS k, " + SpendCurrency + " AS c, SUM(COALESCE(Value, 0)) AS t FROM PurchaseOrder " +
            "WHERE lower(trim(Vendor)) <> '' GROUP BY 1, 2";

        private const string OldKey = "lower(trim(OLD.Vendor))";
        private const string NewKey = "lower(trim(NEW.Vendor))";
        private const string OnlyIfVendorChanged = "lower(trim(OLD.Vendor)) IS NOT lower(trim(NEW.Vendor))";

        /// <summary>Dropped and re-created on every schema upgrade, so a database always carries the
        /// current definition.</summary>
        public static readonly string SqlCreateVendorTriggers = $@"
DROP TRIGGER IF EXISTS TR_Rfq_Vendor_Insert;
DROP TRIGGER IF EXISTS TR_Rfq_Vendor_Delete;
DROP TRIGGER IF EXISTS TR_Rfq_Vendor_Update;
DROP TRIGGER IF EXISTS TR_Po_Vendor_Insert;
DROP TRIGGER IF EXISTS TR_Po_Vendor_Delete;
DROP TRIGGER IF EXISTS TR_Po_Vendor_Update;

CREATE TRIGGER TR_Rfq_Vendor_Insert AFTER INSERT ON RequestForQuotation
BEGIN {SqlRefreshVendor(NewKey)}
END;
CREATE TRIGGER TR_Rfq_Vendor_Delete AFTER DELETE ON RequestForQuotation
BEGIN {SqlRefreshVendor(OldKey)}
END;
-- Saves rewrite every column, so only a real change to what the row feeds is worth a refresh.
CREATE TRIGGER TR_Rfq_Vendor_Update AFTER UPDATE OF Vendor, Currency, PaymentTerms, Incoterms, VatType, SentDate, QuoteReceivedDate ON RequestForQuotation
WHEN OLD.Vendor IS NOT NEW.Vendor OR OLD.Currency IS NOT NEW.Currency OR OLD.PaymentTerms IS NOT NEW.PaymentTerms
  OR OLD.Incoterms IS NOT NEW.Incoterms OR OLD.VatType IS NOT NEW.VatType
  OR OLD.SentDate IS NOT NEW.SentDate OR OLD.QuoteReceivedDate IS NOT NEW.QuoteReceivedDate
BEGIN {SqlRefreshVendor(OldKey, OnlyIfVendorChanged)} {SqlRefreshVendor(NewKey)}
END;

CREATE TRIGGER TR_Po_Vendor_Insert AFTER INSERT ON PurchaseOrder
BEGIN {SqlRefreshVendor(NewKey)}
END;
CREATE TRIGGER TR_Po_Vendor_Delete AFTER DELETE ON PurchaseOrder
BEGIN {SqlRefreshVendor(OldKey)}
END;
CREATE TRIGGER TR_Po_Vendor_Update AFTER UPDATE OF Vendor, Currency, VatType, Date, Value ON PurchaseOrder
WHEN OLD.Vendor IS NOT NEW.Vendor OR OLD.Currency IS NOT NEW.Currency OR OLD.VatType IS NOT NEW.VatType OR OLD.Date IS NOT NEW.Date
  OR OLD.Value IS NOT NEW.Value
BEGIN {SqlRefreshVendor(OldKey, OnlyIfVendorChanged)} {SqlRefreshVendor(NewKey)}
END;";

        public static readonly string SqlRebuildAllVendorAggregates = $@"
DELETE FROM VendorAggregate;
INSERT INTO VendorAggregate {VendorAggregateColumns}
{SqlComputeVendorRows(SqlAllVendorKeys)};
DELETE FROM VendorSpend;
INSERT INTO VendorSpend (VendorKey, Currency, Total) {SqlComputeAllVendorSpend};";

        /// <summary>Rows where VendorAggregate disagrees with a fresh computation, either way. Must
        /// always be 0 - asserted by DatabaseSelfCheck and after every procurement-flow phase.</summary>
        public static readonly string SqlStaleVendorAggregateCount = $@"
SELECT
    (SELECT COUNT(*) FROM (SELECT * FROM VendorAggregate EXCEPT {SqlComputeVendorRows(SqlAllVendorKeys)}))
    +
    (SELECT COUNT(*) FROM ({SqlComputeVendorRows(SqlAllVendorKeys)} EXCEPT SELECT * FROM VendorAggregate))
    +
    (SELECT COUNT(*) FROM (SELECT VendorKey, Currency, round(Total, 4) FROM VendorSpend
                           EXCEPT SELECT k, c, round(t, 4) FROM ({SqlComputeAllVendorSpend})))
    +
    (SELECT COUNT(*) FROM (SELECT k, c, round(t, 4) FROM ({SqlComputeAllVendorSpend})
                           EXCEPT SELECT VendorKey, Currency, round(Total, 4) FROM VendorSpend));";

        /// <summary>The Vendor box's suggestions: names containing what was typed, names starting with
        /// it first, then most recently used. '!' escapes LIKE's wildcards in the typed text.</summary>
        public const string SqlSearchVendors = @"
SELECT VendorName, Currency, PaymentTerms, Incoterms, VatType, LastUsed
FROM VendorAggregate
WHERE VendorName LIKE '%' || @Text || '%' ESCAPE '!'
ORDER BY (VendorName LIKE @Text || '%' ESCAPE '!') DESC, LastUsed DESC, VendorName
LIMIT @Limit;";

        // ---- Last price paid (v24): the newest PO line for an item ------------------------------
        //
        // "Newest" is by the PO's date, which lives on PurchaseOrder - so ordering an item's lines by
        // it meant reading and sorting every line of that item: 10 ms a line at 20,000 PRs for a
        // common item, half a second at a million. PurchaseOrderItem.PoDate carries the PO's date,
        // kept in step by the triggers below, and the index on (item, PoDate) makes the newest line
        // the first one read.

        /// <summary>Run after MigrateSchemaAsync has added PoDate: the index needs the column.
        /// Triggers dropped and re-created on every upgrade, as the vendor ones are.</summary>
        public const string SqlCreatePoDateSync = @"
CREATE INDEX IF NOT EXISTS IX_PoItem_LastPrice ON PurchaseOrderItem(lower(trim(ItemName)), PoDate);

DROP TRIGGER IF EXISTS TR_PoItem_PoDate_Insert;
DROP TRIGGER IF EXISTS TR_PoItem_PoDate_Move;
DROP TRIGGER IF EXISTS TR_Po_Date_ToItems;

CREATE TRIGGER TR_PoItem_PoDate_Insert AFTER INSERT ON PurchaseOrderItem
BEGIN
    UPDATE PurchaseOrderItem SET PoDate = COALESCE((SELECT Date FROM PurchaseOrder WHERE Id = NEW.PoId), '') WHERE rowid = NEW.rowid;
END;
CREATE TRIGGER TR_PoItem_PoDate_Move AFTER UPDATE OF PoId ON PurchaseOrderItem WHEN OLD.PoId IS NOT NEW.PoId
BEGIN
    UPDATE PurchaseOrderItem SET PoDate = COALESCE((SELECT Date FROM PurchaseOrder WHERE Id = NEW.PoId), '') WHERE rowid = NEW.rowid;
END;
CREATE TRIGGER TR_Po_Date_ToItems AFTER UPDATE OF Date ON PurchaseOrder WHEN OLD.Date IS NOT NEW.Date
BEGIN
    UPDATE PurchaseOrderItem SET PoDate = COALESCE(NEW.Date, '') WHERE PoId = NEW.Id;
END;";

        public const string SqlBackfillPoDate =
            "UPDATE PurchaseOrderItem SET PoDate = COALESCE((SELECT Date FROM PurchaseOrder WHERE Id = PoId), '');";

        /// <summary>PO lines whose PoDate disagrees with their PO. Must always be 0.</summary>
        public const string SqlStalePoDateCount = @"
SELECT COUNT(*) FROM PurchaseOrderItem AS i
WHERE i.PoDate IS NOT COALESCE((SELECT Date FROM PurchaseOrder WHERE Id = i.PoId), '');";

        // ---- Price history (v26): the Suppliers & Items page ------------------------------------
        //
        // A quote line's date and currency live on its RFQ, so "one item's quotes" had to read every
        // line of the item and look each one's RFQ up: 1.3 s for 25 items at 20,000 PRs. RfqItem
        // carries QuoteDate and QuoteCurrency, kept by triggers the way PoDate is, and IX_RfqItem_Cover
        // holds everything a market price needs, so it is read from the index alone (0.1 s).

        private const string RfqDateOf = "COALESCE((SELECT COALESCE(QuoteReceivedDate, SentDate) FROM RequestForQuotation WHERE Id = {0}), '')";
        /// <summary>The RFQ's currency, 'AED' when blank - the same default the rest of the app uses.</summary>
        private const string RfqCurrencyOf = "COALESCE((SELECT COALESCE(NULLIF(trim(Currency), ''), 'AED') FROM RequestForQuotation WHERE Id = {0}), 'AED')";
        /// <summary>A quote line's own currency, else its RFQ's (v30: a line can carry its own).</summary>
        private static string LineCurrencyOf(string line, string rfqId) =>
            $"COALESCE(NULLIF(trim({line}.Currency), ''), {string.Format(RfqCurrencyOf, rfqId)})";
        private const string LooseKeyOf =
            "replace(replace(replace(replace(replace(replace(replace(replace(lower(trim({0})),' ',''),'-',''),'_',''),'.',''),'/',''),',',''),'(',''),')','')";

        /// <summary>Trigger body: one more (or one fewer) line naming <paramref name="name"/>.</summary>
        private static string BumpItem(string name, bool add) => add
            ? $@"
    INSERT INTO ItemAggregate (ItemKey, ItemName, LooseKey, LineCount)
    SELECT lower(trim({name})), trim({name}), {string.Format(LooseKeyOf, name)}, 1 WHERE lower(trim({name})) <> ''
    ON CONFLICT(ItemKey) DO UPDATE SET LineCount = LineCount + 1;"
            : $@"
    UPDATE ItemAggregate SET LineCount = LineCount - 1 WHERE ItemKey = lower(trim({name}));
    DELETE FROM ItemAggregate WHERE ItemKey = lower(trim({name})) AND LineCount <= 0;";

        private const string AllItemLines = "SELECT ItemName FROM RfqItem UNION ALL SELECT ItemName FROM PurchaseOrderItem";

        /// <summary>Run after MigrateSchemaAsync has added QuoteDate. Triggers dropped and re-created
        /// on every upgrade.</summary>
        public static readonly string SqlCreateItemPriceSync = $@"
DROP INDEX IF EXISTS IX_RfqItem_Price;
CREATE INDEX IF NOT EXISTS IX_RfqItem_Cover ON RfqItem(lower(trim(ItemName)), QuoteDate, QuoteCurrency, IsQuoted, QuotedUnitPrice, Discount);

DROP TRIGGER IF EXISTS TR_RfqItem_Date_Insert;
DROP TRIGGER IF EXISTS TR_RfqItem_Date_Move;
DROP TRIGGER IF EXISTS TR_Rfq_Date_ToItems;
DROP TRIGGER IF EXISTS TR_RfqItem_Currency;
DROP TRIGGER IF EXISTS TR_RfqItem_Agg_Insert;
DROP TRIGGER IF EXISTS TR_RfqItem_Agg_Delete;
DROP TRIGGER IF EXISTS TR_RfqItem_Agg_Rename;
DROP TRIGGER IF EXISTS TR_PoItem_Agg_Insert;
DROP TRIGGER IF EXISTS TR_PoItem_Agg_Delete;
DROP TRIGGER IF EXISTS TR_PoItem_Agg_Rename;

CREATE TRIGGER TR_RfqItem_Date_Insert AFTER INSERT ON RfqItem
BEGIN
    UPDATE RfqItem SET QuoteDate = {string.Format(RfqDateOf, "NEW.RfqId")}, QuoteCurrency = {LineCurrencyOf("NEW", "NEW.RfqId")} WHERE rowid = NEW.rowid;
END;
CREATE TRIGGER TR_RfqItem_Date_Move AFTER UPDATE OF RfqId ON RfqItem WHEN OLD.RfqId IS NOT NEW.RfqId
BEGIN
    UPDATE RfqItem SET QuoteDate = {string.Format(RfqDateOf, "NEW.RfqId")}, QuoteCurrency = {LineCurrencyOf("NEW", "NEW.RfqId")} WHERE rowid = NEW.rowid;
END;
CREATE TRIGGER TR_RfqItem_Currency AFTER UPDATE OF Currency ON RfqItem WHEN OLD.Currency IS NOT NEW.Currency
BEGIN
    UPDATE RfqItem SET QuoteCurrency = {LineCurrencyOf("NEW", "NEW.RfqId")} WHERE rowid = NEW.rowid;
END;
CREATE TRIGGER TR_Rfq_Date_ToItems AFTER UPDATE OF SentDate, QuoteReceivedDate, Currency ON RequestForQuotation
WHEN COALESCE(OLD.QuoteReceivedDate, OLD.SentDate, '') IS NOT COALESCE(NEW.QuoteReceivedDate, NEW.SentDate, '')
  OR OLD.Currency IS NOT NEW.Currency
BEGIN
    UPDATE RfqItem SET QuoteDate = COALESCE(NEW.QuoteReceivedDate, NEW.SentDate, ''),
                       QuoteCurrency = COALESCE(NULLIF(trim(Currency), ''), NULLIF(trim(NEW.Currency), ''), 'AED') WHERE RfqId = NEW.Id;
END;

CREATE TRIGGER TR_RfqItem_Agg_Insert AFTER INSERT ON RfqItem
BEGIN {BumpItem("NEW.ItemName", true)}
END;
CREATE TRIGGER TR_RfqItem_Agg_Delete AFTER DELETE ON RfqItem
BEGIN {BumpItem("OLD.ItemName", false)}
END;
CREATE TRIGGER TR_RfqItem_Agg_Rename AFTER UPDATE OF ItemName ON RfqItem WHEN OLD.ItemName IS NOT NEW.ItemName
BEGIN {BumpItem("OLD.ItemName", false)} {BumpItem("NEW.ItemName", true)}
END;
CREATE TRIGGER TR_PoItem_Agg_Insert AFTER INSERT ON PurchaseOrderItem
BEGIN {BumpItem("NEW.ItemName", true)}
END;
CREATE TRIGGER TR_PoItem_Agg_Delete AFTER DELETE ON PurchaseOrderItem
BEGIN {BumpItem("OLD.ItemName", false)}
END;
CREATE TRIGGER TR_PoItem_Agg_Rename AFTER UPDATE OF ItemName ON PurchaseOrderItem WHEN OLD.ItemName IS NOT NEW.ItemName
BEGIN {BumpItem("OLD.ItemName", false)} {BumpItem("NEW.ItemName", true)}
END;";

        /// <summary>v28: RFQ order within a PR (drag to reorder). Numbers the existing RFQs in the order
        /// they have always been shown - the order they were written - so nothing moves on upgrade.</summary>
        public const string SqlBackfillRfqSortOrder = @"
UPDATE RequestForQuotation SET SortOrder = (
    SELECT COUNT(*) FROM RequestForQuotation AS r2
    WHERE r2.PrId = RequestForQuotation.PrId AND r2.rowid < RequestForQuotation.rowid);";

        /// <summary>The next position at the bottom of a PR's RFQs - a new RFQ always goes last.</summary>
        public const string SqlNextRfqSortOrder =
            "COALESCE((SELECT MAX(SortOrder) + 1 FROM RequestForQuotation WHERE PrId = @PrId), 0)";

        public static readonly string SqlBackfillItemPrices = $@"
UPDATE RfqItem SET QuoteDate = {string.Format(RfqDateOf, "RfqId")}, QuoteCurrency = {LineCurrencyOf("RfqItem", "RfqId")};
DELETE FROM ItemAggregate;
INSERT INTO ItemAggregate (ItemKey, ItemName, LooseKey, LineCount)
SELECT lower(trim(ItemName)), max(trim(ItemName)), {string.Format(LooseKeyOf, "max(ItemName)")}, COUNT(*)
FROM ({AllItemLines}) WHERE lower(trim(ItemName)) <> '' GROUP BY 1;";

        /// <summary>Quote lines whose QuoteDate or QuoteCurrency disagrees with their RFQ, plus items whose line count
        /// disagrees with a fresh count (either way). Must always be 0.</summary>
        public static readonly string SqlStaleItemPriceCount = $@"
SELECT
    (SELECT COUNT(*) FROM RfqItem AS i WHERE i.QuoteDate IS NOT {string.Format(RfqDateOf, "i.RfqId")}
                                            OR i.QuoteCurrency IS NOT {LineCurrencyOf("i", "i.RfqId")})
    +
    (SELECT COUNT(*) FROM (SELECT ItemKey, LineCount FROM ItemAggregate
        EXCEPT SELECT lower(trim(ItemName)), COUNT(*) FROM ({AllItemLines}) WHERE lower(trim(ItemName)) <> '' GROUP BY 1))
    +
    (SELECT COUNT(*) FROM (SELECT lower(trim(ItemName)), COUNT(*) FROM ({AllItemLines}) WHERE lower(trim(ItemName)) <> '' GROUP BY 1
        EXCEPT SELECT ItemKey, LineCount FROM ItemAggregate));";

        /// <summary>The newest priced PO line for one item name (capitals and outer spaces ignored),
        /// leaving out the requisitions in {0} - a quote's own PR must not supply its own "last price".
        /// Net of the line's per-unit discount: what was actually paid.</summary>
        public const string SqlLastPaidPriceTemplate = @"
SELECT max(0, i.UnitPrice - COALESCE(i.Discount, 0)), COALESCE(NULLIF(trim(i.Currency), ''), po.Currency), po.Date, po.PoNo, po.Vendor
FROM PurchaseOrderItem AS i
JOIN PurchaseOrder AS po ON po.Id = i.PoId
WHERE lower(trim(i.ItemName)) = lower(trim(@Name)) AND i.UnitPrice > 0 AND po.PrId NOT IN ({0})
ORDER BY i.PoDate DESC, i.rowid DESC
LIMIT 1;";
    }
}
