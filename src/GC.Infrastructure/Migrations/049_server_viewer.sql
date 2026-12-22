ALTER TABLE gc.game_host_status ADD COLUMN live jsonb;

-- A claimed row without a message ID prevents a second send after an ambiguous failure.
CREATE TABLE gc.server_viewer (
    channel_id bigint PRIMARY KEY,
    message_id bigint
);
