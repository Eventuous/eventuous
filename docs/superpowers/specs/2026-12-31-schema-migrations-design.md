# Schema versions and migrations for the SQL stores

Design for #680, for 1.0. Covers the SQL Server, PostgreSQL and SQLite stores.

## Why

`Schema.CreateSchema` runs every embedded script on each call and records nothing. Changes to existing tables need
handwritten checks, and an application with `InitializeDatabase` off isn't told that its database is out of date. It
starts, and then fails on the first call that needs the new schema. After #678 that is the first SQL Server append.

The 1.0 schema is the one we'll support longest, and a major version is the right time to ask users to run the scripts.

## Goals

* The database records its schema version, separately for each Eventuous schema in it.
* A schema change is a numbered script that runs once.
* An application with an outdated database fails at startup, with an error that says what to do.
* Any older database can be upgraded directly to 1.0, without losing data or permissions.
* Several instances can start at the same time.

## Not included

* Down migrations.
* A migration library, or a tool that exports the scripts.
* Migrations for users' own tables, such as projections.
* Redis, MongoDB and KurrentDB.

## Approaches

| Approach | Trade-off |
|---|---|
| **Shared runner in `Eventuous.Sql.Base`, with a small part for each database** (chosen) | One implementation of the rules. All three stores already reference the package. |
| A runner in each store | No shared code, but the same rules are written and fixed three times. |
| DbUp, Evolve or FluentMigrator | Less to write, but a new dependency for every user, and we'd still write the baseline and the startup check. |

## Scripts

```
Scripts/
  Migrations/0001_Baseline.sql      runs once
  Migrations/0002_....sql           runs once
  Routines/AppendEvents.sql ...     run each time, after the migrations
```

* `0001_Baseline.sql` is the current `1_Schema.sql`, including all its upgrade checks, plus the version table. It can be
  rerun safely, so it handles both a new database and any older one. **It never changes after it's merged to `dev`**,
  because preview packages are published from there.
* Routines are the current procedure and function scripts. SQLite has none.
* Migrations are ordered by their parsed number, not by name.
* Each store has its own version numbers.

**Every change to a script needs a new migration**, even if only a routine changes. In that case the migration only
records the version. Without this, the startup check can't detect an old procedure. A test compares the scripts with a
stored hash for the current version, and fails when a script changes without a new version.

PostgreSQL can't replace a function whose return type changes, so the function must be dropped first. If its arguments
change, the old function stays beside the new one, and calls can become ambiguous. Drop the old signature in the routine
script, as `AppendEvents.sql` does for the function from before 0.16. That also repairs a database where an old instance
ran its scripts again.

## Version table

`SchemaVersions` in SQL Server, `schema_versions` in PostgreSQL, `<schema>_schema_versions` in SQLite. It has one row
per applied migration: version, name and time. The highest version is the current one.

SQLite has `PRAGMA user_version`, but it's per file and a file can hold several Eventuous schemas.

Each migration script inserts its own row, so scripts that are run by hand also record the version. The runner fails if
the row is missing after it runs a script.

An application's login may only have permissions on specific objects, so the baseline grants `SELECT` on this table to
`public`. It only contains version numbers and dates. SQL Server's `db_ddladmin` can create the table but not grant
permissions on it, so the script grants only if it can. The login that runs the scripts also needs `SELECT` and `INSERT`
on the table, which `db_ddladmin` doesn't include. A member of `db_owner` is the simplest choice.

## Running migrations

`CreateSchema` keeps its signature. In one transaction it:

1. Takes a lock that other instances wait for.
2. Reads the version. No table means version 0.
3. Stops without changes if the database is newer than the application. Otherwise an old instance that restarts during
   a deployment would replace new procedures with old ones.
4. Runs the missing migrations, then all routines.
5. Commits. A failure rolls everything back, including the version.

| Store | Lock |
|---|---|
| SQL Server | `sp_getapplock`, owned by the transaction |
| PostgreSQL | `pg_advisory_xact_lock` |
| SQLite | the write lock, taken when the transaction starts |

The lock covers the whole database, because the schema might not exist yet. Waiting for it and running migrations have
no command timeout, as a migration of a large table can take longer than the default 30 seconds. Cancelling startup
stops them.

## Startup check

`SchemaInitializer` runs the check when `InitializeDatabase` is off:

| Database | Result |
|---|---|
| Current version | Starts |
| Newer version | Starts, and logs the difference |
| Older version, or no version | Fails with `SchemaVersionException` |
| Version table exists but can't be read | Fails, and names the missing permission |
| Can't be reached | Logs a warning and starts, as it does today |

The error contains the schema name, both versions and the fix: run `Schema.CreateSchema` from a deployment step, or turn
on `InitializeDatabase`. SQL Server hides objects from users without permissions on them, so there "no version" and
"can't be read" look the same. Its error mentions both.

The check is also public, as `Schema.CheckVersion`, for applications that create the store without
`AddEventuousSqlServer` and its equivalents. Those applications aren't checked automatically.

PostgreSQL must use the registered data source for the check. `SchemaInitializer` builds its own from the connection
string today, which ignores `configureBuilder` and therefore custom credentials.

## Compatibility

* Failing at startup without a version is a **breaking change in 1.0**. The upgrade guide must say to run the scripts
  before deploying the application.
* In 1.x, migrations must work with the previous minor version, so that old and new instances can run together. Other
  changes wait for a major version.
* A pre-1.0 application with `InitializeDatabase` on doesn't know about versions. If it restarts after the upgrade, it
  puts back its own procedures and the PostgreSQL index below. The next start of a 1.0 application with
  `InitializeDatabase` on restores the procedures. The index stays, which only costs space and write time. The guide
  should say to turn the option off, or stop old instances, before upgrading.

## First migration

PostgreSQL `0002` drops `events_stream_idx`. The unique constraint on `(stream_id, stream_position)` starts with the
same column. Dropping an index briefly blocks reads and writes on the messages table.

SQL Server already dropped its equivalent. **SQLite keeps its index**: the lookup of a stream's last global position
uses it. Without it, that lookup took 10 ms instead of 0.01 ms for a stream with 300,000 events.

SQL Server and SQLite have only the baseline in 1.0. Their runners are tested with extra migrations that exist only in
the tests, passed through an internal constructor.

## Tests

For each store:

* New database, and a second run that changes nothing.
* Upgrade from the schema of the last 0.x release with events in it. For SQL Server, also from the schema before #678,
  with permissions.
* Several concurrent runs, on a new and on an old database.
* A failing migration leaves the old schema and version.
* A newer database isn't changed.
* Each row of the startup check table.
* Two Eventuous schemas in one database with different versions.
* The script hash.

SQL Server tests are excluded on macOS, so CI must run them.

## Other work

* `eventuous-docs`: an "Upgrading to 1.0" page, which also covers the SQL Server change in #678.
* `samples/postgres`: no change expected, but both applications must start with an existing database.
