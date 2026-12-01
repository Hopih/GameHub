
BEGIN;

CREATE TABLE IF NOT EXISTS public.users (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    nickname varchar(120) NOT NULL UNIQUE CHECK (length(btrim(nickname)) > 0),
    email varchar(120) NOT NULL CHECK (length(btrim(email)) > 0),
    password_hash varchar(200) NOT NULL,
    role varchar(120) NOT NULL DEFAULT 'player' CHECK (role IN ('player', 'admin')),
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_users_email ON public.users (lower(email));

CREATE TABLE IF NOT EXISTS public.refresh_tokens (
    id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    user_id       uuid NOT NULL REFERENCES public.users(id) ON DELETE CASCADE,
    family_id     uuid NOT NULL,              -- цепочка токенов одного входа (login)
    token_hash    char(64) NOT NULL UNIQUE,   -- SHA-256 в hex
    created_at    timestamptz NOT NULL DEFAULT now(),
    expires_at    timestamptz NOT NULL,
    revoked_at    timestamptz,                -- NULL = токен активен
    revoke_reason varchar(30),                -- rotated | logout | reuse
    replaced_by   uuid REFERENCES public.refresh_tokens(id) ON DELETE SET NULL
);

CREATE INDEX IF NOT EXISTS ix_refresh_tokens_user   ON public.refresh_tokens (user_id);
CREATE INDEX IF NOT EXISTS ix_refresh_tokens_family ON public.refresh_tokens (family_id);
CREATE INDEX IF NOT EXISTS ix_refresh_tokens_expiry ON public.refresh_tokens (expires_at);
CREATE INDEX IF NOT EXISTS ix_refresh_tokens_replacement ON public.refresh_tokens (replaced_by) WHERE replaced_by IS NOT NULL;

CREATE TABLE IF NOT EXISTS public.user_favorites (
    user_id uuid NOT NULL REFERENCES public.users(id) ON DELETE CASCADE,
    rawg_game_id integer NOT NULL CHECK (rawg_game_id > 0),
    game jsonb NOT NULL,
    added_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (user_id, rawg_game_id)
);

CREATE TABLE IF NOT EXISTS public.user_recommendation_settings (
    user_id uuid PRIMARY KEY REFERENCES public.users(id) ON DELETE CASCADE,
    by_description boolean NOT NULL,
    by_personal boolean NOT NULL
);

CREATE TABLE IF NOT EXISTS public.steam_game_mappings (
    rawg_game_id integer PRIMARY KEY CHECK (rawg_game_id > 0),
    steam_app_id bigint NOT NULL CHECK (steam_app_id BETWEEN 1 AND 4294967295),
    game_name text NOT NULL CHECK (length(btrim(game_name)) > 0)
);

COMMIT;
