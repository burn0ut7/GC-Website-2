-- Decimal megabits per second on the game host's routed network interfaces.
-- No address, interface ID, packet content or inferred zero for a sampling gap.
ALTER TABLE gc.server_resource_samples
    ADD COLUMN receive_mbps real CHECK(receive_mbps>=0),
    ADD COLUMN send_mbps real CHECK(send_mbps>=0);
