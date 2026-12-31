IF (SCHEMA_ID(N'__schema__') IS NULL)
    BEGIN
        EXEC ('CREATE SCHEMA [__schema__] AUTHORIZATION [dbo]')
    END

IF OBJECT_ID('__schema__.Streams', 'U') IS NULL
    BEGIN
        CREATE TABLE __schema__.Streams
        (
            StreamId   INT IDENTITY (1,1) NOT NULL,
            StreamName NVARCHAR(850)      NOT NULL,
            [Version]  INT DEFAULT (-1)   NOT NULL,
            CONSTRAINT PK_Streams PRIMARY KEY CLUSTERED (StreamId) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON),
            CONSTRAINT CK_VersionGteNegativeOne CHECK ([Version] >= -1),
            INDEX UQ_StreamName UNIQUE NONCLUSTERED (StreamName) INCLUDE ([Version])
        );
    END

-- Upgrade existing databases by replacing the UQ_StreamName constraint with a covering index. Preserve the name used by
-- check_stream's duplicate-key handling. The transaction is for running this script on its own: a failure must not leave
-- the table without a unique index. The lock makes concurrent upgrades wait, so that the checks below see the result of
-- the first one.
SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- Lock names are case-sensitive and schema names might not be, so use the table id
DECLARE @upgrade_lock NVARCHAR(255) = CONCAT(N'UQ_StreamName_', OBJECT_ID('__schema__.Streams')), @lock_result INT;
EXEC @lock_result = sp_getapplock @Resource = @upgrade_lock, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @lock_result < 0 THROW 50000, N'Unable to get the lock for the UQ_StreamName upgrade', 1;

IF EXISTS (
    SELECT 1 FROM sys.key_constraints
    WHERE parent_object_id = OBJECT_ID('__schema__.Streams') AND name = N'UQ_StreamName' AND type = 'UQ'
)
    ALTER TABLE __schema__.Streams DROP CONSTRAINT UQ_StreamName;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID('__schema__.Streams') AND name = N'UQ_StreamName'
)
    CREATE UNIQUE NONCLUSTERED INDEX UQ_StreamName ON __schema__.Streams (StreamName) INCLUDE ([Version]);

COMMIT TRANSACTION;

-- Nothing changes these columns and checks in an existing table, so a later migration can't rely on this definition. In databases
-- created before 0.16.0, JsonMetadata and Created are nullable, and CK_JsonDataIsJson and CK_JsonMetadataIsJson are missing.
IF OBJECT_ID('__schema__.Messages', 'U') IS NULL
    BEGIN
        CREATE TABLE __schema__.Messages
        (
            MessageId      UNIQUEIDENTIFIER      NOT NULL,
            MessageType    NVARCHAR(128)         NOT NULL,
            StreamId       INT                   NOT NULL,
            StreamPosition INT                   NOT NULL,
            GlobalPosition BIGINT IDENTITY (0,1) NOT NULL,
            JsonData       NVARCHAR(MAX)         NOT NULL,
            JsonMetadata   NVARCHAR(MAX)         NOT NULL,
            Created        DATETIME2(7)          NOT NULL,
            CONSTRAINT PK_Events PRIMARY KEY CLUSTERED (GlobalPosition) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON),
            CONSTRAINT FK_MessageStreamId FOREIGN KEY (StreamId) REFERENCES __schema__.Streams (StreamId),
            CONSTRAINT UQ_StreamIdAndStreamPosition UNIQUE NONCLUSTERED (StreamId, StreamPosition),
            CONSTRAINT UQ_StreamIdAndMessageId UNIQUE NONCLUSTERED (StreamId, MessageId),
            CONSTRAINT CK_StreamPositionGteZero CHECK (StreamPosition >= 0),
            CONSTRAINT CK_JsonDataIsJson CHECK (ISJSON(JsonData) = 1),
            CONSTRAINT CK_JsonMetadataIsJson CHECK (ISJSON(JsonMetadata) = 1)
        );
    END

-- UQ_StreamIdAndStreamPosition already supports seeks by StreamId. Remove the redundant index from existing databases.
-- INDEX IDX_EventsStream (StreamId)
DROP INDEX IF EXISTS IDX_EventsStream ON __schema__.Messages;

IF OBJECT_ID('__schema__.Checkpoints', 'U') IS NULL
    BEGIN
        CREATE TABLE __schema__.Checkpoints
        (
            Id       NVARCHAR(128) NOT NULL,
            Position BIGINT            NULL,
            CONSTRAINT PK_Checkpoints PRIMARY KEY CLUSTERED (Id),
        );
    END

IF TYPE_ID('__schema__.StreamMessage') IS NULL
    BEGIN
        CREATE type __schema__.StreamMessage AS TABLE
        (
            message_id    UNIQUEIDENTIFIER NOT NULL,
            message_type  NVARCHAR(128)    NOT NULL,
            json_data     NVARCHAR(MAX)    NOT NULL,
            json_metadata NVARCHAR(MAX)    NOT NULL
        )
    END

-- StreamMessage has no ordinal, and a table type can't be altered. Replacing it would break the clients that still use it,
-- so append_ordered_events and its type are separate objects. Users who can append with the old objects must be able to
-- append with the new ones, so the permissions are copied, but only once: later changes made by an administrator stay.
-- The transaction is for running this script on its own: the objects must not exist without the permissions. The lock makes
-- concurrent upgrades wait, so that the checks below see the result of the first one.
BEGIN TRANSACTION;

EXEC @lock_result = sp_getapplock @Resource = @upgrade_lock, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @lock_result < 0 THROW 50000, N'Unable to get the lock for the append_ordered_events upgrade', 1;

-- Without VIEW DEFINITION, which db_ddladmin doesn't have, permissions of other users are hidden and would be lost silently
IF OBJECT_ID('__schema__.append_events', 'P') IS NOT NULL
    AND (TYPE_ID('__schema__.OrderedStreamMessage') IS NULL OR OBJECT_ID('__schema__.append_ordered_events', 'P') IS NULL)
    AND ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', 'VIEW DEFINITION'), 0) = 0
    THROW 50003, N'Unable to read the permissions on append_events, which the new append_ordered_events needs. Run the Eventuous schema scripts once as a member of db_owner', 1;

DECLARE @permissions NVARCHAR(MAX) = N'';

IF TYPE_ID('__schema__.OrderedStreamMessage') IS NULL
    BEGIN
        CREATE TYPE __schema__.OrderedStreamMessage AS TABLE
        (
            ordinal       INT              NOT NULL PRIMARY KEY CLUSTERED,
            message_id    UNIQUEIDENTIFIER NOT NULL,
            message_type  NVARCHAR(128)    NOT NULL,
            json_data     NVARCHAR(MAX)    NOT NULL,
            json_metadata NVARCHAR(MAX)    NOT NULL
        );

        SET @permissions = CONCAT(@permissions, (
            SELECT STRING_AGG(CAST(CONCAT(
                IIF(p.state = 'D', N'DENY ', N'GRANT '), p.permission_name COLLATE DATABASE_DEFAULT,
                N' ON TYPE::__schema__.OrderedStreamMessage TO ', QUOTENAME(r.name) COLLATE DATABASE_DEFAULT,
                IIF(p.state = 'W', N' WITH GRANT OPTION;', N';')
            ) AS NVARCHAR(MAX)), N' ')
            FROM sys.database_permissions p
            JOIN sys.database_principals r ON r.principal_id = p.grantee_principal_id
            WHERE p.class_desc = N'TYPE' AND p.major_id = TYPE_ID('__schema__.StreamMessage')
        ));
    END

-- This is only a placeholder to hold the permissions, Routines/AppendOrderedEvents.sql replaces it
IF OBJECT_ID('__schema__.append_ordered_events', 'P') IS NULL
    BEGIN
        EXEC (N'CREATE PROCEDURE __schema__.append_ordered_events AS THROW 50003, N''Run all the Eventuous schema scripts to create this procedure'', 1;');

        SET @permissions = CONCAT(@permissions, (
            SELECT STRING_AGG(CAST(CONCAT(
                IIF(p.state = 'D', N'DENY ', N'GRANT '), p.permission_name COLLATE DATABASE_DEFAULT,
                N' ON OBJECT::__schema__.append_ordered_events TO ', QUOTENAME(r.name) COLLATE DATABASE_DEFAULT,
                IIF(p.state = 'W', N' WITH GRANT OPTION;', N';')
            ) AS NVARCHAR(MAX)), N' ')
            FROM sys.database_permissions p
            JOIN sys.database_principals r ON r.principal_id = p.grantee_principal_id
            WHERE p.class_desc = N'OBJECT_OR_COLUMN' AND p.major_id = OBJECT_ID('__schema__.append_events')
        ));
    END

-- Users can't change their own permissions: SQL Server skips such a statement without an error. A member of db_owner can do it
-- as dbo, and the upgrade fails for others. Other upgrades don't need dbo, which can be unusable in a restored database.
IF @permissions <> N'' AND EXISTS (
    SELECT 1 FROM sys.database_permissions
    WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID()
      AND ((class_desc = N'TYPE' AND major_id = TYPE_ID('__schema__.StreamMessage'))
        OR (class_desc = N'OBJECT_OR_COLUMN' AND major_id = OBJECT_ID('__schema__.append_events')))
)
    EXEC (@permissions) AS USER = 'dbo';
ELSE
    EXEC (@permissions);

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

COMMIT TRANSACTION;
