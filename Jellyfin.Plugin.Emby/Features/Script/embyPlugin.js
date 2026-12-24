(function () {
    "use strict";
    console.log("[Emby Federation Plugin] Client script active");

    function injectStyles() {
        if (document.getElementById("embyFederationHubStyles")) return;
        var style = document.createElement("style");
        style.id = "embyFederationHubStyles";
        style.textContent = [
            ":root {",
            "  color-scheme: light dark;",
            "  --ef-accent: var(--faserf-accent, var(--faserf-ok, green));",
            "  --ef-ok: var(--faserf-ok, var(--faserf-accent, green));",
            "  --ef-err: var(--faserf-err, crimson);",
            "  --ef-bg: var(--faserf-bg, Canvas);",
            "  --ef-surface: var(--faserf-surface, Canvas);",
            "  --ef-surface-2: var(--faserf-surface-2, ButtonFace);",
            "  --ef-text: var(--faserf-text, CanvasText);",
            "  --ef-muted: var(--faserf-text-muted, GrayText);",
            "  --ef-border: var(--faserf-border, color-mix(in srgb, CanvasText 22%, transparent));",
            "  --ef-on-accent: var(--faserf-on-accent, white);",
            "  --ef-overlay: var(--faserf-overlay, color-mix(in srgb, black 82%, transparent));",
            "}",
            ".emby-hub-btn {",
            "  color: var(--ef-accent); font-weight: 700; font-size: 0.8125rem;",
            "  padding: 6px 12px; min-height: 36px; border: 1px solid var(--ef-accent);",
            "  border-radius: var(--faserf-radius-sm, 6px); margin-right: 8px; cursor: pointer;",
            "  background: color-mix(in srgb, var(--ef-accent) 14%, transparent);",
            "}",
            ".emby-hub-btn:focus-visible, .emby-hub-btn-action:focus-visible, .emby-hub-input:focus-visible, .emby-hub-select:focus-visible {",
            "  outline: 2px solid var(--faserf-focus-ring, var(--ef-accent)); outline-offset: 2px;",
            "}",
            ".emby-hub-modal {",
            "  position: fixed; inset: 0; background: var(--ef-overlay); z-index: 99999;",
            "  display: flex; flex-direction: column; padding: 24px; overflow-y: auto;",
            "  color: var(--ef-text); font-family: var(--faserf-font-sans, system-ui, sans-serif);",
            "  backdrop-filter: blur(8px);",
            "}",
            ".emby-hub-shell {",
            "  max-width: 1040px; width: 100%; margin: 0 auto;",
            "  background: var(--ef-bg); border: 1px solid var(--ef-border);",
            "  border-radius: var(--faserf-radius-lg, 14px); padding: 20px;",
            "}",
            ".emby-hub-header { display: flex; justify-content: space-between; align-items: center; margin-bottom: 16px; flex-wrap: wrap; gap: 10px; }",
            ".emby-hub-title { margin: 0; color: var(--ef-accent); font-size: 1.25rem; }",
            ".emby-hub-actions { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }",
            ".emby-hub-btn-action { background: var(--ef-surface-2); color: var(--ef-text); border: 1px solid var(--ef-border); padding: 8px 14px; border-radius: 6px; cursor: pointer; font-size: 0.8125rem; font-weight: 600; text-decoration: none; }",
            ".emby-hub-btn-primary { background: var(--ef-accent); color: var(--ef-on-accent); border-color: var(--ef-accent); }",
            ".emby-hub-btn-sync { border-color: var(--ef-accent); }",
            ".emby-hub-panel { background: var(--ef-surface); border: 1px solid var(--ef-accent); border-radius: 8px; padding: 14px; margin-bottom: 16px; }",
            ".emby-hub-panel[hidden] { display: none; }",
            ".emby-hub-panel-title { margin: 0 0 10px; color: var(--ef-accent); font-size: 1rem; }",
            ".emby-hub-row { display: flex; gap: 10px; flex-wrap: wrap; margin-bottom: 12px; align-items: flex-end; }",
            ".emby-hub-field { display: flex; flex-direction: column; gap: 4px; flex: 1; min-width: 150px; }",
            ".emby-hub-field-wide { flex: 2; min-width: 220px; }",
            ".emby-hub-label { font-size: 0.75rem; font-weight: 600; color: var(--ef-muted); }",
            ".emby-hub-input, .emby-hub-select { padding: 9px 12px; border-radius: 6px; border: 1px solid var(--ef-border); background: var(--ef-surface-2); color: var(--ef-text); font-size: 0.875rem; width: 100%; box-sizing: border-box; }",
            ".emby-hub-status { font-size: 0.8125rem; color: var(--ef-muted); margin-bottom: 12px; }",
            ".emby-hub-status-ok { color: var(--ef-ok); }",
            ".emby-hub-status-err { color: var(--ef-err); }",
            ".emby-hub-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(220px, 1fr)); gap: 16px; }",
            ".emby-hub-card { background: var(--ef-surface); border: 1px solid var(--ef-border); border-radius: 8px; overflow: hidden; display: flex; flex-direction: column; }",
            ".emby-hub-poster { width: 100%; height: 140px; object-fit: cover; background: var(--ef-surface-2); }",
            ".emby-hub-poster-empty { height: 140px; background: var(--ef-surface-2); display: flex; align-items: center; justify-content: center; color: var(--ef-muted); font-size: 0.8125rem; }",
            ".emby-hub-card-body { padding: 10px; flex: 1; display: flex; flex-direction: column; justify-content: space-between; gap: 8px; }",
            ".emby-hub-card-title { font-weight: 700; font-size: 0.875rem; margin-bottom: 4px; color: var(--ef-text); }",
            ".emby-hub-card-meta { font-size: 0.75rem; color: var(--ef-muted); font-variant-numeric: tabular-nums; }",
            ".emby-hub-card-actions { display: flex; gap: 6px; }",
            ".emby-hub-card-stream { flex: 1; text-align: center; padding: 6px; font-size: 0.75rem; }",
            ".emby-remote-badge { position: absolute; top: 6px; left: 6px; z-index: 5; padding: 2px 7px; border-radius: 4px; font-size: 0.6875rem; font-weight: 700; letter-spacing: 0.3px; backdrop-filter: blur(4px); pointer-events: none; }",
            ".emby-remote-badge-ok { background: var(--ef-overlay); color: var(--ef-ok); border: 1px solid var(--ef-ok); }",
            ".emby-remote-badge-offline { background: var(--ef-overlay); color: var(--ef-err); border: 1px solid var(--ef-err); }",
            "@media (max-width: 640px) {",
            "  .emby-hub-modal { padding: 10px; }",
            "  .emby-hub-shell { padding: 14px; }",
            "  .emby-hub-btn-action, .emby-hub-input, .emby-hub-select { min-height: 44px; }",
            "  .emby-hub-grid { grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 10px; }",
            "}"
        ].join("\n");
        document.head.appendChild(style);
    }

    function injectTopEmbyButton() {
        var headerRight = document.querySelector(".headerRight");
        if (!headerRight || document.getElementById("embyFederationHubBtn")) return;
        injectStyles();

        var btn = document.createElement("button");
        btn.id = "embyFederationHubBtn";
        btn.type = "button";
        btn.className = "paper-icon-button-light emby-hub-btn";
        btn.title = "Emby Federation Hub — Catalog Search, Stream Bridge & Account Link";
        btn.setAttribute("aria-label", "Open Emby Federation Hub");
        btn.textContent = "Emby Hub";
        btn.addEventListener("click", openEmbySearchModal);
        headerRight.insertBefore(btn, headerRight.firstChild);
    }

    function authFetch(url, options) {
        options = options || {};
        var headers = new Headers(options.headers || {});
        var token = window.ApiClient && window.ApiClient.accessToken && window.ApiClient.accessToken();
        if (token) {
            headers.set("X-Emby-Token", token);
        }
        options.headers = headers;
        return fetch(url, options);
    }

    function setStatus(el, text, variant) {
        if (!el) return;
        el.className = "emby-hub-status" + (variant === "ok" ? " emby-hub-status-ok" : (variant === "err" ? " emby-hub-status-err" : ""));
        el.textContent = text;
    }

    function openEmbySearchModal() {
        injectStyles();
        var existing = document.getElementById("embyFederationModal");
        if (existing) existing.remove();
        var previousFocus = document.activeElement;

        var modal = document.createElement("div");
        modal.id = "embyFederationModal";
        modal.className = "emby-hub-modal";
        modal.setAttribute("role", "dialog");
        modal.setAttribute("aria-modal", "true");
        modal.setAttribute("aria-labelledby", "embyHubModalTitle");
        modal.innerHTML =
            '<div class="emby-hub-shell">' +
            '<div class="emby-hub-header">' +
            '<h2 id="embyHubModalTitle" class="emby-hub-title">Emby Federation &amp; Stream Bridge Hub</h2>' +
            '<div class="emby-hub-actions">' +
            '<button type="button" id="embyBtnToggleAccount" class="emby-hub-btn-action" aria-expanded="false" aria-controls="embyAccountPanel">My Emby Account</button>' +
            '<button type="button" id="embyBtnTriggerSyncModal" class="emby-hub-btn-action emby-hub-btn-sync">Sync Library</button>' +
            '<button type="button" id="embyModalClose" class="emby-hub-btn-action" aria-label="Close Emby Federation Hub">Close</button>' +
            '</div></div>' +

            '<div id="embyAccountPanel" class="emby-hub-panel" hidden>' +
            '<h3 class="emby-hub-panel-title">Link Personal Emby Account</h3>' +
            '<div class="emby-hub-row">' +
            '<div class="emby-hub-field emby-hub-field-wide"><label class="emby-hub-label" for="embyModalServerUrl">Server URL</label><input id="embyModalServerUrl" class="emby-hub-input" type="url" placeholder="https://emby.example.com" /></div>' +
            '<div class="emby-hub-field"><label class="emby-hub-label" for="embyModalUsername">Username</label><input id="embyModalUsername" class="emby-hub-input" type="text" placeholder="Username" /></div>' +
            '<div class="emby-hub-field"><label class="emby-hub-label" for="embyModalPassword">Password</label><input id="embyModalPassword" class="emby-hub-input" type="password" placeholder="Password" /></div>' +
            '<button type="button" id="embyModalSaveAccount" class="emby-hub-btn-action emby-hub-btn-primary">Link Account</button>' +
            '</div>' +
            '<div id="embyModalAccountStatus" class="emby-hub-status" role="status" aria-live="polite">Enter your personal credentials to map your Jellyfin watch history and favorites.</div>' +
            '</div>' +

            '<div class="emby-hub-row">' +
            '<div class="emby-hub-field"><label class="emby-hub-label" for="embySearchType">Media Type</label>' +
            '<select id="embySearchType" class="emby-hub-select">' +
            '<option value="">All Media</option>' +
            '<option value="Movie">Movies</option>' +
            '<option value="Series">TV Series</option>' +
            '<option value="Episode">Episodes</option>' +
            '</select></div>' +
            '<div class="emby-hub-field emby-hub-field-wide"><label class="emby-hub-label" for="embySearchInput">Search Catalog</label>' +
            '<input id="embySearchInput" class="emby-hub-input" type="text" placeholder="Search federated Emby catalog (Title, actor, genre)..." /></div>' +
            '<button type="button" id="embySearchGo" class="emby-hub-btn-action emby-hub-btn-primary">Search</button>' +
            '</div>' +

            '<div id="embyStatusBanner" class="emby-hub-status" role="status" aria-live="polite">Checking connection...</div>' +
            '<div id="embySearchResults" class="emby-hub-grid" aria-live="polite"></div>' +
            '</div>';

        document.body.appendChild(modal);

        function closeModal() {
            document.removeEventListener("keydown", onKeyDown);
            modal.remove();
            if (previousFocus && typeof previousFocus.focus === "function") previousFocus.focus();
        }

        function onKeyDown(e) {
            if (e.key === "Escape") {
                e.preventDefault();
                closeModal();
            }
        }

        document.addEventListener("keydown", onKeyDown);
        modal.addEventListener("click", function (e) {
            if (e.target === modal) closeModal();
        });
        document.getElementById("embyModalClose").addEventListener("click", closeModal);

        var searchInput = document.getElementById("embySearchInput");
        if (searchInput && typeof searchInput.focus === "function") searchInput.focus();

        var accountPanel = document.getElementById("embyAccountPanel");
        var toggleAccountBtn = document.getElementById("embyBtnToggleAccount");
        toggleAccountBtn.addEventListener("click", function () {
            var nextHidden = !accountPanel.hidden;
            accountPanel.hidden = nextHidden;
            toggleAccountBtn.setAttribute("aria-expanded", String(!nextHidden));
        });

        authFetch("/api/embyPlugin/status")
            .then(function (r) { return r.json(); })
            .then(function (status) {
                var banner = document.getElementById("embyStatusBanner");
                if (status.connected || status.ok) {
                    setStatus(banner, "Connected: " + (status.serverUrl || "") + " | Synced: " + (status.syncedMovies || 0) + " Movies, " + (status.syncedSeries || 0) + " Series", "ok");
                } else {
                    setStatus(banner, "Emby Server not connected or credentials required.", "err");
                }
            })
            .catch(function (e) {
                console.warn("[Emby Hub] Could not get status", e);
            });

        document.getElementById("embyBtnTriggerSyncModal").addEventListener("click", function () {
            var banner = document.getElementById("embyStatusBanner");
            setStatus(banner, "Syncing Emby catalog into Jellyfin...", "");
            authFetch("/api/embyPlugin/sync", { method: "POST" })
                .then(function (r) { return r.json(); })
                .then(function (res) {
                    setStatus(banner, "Sync finished. Changes: " + (res.changes || 0), "ok");
                })
                .catch(function (err) {
                    setStatus(banner, "Sync failed: " + err.message, "err");
                });
        });

        document.getElementById("embyModalSaveAccount").addEventListener("click", function () {
            var sUrl = document.getElementById("embyModalServerUrl").value.trim();
            var uName = document.getElementById("embyModalUsername").value.trim();
            var pWord = document.getElementById("embyModalPassword").value;
            var stat = document.getElementById("embyModalAccountStatus");

            if (!sUrl || !uName) {
                setStatus(stat, "Please enter server URL and username.", "err");
                return;
            }

            setStatus(stat, "Authenticating with Emby...", "");
            var currentUser = (window.ApiClient && ApiClient.getCurrentUserId) ? ApiClient.getCurrentUserId() : "";

            authFetch("/api/embyPlugin/auth/test", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({
                    serverUrl: sUrl,
                    username: uName,
                    password: pWord,
                    jellyfinUser: uName,
                    jellyfinUserId: currentUser
                })
            }).then(function (r) { return r.json(); })
                .then(function (res) {
                    if (res.ok) {
                        setStatus(stat, "Linked successfully as " + res.embyUser + ".", "ok");
                    } else {
                        setStatus(stat, "Auth failed: " + (res.error || "Check credentials"), "err");
                    }
                }).catch(function (err) {
                    setStatus(stat, "Error: " + err.message, "err");
                });
        });

        function performSearch() {
            var query = document.getElementById("embySearchInput").value.trim();
            var type = document.getElementById("embySearchType").value;
            var resultsEl = document.getElementById("embySearchResults");
            if (!query) return;

            resultsEl.innerHTML = '<div class="emby-hub-status" role="status">Searching remote Emby catalog...</div>';
            var url = "/api/embyPlugin/search?q=" + encodeURIComponent(query);
            if (type) url += "&type=" + encodeURIComponent(type);

            authFetch(url)
                .then(function (r) { return r.json(); })
                .then(function (data) {
                    resultsEl.replaceChildren();
                    var items = (data && data.items) ? data.items : [];
                    if (items.length === 0) {
                        var empty = document.createElement("div");
                        empty.className = "emby-hub-status";
                        empty.textContent = "No matches found on remote Emby server.";
                        resultsEl.appendChild(empty);
                        return;
                    }

                    items.forEach(function (item) {
                        var card = document.createElement("div");
                        card.className = "emby-hub-card";
                        var thumbUrl = item.thumbUrl || item.backdropUrl || "";
                        var imgHtml = thumbUrl
                            ? '<img src="' + escapeHtml(thumbUrl) + '" alt="' + escapeHtml(item.name || "Poster") + '" class="emby-hub-poster" />'
                            : '<div class="emby-hub-poster-empty">No Poster</div>';
                        var playUrl = item.directStreamUrl || ("/api/embyPlugin/stream/" + encodeURIComponent(item.id));
                        card.innerHTML =
                            imgHtml +
                            '<div class="emby-hub-card-body">' +
                            '<div>' +
                            '<div class="emby-hub-card-title">' + escapeHtml(item.name) + '</div>' +
                            '<div class="emby-hub-card-meta">' + escapeHtml(item.type || "") + ' • ' + escapeHtml(String(item.productionYear || "")) + ' • ' + escapeHtml(item.container || "mkv") + '</div>' +
                            '</div>' +
                            '<div class="emby-hub-card-actions">' +
                            '<a href="' + escapeHtml(playUrl) + '" target="_blank" rel="noopener noreferrer" class="emby-hub-btn-action emby-hub-btn-primary emby-hub-card-stream">Stream</a>' +
                            '<button type="button" class="emby-hub-btn-action emby-dl-btn" data-id="' + escapeHtml(item.id) + '" aria-label="Download ' + escapeHtml(item.name || "item") + '">DL</button>' +
                            (item.embyWebUrl ? '<a href="' + escapeHtml(item.embyWebUrl) + '" target="_blank" rel="noopener noreferrer" class="emby-hub-btn-action">Emby</a>' : '') +
                            '</div></div>';

                        var dlBtn = card.querySelector(".emby-dl-btn");
                        if (dlBtn) {
                            dlBtn.addEventListener("click", function () {
                                dlBtn.disabled = true;
                                dlBtn.textContent = "...";
                                authFetch("/api/embyPlugin/transfers/enqueue", {
                                    method: "POST",
                                    headers: { "Content-Type": "application/json" },
                                    body: JSON.stringify({ embyItemId: item.id })
                                }).then(function (r) {
                                    dlBtn.textContent = r.ok ? "Queued" : "Err";
                                }).catch(function () {
                                    dlBtn.textContent = "Err";
                                });
                            });
                        }
                        resultsEl.appendChild(card);
                    });
                })
                .catch(function (err) {
                    resultsEl.replaceChildren();
                    var errEl = document.createElement("div");
                    errEl.className = "emby-hub-status emby-hub-status-err";
                    errEl.textContent = "Search error: " + err.message;
                    resultsEl.appendChild(errEl);
                });
        }

        document.getElementById("embySearchGo").addEventListener("click", performSearch);
        document.getElementById("embySearchInput").addEventListener("keydown", function (e) {
            if (e.key === "Enter") performSearch();
        });
    }

    function escapeHtml(str) {
        if (!str) return "";
        return String(str).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
    }

    var remoteServersCache = null;

    function refreshRemoteServersStatus() {
        authFetch("/api/embyPlugin/servers/status")
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                if (data) {
                    remoteServersCache = data;
                    applyPosterBadges();
                }
            })
            .catch(function () { /* ignore background status error */ });
    }

    function applyPosterBadges() {
        if (!remoteServersCache || !remoteServersCache.enablePosterBadges || !Array.isArray(remoteServersCache.servers)) return;
        var servers = remoteServersCache.servers;
        if (servers.length === 0) return;

        injectStyles();
        var cards = document.querySelectorAll(".card[data-id], .cardBox");
        cards.forEach(function (card) {
            if (card.querySelector(".emby-remote-badge")) return;
            var cardText = (card.textContent || "").toLowerCase();

            var matched = null;
            for (var i = 0; i < servers.length; i++) {
                var srv = servers[i];
                var badge = (srv.badgeName || srv.name || "").toLowerCase();
                if (badge && cardText.indexOf("(" + badge + ")") !== -1) {
                    matched = srv;
                    break;
                }
            }
            if (!matched) return;

            var imgContainer = card.querySelector(".cardImageContainer");
            if (!imgContainer) return;

            var badgeEl = document.createElement("div");
            badgeEl.className = "emby-remote-badge " + (matched.isOnline === false ? "emby-remote-badge-offline" : "emby-remote-badge-ok");
            badgeEl.textContent = (matched.isOnline === false ? "OFFLINE: " : "") + (matched.badgeName || "Remote");
            imgContainer.appendChild(badgeEl);
        });
    }

    if (document.readyState === "complete" || document.readyState === "interactive") {
        injectTopEmbyButton();
        refreshRemoteServersStatus();
    } else {
        document.addEventListener("DOMContentLoaded", function () {
            injectTopEmbyButton();
            refreshRemoteServersStatus();
        });
    }
    window.addEventListener("viewshow", function () {
        injectTopEmbyButton();
        applyPosterBadges();
    });
    setInterval(function () {
        injectTopEmbyButton();
        applyPosterBadges();
    }, 3000);
    setInterval(refreshRemoteServersStatus, 60000);
})();
