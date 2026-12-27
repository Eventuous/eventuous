CREATE OR ALTER PROCEDURE __schema__.try_insert_tombstone
    @gap_position BIGINT,
    @stream_name NVARCHAR(850),
    @message_type NVARCHAR(128),
    @message_id UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- An append that is still open holds the lock on its position. Give up soon and let the next poll try again.
    SET LOCK_TIMEOUT 1000;

    -- Note: The caller needs the ALTER permission on the Messages table, because SET IDENTITY_INSERT requires it.
    -- There is no EXECUTE AS OWNER here, as only the owner can create such a procedure, and this script would then fail
    -- for a deployment login that is, for example, a member of db_ddladmin.
    -- Returns 0 when the position is resolved: it has the tombstone now, or it was already taken.
    -- Returns 1 when it might still be filled by an open append, so it's not safe to skip it. Other failures are thrown.
    -- This procedure manages its own transaction, so don't call it inside another one.

    DECLARE
        @stream_id INT,
        @stream_position INT;

    -- A gap is always below the current identity. A value above it would move the identity for all the later appends.
    IF @gap_position >= IDENT_CURRENT(N'__schema__.Messages')
        BEGIN
            ;THROW 50002, N'The tombstone position is not allocated yet', 1;
        END;

    BEGIN TRY
        -- The stream is created only once and outside of the transaction, so the range lock is released right away.
        IF NOT EXISTS (SELECT 1 FROM __schema__.Streams WHERE StreamName = @stream_name)
            INSERT INTO __schema__.Streams (StreamName, [Version])
            SELECT @stream_name, -1
            WHERE NOT EXISTS (SELECT 1 FROM __schema__.Streams WITH (UPDLOCK, HOLDLOCK) WHERE StreamName = @stream_name);

        BEGIN TRANSACTION;

        -- Allocates the next stream position. Concurrent calls wait here, so they can't get the same one.
        UPDATE __schema__.Streams
        SET @stream_position = [Version] = [Version] + 1,
            @stream_id = StreamId
        WHERE StreamName = @stream_name;

        SET IDENTITY_INSERT __schema__.Messages ON;

        -- Waits for an open append at this position. PK_Events rejects the tombstone if the append commits.
        INSERT INTO __schema__.Messages (
            MessageId,
            MessageType,
            StreamId,
            StreamPosition,
            GlobalPosition,
            JsonData,
            JsonMetadata,
            Created
        )
        VALUES (
            @message_id,
            @message_type,
            @stream_id,
            @stream_position,
            @gap_position,
            N'{}',
            N'{}',
            SYSUTCDATETIME()
        );

        SET IDENTITY_INSERT __schema__.Messages OFF;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;

        SET IDENTITY_INSERT __schema__.Messages OFF;

        IF ERROR_NUMBER() = 1222 -- Lock timeout: an open append or another tombstone, the next poll tries again
            RETURN 1;

        IF ERROR_NUMBER() = 2627 AND ERROR_MESSAGE() LIKE N'%PK[_]Events%' -- The position is taken, so there's no gap
            RETURN 0;

        ;THROW;
    END CATCH;

    RETURN 0;
END;
