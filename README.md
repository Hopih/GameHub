# 🎮 GameHub

GameHub помогает выбрать следующую игру. Ищите знакомые названия в каталоге RAWG или опишите, во что хочется сыграть, например «кооперативная головоломка на один вечер». Сохраняйте находки в избранное, чтобы получать похожие игры и читать их новости из Steam.

[Быстрый старт](#быстрый-старт) · [Рекомендации](#как-работают-рекомендации) · [Тесты](#тесты) · [Карта проекта](#карта-проекта)

![Дизайн-концепт главной страницы GameHub](design/concepts/home.png)

Другие макеты интерфейса — [подбор игр](design/concepts/discovery.png) и [каталог на телефоне](design/concepts/mobile-catalog.png).

## Что внутри

| Раздел | Что можно сделать |
| --- | --- |
| **Каталог** · `/` | Найти игру по названию, выбрать жанр и отсортировать выдачу по популярности, дате выхода, оценке или названию. |
| **Избранное** · `/library` | Войти в аккаунт и собрать свою подборку. Карточки сохраняются в PostgreSQL и доступны при следующем входе. |
| **Для тебя** · `/recommendations` | Подобрать игры по описанию и тегам или включить персональные рекомендации по избранному. |
| **Новости Steam** · `/news` | Найти новости отдельной игры или прочитать общую ленту по играм из избранного. |

## Быстрый старт

Для каталога, аккаунтов и избранного понадобятся **.NET 10 SDK**, запущенный **PostgreSQL** с утилитой `psql` и **ключ RAWG API**. Команды ниже рассчитаны на PowerShell 7.2 или новее и запускаются из корня репозитория.

### 1. Создайте базу

На локальном экземпляре PostgreSQL выполните первый скрипт от имени администратора. Он создаст базу `gamehub` и роль `gamehub_app`. Второй командой задайте пароль роли, затем примените схему от её имени.

```powershell
psql -h localhost -U postgres -d postgres -v ON_ERROR_STOP=1 -f database/create-database.sql
psql -h localhost -U postgres -d postgres -c '\password gamehub_app'
psql -h localhost -U gamehub_app -d gamehub -v ON_ERROR_STOP=1 -f src/GameHub.Server/Infrastructure/Sql/schema.sql
```

### 2. Настройте и запустите сервер

Введите ключ RAWG и строку подключения с паролем из первого шага. Пример строки — `Host=localhost;Database=gamehub;Username=gamehub_app;Password=ваш_пароль`. Команды создадут локальный ключ подписи JWT и отключат кеш Redis для первого запуска.

```powershell
$env:RAWG_API_KEY = Read-Host 'Ключ RAWG API' -MaskInput
$env:GAMEHUB_CONNECTION_STRING = Read-Host 'Строка подключения PostgreSQL' -MaskInput
$env:GAMEHUB_JWT_KEY = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$env:GAMEHUB_CACHE_TTL_SECONDS = '0'

dotnet run --project src/GameHub.Server
```

Откройте [GameHub](http://localhost:8080/). Проверить сервер можно по адресу [/health](http://localhost:8080/health), а подключение к PostgreSQL — через [/health/db](http://localhost:8080/health/db). Оба адреса при успешной проверке вернут `OK`.

## Как работают рекомендации

В режиме поиска по описанию модель превращает текст в вектор, а Qdrant ищет близкие игры. Можно добавить до шести тегов, чтобы ограничить выдачу играми со всеми выбранными признаками. В персональном режиме для подбора используются игры, которые пользователь сохранил в избранное.

Чтобы подключить полный стек, остановите сервер сочетанием `Ctrl+C` и выполните команды в том же окне PowerShell. Docker Compose поднимет Qdrant, модель эмбеддингов, модель повторного ранжирования и Redis. При первом запуске контейнеры с моделями скачают их веса.

```powershell
docker compose up -d --wait --wait-timeout 720
Remove-Item Env:GAMEHUB_CACHE_TTL_SECONDS -ErrorAction SilentlyContinue
dotnet run --project src/GameHub.Server
```

Игровой индекс наполняется отдельно. Пробный импорт на 64 игры позволяет проверить загрузку, а полный импорт на 10 000 игр публикует индекс для поиска. Команды импорта, настройка кеша и портов описаны в [руководстве по инфраструктуре](infrastructure/README.md).

## Тесты

Сервер и ORM проверяются через xUnit. Для тестов браузерных модулей подойдёт Node.js 24 со встроенным тестовым раннером.

```powershell
dotnet test GameHub.sln -c Release
node --test tests/*.test.mjs
```

Два интеграционных теста используют отдельные сервисы. Для их запуска задайте `GAMEHUB_TEST_DATABASE` со строкой подключения к тестовой базе с применённой схемой и `GAMEHUB_TEST_REDIS` с адресом тестового Redis. Без соответствующей переменной тест будет пропущен.

## Карта проекта

| Где смотреть | Что там находится |
| --- | --- |
| [Сервер](src/GameHub.Server/) | HTTP-сервер на `HttpListener`, маршруты, контроллеры и авторизация. |
| [Веб-интерфейс](src/GameHub.Server/wwwroot/) | Страницы, стили и JavaScript-модули. Сервер раздаёт их напрямую. |
| [Интеграции](src/GameHub.Server/Infrastructure/) | Клиенты RAWG и Steam, импорт игр и поиск рекомендаций. |
| [GameHub.Orm](src/orm/README.md) | Собственная ORM для PostgreSQL на базе Npgsql, с примерами маппинга и запросов. |
| [SQL-схема](src/GameHub.Server/Infrastructure/Sql/) | Таблицы приложения и миграции. |
| [Compose](compose.yaml) | Сервисы поиска и кеша, их порты и тома. |
