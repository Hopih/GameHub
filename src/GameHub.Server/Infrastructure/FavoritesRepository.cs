using GameHub.Orm;
using GameHub.Server.Models;

namespace GameHub.Server.Infrastructure;

public sealed class FavoritesRepository(PgDb database)
{
    private PgTable<UserFavorite, (Guid, int)> Favorites => database.Table<UserFavorite, (Guid, int)>();

    public Task<IReadOnlyList<string>> ListAsync(Guid userId) =>
        Favorites.Where(row => row.UserId == userId)
            .OrderByDescending(row => row.AddedAt)
            .ThenBy(row => row.GameId)
            .SelectAsync(row => row.GameJson);

    public Task SaveAsync(Guid userId, int gameId, string gameJson) =>
        Favorites.UpsertAsync(new UserFavorite
        {
            UserId = userId,
            GameId = gameId,
            GameJson = gameJson
        });

    public Task DeleteAsync(Guid userId, int gameId) =>
        Favorites.DeleteAsync((userId, gameId));

    public Task ClearAsync(Guid userId) =>
        Favorites.Where(row => row.UserId == userId).DeleteAsync();
}
