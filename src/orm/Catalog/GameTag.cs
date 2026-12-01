using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GameHub.Orm.Catalog;

[Table("game_tags", Schema = "public")]
internal sealed class GameTag
{
    [Key, Column("game_id", Order = 0)]
    public Guid GameId { get; init; }

    [Key, Column("tag_id", Order = 1)]
    public string TagId { get; init; } = "";
}
