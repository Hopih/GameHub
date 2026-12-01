using GameHub.Orm;
using GameHub.Server.Models;
using Npgsql;

namespace GameHub.Server.Auth;

public sealed class RefreshSessions(PgDb database, TokenService tokens)
{
    public async Task RunCleanupAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            do
            {
                try
                {
                    await database.ExecuteAsync(
                        "DELETE FROM public.refresh_tokens WHERE expires_at <= statement_timestamp();",
                        cancellationToken);
                }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                    Console.Error.WriteLine($"Не удалось удалить истёкшие refresh-токены: {exception.Message}");
                }
            } while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    public async Task<(string Token, DateTime ExpiresAt)> CreateAsync(Guid userId)
    {
        var refresh = tokens.CreateRefreshToken();
        await database.ExecuteAsync(
            """
            INSERT INTO public.refresh_tokens (user_id, family_id, token_hash, expires_at)
            VALUES ($1, $2, $3, $4);
            """,
            parameters:
            [
                new NpgsqlParameter<Guid> { TypedValue = userId },
                new NpgsqlParameter<Guid> { TypedValue = Guid.NewGuid() },
                new NpgsqlParameter<string> { TypedValue = refresh.Hash },
                new NpgsqlParameter<DateTime> { TypedValue = refresh.ExpiresAt }
            ]);
        return (refresh.Token, refresh.ExpiresAt);
    }

    public Task<(User User, string Token, DateTime ExpiresAt)?> RotateAsync(string token)
    {
        var hash = TokenService.HashRefreshToken(token);
        return database.InTransactionAsync<(User User, string Token, DateTime ExpiresAt)?>(async (session, ct) =>
        {
            var familyId = await LockFamilyAsync(session, hash, ct);
            if (familyId is null)
                return null;

            var next = tokens.CreateRefreshToken();
            var result = await session.QueryFirstOrDefaultAsync(
                """
                WITH previous AS (
                    UPDATE public.refresh_tokens
                    SET revoked_at = statement_timestamp(), revoke_reason = 'rotated', replaced_by = $2
                    WHERE token_hash = $1 AND revoked_at IS NULL AND expires_at > statement_timestamp()
                    RETURNING user_id, family_id, expires_at
                ), replacement AS (
                    INSERT INTO public.refresh_tokens (id, user_id, family_id, token_hash, expires_at)
                    SELECT $2, user_id, family_id, $3, expires_at FROM previous
                    RETURNING user_id, expires_at
                )
                SELECT u.id, u.nickname, u.email, u.role, r.expires_at
                FROM replacement r JOIN public.users u ON u.id = r.user_id;
                """,
                static reader => new
                {
                    User = new User
                    {
                        Id = reader.GetGuid(0),
                        Nickname = reader.GetString(1),
                        Email = reader.GetString(2),
                        Role = reader.GetString(3)
                    },
                    ExpiresAt = reader.GetDateTime(4)
                },
                ct,
                new NpgsqlParameter<string> { TypedValue = hash },
                new NpgsqlParameter<Guid> { TypedValue = Guid.NewGuid() },
                new NpgsqlParameter<string> { TypedValue = next.Hash });

            if (result is not null)
                return (result.User, next.Token, result.ExpiresAt);

            // Пересёкшиеся запросы могут принести старую cookie, пока ответ с новой ещё в пути.
            await session.ExecuteAsync(
                """
                UPDATE public.refresh_tokens
                SET revoked_at = statement_timestamp(), revoke_reason = 'reuse'
                WHERE family_id = $1 AND revoked_at IS NULL AND EXISTS (
                    SELECT 1 FROM public.refresh_tokens
                    WHERE token_hash = $2 AND revoke_reason = 'rotated'
                      AND expires_at > statement_timestamp()
                      AND revoked_at < statement_timestamp() - interval '5 seconds'
                );
                """,
                ct,
                new NpgsqlParameter<Guid> { TypedValue = familyId.Value },
                new NpgsqlParameter<string> { TypedValue = hash });

            return null;
        });
    }

    public Task RevokeAsync(string token) =>
        database.InTransactionAsync(async (session, ct) =>
        {
            var familyId = await LockFamilyAsync(session, TokenService.HashRefreshToken(token), ct);
            if (familyId is null)
                return;

            await session.ExecuteAsync(
                """
                UPDATE public.refresh_tokens
                SET revoked_at = statement_timestamp(), revoke_reason = 'logout'
                WHERE family_id = $1 AND revoked_at IS NULL;
                """,
                ct,
                new NpgsqlParameter<Guid> { TypedValue = familyId.Value });
        });

    private static async Task<Guid?> LockFamilyAsync(PgSession session, string hash, CancellationToken ct)
    {
        var familyId = await session.QueryFirstOrDefaultAsync<Guid?>(
            "SELECT family_id FROM public.refresh_tokens WHERE token_hash = $1;",
            static reader => reader.GetGuid(0),
            ct,
            new NpgsqlParameter<string> { TypedValue = hash });
        if (familyId is null)
            return null;

        // Один вход обрабатывается последовательно даже при одновременных refresh и logout.
        await session.ExecuteAsync(
            "SELECT pg_advisory_xact_lock(hashtextextended(CAST($1 AS text), 0));",
            ct,
            new NpgsqlParameter<Guid> { TypedValue = familyId.Value });
        return familyId;
    }
}
