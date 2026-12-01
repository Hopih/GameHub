using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GameHub.Server.Models;

[Table("user_recommendation_settings", Schema = "public")]
internal sealed class UserRecommendationSettings
{
    [Key, Column("user_id")]
    public Guid UserId { get; init; }

    [Column("by_description")]
    public bool ByDescription { get; init; }

    [Column("by_personal")]
    public bool ByPersonal { get; init; }
}
