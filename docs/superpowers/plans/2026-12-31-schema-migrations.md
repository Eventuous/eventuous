# Schema Versions and Migrations Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The SQL Server, PostgreSQL and SQLite stores record a schema version, run numbered migrations once, and refuse to start on an outdated database.

**Architecture:** An internal runner in `Eventuous.Sql.Base` loads the scripts, takes a lock, runs missing migrations and then all routines in one transaction. Each store supplies a small subclass with its lock and catalog queries. `SchemaInitializer` either migrates or checks the version.

**Tech Stack:** .NET 10/11, ADO.NET, Microsoft.Data.SqlClient, Npgsql, Microsoft.Data.Sqlite, TUnit, Testcontainers

**Spec:** `docs/superpowers/specs/2026-12-31-schema-migrations-design.md`

## Global Constraints

- No new package dependencies.
- `Schema.CreateSchema` keeps its signature in each store.
- `0001_Baseline.sql` is the current `1_Schema.sql` with all its upgrade checks, plus the version table.
- Every change to a script needs a new migration.
- Each migration script inserts its own version row.
- Every await in library code uses `.NoContext()`. Tests don't use it.
- `Eventuous.Sql.Base` is AOT compatible. Don't add reflection beyond `GetManifestResourceNames` and `GetManifestResourceStream`.
- Check warnings with `rtk proxy dotnet build`; the target is 0.
- Select tests with `-- --treenode-filter "/*/<namespace>/<class>/*"`. `--filter` runs no tests.
- SQL Server tests are excluded on macOS. Don't report them as passed unless they ran. `ExcludeOnMacOs.cs` can be commented out for a local run, but never committed that way.

## Review Focus

- A migration fails and SQL Server has already ended the transaction: the caller gets the SQL error, not an error from the rollback. (Task 5)
- A schema name in mixed case, such as `MyApp`: the second run finds the version table. (Tasks 2, 4, 5)
- Startup is cancelled while it waits for another instance's lock: it stops promptly and changes nothing. (Tasks 4, 5)
- The version table exists but is empty: it counts as version 0, so the baseline runs. (Task 2)
- Scripts are checked out with CRLF line endings: the hash test still passes. (Task 1)

## Files

| File | Responsibility |
|---|---|
| `src/Relational/src/Eventuous.Sql.Base/Migrations/SchemaScripts.cs` | Loads, orders and validates scripts; computes the hash |
| `src/Relational/src/Eventuous.Sql.Base/Migrations/SchemaMigrator.cs` | Rules for running migrations and checking the version |
| `src/Relational/src/Eventuous.Sql.Base/SchemaVersionException.cs` | Public error of the startup check |
| `<Store>/<Store>SchemaMigrator.cs` | Lock and catalog queries for one database |
| `<Store>/Schema.cs`, `SchemaInitializer.cs` | Public API and startup |
| `<Store>/Scripts/Migrations`, `Scripts/Routines` | Scripts, without the old number prefix on routines |
| `<Store tests>/Legacy/0.17.1/*.sql` | Scripts of the last release, from `git show 0.17.1:<path>`, embedded in the test assembly |

---

### Task 1: Script loading

**Files:**
- Create: `src/Relational/src/Eventuous.Sql.Base/Migrations/SchemaScripts.cs`
- Modify: `src/Relational/src/Eventuous.Sql.Base/Eventuous.Sql.Base.csproj` (`InternalsVisibleTo` for `Eventuous.SqlServer`, `Eventuous.Postgresql`, `Eventuous.Sqlite`, and `Eventuous.Tests.SqlServer`, `Eventuous.Tests.Postgres`, `Eventuous.Tests.Sqlite`)
- Test: `src/Sqlite/test/Eventuous.Tests.Sqlite/Store/SchemaScriptsTests.cs`

**Interfaces:**
- Produces, in namespace `Eventuous.Sql.Base.Migrations`:

```csharp
internal record SchemaScript(string Name, string Sql);
internal record SchemaMigration(int Version, string Name, string Sql);

internal sealed class SchemaScripts {
    public SchemaScripts(IEnumerable<SchemaMigration> migrations, IEnumerable<SchemaScript> routines);
    public IReadOnlyList<SchemaMigration> Migrations { get; }  // by version
    public IReadOnlyList<SchemaScript>    Routines   { get; }  // by name, ordinal
    public int Version { get; }                                // the last migration
    public static SchemaScripts Load(Assembly assembly);
    public static SchemaScripts Parse(IEnumerable<SchemaScript> resources);  // full resource names
    public string ComputeHash();                               // SHA-256, hex
}
```

`Parse` recognizes `.Scripts.Migrations.<number>_<name>.sql` and `.Scripts.Routines.<name>.sql`. The hash covers versions, names and texts, with CRLF replaced by LF.

- [ ] **Step 1: Write the failing tests**
  - `ShouldOrderMigrationsByNumber`: resources `1_M.sql` to `10_M.sql` without leading zeros, passed in reverse. `Migrations.Select(x => x.Version)` equals `1..10` and `Version` is `10`.
  - `ShouldRejectGapsAndDuplicates`: versions `1, 3` and `1, 1` each throw `InvalidOperationException`.
  - `ShouldRejectUnknownScripts`: `Eventuous.X.Scripts.Other.sql` throws `InvalidOperationException`, so a misplaced script can't be skipped silently.
  - `ShouldIgnoreLineEndingsInHash`: the same scripts with `\n` and `\r\n` have equal hashes, and a changed word gives a different one.
- [ ] **Step 2: Run them.** `dotnet test src/Sqlite/test/Eventuous.Tests.Sqlite/Eventuous.Tests.Sqlite.csproj -f net11.0 -- --treenode-filter "/*/*/SchemaScriptsTests/*"`. Expected: doesn't compile.
- [ ] **Step 3: Implement `SchemaScripts`.**
- [ ] **Step 4: Run them again.** Expected: 4 passed.
- [ ] **Step 5: Commit** `feat(sql): load numbered schema scripts`

---

### Task 2: Runner and SQLite migrations

**Files:**
- Create: `src/Relational/src/Eventuous.Sql.Base/Migrations/SchemaMigrator.cs`, `src/Sqlite/src/Eventuous.Sqlite/SqliteSchemaMigrator.cs`
- Move: SQLite `Scripts/1_Schema.sql` to `Scripts/Migrations/0001_Baseline.sql`
- Modify: SQLite `Schema.cs`, `Eventuous.Sqlite.csproj` (embed `Scripts\**\*.sql`), test csproj (embed `Legacy\**\*.sql`)
- Test: `src/Sqlite/test/Eventuous.Tests.Sqlite/Store/SchemaMigrationTests.cs`

**Interfaces:**
- Consumes: `SchemaScripts` from Task 1.
- Produces:

```csharp
internal abstract class SchemaMigrator(string schema, SchemaScripts scripts, ILogger? log) {
    public Task Migrate(DbConnection connection, CancellationToken cancellationToken);
    // 0 without a version table or without rows in it
    public Task<int> ReadVersion(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken);

    protected abstract string VersionTable { get; }
    protected virtual  Task   AcquireLock(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken);
    protected abstract Task<bool> VersionTableExists(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken);
}
```

- Each store's `Schema` gets `internal Schema(string schema, SchemaScripts scripts) : this(schema)` for tests. The public constructor uses `SchemaScripts.Load` for its own assembly, loaded once.

`Migrate`, in one transaction: lock; read version; if it's higher than `scripts.Version`, log a warning and return; run each missing migration, and after each one check that `ReadVersion` returns its number, else throw `InvalidOperationException` naming the script; run all routines; commit. All its commands use `CommandTimeout = 0`. On failure, log the error, roll back, log but don't throw an error from the rollback, and rethrow the original.

SQLite: `BeginTransactionAsync` must take the write lock at once, so `AcquireLock` does nothing. Set `connection.DefaultTimeout = 0` before the transaction so that waiting isn't limited. Find the table in `sqlite_master` with `COLLATE NOCASE`.

Added to the SQLite baseline:

```sql
CREATE TABLE IF NOT EXISTS __schema___schema_versions (
    version INTEGER PRIMARY KEY,
    name    TEXT NOT NULL,
    applied TEXT NOT NULL DEFAULT(strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
);

INSERT OR IGNORE INTO __schema___schema_versions (version, name) VALUES (1, 'Baseline');
```

- [ ] **Step 1: Write the failing tests.** Use a temporary database file for each test. "Extra migration" means `new Schema(name, new SchemaScripts([.. loaded.Migrations, extra], loaded.Routines))`.
  - `ShouldCreateSchemaOnce`: two `CreateSchema` calls leave exactly one version row, `1, Baseline`, with an unchanged `applied`.
  - `ShouldUpgradeLegacyDatabase`: run the 0.17.1 script, insert a stream with two events, call `CreateSchema`. Both events are unchanged, the version is 1, and the store can append a third.
  - `ShouldRunNewMigrationOnce`: the extra migration 2 creates table `x` without `IF NOT EXISTS`. Two calls succeed and the version is 2.
  - `ShouldRollBackFailedMigration`: migration 2 creates table `x`, records its row, then runs invalid SQL. `CreateSchema` throws `SqliteException`, `x` doesn't exist and the version is 1.
  - `ShouldRejectMigrationWithoutVersionRow`: migration 2 is `SELECT 1;`. Throws `InvalidOperationException` containing its name.
  - `ShouldNotChangeNewerDatabase`: with version row 99 and a routine that would create table `y`, `CreateSchema` succeeds, `y` doesn't exist and the version is 99.
  - `ShouldRunConcurrently`: 8 parallel `CreateSchema` calls succeed with one row per version, for a new database and for a 0.17.1 one. Use the extra migration of `ShouldRunNewMigrationOnce`.
  - `ShouldKeepVersionsPerSchema`: schemas `one` (version 1) and `two` (version 2) in one file keep their versions.
  - `ShouldFindVersionTableWithMixedCaseName`: schema `MyApp`, called twice with the extra migration, succeeds.
  - `ShouldTreatEmptyVersionTableAsNoVersion`: delete the rows, call `CreateSchema`, version is 1.
  - `ScriptsShouldMatchVersion`: `Version` is `1` and `ComputeHash()` equals a constant. Failure message: `Schema scripts changed. Add a migration with a new version, then update the version and hash in this test.`
- [ ] **Step 2: Run them** with filter `/*/*/SchemaMigrationTests/*`. Expected: doesn't compile.
- [ ] **Step 3: Implement** `SchemaMigrator`, `SqliteSchemaMigrator` and the changes to SQLite `Schema`. Set the hash constant from the first run.
- [ ] **Step 4: Run the whole SQLite test project** for net10.0 and net11.0. Expected: all pass.
- [ ] **Step 5: Check the write lock between processes.** Run two processes that call `CreateSchema` on the same new file at the same time, 20 times, from a throwaway program in the scratchpad. Expected: no errors. If one fails with `SQLITE_BUSY` from `PRAGMA journal_mode=WAL` in `ConnectionFactory`, the retry in `SchemaInitializer` covers it; record that in the PR.
- [ ] **Step 6: Commit** `feat(sqlite): run numbered schema migrations`

---

### Task 3: Startup check, SQLite

**Files:**
- Create: `src/Relational/src/Eventuous.Sql.Base/SchemaVersionException.cs`
- Modify: `SchemaMigrator.cs`, SQLite `Schema.cs`, SQLite `SchemaInitializer.cs`, XML docs of `InitializeDatabase` and `initializeDatabase`
- Test: `src/Sqlite/test/Eventuous.Tests.Sqlite/Store/SchemaCheckTests.cs`

**Interfaces:**
- Produces:

```csharp
// Eventuous.Sql.Base, public
public class SchemaVersionException : Exception {
    public string Schema          { get; }
    public int?   DatabaseVersion { get; }  // null when it couldn't be read
    public int    RequiredVersion { get; }
}

// SchemaMigrator
public Task CheckVersion(DbConnection connection, CancellationToken cancellationToken);
protected virtual string MissingVersionHint => "";
protected abstract bool  IsPermissionDenied(DbException exception);

// Schema, public
public Task CheckVersion(string connectionString, ILogger<Schema>? log, CancellationToken cancellationToken);
```

Messages:
- Old: `Database schema '{schema}' has version {actual}, but the application needs version {required}. Run Schema.CreateSchema from a deployment step, or set InitializeDatabase to true.`
- None: `Database schema '{schema}' has no version, but the application needs version {required}. Run Schema.CreateSchema from a deployment step, or set InitializeDatabase to true.` followed by `MissingVersionHint`.
- Unreadable: `Unable to read the version of database schema '{schema}'. Grant SELECT on {table} to the application's user.`, with the database error as the inner exception.

With `InitializeDatabase` off, `SchemaInitializer.StartAsync` calls `CheckVersion` once, without retries. `SchemaVersionException` stops startup. Any other `DbException` is logged as a warning, and the application starts.

- [ ] **Step 1: Write the failing tests**, all through `SchemaInitializer.StartAsync` with `InitializeDatabase = false`:
  - `ShouldStartWithCurrentVersion`: no exception.
  - `ShouldStartWithNewerVersion`: version row 99, no exception.
  - `ShouldFailWithOlderVersion`: throws with `DatabaseVersion` 0 and `RequiredVersion` 1 for an empty version table.
  - `ShouldFailWithoutVersion`: 0.17.1 database; throws, and the message contains `has no version` and `Schema.CreateSchema`.
  - `ShouldStartWhenDatabaseIsUnavailable`: `Data Source` in a directory that doesn't exist; no exception, and one warning is logged.
- [ ] **Step 2: Run them.** Expected: doesn't compile.
- [ ] **Step 3: Implement.** An empty version table uses the "Old" message with version 0; a missing table uses "None" and also reports `DatabaseVersion` 0.
- [ ] **Step 4: Run the whole SQLite test project.** Expected: all pass.
- [ ] **Step 5: Commit** `feat(sqlite)!: check the schema version at startup`

---

### Task 4: PostgreSQL

**Files:**
- Create: `src/Postgres/src/Eventuous.Postgresql/PostgresSchemaMigrator.cs`, `Scripts/Migrations/0002_DropEventsStreamIndex.sql`
- Move: `1_Schema.sql` to `Scripts/Migrations/0001_Baseline.sql`; `2_`..`9_*.sql` to `Scripts/Routines/` without the prefix
- Modify: `Schema.cs`, `SchemaInitializer.cs`, `Eventuous.Postgresql.csproj`, test csproj
- Test: `src/Postgres/test/Eventuous.Tests.Postgres/Store/SchemaMigrationTests.cs`, `SchemaCheckTests.cs`

**Interfaces:**
- Consumes: `SchemaMigrator` and `SchemaVersionException` from Tasks 2 and 3.
- Produces: `public Task Schema.CheckVersion(NpgsqlDataSource dataSource, ILogger<Schema>? log, CancellationToken cancellationToken = default)`; `SchemaInitializer(PostgresStoreOptions options, IServiceProvider serviceProvider, ILoggerFactory? loggerFactory = null)`, plus the existing `(options, loggerFactory = null)` constructor so that current callers compile. The provider is required, otherwise `new SchemaInitializer(options)` is ambiguous. Mark the constructor for DI with `[ActivatorUtilitiesConstructor]`.

Specifics:
- Lock: `select pg_advisory_xact_lock(hashtext('eventuous_schema'))`. Table: `to_regclass('<schema>.schema_versions')`. Permission error: SQLSTATE `42501`.
- `CreateSchema` still calls `ReloadTypesAsync` after the commit.
- Both the check and the migration use the registered `NpgsqlDataSource`, resolved in a new scope because its lifetime is configurable. Without a service provider, build one from the connection string as today, and dispose it.

Added to the baseline, with the grant only when the table is created, so that a later revoke stays:

```sql
do $$
begin
    if to_regclass('__schema__.schema_versions') is null then
        create table __schema__.schema_versions (
            version integer primary key,
            name    varchar(200) not null,
            applied timestamptz not null default now()
        );
        grant select on __schema__.schema_versions to public;
    end if;
end $$;

insert into __schema__.schema_versions (version, name) values (1, 'Baseline') on conflict do nothing;
```

`0002_DropEventsStreamIndex.sql`:

```sql
drop index if exists __schema__.events_stream_idx;

insert into __schema__.schema_versions (version, name) values (2, 'DropEventsStreamIndex');
```

- [ ] **Step 1: Write the failing tests.** Repeat every Task 2 test except the empty table one, with the current version 2 and extra migration 3, and every Task 3 test. Add:
  - `ShouldDropStreamIndex`: absent for a new database and after an upgrade from 0.17.1; `explain` of a lookup by `stream_id` with `enable_seqscan = off` uses `uq_messages_stream_id_and_stream_position` or `uq_stream_id_and_message_id`.
  - `ShouldStopWaitingWhenCancelled`: hold the advisory lock in another transaction and cancel after 1 second. `CreateSchema` throws `OperationCanceledException` within 5 seconds and no schema is created.
  - `ShouldCheckVersionWithLimitedUser`: a role with only `usage` on the schema passes the check. After `revoke select on ... from public` it throws, with a null `DatabaseVersion` and `Grant SELECT` in the message.
  - `ShouldUseRegisteredDataSource`: `AddEventuousPostgres` with a wrong password in the connection string and the right one set in `configureBuilder` starts with `initializeDatabase` both true and false.
- [ ] **Step 2: Run them** with filter `/*/*/Schema*Tests/*`. Expected: doesn't compile.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the whole PostgreSQL test project** for net11.0. Expected: all pass.
- [ ] **Step 5: Run `samples/postgres`** `Bookings` and `Bookings.Payments` against a database created with the 0.17.1 scripts. Expected: both start. They call `CreateSchema` in `Program.cs` before the host starts, which must remain valid.
- [ ] **Step 6: Commit** `feat(postgres)!: run numbered schema migrations and check the version`

---

### Task 5: SQL Server

**Files:**
- Create: `src/SqlServer/src/Eventuous.SqlServer/SqlServerSchemaMigrator.cs`
- Move: `1_Schema.sql` to `Scripts/Migrations/0001_Baseline.sql`; the other scripts to `Scripts/Routines/` without the prefix
- Modify: `Schema.cs`, `SchemaInitializer.cs`, `Eventuous.SqlServer.csproj`, test csproj
- Modify: `Store/SchemaTests.cs`, `Store/AppendOrderTests.cs` (resource name `0001_Baseline.sql`; drop `SchemaVersions` wherever a test recreates an old schema, or the baseline won't run)
- Test: `src/SqlServer/test/Eventuous.Tests.SqlServer/Store/SchemaMigrationTests.cs`, `SchemaCheckTests.cs`

**Interfaces:**
- Consumes: `SchemaMigrator` and `SchemaVersionException` from Tasks 2 and 3.
- Produces: `public Task Schema.CheckVersion(string connectionString, ILogger<Schema>? log, CancellationToken cancellationToken)`.

Specifics:
- Lock: `sp_getapplock` with `@Resource = N'Eventuous_schema'`, `Exclusive`, `Transaction`, `@LockTimeout = -1`. Throw when the result is negative. The baseline keeps its own locks, because it can be run by hand.
- Table: `OBJECT_ID('<schema>.SchemaVersions', 'U')`. Permission error: number `229`.
- `MissingVersionHint`: ` If the scripts have already run, grant SELECT on {schema}.SchemaVersions to the application's user.`

Added at the end of the baseline's last transaction, before its `COMMIT`:

```sql
IF OBJECT_ID('__schema__.SchemaVersions', 'U') IS NULL
    BEGIN
        CREATE TABLE __schema__.SchemaVersions
        (
            [Version] INT           NOT NULL,
            [Name]    NVARCHAR(200) NOT NULL,
            Applied   DATETIME2(7)  NOT NULL CONSTRAINT DF_SchemaVersions_Applied DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_SchemaVersions PRIMARY KEY CLUSTERED ([Version])
        );

        -- db_ddladmin can create the table but can't grant permissions on it
        IF HAS_PERMS_BY_NAME('__schema__.SchemaVersions', 'OBJECT', 'CONTROL') = 1
            GRANT SELECT ON __schema__.SchemaVersions TO public;
    END

IF NOT EXISTS (SELECT 1 FROM __schema__.SchemaVersions WHERE [Version] = 1)
    INSERT INTO __schema__.SchemaVersions ([Version], [Name]) VALUES (1, N'Baseline');
```

- [ ] **Step 1: Write the failing tests.** Repeat every Task 2 test except the empty table one, with the current version 1, and every Task 3 test. Add:
  - `ShouldStopWaitingWhenCancelled`: as in Task 4, holding the application lock. Accept `OperationCanceledException` or the `SqlException` that SqlClient throws for a cancelled command.
  - `ShouldReportOriginalError`: extra migration `SET XACT_ABORT ON; THROW 50001, N'Migration failed', 1;`. `CreateSchema` throws `SqlException` with number 50001.
  - `ShouldCreateNewSchemaAsDdlAdmin`: run the baseline as a user in `db_ddladmin` on a new schema. The table has version 1 and there is no grant to `public`.
  - `ShouldCheckVersionWithLimitedUser`: a login with only `EXECUTE` on the schema's procedures passes the check. After `REVOKE SELECT ... FROM public` it throws, and the message contains `grant SELECT`.
  - Extend `ShouldUpgradeLegacyDatabase` with `GRANT EXECUTE` on the 0.17.1 `append_events` and `StreamMessage`; the same user has them on `append_ordered_events` and `OrderedStreamMessage` after the upgrade.
- [ ] **Step 2: Run them** with filter `/*/*/Schema*Tests/*` and the macOS exclusion lifted locally. Expected: doesn't compile.
- [ ] **Step 3: Implement.** If the `CONTROL` check doesn't work for `db_ddladmin`, stop and report instead of removing the grant.
- [ ] **Step 4: Run the namespace `Eventuous.Tests.SqlServer.Store`** for net11.0. Expected: all pass. Restore `ExcludeOnMacOs.cs` and check that `git status` doesn't list it.
- [ ] **Step 5: Commit** `feat(sqlserver)!: run numbered schema migrations and check the version`

---

### Task 6: Pull request

- [ ] **Step 1: Build** `rtk proxy dotnet build Eventuous.slnx`. Expected: 0 warnings, 0 errors.
- [ ] **Step 2: Search for old script names** in `src`, `samples` and `.github`: `1_Schema`, `2_Append`. Expected: only `Legacy` folders and history documents.
- [ ] **Step 3: Push and open a PR** against `dev` that closes #680. It must state the breaking change, that old instances with `InitializeDatabase` on should be stopped before upgrading, and that SQLite keeps its stream index. Don't merge it.
- [ ] **Step 4: Check CI.** The SQL Server job must show the new tests as executed.
- [ ] **Step 5: Record a loose end** for the "Upgrading to 1.0" page in `eventuous-docs`, including the #678 change.
