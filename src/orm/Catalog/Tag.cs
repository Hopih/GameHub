using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GameHub.Orm.Catalog;

[Table("tags", Schema = "public")]
public sealed class Tag
{
    [Key, Column("id")]
    public string Id { get; init; } = "";

    [Column("name")]
    public string Name { get; set; } = "";

    [Column("description")]
    public string Description { get; set; } = "";
}
