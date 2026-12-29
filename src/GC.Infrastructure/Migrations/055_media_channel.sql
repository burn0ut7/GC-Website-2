-- Keep the old channel pinned until Discord confirms that the empty, bot-created
-- room was retired. A retry must never target an unrelated channel by name.
ALTER TABLE gc.media_spaces ADD COLUMN retired_channel_id text;
ALTER TABLE gc.media_posts ADD COLUMN caption text CHECK (length(caption)<=240);
