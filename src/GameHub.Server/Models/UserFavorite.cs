using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GameHub.Server.Models;

[Table("user_favorites", Schema = "public")]
internal sealed class UserFavorite
{
    [Key, Column("user_id", Order = 0)]
    public Guid UserId { get; init; }

    [Key, Column("rawg_game_id", Order = 1)]
    public int GameId { get; init; }

    [Column("game", TypeName = "jsonb")]
    public string GameJson { get; init; } = "";

    [Column("added_at"), DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public DateTime AddedAt { get; init; }
}
