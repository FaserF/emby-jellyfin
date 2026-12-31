/* Media Federation & Bridge — Configuration Page Controller (v10.0.0) */
(function () {
    "use strict";
    var ns = window.EmbyConfigUI;
    var pluginId = ns.pluginId;
    var notify = ns.notify, authFetch = ns.authFetch;
    var setVal = ns.setVal, setChk = ns.setChk, getVal = ns.getVal, getChk = ns.getChk;
    var loadDiagnostics = ns.loadDiagnostics, openServerEditor = ns.openServerEditor;
    var saveMultiServers = ns.saveMultiServers, loadMultiServersAndTransfers = ns.loadMultiServersAndTransfers;
    var bindQualityProfile = ns.bindQualityProfile, populateJellyfinUsers = ns.populateJellyfinUsers;
    var ui = ns.ui;
    function loadConfig(page) { ns.loadConfig = loadConfig;
        Dashboard.showLoadingMsg();
        loadDiagnostics(page);
        ApiClient.getPluginConfiguration(pluginId).then(function (config) {
            try {
                setVal(page, "#txtEmbyServerUrl", config.EmbyServerUrl || "");
                setVal(page, "#txtEmbyUsername", config.EmbyUsername || "");
                setVal(page, "#txtEmbyPassword", config.EmbyPassword || "");
                setVal(page, "#txtEmbyApiKey", config.EmbyApiKey || "");
                setChk(page, "#chkEnablePublicFallback", config.EnablePublicFallbackForUnlinkedUsers !== false);
                setChk(page, "#chkEnableLibraryFederation", config.EnableLibraryFederation !== false);
                setChk(page, "#chkEnableMoviesFederation", config.EnableMoviesFederation !== false);
                setChk(page, "#chkEnableSeriesFederation", config.EnableSeriesFederation !== false);
                setChk(page, "#chkSmartCrossSourceDedup", config.EnableSmartCrossSourceDedup !== false);
                setChk(page, "#chkAttachToExistingLibraries", config.AttachToExistingLibraries === true);
                setVal(page, "#txtTargetMoviesLibrary", config.TargetMoviesLibraryName || "Filme (Emby)");
                setVal(page, "#txtTargetSeriesLibrary", config.TargetSeriesLibraryName || "Serien (Emby)");
                setVal(page, "#txtStrmLibraryPath", config.StrmLibraryPath || "/data/emby");
                setChk(page, "#chkUseDirectEmbyStreamUrls", config.UseDirectEmbyStreamUrls !== false);
                setVal(page, "#txtSyncIntervalHours", config.SyncIntervalHours || 24);
                setVal(page, "#txtApiRequestDelayMs", config.ApiRequestDelayMs !== undefined ? config.ApiRequestDelayMs : 350);
                setVal(page, "#txtUserAgent", config.UserAgent || "");
                setChk(page, "#chkEnableIncrementalSync", config.EnableIncrementalSync !== false);
                var lblSync = page.querySelector("#lblLastSyncStatus");
                if (lblSync) {
                    lblSync.textContent = config.LastSyncUtc ? ("Last sync: " + new Date(config.LastSyncUtc).toLocaleString() + " (" + (config.LastSyncItemCount || 0) + " changes)") : "Last sync: Never";
                }
                setChk(page, "#chkEnablePlayheadSync", config.EnablePlayheadSync === true);
                setChk(page, "#chkEnableFavoriteSync", config.EnableFavoriteSync === true);
                setChk(page, "#chkFetchArtworkFromEmby", config.FetchArtworkFromEmby !== false);
                setChk(page, "#chkEnableSeerrRequestGuard", config.EnableSeerrRequestGuard !== false);
                setVal(page, "#txtSeerrUrl", config.SeerrUrl || "http://jellyseerr:5055");
                setVal(page, "#txtSeerrApiKey", config.SeerrApiKey || "");
                setVal(page, "#txtSonarrUrl", config.SonarrUrl || "http://sonarr:8989");
                setVal(page, "#txtSonarrApiKey", config.SonarrApiKey || "");
                setVal(page, "#txtRadarrUrl", config.RadarrUrl || "http://radarr:7878");
                setVal(page, "#txtRadarrApiKey", config.RadarrApiKey || "");
                setChk(page, "#chkEnableMediaSegments", config.EnableMediaSegments !== false);
                setChk(page, "#chkEnableArrIndexer", config.EnableArrIndexer === true);
                setVal(page, "#txtArrApiKey", config.ArrApiKey || "");
                var lblWebhook = page.querySelector("#lblSeerrWebhookUrl");
                if (lblWebhook) lblWebhook.textContent = window.location.origin + "/api/embyPlugin/webhook/seerr";
                window.__embyQualityProfiles = config.QualityProfiles || [];
                bindQualityProfile(page, getVal(page, "#selScoringCategory", "Anime"));
                var autoCfg = config.AutoMode || {};
                setChk(page, "#chkAutoModeEnabled", autoCfg.Enabled !== false);
                setChk(page, "#chkAutoStopOnCutoff", autoCfg.StopOnFirstCutoffMatch !== false);
                setChk(page, "#chkAutoFallbackOnDelete", autoCfg.EnableFallbackReplacementOnDelete !== false);
                setChk(page, "#chkAutoEnableCache", autoCfg.EnableResponseCache !== false);
                setVal(page, "#txtAutoCacheTtl", autoCfg.CacheTtlMinutes || 10);
                setVal(page, "#txtAutoMaxProviders", autoCfg.MaxProvidersPerQuery || 4);
                setVal(page, "#txtAutoAnimeProviders", autoCfg.AnimeProviders || "Local,StreamHub,Blessed Media,Silo,Emby");
                setVal(page, "#txtAutoMovieProviders", autoCfg.MovieProviders || "Local,Emby,Blessed Media,VoidMedia,Silo");
                setVal(page, "#txtAutoSeriesProviders", autoCfg.SeriesProviders || "Local,Emby,Blessed Media,VoidMedia,Silo,StreamHub");
                populateJellyfinUsers(page, config);
            } finally {
                Dashboard.hideLoadingMsg();
            }
        }).catch(function (err) {
            Dashboard.hideLoadingMsg();
            notify("Failed to load Media Federation config: " + (err && err.message ? err.message : err), "error");
        });
    }

    function bindPageEvents(pageElem) {
        var helper = ui();
        if (helper && typeof helper.initTabs === "function") {
            helper.initTabs(pageElem, { defaultTab: "servers" });
        }

        pageElem.addEventListener("pageshow", function () {
            loadConfig(pageElem);
            loadMultiServersAndTransfers(pageElem);
        });

        pageElem.querySelector("#btnRefreshEmbyDiag").addEventListener("click", function () {
            loadDiagnostics(pageElem);
            loadMultiServersAndTransfers(pageElem);
        });
        pageElem.querySelector("#btnNewServerProfile").addEventListener("click", function () { openServerEditor(pageElem, -1); });
        pageElem.querySelector("#btnCancelSrvEdit").addEventListener("click", function () {
            pageElem.querySelector("#serverEditorBox").hidden = true;
        });
        pageElem.querySelector("#btnSaveServerProfile").addEventListener("click", function () {
            var idx = parseInt(getVal(pageElem, "#srvEditIdx", "-1"), 10);
            var existing = idx >= 0 && ns.cachedServerProfiles[idx] ? ns.cachedServerProfiles[idx] : {};
            var updated = Object.assign({}, existing, {
                name: getVal(pageElem, "#srvName").trim(),
                serverUrl: getVal(pageElem, "#srvUrl").trim(),
                serverType: getVal(pageElem, "#srvType", "Auto"),
                priority: parseInt(getVal(pageElem, "#srvPriority", "20"), 10) || 20,
                minReleaseYear: parseInt(getVal(pageElem, "#srvMinYear", "0"), 10) || 0,
                allowedAudioLanguages: getVal(pageElem, "#srvAllowedAudioLangs").trim(),
                apiRequestDelayMs: parseInt(getVal(pageElem, "#srvDelayMs", "350"), 10) || 0,
                offlineCleanupGraceDays: parseInt(getVal(pageElem, "#srvOfflineGraceDays", "7"), 10) || 0,
                libraryMode: getVal(pageElem, "#srvLibMode", "Dedicated"),
                moviesLibraryName: getVal(pageElem, "#srvMoviesLib").trim(),
                seriesLibraryName: getVal(pageElem, "#srvSeriesLib").trim(),
                username: getVal(pageElem, "#srvUsername").trim(),
                apiKey: getVal(pageElem, "#srvApiKey").trim(),
                maxEpisodeCount: parseInt(getVal(pageElem, "#srvMaxEpisodeCount", "0"), 10) || 0,
                excludedSeriesTitles: getVal(pageElem, "#srvExcludedSeriesTitles").trim(),
                enabled: getChk(pageElem, "#srvEnabled"),
                includeUnknownYear: getChk(pageElem, "#srvIncludeUnknownYear"),
                proxyStreams: getChk(pageElem, "#srvProxyStreams")
            });
            var pw = getVal(pageElem, "#srvPassword");
            if (pw) updated.password = pw;
            if (idx >= 0) ns.cachedServerProfiles[idx] = updated;
            else ns.cachedServerProfiles.push(updated);
            saveMultiServers(pageElem);
        });

        pageElem.querySelector("#btnRunEmbySyncNow").addEventListener("click", function () {
            var res = pageElem.querySelector("#embySyncActionResult");
            res.textContent = "Starting sync...";
            authFetch("/api/embyPlugin/sync", { method: "POST" })
                .then(function (r) { return r.json(); })
                .then(function (d) {
                    res.textContent = d.message || "Sync triggered.";
                    notify(res.textContent, "ok");
                    loadDiagnostics(pageElem);
                })
                .catch(function (e) {
                    res.textContent = "Sync error: " + e;
                    notify(res.textContent, "error");
                });
        });

        pageElem.querySelector("#btnTestEmbyAuth").addEventListener("click", function () {
            var res = pageElem.querySelector("#embyAuthTestResult");
            res.textContent = "Testing...";
            authFetch("/api/embyPlugin/auth/test", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({
                    serverUrl: getVal(pageElem, "#txtEmbyServerUrl"),
                    username: getVal(pageElem, "#txtEmbyUsername"),
                    password: getVal(pageElem, "#txtEmbyPassword"),
                    apiKey: getVal(pageElem, "#txtEmbyApiKey")
                })
            }).then(function (r) { return r.json(); })
                .then(function (d) { res.textContent = d.ok ? ("Connected: " + d.serverName) : ("Failed: " + (d.error || "Unknown")); })
                .catch(function (e) { res.textContent = "Error: " + e; });
        });

        var selScoringCat = pageElem.querySelector("#selScoringCategory");
        if (selScoringCat) {
            selScoringCat.addEventListener("change", function () { bindQualityProfile(pageElem, selScoringCat.value); });
        }

        var btnEval = pageElem.querySelector("#btnRunSeerrEval");
        if (btnEval) {
            btnEval.addEventListener("click", function () {
                var box = pageElem.querySelector("#evalResultBox");
                if (box) box.textContent = "Evaluating providers...";
                authFetch("/api/embyPlugin/seerr/evaluate", {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({
                        query: getVal(pageElem, "#txtEvalQuery", "Blue Box"),
                        category: getVal(pageElem, "#selEvalCategory", "Series"),
                        providers: getVal(pageElem, "#txtEvalProviders", "Auto"),
                        bypassCache: true
                    })
                }).then(function (r) { return r.json(); })
                    .then(function (d) { if (box) box.textContent = JSON.stringify(d, null, 2); })
                    .catch(function (e) { if (box) box.textContent = "Error: " + e; });
            });
        }

        pageElem.querySelector("#btnTestSeerr").addEventListener("click", function () {
            var res = pageElem.querySelector("#embySeerrTestResult");
            res.textContent = "Testing Seerr...";
            authFetch("/api/embyPlugin/seerr/test", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ seerrUrl: getVal(pageElem, "#txtSeerrUrl"), seerrApiKey: getVal(pageElem, "#txtSeerrApiKey") })
            }).then(function (r) { return r.json(); })
                .then(function (d) { res.textContent = d.ok ? "Seerr OK" : ("Failed: " + (d.error || "Unknown")); })
                .catch(function (e) { res.textContent = "Error: " + e; });
        });

        pageElem.querySelector("#btnAddUserMapping").addEventListener("click", function () {
            var sel = pageElem.querySelector("#selectMapJellyfinUser");
            var jfId = sel ? sel.value : "";
            var jfName = sel && sel.selectedOptions[0] ? sel.selectedOptions[0].textContent : "";
            authFetch("/api/embyPlugin/auth/test", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({
                    serverUrl: getVal(pageElem, "#txtEmbyServerUrl"),
                    username: getVal(pageElem, "#txtMapEmbyUsername"),
                    password: getVal(pageElem, "#txtMapEmbyPassword"),
                    jellyfinUserId: jfId,
                    jellyfinUser: jfName,
                    saveMapping: true
                })
            }).then(function () {
                notify("User mapping added.", "ok");
                loadConfig(pageElem);
            }).catch(function (e) {
                notify("Failed to add user mapping: " + e, "error");
            });
        });

        pageElem.querySelector("#EmbyConfigForm").addEventListener("submit", function (e) {
            e.preventDefault();
            Dashboard.showLoadingMsg();
            ApiClient.getPluginConfiguration(pluginId).then(function (config) {
                config.EmbyServerUrl = getVal(pageElem, "#txtEmbyServerUrl").trim();
                config.EmbyUsername = getVal(pageElem, "#txtEmbyUsername").trim();
                config.EmbyPassword = getVal(pageElem, "#txtEmbyPassword");
                config.EmbyApiKey = getVal(pageElem, "#txtEmbyApiKey").trim();
                config.EnablePublicFallbackForUnlinkedUsers = getChk(pageElem, "#chkEnablePublicFallback");
                config.EnableLibraryFederation = getChk(pageElem, "#chkEnableLibraryFederation");
                config.EnableMoviesFederation = getChk(pageElem, "#chkEnableMoviesFederation");
                config.EnableSeriesFederation = getChk(pageElem, "#chkEnableSeriesFederation");
                config.EnableSmartCrossSourceDedup = getChk(pageElem, "#chkSmartCrossSourceDedup");
                config.AttachToExistingLibraries = getChk(pageElem, "#chkAttachToExistingLibraries");
                config.TargetMoviesLibraryName = getVal(pageElem, "#txtTargetMoviesLibrary").trim() || "Filme (Emby)";
                config.TargetSeriesLibraryName = getVal(pageElem, "#txtTargetSeriesLibrary").trim() || "Serien (Emby)";
                config.StrmLibraryPath = getVal(pageElem, "#txtStrmLibraryPath").trim() || "/data/emby";
                config.UseDirectEmbyStreamUrls = getChk(pageElem, "#chkUseDirectEmbyStreamUrls");
                config.SyncIntervalHours = parseInt(getVal(pageElem, "#txtSyncIntervalHours", "24"), 10) || 24;
                config.ApiRequestDelayMs = parseInt(getVal(pageElem, "#txtApiRequestDelayMs", "350"), 10) || 0;
                config.UserAgent = getVal(pageElem, "#txtUserAgent").trim();
                config.EnableIncrementalSync = getChk(pageElem, "#chkEnableIncrementalSync");
                config.EnablePlayheadSync = getChk(pageElem, "#chkEnablePlayheadSync");
                config.EnableFavoriteSync = getChk(pageElem, "#chkEnableFavoriteSync");
                config.FetchArtworkFromEmby = getChk(pageElem, "#chkFetchArtworkFromEmby");
                config.EnableSeerrRequestGuard = getChk(pageElem, "#chkEnableSeerrRequestGuard");
                config.SeerrUrl = getVal(pageElem, "#txtSeerrUrl").trim();
                config.SeerrApiKey = getVal(pageElem, "#txtSeerrApiKey").trim();
                config.SonarrUrl = getVal(pageElem, "#txtSonarrUrl").trim();
                config.SonarrApiKey = getVal(pageElem, "#txtSonarrApiKey").trim();
                config.RadarrUrl = getVal(pageElem, "#txtRadarrUrl").trim();
                config.RadarrApiKey = getVal(pageElem, "#txtRadarrApiKey").trim();
                config.EnableMediaSegments = getChk(pageElem, "#chkEnableMediaSegments");
                config.EnableArrIndexer = getChk(pageElem, "#chkEnableArrIndexer");
                config.ArrApiKey = getVal(pageElem, "#txtArrApiKey").trim();
                var priSel = pageElem.querySelector("#selectPrimaryJellyfinUser");
                config.PrimaryJellyfinUserId = priSel ? priSel.value : "";
                config.PrimaryJellyfinUser = (priSel && priSel.selectedOptions[0]) ? priSel.selectedOptions[0].textContent : "";

                var cat = getVal(pageElem, "#selScoringCategory", "Anime");
                config.QualityProfiles = config.QualityProfiles || [];
                var qp = config.QualityProfiles.find(function (x) { return (x.Category || "").toLowerCase() === cat.toLowerCase(); });
                if (!qp) {
                    qp = { Name: cat + " Profile", Category: cat };
                    config.QualityProfiles.push(qp);
                }
                qp.CutoffQuality = getVal(pageElem, "#selCutoffQuality", "1080p");
                qp.AllowedQualities = getVal(pageElem, "#txtAllowedQualities", "2160p,1080p,720p,480p");
                qp.PreferredLanguages = getVal(pageElem, "#txtPreferredLanguages", "de,en,ja");
                qp.ExcludedLanguages = getVal(pageElem, "#txtExcludedLanguages", "");
                qp.RealFileWeight = parseInt(getVal(pageElem, "#numRealFileWeight", "500"), 10) || 0;
                qp.StrmFileWeight = parseInt(getVal(pageElem, "#numStrmFileWeight", "0"), 10) || 0;
                qp.FullSeriesBonus = parseInt(getVal(pageElem, "#numFullSeriesBonus", "350"), 10) || 0;
                qp.FullSeasonBonus = parseInt(getVal(pageElem, "#numFullSeasonBonus", "150"), 10) || 0;
                qp.QualityStepWeight = parseInt(getVal(pageElem, "#numQualityStepWeight", "40"), 10) || 0;
                qp.LanguageMatchWeight = parseInt(getVal(pageElem, "#numLanguageMatchWeight", "120"), 10) || 0;
                qp.DualAudioBonus = parseInt(getVal(pageElem, "#numDualAudioBonus", "80"), 10) || 0;
                qp.ProviderPriorityWeight = parseInt(getVal(pageElem, "#numProviderPriorityWeight", "25"), 10) || 0;
                qp.AllowAutoUpgrade = getChk(pageElem, "#chkAllowAutoUpgrade");

                config.AutoMode = {
                    Enabled: getChk(pageElem, "#chkAutoModeEnabled"),
                    StopOnFirstCutoffMatch: getChk(pageElem, "#chkAutoStopOnCutoff"),
                    EnableFallbackReplacementOnDelete: getChk(pageElem, "#chkAutoFallbackOnDelete"),
                    EnableResponseCache: getChk(pageElem, "#chkAutoEnableCache"),
                    CacheTtlMinutes: parseInt(getVal(pageElem, "#txtAutoCacheTtl", "10"), 10) || 10,
                    MaxProvidersPerQuery: parseInt(getVal(pageElem, "#txtAutoMaxProviders", "4"), 10) || 4,
                    ParallelQueries: true,
                    AnimeProviders: getVal(pageElem, "#txtAutoAnimeProviders", "Local,StreamHub,Blessed Media,Silo,Emby"),
                    MovieProviders: getVal(pageElem, "#txtAutoMovieProviders", "Local,Emby,Blessed Media,VoidMedia,Silo"),
                    SeriesProviders: getVal(pageElem, "#txtAutoSeriesProviders", "Local,Emby,Blessed Media,VoidMedia,Silo,StreamHub")
                };

                return ApiClient.updatePluginConfiguration(pluginId, config);
            }).then(function (result) {
                Dashboard.processPluginConfigurationUpdateResult(result);
                notify("Configuration saved.", "ok");
            }).catch(function (err) {
                Dashboard.hideLoadingMsg();
                notify("Error saving configuration: " + err, "error");
            });
        });
    }

    var pageElem = document.querySelector("#EmbyConfigPage");
    if (pageElem) bindPageEvents(pageElem);
})();
