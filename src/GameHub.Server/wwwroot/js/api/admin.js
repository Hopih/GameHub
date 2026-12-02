function isGame(game) {
    return Number.isSafeInteger(game?.id) && typeof game.name === "string"
        && Array.isArray(game.tagSlugs) && game.tagSlugs.every(slug => typeof slug === "string");
}

export function createAdminApi(session) {
    async function read(path, options) {
        const response = await session.request(path, options);
        return response.json();
    }

    async function save(path, method, data) {
        const game = await read(path, {
            method,
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(data)
        });
        if (!isGame(game)) throw new Error("Сервер вернул карточку в неизвестном формате.");
        return game;
    }

    return {
        async getGames(page, search, cursor) {
            const params = new URLSearchParams({ page: String(page) });
            if (search) params.set("search", search);
            if (cursor != null) params.set("cursor", String(cursor));
            const data = await read(`/admin/games?${params}`);
            if (!Array.isArray(data?.results) || !data.results.every(isGame)
                || data.page !== page || typeof data.hasNext !== "boolean") {
                throw new Error("Сервер вернул каталог в неизвестном формате.");
            }
            if (data.nextCursor != null && typeof data.nextCursor !== "string" && !Number.isSafeInteger(data.nextCursor)) {
                throw new Error("Сервер вернул курсор в неизвестном формате.");
            }
            return data;
        },
        async getTags() {
            const data = await read("/admin/tags");
            if (!Array.isArray(data?.results) || !data.results.every(tag =>
                typeof tag?.slug === "string" && typeof tag.name === "string")) {
                throw new Error("Сервер вернул теги в неизвестном формате.");
            }
            return data.results;
        },
        createGame(game) {
            return save("/admin/games", "POST", game);
        },
        updateGameTags(id, tagSlugs) {
            return save("/admin/games/tags", "PUT", { id, tagSlugs });
        }
    };
}
