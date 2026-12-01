using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GameHub.Server.Models;

[Table("steam_game_mappings", Schema = "public")]
internal sealed class SteamGameMapping
{
    [Key, Column("rawg_game_id")]
    public int RawgGameId { get; init; }

    [Column("steam_app_id")]
    public long AppId { get; init; }

    [Column("game_name")]
    public string Name { get; init; } = "";
}
