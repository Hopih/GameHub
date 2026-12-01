using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using GameHub.Orm.Catalog;

namespace GameHub.Orm.Tests;

public sealed class EntityMapTests
{
    [Fact]
    public void GeneratesCrudSqlWithQuotedIdentifiersAndPositionalParameters()
    {
        var map = EntityMap<GameNote>.Instance;

        Assert.Equal("""SELECT "display""name", "id", "rating" FROM "app data"."game""notes" WHERE "id" = $1""", map.FindSql);
        Assert.Equal("""INSERT INTO "app data"."game""notes" ("display""name", "id", "rating") VALUES ($1, $2, $3)""", map.InsertSql);
        Assert.Equal("""UPDATE "app data"."game""notes" SET "display""name" = $1, "rating" = $2 WHERE "id" = $3""", map.UpdateSql);
        Assert.Equal("""DELETE FROM "app data"."game""notes" WHERE "id" = $1""", map.DeleteSql);
        Assert.Equal(
            map.InsertSql + " " + """
                ON CONFLICT ("id") DO UPDATE SET "display""name" = EXCLUDED."display""name", "rating" = EXCLUDED."rating"
                """,
            map.UpsertSql);
    }

    [Fact]
    public void InsertUsesColumnOrderAndPreservesTheTypeOfANullParameter()
    {
        var note = new GameNote { Id = Guid.NewGuid(), Title = "Player's notes" };

        var parameters = EntityMap<GameNote>.Instance.InsertParameters(note);

        Assert.Collection(parameters,
            parameter => Assert.Equal(note.Title, parameter.Value),
            parameter => Assert.Equal(note.Id, parameter.Value),
            parameter =>
            {
                Assert.Same(DBNull.Value, parameter.Value);
                Assert.Equal("integer", parameter.DataTypeName);
            });
    }

    [Fact]
    public void UpdatePlacesTheKeyAfterTheValues()
    {
        var note = new GameNote { Id = Guid.NewGuid(), Title = "Updated note", Rating = 8 };

        var parameters = EntityMap<GameNote>.Instance.UpdateParameters(note);

        Assert.Collection(parameters,
            parameter => Assert.Equal(note.Title, parameter.Value),
            parameter => Assert.Equal(8, parameter.Value),
            parameter => Assert.Equal(note.Id, parameter.Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(8)]
    public void ReadsColumnsAtTheSuppliedOrdinalsAndSupportsNullableValues(int? rating)
    {
        var id = Guid.NewGuid();
        using var rows = CreateNoteTable();
        rows.Rows.Add((object?)rating ?? DBNull.Value, id, "Player's notes");
        using var reader = rows.CreateDataReader();
        var map = EntityMap<GameNote>.Instance;

        Assert.True(reader.Read());
        var note = map.Read(reader, [2, 1, 0]);

        Assert.Equal(id, note.Id);
        Assert.Equal("Player's notes", note.Title);
        Assert.Equal(rating, note.Rating);
    }

    [Fact]
    public void RejectsDatabaseNullForANonNullableProperty()
    {
        using var rows = CreateNoteTable();
        rows.Rows.Add(DBNull.Value, DBNull.Value, "Player's notes");
        using var reader = rows.CreateDataReader();
        var map = EntityMap<GameNote>.Instance;
        Assert.True(reader.Read());

        var error = Assert.Throws<InvalidOperationException>(() => map.Read(reader, [2, 1, 0]));

        Assert.Equal("Column \"id\" contains NULL for Id.", error.Message);
    }

    [Fact]
    public void RejectsANullPrimaryKeyWhenBindingAnEntity()
    {
        var tag = new Tag { Id = null!, Name = "Cozy" };

        var error = Assert.Throws<InvalidOperationException>(() => EntityMap<Tag>.Instance.InsertParameters(tag));

        Assert.Contains("primary key Id cannot be null", error.Message);
    }

    [Fact]
    public void RejectsAnEntityWithoutATableMapping()
    {
        var error = Assert.Throws<InvalidOperationException>(() => EntityMap<object>.Instance);

        Assert.Contains("requires a [Table] mapping", error.Message);
    }

    [Fact]
    public void RejectsDuplicateColumnNames()
    {
        var error = Assert.Throws<InvalidOperationException>(() => EntityMap<DuplicateColumnEntity>.Instance);

        Assert.Contains("duplicate column names", error.Message);
    }

    [Fact]
    public void UsesOrderedParametersForACompositeKey()
    {
        var map = EntityMap<GameTag>.Instance;
        var gameId = Guid.NewGuid();

        map.ValidateKey(typeof((Guid, string)));
        var parameters = map.KeyParameters((gameId, "cozy"));

        Assert.Equal("""SELECT "game_id", "tag_id" FROM "public"."game_tags" WHERE "game_id" = $1 AND "tag_id" = $2""", map.FindSql);
        Assert.Collection(parameters,
            parameter => Assert.Equal(gameId, parameter.Value),
            parameter => Assert.Equal("cozy", parameter.Value));
        Assert.Null(map.UpdateSql);
        Assert.EndsWith("""ON CONFLICT ("game_id", "tag_id") DO NOTHING""", map.UpsertSql);
    }

    [Fact]
    public void RejectsACompositeKeyWithReversedTypes()
    {
        var map = EntityMap<GameTag>.Instance;

        var error = Assert.Throws<InvalidOperationException>(() => map.ValidateKey(typeof((string, Guid))));

        Assert.Contains("does not match the mapping for GameTag", error.Message);
    }

    private static DataTable CreateNoteTable()
    {
        var rows = new DataTable();
        rows.Columns.Add("rating", typeof(int));
        rows.Columns.Add("id", typeof(Guid));
        rows.Columns.Add("display\"name", typeof(string));
        return rows;
    }

    [Table("game\"notes", Schema = "app data")]
    private sealed class GameNote
    {
        [Column("display\"name")]
        public string Title { get; set; } = "";

        [Key, Column("id")]
        public Guid Id { get; init; }

        [Column("rating", TypeName = "integer")]
        public int? Rating { get; set; }
    }

    [Table("duplicate_columns")]
    private sealed class DuplicateColumnEntity
    {
        [Key, Column("id")]
        public int Id { get; set; }

        [Column("id")]
        public int OtherId { get; set; }
    }
}
