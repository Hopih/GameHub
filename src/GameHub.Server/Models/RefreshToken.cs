using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GameHub.Server.Models;

[Table("refresh_tokens", Schema = "public")]
internal sealed class RefreshToken
{
    [Key, Column("id"), DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public Guid Id { get; init; }

    [Column("user_id")]
    public Guid UserId { get; init; }

    [Column("family_id")]
    public Guid FamilyId { get; init; }

    [Column("token_hash")]
    public string TokenHash { get; init; } = "";

    [Column("expires_at")]
    public DateTime ExpiresAt { get; init; }

    [Column("revoked_at")]
    public DateTime? RevokedAt { get; init; }

    [Column("revoke_reason")]
    public string? RevokeReason { get; init; }

    [Column("replaced_by")]
    public Guid? ReplacedBy { get; init; }
}
