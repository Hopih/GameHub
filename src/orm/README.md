# ORM GameHub для PostgreSQL

Библиотека для .NET 8 и новее использует Npgsql. Она кэширует маппинг модели, строит SQL с позиционными параметрами и загружает сущности по именам колонок.

## Подключение

GameHub.Server ссылается на GameHub.Orm.csproj и создаёт один PgDb со строкой подключения из конфигурации. Сервер выполняет через него запросы к PostgreSQL и транзакции обновления сессий.

Для каталога GameHub метод EnsureSchemaAsync создаёт таблицы public.games, public.tags и public.game_tags в новой базе. Его запускают при первоначальной настройке. SQL доступен в [Schema/catalog.sql](Schema/catalog.sql).

~~~csharp
using GameHub.Orm;
using GameHub.Orm.Catalog;

await using var db = new PgDb(connectionString);
var catalog = new GameCatalog(db);

await catalog.EnsureSchemaAsync(cancellationToken);
await using var input = File.OpenRead(catalogPath);
await catalog.ImportAsync(input, cancellationToken);

var cozyGames = await catalog.FindByTagAsync("cozy", cancellationToken);
var games = db.Table<Game, Guid>();
var game = await games.FindAsync(gameId, cancellationToken);

if (game is not null)
{
    game.Description = newDescription;
    await games.UpdateAsync(game, cancellationToken);
}
~~~

Передайте в catalogPath путь к JSON-файлу с массивами tags и games. Для тега укажите id, name и description. Для игры укажите title, description, массив tags со строковыми ID тегов и при необходимости id. Значение gameId берётся из приложения или из результатов поиска.

## Маппинг

- Поставьте [Table] на класс с открытым конструктором без параметров. Для свойств с открытым чтением и записью укажите [Column] с именем колонки.
- Отметьте одну колонку атрибутом [Key]. Модель должна содержать хотя бы одну колонку с данными. Первичный ключ назначает вызывающий код.
- Для свойств используйте типы, которые Npgsql умеет читать из соответствующих колонок. Для явного типа входного параметра можно указать TypeName в [Column].
- FindAsync ищет по первичному ключу. InsertAsync, UpdateAsync, DeleteAsync и UpsertAsync возвращают число затронутых строк. Методы QueryAsync и QueryFirstOrDefaultAsync в PgTable принимают SQL, который возвращает все колонки модели под их именами из маппинга. В PgSession эти методы принимают функцию для чтения строк с произвольным набором колонок.
- InTransactionAsync передаёт PgSession в функцию. Выполняйте команды через эту сессию последовательно. При исключении транзакция откатывается.

## Импорт

Игры и теги импортируются одной транзакцией. Повторный импорт обновляет существующие записи и заменяет набор тегов только для игр из файла. Игры и теги, отсутствующие в новом файле, сохраняются в базе.

Для старых файлов без id импорт вычисляет UUID по названию без учёта регистра и повторных пробелов. Чтобы при переименовании сохранить игру, укажите её существующий UUID в поле id.

