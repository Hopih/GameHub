import { createAdminApi } from "./api/admin.js";
import { createSession } from "./api/session.js";
import { createPagination } from "./components/pagination.js";
import { bindAccount } from "./features/account.js";
import { createIcon, setGameImage } from "./shared/dom.js";
import { createNotifier } from "./ui/notification.js";

const get = id => document.getElementById(id);
const notify = createNotifier();
const session = createSession({
    onSignInRequired: message => openLogin(message),
    onError: error => notify(error.message)
});
const openLogin = bindAccount(session, notify);
const api = createAdminApi(session);
const access = get("admin-access");
const accessMessage = get("admin-access-message");
const accountEntry = get("account-entry");
const workspace = get("admin-workspace");
const addGame = get("admin-new");
const search = get("admin-search");
const gamesList = get("admin-games");
const catalogStatus = get("admin-catalog-status");
const retryGames = get("admin-retry-games");
const editor = get("admin-game-form");
const editorTitle = get("admin-editor-title");
const editorFields = get("admin-fields");
const nameField = get("admin-name");
const descriptionField = get("admin-description");
const tagSearch = get("admin-tag-search");
const tagResults = get("admin-tag-results");
const tagsList = get("admin-game-tags");
const tagStatus = get("admin-tag-status");
const retryTags = get("admin-retry-tags");
const editorError = get("admin-editor-error");
const editorStatus = get("admin-editor-status");
const save = get("admin-save");
const pageCursors = new Map();

let accessRevision = 0;
let catalogRequest = 0;
let page = 1;
let query = "";
let games = [];
let tags = null;
let tagsFailed = false;
let draft = null;
let saving = false;

const pagination = createPagination({
    onPrevious: () => void loadGames(page - 1),
    onNext: () => void loadGames(page + 1)
});

function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
}

function showAccess(profile) {
    accessRevision++;
    catalogRequest++;
    const allowed = profile?.role === "admin";
    access.hidden = allowed;
    workspace.hidden = !allowed;
    addGame.hidden = !allowed;
    accountEntry.disabled = Boolean(profile);
    accessMessage.textContent = profile
        ? "Для управления каталогом нужна роль администратора."
        : "Войди с учётной записью администратора.";
    search.value = query = "";
    page = 1;
    pageCursors.clear();
    games = [];
    tags = null;
    tagsFailed = false;
    saving = false;
    showEditor(null, false);
    gamesList.replaceChildren();
    if (allowed) {
        void loadGames(1);
        void loadTags();
    }
}

async function loadGames(targetPage = page) {
    const request = ++catalogRequest;
    catalogStatus.textContent = "Загружаем игры…";
    retryGames.hidden = true;
    gamesList.setAttribute("aria-busy", "true");
    pagination.render({ page, hasNext: false, disabled: true, hidden: games.length === 0 });
    try {
        const data = await api.getGames(targetPage, query, pageCursors.get(targetPage));
        if (request !== catalogRequest) return;
        games = data.results;
        page = data.page;
        if (data.nextCursor == null) pageCursors.delete(page + 1);
        else pageCursors.set(page + 1, data.nextCursor);
        renderGames();
        catalogStatus.textContent = games.length ? "" : (query ? "Игры по этому запросу не найдены." : "В каталоге пока нет игр.");
        pagination.render({ page, hasNext: data.hasNext, disabled: false, hidden: page === 1 && !data.hasNext });
    } catch (error) {
        if (request !== catalogRequest) return;
        catalogStatus.textContent = targetPage === page && !games.length
            ? "Не удалось загрузить каталог."
            : "Не удалось обновить список игр.";
        retryGames.hidden = false;
        retryGames.onclick = () => void loadGames(targetPage);
        console.error(error);
    } finally {
        if (request === catalogRequest) gamesList.setAttribute("aria-busy", "false");
    }
}

async function loadTags() {
    const revision = accessRevision;
    tagsFailed = false;
    renderTagResults();
    try {
        const data = await api.getTags();
        if (revision !== accessRevision) return;
        tags = new Map(data.map(tag => [tag.slug, tag.name]));
        renderGames();
        renderChips();
    } catch (error) {
        if (revision !== accessRevision) return;
        tagsFailed = true;
        console.error(error);
    } finally {
        if (revision === accessRevision) renderTagResults();
    }
}

function tagName(slug) {
    return tags?.get(slug) || slug;
}

function renderGames() {
    const focused = gamesList.contains(document.activeElement) ? document.activeElement.dataset.gameId : null;
    gamesList.replaceChildren(...games.map(game => {
        const item = element("li");
        const row = element("button", "admin-game-row");
        row.type = "button";
        row.dataset.gameId = game.id;
        row.setAttribute("aria-pressed", String(draft?.game?.id === game.id));
        row.setAttribute("aria-label", `Редактировать теги: ${game.name}, ID ${game.id}`);
        row.addEventListener("click", () => {
            if (saving) return;
            if (draft?.game?.id !== game.id) {
                if (!canSwitchEditor()) return;
                showEditor(game);
            }
            (tagSearch.disabled ? editorTitle : tagSearch).focus();
        });
        const identity = element("span", "admin-row-game");
        const cover = element("span", "admin-cover", Array.from(game.name.trim())[0]?.toUpperCase() || "—");
        cover.setAttribute("aria-hidden", "true");
        if (game.background_image) {
            const image = element("img");
            image.loading = "lazy";
            image.decoding = "async";
            setGameImage(image, game.background_image);
            cover.append(image);
        }
        const label = element("span", "admin-row-name");
        label.append(element("strong", "", game.name), element("small", "", `ID ${game.id}`));
        identity.append(cover, label);
        const preview = element("span", "admin-row-tags");
        const tagSlugs = [...new Set(game.tagSlugs)];
        if (tagSlugs.length) {
            for (const slug of tagSlugs.slice(0, 2)) preview.append(element("span", "admin-chip", tagName(slug)));
            if (tagSlugs.length > 2) preview.append(element("span", "admin-chip", `+${tagSlugs.length - 2}`));
        } else {
            preview.append(element("span", "admin-muted", "Без тегов"));
        }
        row.append(identity, preview, createIcon("chevron"));
        item.append(row);
        return item;
    }));
    if (focused) [...gamesList.querySelectorAll("button")].find(row => row.dataset.gameId === focused)?.focus({ preventScroll: true });
}

function showEditor(game, open = true) {
    draft = open ? { game, tags: new Set(game?.tagSlugs) } : null;
    const creating = open && !game;
    editor.hidden = !open;
    get("admin-empty-editor").hidden = open;
    get("admin-create-fields").hidden = !creating;
    get("admin-game-identity").hidden = !game;
    editorTitle.textContent = creating ? "Новая игра" : game ? "Редактирование тегов" : "Карточка игры";
    get("admin-game-name").textContent = game?.name || "";
    get("admin-game-id").textContent = game ? `ID ${game.id}` : "";
    nameField.disabled = descriptionField.disabled = !creating;
    nameField.value = descriptionField.value = tagSearch.value = "";
    nameField.setCustomValidity("");
    descriptionField.setCustomValidity("");
    editorError.textContent = editorStatus.textContent = "";
    for (const row of gamesList.querySelectorAll("button")) {
        row.setAttribute("aria-pressed", String(Boolean(game) && Number(row.dataset.gameId) === game.id));
    }
    renderChips();
    renderTagResults();
    renderSaveState();
}

function hasChanges() {
    if (!draft) return false;
    if (!draft.game) return Boolean(nameField.value || descriptionField.value || draft.tags.size);
    const original = new Set(draft.game.tagSlugs);
    return original.size !== draft.tags.size || [...draft.tags].some(slug => !original.has(slug));
}

function canSwitchEditor() {
    return !saving && (!hasChanges() || window.confirm("Сбросить несохранённые изменения?"));
}

function renderSaveState() {
    editorFields.disabled = saving;
    addGame.disabled = saving;
    save.disabled = saving || !hasChanges();
    save.textContent = saving ? "Сохранение…" : draft?.game ? "Сохранить теги" : "Добавить игру";
}

function changeTag(slug, selected) {
    if (!draft || saving) return;
    if (selected) {
        draft.tags.add(slug);
        tagSearch.value = "";
    } else {
        draft.tags.delete(slug);
    }
    editorError.textContent = editorStatus.textContent = "";
    renderChips();
    renderTagResults();
    renderSaveState();
    if (!tagSearch.disabled) tagSearch.focus();
    else tagsList.querySelector("button")?.focus();
}

function renderChips() {
    const selected = [...(draft?.tags || [])];
    get("admin-tag-count").textContent = selected.length ? String(selected.length) : "";
    get("admin-no-tags").hidden = selected.length > 0;
    tagsList.replaceChildren(...selected.map(slug => {
        const item = element("li");
        const name = tagName(slug);
        const chip = element("button", "admin-chip", name);
        chip.type = "button";
        chip.setAttribute("aria-label", `Убрать тег «${name}» (${slug})`);
        const cross = element("span", "", "×");
        cross.setAttribute("aria-hidden", "true");
        chip.append(cross);
        chip.addEventListener("click", () => changeTag(slug, false));
        item.append(chip);
        return item;
    }));
}

function renderTagResults() {
    tagSearch.disabled = !tags;
    retryTags.hidden = !tagsFailed;
    tagResults.replaceChildren();
    tagResults.hidden = true;
    tagStatus.textContent = tagsFailed ? "Не удалось загрузить список тегов." : tags ? "" : "Загружаем теги…";
    const term = tagSearch.value.trim().toLocaleLowerCase("ru");
    if (!tags || !term || !draft) return;
    const matches = [...tags].filter(([slug, name]) => !draft.tags.has(slug)
        && (slug.toLowerCase().includes(term) || name.toLocaleLowerCase("ru").includes(term)));
    tagStatus.textContent = !matches.length ? "Подходящие теги не найдены." : matches.length > 8 ? "Уточни поиск, чтобы увидеть остальные теги." : "";
    tagResults.hidden = matches.length === 0;
    for (const [slug, name] of matches.slice(0, 8)) {
        const item = element("li");
        const option = element("button", "", name);
        option.type = "button";
        option.append(element("small", "", slug));
        option.addEventListener("click", () => changeTag(slug, true));
        item.append(option);
        tagResults.append(item);
    }
}

get("admin-search-form").addEventListener("submit", event => {
    event.preventDefault();
    query = search.value.trim();
    games = [];
    gamesList.replaceChildren();
    page = 1;
    pageCursors.clear();
    void loadGames(1);
});
addGame.addEventListener("click", () => {
    if (!canSwitchEditor()) return;
    showEditor(null);
    nameField.focus();
});
get("admin-cancel").addEventListener("click", () => {
    const previous = draft?.game?.id;
    showEditor(null, false);
    ([...gamesList.querySelectorAll("button")].find(row => Number(row.dataset.gameId) === previous) || addGame).focus();
});
retryTags.addEventListener("click", loadTags);
tagSearch.addEventListener("input", renderTagResults);
tagSearch.addEventListener("keydown", event => {
    if (event.key !== "Enter") return;
    event.preventDefault();
    tagResults.querySelector("button")?.click();
});
for (const field of [nameField, descriptionField]) {
    field.addEventListener("input", () => {
        field.setCustomValidity("");
        renderSaveState();
    });
}

editor.addEventListener("submit", async event => {
    event.preventDefault();
    if (saving || !hasChanges()) return;
    const { game, tags: selected } = draft;
    const name = nameField.value.trim();
    const description = descriptionField.value.trim();
    if (!game) {
        nameField.setCustomValidity(name ? "" : "Введи название игры.");
        descriptionField.setCustomValidity(description ? "" : "Введи описание игры.");
        if (!editor.reportValidity()) return;
    }
    const revision = accessRevision;
    const tagSlugs = [...selected];
    saving = true;
    renderSaveState();
    editorError.textContent = editorStatus.textContent = "";
    try {
        const saved = game ? await api.updateGameTags(game.id, tagSlugs) : await api.createGame({ name, description, tagSlugs });
        if (revision !== accessRevision) return;
        showEditor(saved);
        editorStatus.textContent = game ? "Теги сохранены." : "Игра добавлена в каталог.";
        notify(editorStatus.textContent);
        void loadGames();
    } catch (error) {
        if (revision !== accessRevision) return;
        editorError.textContent = error.message || "Не удалось сохранить игру. Попробуй ещё раз.";
    } finally {
        if (revision === accessRevision) {
            saving = false;
            renderSaveState();
        }
    }
});

session.subscribe(showAccess);
void session.restore().then(() => {
    if (!session.profile && accessRevision === 0) showAccess(null);
}).catch(error => {
    if (accessRevision === 0) showAccess(null);
    notify(error.message);
});
