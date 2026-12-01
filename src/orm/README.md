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
- Отметьте ключевые колонки атрибутом [Key]. Для составного ключа пронумеруйте их через Column(Order = ...) с нуля и укажите ValueTuple как TKey, например Table<UserFavorite, (Guid, int)>().
- DatabaseGeneratedOption.Identity обозначает колонку, которую при вставке заполняет PostgreSQL. DatabaseGeneratedOption.Computed исключает колонку из вставки и обновления. UpsertAsync требует ключ от вызывающего кода и обновляет только поля, участвующие во вставке.
- Для свойств используйте типы, которые Npgsql умеет читать из соответствующих колонок. Для явного типа входного параметра можно указать TypeName в [Column].
- FindAsync ищет по первичному ключу. InsertAsync, InsertManyAsync, UpdateAsync, DeleteAsync и UpsertAsync возвращают число затронутых строк. InsertReturningAsync возвращает сохранённую сущность со значениями из базы.
- InTransactionAsync передаёт PgSession в функцию. Выполняйте команды через эту сессию последовательно. При исключении транзакция откатывается. В этой сессии доступны ForUpdate и AcquireTransactionLockAsync.

## Запросы

Where принимает выражение над моделью. ORM переводит сравнения, NULL, логические операторы и функции PgFunctions в PostgreSQL, а значения передаёт параметрами. OrderBy, OrderByDescending и ThenBy задают сортировку. ToListAsync читает сущности, FirstOrDefaultAsync — первую сущность, SelectAsync — выбранное значение. LeftJoinAsync и InnerJoinAsync соединяют два запроса из одной сессии. В результате LEFT JOIN пустая правая сторона представлена null.

~~~csharp
var games = await db.Table<Game, Guid>()
    .Where(game => PgFunctions.Lower(game.Title) == PgFunctions.Lower(title))
    .OrderBy(game => game.Title)
    .ThenBy(game => game.Id)
    .ToListAsync(cancellationToken);
~~~

UpdateAsync с инициализатором задаёт только перечисленные свойства. Для такого обновления и для массового удаления требуется Where. Для удаления по ключу используется DeleteAsync на таблице.

## Импорт

Игры и теги импортируются одной транзакцией. Повторный импорт обновляет существующие записи и заменяет набор тегов только для игр из файла. Игры и теги, отсутствующие в новом файле, сохраняются в базе.

Для старых файлов без id импорт вычисляет UUID по названию без учёта регистра и повторных пробелов. Чтобы при переименовании сохранить игру, укажите её существующий UUID в поле id.

