using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GameHub.Orm.Catalog;

[Table("games", Schema = "public")]
public sealed class Game
{
    [Key, Column("id")]
    public Guid Id { get; init; }

    [Column("title")]
    public string Title { get; set; } = "";

    [Column("description")]
    public string Description { get; set; } = "";
}
