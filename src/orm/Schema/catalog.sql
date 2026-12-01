CREATE TABLE IF NOT EXISTS public.games (
    id uuid PRIMARY KEY,
    title text NOT NULL,
    description text NOT NULL
);

CREATE TABLE IF NOT EXISTS public.tags (
    id text PRIMARY KEY,
    name text NOT NULL,
    description text NOT NULL
);

CREATE TABLE IF NOT EXISTS public.game_tags (
    game_id uuid NOT NULL REFERENCES public.games(id) ON DELETE CASCADE,
    tag_id text NOT NULL REFERENCES public.tags(id) ON DELETE CASCADE,
    PRIMARY KEY (game_id, tag_id)
);

CREATE INDEX IF NOT EXISTS game_tags_tag_id_idx ON public.game_tags (tag_id);
