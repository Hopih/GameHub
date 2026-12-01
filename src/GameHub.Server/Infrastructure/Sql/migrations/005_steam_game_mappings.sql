BEGIN;

CREATE TABLE IF NOT EXISTS public.steam_game_mappings (
    rawg_game_id integer PRIMARY KEY CHECK (rawg_game_id > 0),
    steam_app_id bigint NOT NULL CHECK (steam_app_id BETWEEN 1 AND 4294967295),
    game_name text NOT NULL CHECK (length(btrim(game_name)) > 0)
);

COMMIT;
