CREATE TABLE gc.discord_member_roles (
    guild_id text NOT NULL,
    user_id uuid NOT NULL REFERENCES gc.users(id) ON DELETE CASCADE,
    subject text NOT NULL,
    member boolean NOT NULL,
    role_ids text[] NOT NULL,
    observed_at timestamptz NOT NULL,
    changed_at timestamptz,
    PRIMARY KEY (guild_id, user_id)
);
