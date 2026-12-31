drop index if exists __schema__.events_stream_idx;

insert into __schema__.schema_versions (version, name) values (2, 'DropEventsStreamIndex');
