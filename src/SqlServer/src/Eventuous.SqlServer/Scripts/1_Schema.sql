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
