ALTER TABLE gc.account_preferences
    ADD COLUMN discord_account_name text,
    ADD COLUMN discord_nickname text,
    ADD COLUMN name_moderated boolean NOT NULL DEFAULT false;

UPDATE gc.account_preferences p SET discord_account_name = d.display_name,
    name_moderated = p.display_name = gc.member_name(p.user_id) AND EXISTS (
        SELECT 1 FROM gc.account_moderation_log l WHERE l.target=p.user_id AND l.action IN ('reset-name','remove'))
FROM gc.external_identities d WHERE d.user_id=p.user_id AND d.provider='discord';

-- Discord allows duplicate names, Unicode and punctuation. Account IDs identify players.
ALTER TABLE gc.account_preferences DROP COLUMN display_name;
ALTER TABLE gc.account_preferences ADD COLUMN display_name text GENERATED ALWAYS AS (
    CASE WHEN name_moderated THEN gc.member_name(user_id)
         ELSE coalesce(discord_nickname,discord_account_name,gc.member_name(user_id)) END
) STORED;
