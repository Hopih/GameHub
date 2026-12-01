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
} else if (page === "news") {
    initNavigation();
    initSteamNews(session);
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
    const tagsInput = document.getElementById("recommendation-tags");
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
    const modes = settingsForm.elements.namedItem("recommendation-mode");
    const defaultMode = modes.value;
    let mode = defaultMode;
    let accountVersion = 0;
    let activeQuery = null;
    let latestRequest = 0;
    let latestPersonalRequest = 0;

    openSettings.addEventListener("click", () => {
        modes.value = mode;
        settingsError.hidden = true;
        settings.showModal();
    });
    cancelSettings.addEventListener("click", () => settings.close());
    settings.addEventListener("cancel", event => {
        if (saveSettings.disabled) event.preventDefault();
    });
    settingsForm.addEventListener("submit", async event => {
        event.preventDefault();
        if (saveSettings.disabled) return;
        const next = modes.value;
        if (next === "personal" && !session.profile) {
            settings.close();
            openLogin("Войди, чтобы получить рекомендации по избранным играм.");
            return;
        }
        if (next === mode) {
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
                    body: JSON.stringify({ description: next === "description", personal: next === "personal" })
                });
            }
            if (version !== accountVersion) return;
            settings.close();
            applyMode(next);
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
        applyMode(defaultMode);
        if (!profile) return;

        try {
            const response = await session.request("/settings");
            const saved = await response.json();
            if (version !== accountVersion) return;
            if (typeof saved?.description !== "boolean" || typeof saved?.personal !== "boolean") {
                throw new Error("Неверный формат настроек.");
            }
            applyMode(saved.personal && !saved.description ? "personal" : defaultMode);
        } catch {
            if (version === accountVersion) notify("Не удалось загрузить настройки рекомендаций.");
        } finally {
            if (version === accountVersion) openSettings.disabled = false;
        }
    });

    function setSaving(saving) {
        criteria.disabled = saveSettings.disabled = cancelSettings.disabled = saving;
    }

    function applyMode(next) {
        if (next === mode) return;
        mode = next;
        descriptionFields.hidden = search.hidden = mode !== "description";
        void loadRecommendations();
        void loadPersonalRecommendations();
    }

    description.addEventListener("input", () => description.setCustomValidity(""));
    tagsInput.addEventListener("input", () => {
        description.setCustomValidity("");
        tagsInput.setCustomValidity("");
        tagChoices.replaceChildren();
        tagChoices.hidden = true;
    });

    function showTagChoices(unresolved) {
        tagChoices.replaceChildren();
        for (const { input, suggestions } of unresolved) {
            if (!suggestions.length) {
                const message = document.createElement("p");
                message.textContent = `Не удалось распознать «${input}». Измени или удали тег.`;
                tagChoices.append(message);
                continue;
            }
            const label = document.createElement("label");
            label.textContent = `Что ты имеешь в виду под «${input}»?`;
            const select = document.createElement("select");
            select.dataset.term = input.toLowerCase();
            select.required = true;
            select.add(new Option("Выбери вариант", ""));
            for (const option of suggestions) {
                select.add(new Option(`${option.name} (${option.isGenre ? "жанр" : "тег"}, ${option.id.split(":")[1]})`, option.id));
            }
            label.append(select);
            tagChoices.append(label);
        }
        tagChoices.hidden = false;
    }

    form.addEventListener("submit", event => {
        event.preventDefault();
        if (mode !== "description") return;
        const terms = tagsInput.value.split(",").map(term => term.trim()).filter(Boolean);
        const choices = new Map(Array.from(tagChoices.querySelectorAll("select"), select => [select.dataset.term, select.value]));
        const tags = terms.map(term => choices.get(term.toLowerCase()) || term);
        const text = description.value.trim();
        description.setCustomValidity(text || tags.length ? "" : "Введи описание игры или теги.");
        tagsInput.setCustomValidity(tags.length > 6 || tags.some(tag => tag.length > 100)
            ? "Укажи до 6 тегов длиной до 100 символов каждый." : "");
        if (!form.reportValidity()) return;
        activeQuery = { description: text, tags, input: tagsInput.value };
        void loadRecommendations();
    });
    reset.addEventListener("click", () => {
        form.reset();
        description.setCustomValidity("");
        tagsInput.setCustomValidity("");
        tagChoices.replaceChildren();
        tagChoices.hidden = true;
        activeQuery = null;
        description.focus();
        void loadRecommendations();
    });
    document.getElementById("retry-recommendations").addEventListener("click", loadRecommendations);
    personalRetry.addEventListener("click", loadPersonalRecommendations);
    favorites.subscribe(changed => {
        if (changed && mode === "personal") void loadPersonalRecommendations();
    });
    window.addEventListener("pageshow", event => {
        if (event.persisted && mode === "personal") void loadPersonalRecommendations();
    });

    async function loadRecommendations() {
        const request = ++latestRequest;
        const searching = mode === "description" && Boolean(activeQuery);
        reset.hidden = descriptionResults.hidden = !searching;
        if (!searching) {
            recommendations.clear();
            return;
        }
        recommendations.startLoading();
        try {
            const data = await getRecommendations(activeQuery.description, activeQuery.tags);
            if (request !== latestRequest) return;
            if (data.unresolvedTags?.length && activeQuery.input === tagsInput.value)
                showTagChoices(data.unresolvedTags);
            recommendations.setResults(data);
        } catch (error) {
            if (request !== latestRequest) return;
            console.error("Не удалось загрузить рекомендации:", error);
            recommendations.showError();
        }
    }

    async function loadPersonalRecommendations() {
        // Учитываем только последний запрос после изменения настроек или состава избранного.
        const request = ++latestPersonalRequest;
        personal.hidden = mode !== "personal";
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
