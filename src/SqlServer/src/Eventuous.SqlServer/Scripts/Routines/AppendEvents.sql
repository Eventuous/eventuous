-- Kept for clients that were built before append_ordered_events. StreamMessage has no ordinal, so the order of events within
-- a batch isn't guaranteed here.
CREATE OR ALTER PROCEDURE __schema__.append_events
    @stream_name NVARCHAR(850),
    @expected_version INT,
    @created DATETIME2(7) NULL,
    @messages __schema__.StreamMessage READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @ordered_messages __schema__.OrderedStreamMessage;

    INSERT INTO @ordered_messages (ordinal, message_id, message_type, json_data, json_metadata)
    SELECT
        ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
        message_id,
        message_type,
        json_data,
        json_metadata
    FROM @messages;

    EXEC __schema__.append_ordered_events
        @stream_name      = @stream_name,
        @expected_version = @expected_version,
        @created          = @created,
        @messages         = @ordered_messages;
END;
