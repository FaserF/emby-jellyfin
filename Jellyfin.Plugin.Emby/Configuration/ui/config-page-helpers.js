/* Media Federation & Bridge — Config Helpers (v10.0.0) */
(function (ns) {
    "use strict";
    ns.pluginId = "b4c8e3a2-9f1d-4a7e-8b2c-6d5e4f3a2b1c";
    ns.cachedServerProfiles = [];

    function ui() {
        return window.FaserFJellyfinUI || null;
    }

    function notify(msg, variant) {
        var helper = ui();
        if (helper && typeof helper.showToast === "function") {
            helper.showToast(msg, variant);
        } else if (window.Dashboard && typeof window.Dashboard.alert === "function") {
            window.Dashboard.alert(msg);
        }
    }

    function confirmAction(title, message, confirmLabel, danger) {
        var helper = ui();
        if (helper && typeof helper.confirmModal === "function") {
            return helper.confirmModal({
                title: title,
                message: message,
                confirmLabel: confirmLabel || "Confirm",
                cancelLabel: "Cancel",
                danger: !!danger
            });
        }
        return Promise.resolve(true);
    }

    function authFetch(url, options) {
        options = options || {};
        var headers = new Headers(options.headers || {});
        var token = window.ApiClient && window.ApiClient.accessToken && window.ApiClient.accessToken();
        if (token) {
            headers.set("Authorization", 'MediaBrowser Token="' + token + '"');
            headers.set("X-Emby-Token", token);
        }
        options.headers = headers;
        return fetch(url, options);
    }

    function setVal(page, sel, val) {
        var el = page.querySelector(sel);
        if (el) el.value = val !== undefined && val !== null ? val : "";
    }

    function setChk(page, sel, val) {
        var el = page.querySelector(sel);
        if (el) el.checked = !!val;
    }

    function getVal(page, sel, def) {
        var el = page.querySelector(sel);
        return el ? el.value : (def || "");
    }

    function getChk(page, sel) {
        var el = page.querySelector(sel);
        return el ? !!el.checked : false;
    }

    function createBadge(ok, label) {
        var span = document.createElement("span");
        span.className = "mf-status-badge " + (ok ? "mf-status-badge-ok" : "mf-status-badge-warn");
        span.textContent = (ok ? "OK: " : "WARN: ") + label;
        return span;
    }

    async function loadDiagnostics(page) {
        var container = page.querySelector("#embyDiagBadges");
        if (!container) return;
        try {
            var res = await authFetch("/api/embyPlugin/status");
            if (!res.ok) {
                container.textContent = "Status unavailable (HTTP " + res.status + ")";
                return;
            }
            var s = await res.json();
            container.replaceChildren(
                createBadge(s.connected || s.ok, (s.connected || s.ok) ? "Connected (" + (s.embyUser || "OK") + ")" : "Not Connected"),
                createBadge(s.strmPathWritable, s.strmPathWritable ? "Storage (" + (s.strmLibraryPath || "/data/emby") + ")" : "Storage Error"),
                createBadge(true, (s.syncedMovies || 0) + " Movies / " + (s.syncedSeries || 0) + " Series"),
                createBadge(true, (s.userMappingsCount || 0) + " User Mapping(s)")
            );
        } catch (e) {
            container.textContent = "Status error: " + (e && e.message ? e.message : "Unknown");
        }
    }

    function renderServerProfiles(page) {
        var list = page.querySelector("#embyServersList");
        if (!list) return;
        list.replaceChildren();
        if (!ns.cachedServerProfiles.length) {
            list.textContent = "No remote server profiles configured.";
            return;
        }
        ns.cachedServerProfiles.forEach(function (srv, idx) {
            var card = document.createElement("div");
            card.className = "mf-srv-card";

            var top = document.createElement("div");
            top.className = "mf-srv-top";
            var title = document.createElement("strong");
            title.className = "mf-srv-title";
            var icon = srv.enabled === false ? "[DISABLED] " : (srv.isOnline === false ? "[OFFLINE] " : "[ONLINE] ");
            title.textContent = icon + "#" + srv.priority + " " + srv.name + " (" + (srv.serverUrl || "-") + ")";

            var btns = document.createElement("div");
            btns.className = "mf-srv-actions";
            var editBtn = document.createElement("button");
            editBtn.type = "button";
            editBtn.className = "mf-btn-sm mf-btn-primary";
            editBtn.textContent = "Edit";
            editBtn.addEventListener("click", function () { openServerEditor(page, idx); });

            var delBtn = document.createElement("button");
            delBtn.type = "button";
            delBtn.className = "mf-btn-sm mf-btn-danger";
            delBtn.textContent = "Delete";
            delBtn.addEventListener("click", function () {
                confirmAction("Delete Server Profile", "Remove server profile \"" + (srv.name || srv.serverUrl || "") + "\"?", "Delete", true)
                    .then(function (confirmed) {
                        if (!confirmed) return;
                        ns.cachedServerProfiles.splice(idx, 1);
                        saveMultiServers(page);
                    });
            });
            btns.append(editBtn, delBtn);
            top.append(title, btns);

            var meta = document.createElement("div");
            meta.className = "mf-srv-meta";
            var yearText = srv.minReleaseYear > 0 ? ("Year > " + srv.minReleaseYear) : "All Years";
            var syncText = srv.lastSyncUtc ? ("Last Sync: " + new Date(srv.lastSyncUtc).toLocaleString() + " (" + (srv.lastSyncItemCount || 0) + " items)") : "Never Synced";
            [
                "Type: " + (srv.effectiveServerType || srv.serverType || "Auto"),
                "Mode: " + (srv.libraryMode || "Shared"),
                yearText,
                "Delay: " + (srv.apiRequestDelayMs || 0) + "ms",
                "Libs: " + (srv.moviesLibraryName || "-") + " / " + (srv.seriesLibraryName || "-"),
                syncText
            ].concat(srv.proxyStreams === true ? ["Proxy"] : []).forEach(function (txt) {
                var p = document.createElement("span");
                p.className = "mf-pill";
                p.textContent = txt;
                meta.appendChild(p);
            });
            card.append(top, meta);
            if (srv.lastError) {
                var errDiv = document.createElement("div");
                errDiv.className = "mf-srv-err";
                errDiv.textContent = "Last Error: " + srv.lastError;
                card.appendChild(errDiv);
            }
            list.appendChild(card);
        });
    }

    function openServerEditor(page, idx) {
        var box = page.querySelector("#serverEditorBox");
        if (!box) return;
        box.hidden = false;
        setVal(page, "#srvEditIdx", String(idx));
        var srv = idx >= 0 && ns.cachedServerProfiles[idx] ? ns.cachedServerProfiles[idx] : {
            name: "", serverUrl: "", serverType: "Auto", priority: 20, minReleaseYear: 2009, allowedAudioLanguages: "",
            apiRequestDelayMs: 350, libraryMode: "Dedicated", moviesLibraryName: "", seriesLibraryName: "",
            username: "", apiKey: "", maxEpisodeCount: 0, excludedSeriesTitles: "", enabled: true, includeUnknownYear: true, proxyStreams: false
        };
        page.querySelector("#srvEditorTitle").textContent = idx >= 0 ? ("Edit: " + srv.name) : "Add New Server";
        setVal(page, "#srvName", srv.name || "");
        setVal(page, "#srvUrl", srv.serverUrl || "");
        setVal(page, "#srvType", srv.serverType || "Auto");
        setVal(page, "#srvPriority", srv.priority || 20);
        setVal(page, "#srvMinYear", srv.minReleaseYear !== undefined ? srv.minReleaseYear : 2009);
        setVal(page, "#srvAllowedAudioLangs", srv.allowedAudioLanguages || "");
        setVal(page, "#srvDelayMs", srv.apiRequestDelayMs !== undefined ? srv.apiRequestDelayMs : 350);
        setVal(page, "#srvOfflineGraceDays", srv.offlineCleanupGraceDays !== undefined ? srv.offlineCleanupGraceDays : 7);
        setVal(page, "#srvLibMode", srv.libraryMode || "Dedicated");
        setVal(page, "#srvMoviesLib", srv.moviesLibraryName || "");
        setVal(page, "#srvSeriesLib", srv.seriesLibraryName || "");
        setVal(page, "#srvUsername", srv.username || "");
        setVal(page, "#srvPassword", "");
        setVal(page, "#srvApiKey", srv.apiKey || "");
        setVal(page, "#srvMaxEpisodeCount", srv.maxEpisodeCount !== undefined ? srv.maxEpisodeCount : 0);
        setVal(page, "#srvExcludedSeriesTitles", srv.excludedSeriesTitles || "");
        setChk(page, "#srvEnabled", srv.enabled !== false);
        setChk(page, "#srvIncludeUnknownYear", srv.includeUnknownYear !== false);
        setChk(page, "#srvProxyStreams", srv.proxyStreams === true);
        var nameInput = page.querySelector("#srvName");
        if (nameInput && typeof nameInput.focus === "function") nameInput.focus();
    }

    function saveMultiServers(page) {
        return authFetch("/api/embyPlugin/servers", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
                defaultSyncMode: parseInt(getVal(page, "#selDefaultSyncMode", "0"), 10) || 0,
                maxConcurrentDownloads: parseInt(getVal(page, "#txtMaxConcurrentDownloads", "2"), 10) || 2,
                downloadBandwidthLimitKbps: parseInt(getVal(page, "#txtBandwidthLimitKbps", "0"), 10) || 0,
                autoRemoveStrmOnDownload: getChk(page, "#chkAutoRemoveStrm"),
                servers: ns.cachedServerProfiles
            })
        }).then(function () {
            var box = page.querySelector("#serverEditorBox");
            if (box) box.hidden = true;
            notify("Server profiles saved.", "ok");
            return loadMultiServersAndTransfers(page);
        }).catch(function (err) {
            notify("Failed to save server profiles: " + (err && err.message ? err.message : err), "error");
        });
    }

    function loadMultiServersAndTransfers(page) {
        authFetch("/api/embyPlugin/servers").then(function (r) { return r.ok ? r.json() : null; }).then(function (data) {
            if (!data) return;
            setVal(page, "#selDefaultSyncMode", data.defaultSyncMode === "FullDownload" ? "1" : "0");
            setVal(page, "#txtMaxConcurrentDownloads", data.maxConcurrentDownloads || 2);
            setVal(page, "#txtBandwidthLimitKbps", data.downloadBandwidthLimitKbps || 0);
            setChk(page, "#chkAutoRemoveStrm", data.autoRemoveStrmOnDownload !== false);
            ns.cachedServerProfiles = data.servers || [];
            renderServerProfiles(page);
        }).catch(function () { /* ignore transient fetch error */ });

        authFetch("/api/embyPlugin/transfers").then(function (r) { return r.ok ? r.json() : null; }).then(function (data) {
            var el = page.querySelector("#embyTransferQueueList");
            if (!el) return;
            var jobs = (data && data.jobs) ? data.jobs : [];
            el.textContent = jobs.length === 0 ? "No transfers queued." : (jobs.length + " transfer(s) in queue.");
        }).catch(function () { /* ignore transient fetch error */ });
    }

    function bindQualityProfile(page, cat) {
        var p = (window.__embyQualityProfiles || []).find(function (x) {
            return (x.Category || "").toLowerCase() === cat.toLowerCase();
        }) || {};
        setVal(page, "#selCutoffQuality", p.CutoffQuality || "1080p");
        setVal(page, "#txtAllowedQualities", p.AllowedQualities || "2160p,1080p,720p,480p");
        setVal(page, "#txtPreferredLanguages", p.PreferredLanguages || "de,en,ja");
        setVal(page, "#txtExcludedLanguages", p.ExcludedLanguages || "");
        setVal(page, "#numRealFileWeight", p.RealFileWeight !== undefined ? p.RealFileWeight : 500);
        setVal(page, "#numStrmFileWeight", p.StrmFileWeight !== undefined ? p.StrmFileWeight : 0);
        setVal(page, "#numFullSeriesBonus", p.FullSeriesBonus !== undefined ? p.FullSeriesBonus : 350);
        setVal(page, "#numFullSeasonBonus", p.FullSeasonBonus !== undefined ? p.FullSeasonBonus : 150);
        setVal(page, "#numQualityStepWeight", p.QualityStepWeight !== undefined ? p.QualityStepWeight : 40);
        setVal(page, "#numLanguageMatchWeight", p.LanguageMatchWeight !== undefined ? p.LanguageMatchWeight : 120);
        setVal(page, "#numDualAudioBonus", p.DualAudioBonus !== undefined ? p.DualAudioBonus : 80);
        setVal(page, "#numProviderPriorityWeight", p.ProviderPriorityWeight !== undefined ? p.ProviderPriorityWeight : 25);
        setChk(page, "#chkAllowAutoUpgrade", p.AllowAutoUpgrade !== false);
    }

    function renderUserMappings(page, accounts) {
        var container = page.querySelector("#userMappingsContainer");
        if (!container) return;
        container.replaceChildren();
        if (!accounts.length) {
            container.textContent = "No user mappings configured.";
            return;
        }
        accounts.forEach(function (entry) {
            var row = document.createElement("div");
            row.className = "mf-mapping-row";
            var info = document.createElement("span");
            info.textContent = (entry.JellyfinUser || entry.JellyfinUserId) + " -> " + (entry.EmbyUsername || "(Token)");
            var rmBtn = document.createElement("button");
            rmBtn.type = "button";
            rmBtn.className = "mf-btn-sm mf-btn-danger";
            rmBtn.textContent = "Remove";
            rmBtn.addEventListener("click", function () {
                confirmAction("Remove User Mapping", "Remove mapping for \"" + (entry.JellyfinUser || entry.JellyfinUserId) + "\"?", "Remove", true)
                    .then(async function (confirmed) {
                        if (!confirmed) return;
                        await authFetch("/api/embyPlugin/users/" + encodeURIComponent(entry.JellyfinUserId || entry.JellyfinUser), { method: "DELETE" });
                        notify("User mapping removed.", "ok");
                        if (ns.loadConfig) ns.loadConfig(page);
                    });
            });
            row.append(info, rmBtn);
            container.appendChild(row);
        });
    }

    function populateJellyfinUsers(page, config) {
        ApiClient.getUsers().then(function (users) {
            var selectPrimary = page.querySelector("#selectPrimaryJellyfinUser");
            var selectMap = page.querySelector("#selectMapJellyfinUser");
            if (!selectPrimary || !selectMap) return;
            var defaultOpt = document.createElement("option");
            defaultOpt.value = "";
            defaultOpt.textContent = "-- None / System Default --";
            selectPrimary.replaceChildren(defaultOpt);
            selectMap.replaceChildren();
            users.forEach(function (u) {
                var opt1 = document.createElement("option");
                opt1.value = u.Id;
                opt1.textContent = u.Name;
                selectPrimary.appendChild(opt1);
                var opt2 = document.createElement("option");
                opt2.value = u.Id;
                opt2.textContent = u.Name;
                selectMap.appendChild(opt2);
            });
            selectPrimary.value = config.PrimaryJellyfinUserId || "";
            renderUserMappings(page, config.UserAccounts || []);
        }).catch(function () { /* ignore unavailable users */ });
    }

    ns.ui = ui;
    ns.notify = notify;
    ns.confirmAction = confirmAction;
    ns.authFetch = authFetch;
    ns.setVal = setVal;
    ns.setChk = setChk;
    ns.getVal = getVal;
    ns.getChk = getChk;
    ns.loadDiagnostics = loadDiagnostics;
    ns.renderServerProfiles = renderServerProfiles;
    ns.openServerEditor = openServerEditor;
    ns.saveMultiServers = saveMultiServers;
    ns.loadMultiServersAndTransfers = loadMultiServersAndTransfers;
    ns.bindQualityProfile = bindQualityProfile;
    ns.populateJellyfinUsers = populateJellyfinUsers;
})(window.EmbyConfigUI = window.EmbyConfigUI || {});
