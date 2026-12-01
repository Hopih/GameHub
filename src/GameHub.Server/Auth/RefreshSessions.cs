using GameHub.Orm;
using GameHub.Server.Models;
using Npgsql;

namespace GameHub.Server.Auth;

public sealed class RefreshSessions(PgDb database, TokenService tokens)
{
    private const string Rotated = "rotated";
    private static readonly TimeSpan ReuseGrace = TimeSpan.FromSeconds(5);

    public async Task RunCleanupAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            do
            {
                try
                {
                    await database.Table<RefreshToken, Guid>()
                        .Where(row => row.ExpiresAt <= PgFunctions.StatementTimestamp())
                        .DeleteAsync(cancellationToken);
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
        await database.Table<RefreshToken, Guid>().InsertAsync(new RefreshToken
        {
            UserId = userId,
            FamilyId = Guid.NewGuid(),
            TokenHash = refresh.Hash,
            ExpiresAt = refresh.ExpiresAt
        });
        return (refresh.Token, refresh.ExpiresAt);
    }

    public Task<(User User, string Token, DateTime ExpiresAt)?> RotateAsync(string token) =>
        database.InTransactionAsync<(User User, string Token, DateTime ExpiresAt)?>(async (session, ct) =>
        {
            var hash = TokenService.HashRefreshToken(token);
            var familyId = await LockFamilyAsync(session, hash, ct);
            if (familyId is null)
                return null;

            var table = session.Table<RefreshToken, Guid>();
            var current = await table.Where(row => row.TokenHash == hash).ForUpdate().FirstOrDefaultAsync(ct);
            if (current is null)
                return null;

            var now = await session.GetStatementTimestampAsync(ct);
            if (current.RevokedAt is null && current.ExpiresAt > now)
            {
                var user = await session.Table<User, Guid>().FindAsync(current.UserId, ct);
                if (user is null)
                    return null;

                var next = tokens.CreateRefreshToken();
                var replacement = await table.InsertReturningAsync(new RefreshToken
                {
                    UserId = current.UserId,
                    FamilyId = current.FamilyId,
                    TokenHash = next.Hash,
                    ExpiresAt = current.ExpiresAt
                }, ct);

                await table.Where(row => row.Id == current.Id).UpdateAsync(() => new RefreshToken
                {
                    RevokedAt = now,
                    RevokeReason = Rotated,
                    ReplacedBy = replacement.Id
                }, ct);
                return (user, next.Token, replacement.ExpiresAt);
            }

            // Другая вкладка может прислать старую cookie, пока ответ с новой ещё в пути.
            if (current.RevokeReason == Rotated && current.ExpiresAt > now && current.RevokedAt < now - ReuseGrace)
                await RevokeFamilyAsync(session, current.FamilyId, now, "reuse", ct);

            return null;
        });

    public Task RevokeAsync(string token) =>
        database.InTransactionAsync(async (session, ct) =>
        {
            var familyId = await LockFamilyAsync(session, TokenService.HashRefreshToken(token), ct);
            if (familyId is null)
                return;

            var now = await session.GetStatementTimestampAsync(ct);
            await RevokeFamilyAsync(session, familyId.Value, now, "logout", ct);
        });

    private static Task<int> RevokeFamilyAsync(
        PgSession session, Guid familyId, DateTime now, string reason, CancellationToken ct) =>
        session.Table<RefreshToken, Guid>()
            .Where(row => row.FamilyId == familyId && row.RevokedAt == null)
            .UpdateAsync(() => new RefreshToken { RevokedAt = now, RevokeReason = reason }, ct);

    private static async Task<Guid?> LockFamilyAsync(PgSession session, string hash, CancellationToken ct)
    {
        var matches = await session.Table<RefreshToken, Guid>().Where(row => row.TokenHash == hash)
            .SelectAsync(row => row.FamilyId, ct);
        if (matches.Count == 0)
            return null;

        var familyId = matches[0];
        await session.AcquireTransactionLockAsync(familyId, ct);
        return familyId;
    }
}
