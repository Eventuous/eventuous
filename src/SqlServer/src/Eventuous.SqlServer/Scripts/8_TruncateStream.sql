CREATE OR ALTER PROCEDURE __schema__.truncate_stream
    @stream_name NVARCHAR(850),
    @expected_version INT,
    @position INT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE
        @current_version INT,
        @stream_id INT;

    -- The caller doesn't start a transaction. XACT_ABORT rolls this one back when an error is thrown.
    BEGIN TRANSACTION;

    -- UPDLOCK makes concurrent appends wait, so events added after the version check are not deleted.
    SELECT
        @current_version = [Version],
        @stream_id = StreamId
    FROM __schema__.Streams WITH (UPDLOCK)
    WHERE StreamName = @stream_name;

    IF @stream_id IS NULL
    BEGIN
        ;THROW 50001, 'StreamNotFound', 1;
    END;

    IF @expected_version != -2 AND @expected_version != @current_version
    BEGIN
        DECLARE @customMessage NVARCHAR(4000);
        SELECT @customMessage = FORMATMESSAGE(N'WrongExpectedVersion %i, current version %i', @expected_version, @current_version);
        ;THROW 50000, @customMessage, 1;
    END;

    IF @position - 1 > @current_version
    BEGIN
        DECLARE @positionMessage NVARCHAR(4000);
        SELECT @positionMessage = FORMATMESSAGE(N'InvalidTruncatePosition %i, current version %i', @position, @current_version);
        ;THROW 50003, @positionMessage, 1;
    END;

    DELETE m
    FROM __schema__.Messages m
    WHERE m.StreamId = @stream_id
    AND m.StreamPosition < @position;

    COMMIT TRANSACTION;
END;