import { getGames, getFeaturedGames, getRecommendations, getPersonalRecommendations } from "./api/games.js";
import { createSession } from "./api/session.js";
import { renderGameCards } from "./components/game-card.js";
import { bindAccount } from "./features/account.js";
import { createCatalog } from "./features/catalog.js";
import { createDiscovery, createRecommendations } from "./features/discovery.js";
import { initSteamNews } from "./features/steam-news.js";
import { createFavorites, bindFavoriteControls } from "./features/favorites.js";
import { initNavigation, scrollToCatalog } from "./features/navigation.js";
import { createNotifier } from "./ui/notification.js";

const notify = createNotifier();
const session = createSession({
    onSignInRequired: message => openLogin(message),
    onError: error => notify(error.message)
});
const openLogin = bindAccount(session, notify);
const favorites = createFavorites(session);
bindFavoriteControls(favorites, session, openLogin, notify);

const page = document.getElementById("main-content").dataset.currentPage;
if (page === "recommendations") {
    initNavigation();
    initRecommendations();
} else {
    initCatalog(page === "library");
}
void session.restore().catch(error => notify(error.message));

function initCatalog(isLibrary) {
    const discovery = isLibrary ? null : createDiscovery(favorites);
    let previewGames = null;
    let previewFailed = false;
    let personalGames = [];
    let latestPersonalPreview = 0;
    let latestRequest = 0;
    const catalog = createCatalog({
        favorites,
        onViewChange(view) {
            if (isLibrary && view === "catalog") location.assign("/#catalog");
            else scrollToCatalog();
        },
        onPageChange: loadCatalog
    });
    initNavigation(catalog);

    if (isLibrary) {
        catalog.show(true);
        return;
    }

    initSteamNews();
    session.subscribe(profile => {
        // При смене аккаунта ответы на запросы предыдущего пользователя больше не применяем.
        latestPersonalPreview++;
        const showedPersonalGames = personalGames.length > 0;
        personalGames = [];
        if (showedPersonalGames) renderPreview();
        if (profile) void loadPersonalPreview();
    });
    favorites.subscribe(changed => {
        if (changed) void loadPersonalPreview();
    });
    window.addEventListener("pageshow", event => {
        if (event.persisted) void loadPersonalPreview();
    });
    const query = new URLSearchParams(location.search).get("q")?.trim();
    if (query) {
        catalog.setQuery(query);
        void getGames().then(setPreview).catch(showPreviewError);
    } else {
        void loadCatalog();
    }
    document.getElementById("retry-spotlights").addEventListener("click", loadSpotlights);
    void loadSpotlights();

    function setPreview(data) {
        if (previewGames) return;
        previewGames = data.results;
        renderPreview();
    }

    function renderPreview() {
        // Популярные игры остаются запасной подборкой, пока персональная недоступна или пуста.
        if (personalGames.length) discovery.setGames(personalGames, true);
        else if (previewGames) discovery.setGames(previewGames);
        else if (previewFailed) discovery.showError();
        else discovery.startLoading();
    }

    function showPreviewError() {
        previewFailed = true;
        renderPreview();
    }

    async function loadPersonalPreview() {
        if (!session.profile) return;
        const request = ++latestPersonalPreview;
        try {
            const { results } = await getPersonalRecommendations(session);
            if (request !== latestPersonalPreview) return;
            personalGames = results;
        } catch (error) {
            if (request !== latestPersonalPreview) return;
            console.error("Не удалось загрузить рекомендации по избранному:", error);
            personalGames = [];
        }
        renderPreview();
    }

    async function loadCatalog(page = 1, sort = "popular", query = "") {
        if (!catalog.startLoading(page, sort, query)) return;
        const request = ++latestRequest;
        const includesPreview = !query && page === 1 && sort === "popular";
        try {
            const data = await getGames(page, sort, query);
            if (request === latestRequest) catalog.setPage(data, sort);
            if (includesPreview) setPreview(data);
        } catch (error) {
            console.error("Не удалось загрузить каталог:", error);
            if (request === latestRequest) catalog.showError();
            if (includesPreview && !previewGames) showPreviewError();
        }
    }

    async function loadSpotlights() {
        discovery.startSpotlightLoading();
        try {
            discovery.setSpotlights(await getFeaturedGames());
        } catch (error) {
            console.error("Не удалось загрузить подборку:", error);
            discovery.showSpotlightError();
        }
    }
}

function initRecommendations() {
    const recommendations = createRecommendations(favorites);
    const form = document.getElementById("recommendation-form");
    const description = document.getElementById("recommendation-description");
    const tagInput = document.getElementById("recommendation-tags");
    const tagChoices = document.getElementById("recommendation-tag-choices");
    const descriptionFields = document.getElementById("recommendation-description-fields");
    const search = document.getElementById("search-recommendations");
    const reset = document.getElementById("reset-recommendations");
    const descriptionResults = document.getElementById("recommended-results");
    const personal = document.getElementById("personal-recommendations");
    const personalStatus = document.getElementById("personal-recommendations-status");
    const personalGrid = document.getElementById("personal-recommendation-games");
    const personalRetry = document.getElementById("retry-personal-recommendations");
    const settings = document.getElementById("recommendation-settings");
    const openSettings = document.getElementById("open-recommendation-settings");
    const cancelSettings = document.getElementById("cancel-recommendation-settings");
    const settingsForm = document.getElementById("recommendation-settings-form");
    const criteria = settingsForm.querySelector("fieldset");
    const saveSettings = settingsForm.querySelector("[type=submit]");
    const settingsError = document.getElementById("recommendation-settings-error");
    const byDescription = document.getElementById("recommendation-sort-description");
    const byPersonal = document.getElementById("recommendation-sort-personal");
    const all = document.getElementById("recommendation-sort-all");
    const defaultSettings = { description: byDescription.defaultChecked, personal: byPersonal.defaultChecked };
    let sortOptions = defaultSettings;
    let accountVersion = 0;
    let activeDescription = "";
    let activeTags = [];
    let latestRequest = 0;
    let latestPersonalRequest = 0;
    const chosenTags = new Map();

    openSettings.addEventListener("click", () => {
        byDescription.checked = sortOptions.description;
        byPersonal.checked = sortOptions.personal;
        updateAll();
        settingsError.hidden = true;
        settings.showModal();
    });
    cancelSettings.addEventListener("click", () => settings.close());
    settings.addEventListener("cancel", event => {
        if (saveSettings.disabled) event.preventDefault();
    });
    byDescription.addEventListener("change", updateAll);
    byPersonal.addEventListener("change", updateAll);
    all.addEventListener("change", () => {
        byDescription.checked = byPersonal.checked = all.checked;
        updateAll();
    });
    settingsForm.addEventListener("submit", async event => {
        event.preventDefault();
        if (saveSettings.disabled) return;
        const next = { description: byDescription.checked, personal: byPersonal.checked };
        if (next.personal && !session.profile) {
            settings.close();
            openLogin("Войди, чтобы получить рекомендации по избранным играм.");
            return;
        }
        if (next.description === sortOptions.description && next.personal === sortOptions.personal) {
            settings.close();
            return;
        }

        const version = accountVersion;
        settingsError.hidden = true;
        setSaving(true);
        try {
            if (session.profile) {
                await session.request("/settings", {
                    method: "PUT",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify(next)
                });
            }
            if (version !== accountVersion) return;
            settings.close();
            applyOptions(next);
        } catch {
            if (version !== accountVersion) return;
            settingsError.textContent = "Не удалось сохранить настройки. Попробуй ещё раз.";
            settingsError.hidden = false;
        } finally {
            if (version === accountVersion) setSaving(false);
        }
    });

    session.subscribe(async profile => {
        const version = ++accountVersion;
        settings.close();
        setSaving(false);
        openSettings.disabled = Boolean(profile);
        applyOptions(defaultSettings);
        if (!profile) return;

        try {
            const response = await session.request("/settings");
            const saved = await response.json();
            if (version !== accountVersion) return;
            if (typeof saved?.description !== "boolean" || typeof saved?.personal !== "boolean") {
                throw new Error("Неверный формат настроек.");
            }
            applyOptions(saved);
        } catch {
            if (version === accountVersion) notify("Не удалось загрузить настройки рекомендаций.");
        } finally {
            if (version === accountVersion) openSettings.disabled = false;
        }
    });

    function setSaving(saving) {
        criteria.disabled = saveSettings.disabled = cancelSettings.disabled = saving;
    }

    function applyOptions(next) {
        const descriptionChanged = sortOptions.description !== next.description;
        const personalChanged = sortOptions.personal !== next.personal;
        sortOptions = next;
        descriptionFields.hidden = description.disabled = search.hidden = !sortOptions.description;
        if (descriptionChanged || personalChanged) void loadRecommendations();
        if (personalChanged) void loadPersonalRecommendations();
    }

    function updateAll() {
        all.checked = byDescription.checked && byPersonal.checked;
        all.indeterminate = byDescription.checked !== byPersonal.checked;
    }

    function enteredTags() {
        return tagInput.value.split(",").map(tag => tag.trim()).filter(Boolean);
    }

    function clearValidity() {
        description.setCustomValidity("");
        tagInput.setCustomValidity("");
    }

    function showTagChoices(unresolvedTags = []) {
        tagChoices.replaceChildren();
        tagChoices.hidden = unresolvedTags.length === 0;
        for (const { input, suggestions } of unresolvedTags) {
            const group = document.createElement("div");
            const label = document.createElement("p");
            label.textContent = suggestions.length
                ? `Выбери тег для «${input}»`
                : `Для «${input}» не нашли близких тегов. Попробуй другой вариант.`;
            const actions = document.createElement("div");
            actions.className = "recommendation-actions";
            for (const option of suggestions) {
                const button = document.createElement("button");
                button.type = "button";
                button.className = "button button-secondary";
                button.textContent = option.isGenre ? `${option.name} (жанр)` : option.name;
                button.addEventListener("click", () => {
                    const tags = enteredTags();
                    const index = tags.indexOf(input);
                    if (index === -1) return;
                    const name = option.name.includes(",") ? option.id : button.textContent;
                    chosenTags.set(name, option.id);
                    tags[index] = name;
                    tagInput.value = tags.join(", ");
                    clearValidity();
                    tagInput.focus();
                    form.requestSubmit();
                });
                actions.append(button);
            }
            group.append(label, actions);
            tagChoices.append(group);
        }
    }

    description.addEventListener("input", clearValidity);
    tagInput.addEventListener("input", () => {
        clearValidity();
        showTagChoices();
        const terms = enteredTags();
        for (const name of chosenTags.keys()) {
            if (!terms.includes(name)) chosenTags.delete(name);
        }
    });

    form.addEventListener("submit", event => {
        event.preventDefault();
        if (!sortOptions.description) return;
        description.value = description.value.trim();
        const terms = enteredTags();
        if (!description.value && terms.length === 0) {
            description.setCustomValidity("Введи описание или хотя бы один тег.");
        }
        if (terms.length > 6 || terms.some(tag => tag.length > 100)) {
            tagInput.setCustomValidity("Введи до 6 тегов по 100 символов.");
        }
        if (!form.reportValidity()) return;
        activeDescription = description.value;
        activeTags = terms.map(tag => chosenTags.get(tag) ?? tag);
        void loadRecommendations();
    });
    reset.addEventListener("click", () => {
        form.reset();
        clearValidity();
        chosenTags.clear();
        activeDescription = "";
        activeTags = [];
        description.focus();
        void loadRecommendations();
    });
    document.getElementById("retry-recommendations").addEventListener("click", loadRecommendations);
    personalRetry.addEventListener("click", loadPersonalRecommendations);
    favorites.subscribe(changed => {
        if (changed && sortOptions.personal) void loadPersonalRecommendations();
    });
    window.addEventListener("pageshow", event => {
        if (event.persisted && sortOptions.personal) void loadPersonalRecommendations();
    });
    void loadRecommendations();

    async function loadRecommendations() {
        const query = sortOptions.description ? activeDescription : "";
        const tags = sortOptions.description ? activeTags : [];
        const searching = Boolean(query || tags.length);
        const request = ++latestRequest;
        reset.hidden = !searching;
        showTagChoices();
        // При включённом избранном этот блок нужен только для результатов поиска по описанию или тегам.
        descriptionResults.hidden = sortOptions.personal && !searching;
        if (descriptionResults.hidden) return;
        recommendations.startLoading(searching);
        try {
            const data = searching ? await getRecommendations(query, tags) : await getGames();
            if (request !== latestRequest) return;
            const draft = enteredTags().map(tag => chosenTags.get(tag) ?? tag);
            if (draft.length === tags.length && draft.every((tag, index) => tag === tags[index])) {
                showTagChoices(data.unresolvedTags);
            }
            recommendations.setResults(data);
        } catch (error) {
            if (request !== latestRequest) return;
            console.error("Не удалось загрузить рекомендации:", error);
            recommendations.showError(searching);
        }
    }

    async function loadPersonalRecommendations() {
        // Учитываем только последний запрос после изменения настроек или состава избранного.
        const request = ++latestPersonalRequest;
        personal.hidden = !sortOptions.personal;
        personalGrid.replaceChildren();
        personalRetry.hidden = true;
        if (personal.hidden) return;

        personalGrid.setAttribute("aria-busy", "true");
        personalStatus.textContent = "Подбираем игры по избранному…";
        try {
            const { enabled, hasFavorites, results } = await getPersonalRecommendations(session);
            if (request !== latestPersonalRequest) return;
            renderGameCards(personalGrid, results, favorites);
            if (!enabled) personalStatus.textContent = "Включи подбор по избранному в настройках рекомендаций.";
            else if (!hasFavorites) personalStatus.textContent = "Добавь игры в избранное, чтобы получить рекомендации.";
            else personalStatus.textContent = results.length ? "" : "Пока не нашли похожих игр в каталоге.";
        } catch (error) {
            if (request !== latestPersonalRequest) return;
            console.error("Не удалось загрузить рекомендации по избранному:", error);
            personalGrid.setAttribute("aria-busy", "false");
            personalStatus.textContent = "Не удалось загрузить рекомендации по избранному.";
            personalRetry.hidden = false;
        }
    }
}
