using System.Net;
using System.Net.Http;
using FluentAssertions;
using Jellyfin.Data;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.ScheduledTasks;
using Jellyfin.Plugin.Emby.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public sealed class EmbyHealthAndDedupTests
{
    [Theory]
    [InlineData("Bluey (2018)", 2018, "Bluey (2018) [tvdbid-353546] [EmbySeries-1]")]
    [InlineData("Dark Matter (2024)", 2024, "Dark Matter (2024) [tvdbid-353546] [EmbySeries-1]")]
    [InlineData("INVINCIBLE (2021) (2021)", 2021, "INVINCIBLE (2021) [tvdbid-353546] [EmbySeries-1]")]
    public void BuildSeriesFolderName_ShouldNotDuplicateYearSuffix(string name, int year, string expected)
    {
        var dto = new EmbyItemDto
        {
            Id = "1",
            Name = name,
            ProductionYear = year,
            ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "353546" }
        };

        SyncEmbyLibraryTask.BuildSeriesFolderName(dto).Should().Be(expected);
    }

    [Fact]
    public void ScoreDirectoryNfo_ShouldRankDualAudioOverEnOverUnd()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"emby_score_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var dualDir = Path.Combine(tmp, "dual");
            var enDir = Path.Combine(tmp, "en");
            var undDir = Path.Combine(tmp, "und");
            Directory.CreateDirectory(dualDir);
            Directory.CreateDirectory(enDir);
            Directory.CreateDirectory(undDir);

            File.WriteAllText(Path.Combine(dualDir, "ep.nfo"),
                "<episodedetails><fileinfo><streamdetails><audio><language>deu</language></audio><audio><language>eng</language></audio><video><height>1080</height></video></streamdetails></fileinfo></episodedetails>");
            File.WriteAllText(Path.Combine(enDir, "ep.nfo"),
                "<episodedetails><fileinfo><streamdetails><audio><language>eng</language></audio><video><height>1080</height></video></streamdetails></fileinfo></episodedetails>");
            File.WriteAllText(Path.Combine(undDir, "ep.nfo"),
                "<episodedetails><fileinfo><streamdetails><audio><language>und</language></audio><video><height>1080</height></video></streamdetails></fileinfo></episodedetails>");

            var dualScore = CrossSourceDeduplicator.ScoreDirectoryNfo(dualDir);
            var enScore = CrossSourceDeduplicator.ScoreDirectoryNfo(enDir);
            var undScore = CrossSourceDeduplicator.ScoreDirectoryNfo(undDir);

            dualScore.Should().BeGreaterThan(enScore);
            enScore.Should().BeGreaterThan(undScore);
            undScore.Should().Be(30); // resolution only, no language bonus for 'und'
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void RedactSecrets_ShouldMaskApiKeyAndToken()
    {
        var raw = "https://example.invalid/Videos/abc/stream?static=true&api_key=SECRET123&token=TOK456";
        var redacted = EmbyStreamHealthService.RedactSecrets(raw);

        redacted.Should().NotContain("SECRET123");
        redacted.Should().NotContain("TOK456");
        redacted.Should().Contain("[REDACTED]");
    }

    [Fact]
    public void IsSignedUrlExpired_ShouldDetectExpiredAndValidUrls()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        EmbyStreamHealthService.IsSignedUrlExpired($"https://example.invalid/img.webp?exp={now.ToUnixTimeSeconds() - 10}&sig=x", now).Should().BeTrue();
        EmbyStreamHealthService.IsSignedUrlExpired($"https://example.invalid/img.webp?exp={now.ToUnixTimeSeconds() + 3600}&sig=x", now).Should().BeFalse();
        EmbyStreamHealthService.IsSignedUrlExpired("https://example.invalid/img.webp", now).Should().BeFalse();
    }

    [Fact]
    public async Task PruneDeadStrmsAsync_ShouldRemove404SeriesAndKeep200Series()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"emby_health_{Guid.NewGuid():N}");
        var deadDir = Path.Combine(tmp, "profiles", "p1", "tv", "Dead Show (2025)", "Season 01");
        var liveDir = Path.Combine(tmp, "profiles", "p1", "tv", "Live Show (2025)", "Season 01");
        Directory.CreateDirectory(deadDir);
        Directory.CreateDirectory(liveDir);
        try
        {
            File.WriteAllText(Path.Combine(deadDir, "S01E01.strm"), "https://upstream.invalid/Videos/dead1/stream?static=true&api_key=k");
            File.WriteAllText(Path.Combine(deadDir, "S01E01.nfo"), "<episodedetails/>");
            File.WriteAllText(Path.Combine(deadDir, "S01E02.strm"), "https://upstream.invalid/Videos/dead2/stream?static=true&api_key=k");
            File.WriteAllText(Path.Combine(deadDir, "S01E02.nfo"), "<episodedetails/>");

            File.WriteAllText(Path.Combine(liveDir, "S01E01.strm"), "https://upstream.invalid/Videos/live1/stream?static=true&api_key=k");
            File.WriteAllText(Path.Combine(liveDir, "S01E01.nfo"), "<episodedetails/>");

            using var http = new HttpClient(new StubHandler(req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? string.Empty;
                return path.Contains("dead", StringComparison.OrdinalIgnoreCase)
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK);
            }));

            var config = new PluginConfiguration { StrmLibraryPath = tmp };
            var summary = await EmbyStreamHealthService.PruneDeadStrmsAsync(http, config, NullLogger.Instance, CancellationToken.None, maxConcurrency: 2);

            summary.RemovedDead.Should().Be(2);
            summary.RemovedEmptyDirs.Should().Be(1);
            Directory.Exists(Path.Combine(tmp, "profiles", "p1", "tv", "Dead Show (2025)")).Should().BeFalse();
            File.Exists(Path.Combine(liveDir, "S01E01.strm")).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task PruneDeadStrmsAsync_ShouldSkipSelfProxyUrls()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"emby_selfproxy_{Guid.NewGuid():N}");
        var siloDir = Path.Combine(tmp, "profiles", "silo", "movies", "Some Movie (2025)");
        Directory.CreateDirectory(siloDir);
        try
        {
            var strmPath = Path.Combine(siloDir, "Some Movie (2025).strm");
            File.WriteAllText(strmPath, "https://self.invalid/api/embyPlugin/stream/movie-tmdb-123/stream.mkv?profileId=silo");

            var called = false;
            using var http = new HttpClient(new StubHandler(_ =>
            {
                called = true;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var config = new PluginConfiguration { StrmLibraryPath = tmp, PublicServerUrl = "https://self.invalid" };
            var summary = await EmbyStreamHealthService.PruneDeadStrmsAsync(http, config, NullLogger.Instance, CancellationToken.None);

            called.Should().BeFalse();
            summary.RemovedDead.Should().Be(0);
            summary.SkippedTransient.Should().Be(1);
            File.Exists(strmPath).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ExtractIdentityKeys_ShouldNotEmitDashPrefixForTvSeries()
    {
        var spinoffKeys = CrossSourceDeduplicator.ExtractIdentityKeys("Rick and Morty - The Anime (2024) [tvdbid-420279]", isMovie: false);
        var parentKeys = CrossSourceDeduplicator.ExtractIdentityKeys("Rick and Morty (2013) [tvdbid-275274]", isMovie: false);

        spinoffKeys.Should().Contain("tvdb:420279");
        spinoffKeys.Should().NotContain("title:rick and morty");
        parentKeys.Should().Contain("tvdb:275274");
    }


    [Fact]
    public void EmbyNfoFormatter_ShouldOmitExpiringSignedArtworkUrls()
    {
        var item = new EmbyItemDto { Id = "movie-tmdb-123", Name = "Signed Art Test", ProductionYear = 2025, RemotePrimaryImageUrl = "https://example.invalid/poster.webp?exp=1797912000&sig=abc123", RemoteBackdropImageUrl = "https://example.invalid/backdrop.jpg" };
        var nfo = EmbyNfoFormatter.FormatMovieNfo(item, "https://example.invalid", "srv1");
        nfo.Should().NotContain("exp=1797912000");
        nfo.Should().Contain("https://example.invalid/backdrop.jpg");
    }

    [Fact]
    public void StripExpiredArtworkFromNfos_ShouldRemoveSignedThumbAndEmptyFanart()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"emby_strip_{Guid.NewGuid():N}");
        var dir = Path.Combine(tmp, "profiles", "silo", "movies", "Test Movie (2025)");
        Directory.CreateDirectory(dir);
        try
        {
            var nfoPath = Path.Combine(dir, "movie.nfo");
            File.WriteAllText(nfoPath, "<movie>\n  <title>Test Movie</title>\n  <thumb aspect=\"poster\">https://example.invalid/poster.webp?exp=1797912000&amp;sig=abc</thumb>\n  <fanart>\n    <thumb>https://example.invalid/backdrop.webp?exp=1797912000&amp;sig=def</thumb>\n  </fanart>\n</movie>\n");
            SyncEmbyLibraryTask.StripExpiredArtworkFromNfos(tmp, NullLogger.Instance).Should().Be(1);
            var updated = File.ReadAllText(nfoPath);
            updated.Should().NotContain("exp=");
            updated.Should().NotContain("<fanart>");
        }
        finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); }
    }

    [Fact]
    public void StripExpiredArtworkFromNfos_ShouldRemoveRemoteItemImageUrlsAndEmptyFanart()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"emby_strip_remote_{Guid.NewGuid():N}");
        var dir = Path.Combine(tmp, "profiles", "blessed-media", "movies", "Test Movie (2025)");
        Directory.CreateDirectory(dir);
        try
        {
            var nfoPath = Path.Combine(dir, "movie.nfo");
            File.WriteAllText(nfoPath, "<movie>\n  <title>Test Movie</title>\n  <website>https://remote.example/web/index.html</website>\n  <thumb aspect=\"poster\">https://remote.example/Items/abc123/Images/Primary?tag=xyz</thumb>\n  <fanart>\n    <thumb>https://remote.example/Items/abc123/Images/Backdrop/0?tag=bg1</thumb>\n  </fanart>\n</movie>\n");
            SyncEmbyLibraryTask.StripExpiredArtworkFromNfos(tmp, NullLogger.Instance).Should().Be(1);
            var updated = File.ReadAllText(nfoPath);
            updated.Should().Contain("<website>https://remote.example/web/index.html</website>");
            updated.Should().NotContain("/Images/");
            updated.Should().NotContain("<fanart>");
        }
        finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); }
    }

    [Fact]
    public async Task IsImageReachableAsync_HandlesOkNotFoundAndMethodNotAllowedRangeFallback()
    {
        using var okClient = new HttpClient(new StubHandler(req =>
            req.Method == HttpMethod.Head
                ? new HttpResponseMessage(HttpStatusCode.OK)
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        (await Jellyfin.Plugin.Emby.Providers.EmbyImageProvider.IsImageReachableAsync(okClient, "https://example.invalid/ok.jpg", CancellationToken.None)).Should().BeTrue();

        using var notFoundClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        (await Jellyfin.Plugin.Emby.Providers.EmbyImageProvider.IsImageReachableAsync(notFoundClient, "https://example.invalid/missing.jpg", CancellationToken.None)).Should().BeFalse();

        using var fallbackClient = new HttpClient(new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Head) return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            if (req.Method == HttpMethod.Get && req.Headers.Range?.Ranges.Count == 1)
                return new HttpResponseMessage(HttpStatusCode.PartialContent);
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }));
        (await Jellyfin.Plugin.Emby.Providers.EmbyImageProvider.IsImageReachableAsync(fallbackClient, "https://example.invalid/range.jpg", CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public void HasUnindexedLibraryFolders_DetectsNonEmptyDirMissingFromLibraryManager()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"emby_unindexed_{Guid.NewGuid():N}");
        var moviesDir = Path.Combine(tmp, "movies");
        var emptyDir = Path.Combine(tmp, "empty");
        Directory.CreateDirectory(Path.Combine(moviesDir, "Movie (2026)"));
        Directory.CreateDirectory(emptyDir);
        try
        {
            var lm = new Moq.Mock<MediaBrowser.Controller.Library.ILibraryManager>();
            lm.Setup(m => m.FindByPath(Moq.It.IsAny<string>(), true)).Returns((MediaBrowser.Controller.Entities.BaseItem?)null);

            SyncEmbyLibraryTask.HasUnindexedLibraryFolders(lm.Object, new[] { emptyDir }).Should().BeFalse();
            SyncEmbyLibraryTask.HasUnindexedLibraryFolders(lm.Object, new[] { moviesDir }).Should().BeTrue();

            var folder = new MediaBrowser.Controller.Entities.Folder { Path = moviesDir };
            lm.Setup(m => m.FindByPath(moviesDir, true)).Returns(folder);
            SyncEmbyLibraryTask.HasUnindexedLibraryFolders(lm.Object, new[] { moviesDir }).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureAllUsersHaveEmbyLibraryAccessAsync_GrantsDedicatedLibrariesToRestrictedUsers()
    {
        var erisMoviesId = Guid.NewGuid();
        var erisTvId = Guid.NewGuid();
        var siloMoviesId = Guid.NewGuid();

        var lm = new Moq.Mock<MediaBrowser.Controller.Library.ILibraryManager>();
        lm.Setup(m => m.GetVirtualFolders()).Returns(new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
        {
            new() { Name = "Filme (Eris)", ItemId = erisMoviesId.ToString("N") },
            new() { Name = "Serien (Eris)", ItemId = erisTvId.ToString("N") },
            new() { Name = "Filme (Silo)", ItemId = siloMoviesId.ToString("N") },
            new() { Name = "Other", ItemId = Guid.NewGuid().ToString("N") }
        });

        var restricted = new Jellyfin.Database.Implementations.Entities.User("flo", "default", "default");
        restricted.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.EnableAllFolders, false);
        restricted.SetPreference(Jellyfin.Database.Implementations.Enums.PreferenceKind.EnabledFolders, new[] { siloMoviesId.ToString("N") });

        var unrestricted = new Jellyfin.Database.Implementations.Entities.User("fabian", "default", "default");
        unrestricted.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.EnableAllFolders, true);

        var um = new Moq.Mock<MediaBrowser.Controller.Library.IUserManager>();
        um.Setup(m => m.GetUsers()).Returns(new[] { restricted, unrestricted });

        var updated = await Jellyfin.Plugin.Emby.Services.EmbyStartupService.EnsureAllUsersHaveEmbyLibraryAccessAsync(
            lm.Object,
            um.Object,
            new[] { "Filme (Eris)", "Serien (Eris)", "Filme (Silo)" },
            NullLogger.Instance);

        updated.Should().Be(1);
        var enabled = restricted.GetPreference(Jellyfin.Database.Implementations.Enums.PreferenceKind.EnabledFolders);
        enabled.Should().Contain(erisMoviesId.ToString("N"));
        enabled.Should().Contain(erisTvId.ToString("N"));
        enabled.Should().Contain(siloMoviesId.ToString("N"));
        um.Verify(m => m.UpdateUserAsync(restricted), Moq.Times.Once);
        um.Verify(m => m.UpdateUserAsync(unrestricted), Moq.Times.Never);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
