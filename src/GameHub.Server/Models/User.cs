using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace GameHub.Server.Models;

[Table("users", Schema = "public")]
public class User
{
    [Key, Column("id")]
    public Guid Id { get; set; }

    [Column("nickname")]
    public string Nickname { get; set; } = string.Empty;

    [Column("email")]
    public string Email { get; set; } = string.Empty;

    [JsonIgnore]
    [Column("password_hash")]
    public string PasswordHash { get; set; } = string.Empty;

    [Column("role")]
    public string Role { get; set; } = "player";

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
