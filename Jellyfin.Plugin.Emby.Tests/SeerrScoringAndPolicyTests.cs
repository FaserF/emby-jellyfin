using FluentAssertions;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class SeerrScoringAndPolicyTests
{
    [Fact]
    public void ScoreCandidate_ShouldPreferRealFileAndHigherQuality()
    {
        var profile = new SeerrQualityProfile
        {
            CutoffQuality = "1080p",
            PreferredLanguages = "de,en",
            RealFileWeight = 500,
            StrmFileWeight = 0,
            FullSeriesBonus = 350
        };

        var real1080 = SeerrScoringEngine.ScoreCandidate(
            new SeerrScoringEngine.CandidateInfo(
                ProviderName: "Local",
                ProviderPriority: 10,
                IsRealFile: true,
                QualityHeight: 1080,
                Languages: new[] { "de" },
                IsFullSeries: true,
                IsFullSeason: true,
                EpisodeCount: 12,
                ExpectedEpisodeCount: 12,
                Title: "Blue Box"),
            profile);

        var strm720 = SeerrScoringEngine.ScoreCandidate(
            new SeerrScoringEngine.CandidateInfo(
                ProviderName: "Remote",
                ProviderPriority: 30,
                IsRealFile: false,
                QualityHeight: 720,
                Languages: new[] { "en" },
                IsFullSeries: false,
                IsFullSeason: false,
                EpisodeCount: 6,
                ExpectedEpisodeCount: 12,
                Title: "Blue Box"),
            profile);

        real1080.TotalScore.Should().BeGreaterThan(strm720.TotalScore);
        real1080.MeetsCutoff.Should().BeTrue();
    }

    [Fact]
    public void EmbyServerProfile_ShouldEnforceExcludedTitlesAndMaxEpisodes()
    {
        var profile = new EmbyServerProfile
        {
            Name = "Test",
            MinReleaseYear = 2009,
            MaxEpisodeCount = 400,
            ExcludedSeriesTitles = "NINTEEN 19, Golgo 13, Lucky Star"
        };

        profile.IsSeriesTitleExcluded("Golgo 13").Should().BeTrue();
        profile.IsSeriesTitleExcluded("Lucky Star (2007)").Should().BeTrue();
        profile.IsSeriesTitleExcluded("Lucky☆Star (2007) [tvdbid-80177]").Should().BeTrue();
        profile.IsSeriesTitleExcluded("Blue Box").Should().BeFalse();
        ProfileLibraryMode.MergeIntoMain.Should().BeDefined();

        var blueBox = new EmbyItemDto { Name = "Blue Box", ProductionYear = 2024 };
        var excluded = new EmbyItemDto { Name = "Golgo 13", ProductionYear = 2015 };
        var oversizedEpisodes = Enumerable.Range(1, 401).Select(i => new EmbyItemDto { Id = i.ToString() }).ToList();

        profile.MatchesSeriesPolicy(blueBox, null).Should().BeTrue();
        profile.MatchesSeriesPolicy(blueBox, oversizedEpisodes).Should().BeFalse();
        profile.MatchesSeriesPolicy(excluded, null).Should().BeFalse();
    }

    [Fact]
    public void GetEffectiveQualityProfiles_ShouldReturnDefaultsAndDeduplicate()
    {
        var emptyConfig = new PluginConfiguration();
        var defaults = emptyConfig.GetEffectiveQualityProfiles();
        defaults.Should().HaveCount(3);
        defaults.Select(p => p.Category).Should().Contain(new[] { "Anime", "Movie", "Series" });

        var dupConfig = new PluginConfiguration
        {
            QualityProfiles = new List<SeerrQualityProfile>
            {
                new() { Name = "Custom", Category = "Movie", CutoffQuality = "1080p", PreferredLanguages = "de,en" },
                new() { Name = " custom ", Category = "movie", CutoffQuality = "4K", PreferredLanguages = "en" }
            }
        };

        var effective = dupConfig.GetEffectiveQualityProfiles();
        effective.Should().HaveCount(1);
        effective[0].CutoffQuality.Should().Be("1080p");
    }

    [Fact]
    public void AnimeDefaultProfile_ShouldPreferStrmOnTieAndRealOnEnglishOrHigherQuality()
    {
        var anime = PluginConfiguration.CreateDefaultQualityProfiles()
            .Single(p => p.Category == "Anime");

        var strmJa1080 = SeerrScoringEngine.ScoreCandidate(
            new SeerrScoringEngine.CandidateInfo("StreamHub", 20, IsRealFile: false, 1080, new[] { "ja" }, true, true, 12, 12, "Show"),
            anime);
        var realJa1080 = SeerrScoringEngine.ScoreCandidate(
            new SeerrScoringEngine.CandidateInfo("Local", 10, IsRealFile: true, 1080, new[] { "ja" }, true, true, 12, 12, "Show"),
            anime);
        var realEn1080 = SeerrScoringEngine.ScoreCandidate(
            new SeerrScoringEngine.CandidateInfo("Local", 10, IsRealFile: true, 1080, new[] { "en" }, true, true, 12, 12, "Show"),
            anime);
        var realDual1080 = SeerrScoringEngine.ScoreCandidate(
            new SeerrScoringEngine.CandidateInfo("Local", 10, IsRealFile: true, 1080, new[] { "en", "ja" }, true, true, 12, 12, "Show"),
            anime);
        var strmJa720 = SeerrScoringEngine.ScoreCandidate(
            new SeerrScoringEngine.CandidateInfo("StreamHub", 20, IsRealFile: false, 720, new[] { "ja" }, true, true, 12, 12, "Show"),
            anime);

        strmJa1080.TotalScore.Should().BeGreaterThan(realJa1080.TotalScore);
        realEn1080.TotalScore.Should().BeGreaterThan(strmJa1080.TotalScore);
        realDual1080.TotalScore.Should().BeGreaterThan(strmJa1080.TotalScore);
        realJa1080.TotalScore.Should().BeGreaterThan(strmJa720.TotalScore);
    }

    [Fact]
    public void MapStreamHubSourcesToCandidates_ShouldMapDirectAndIndexerAndRankGermanDualAboveSubStrm()
    {
        const string json = """
        {
          "sources": [
            { "source": "direct:dexter", "kind": "streaming", "title": "Wild Last Boss", "available": true, "qualities": ["1080p"], "audioLanguages": ["jpn"], "hasDub": false, "hasSub": true, "episodeCount": 12 },
            { "source": "altHUB", "kind": "indexer", "title": "A.Wild.Last.Boss.Appeared.S01E01.GERMAN.DL.ANiME.1080p.WEB.H264-GERTv", "available": true, "qualities": ["1080p"], "audioLanguages": ["deu", "jpn"], "hasDub": true, "hasSub": false, "episodeCount": 12 },
            { "source": "emby:blessed-media", "kind": "library", "title": "Wild Last Boss", "available": true, "qualities": [], "audioLanguages": [], "hasDub": false, "hasSub": true, "episodeCount": 12 }
          ]
        }
        """;

        var candidates = Jellyfin.Plugin.Emby.Controllers.SeerrScoringController.MapStreamHubSourcesToCandidates(json, "Wild Last Boss", "tv");
        candidates.Should().HaveCount(2);
        candidates.Select(c => c.ProviderName).Should().Contain(new[] { "direct:dexter", "altHUB" });

        var animeProfile = PluginConfiguration.CreateDefaultQualityProfiles().Single(p => p.Category == "Anime");
        var ranked = SeerrScoringEngine.EvaluateAll(candidates, animeProfile);
        ranked[0].Candidate.ProviderName.Should().Be("altHUB");
        ranked[0].Candidate.IsRealFile.Should().BeTrue();
    }

    [Fact]
    public void AnimeDefaultProfile_ShouldRankEnglishAboveGermanAboveJapaneseOnly()
    {
        var anime = PluginConfiguration.CreateDefaultQualityProfiles().Single(p => p.Category == "Anime");
        anime.PreferredLanguages.Should().Be("en,de,ja");

        var en = SeerrScoringEngine.ScoreCandidate(new("P1", 10, true, 1080, new[] { "en", "ja" }, true, true, 12, 12, "Show"), anime);
        var de = SeerrScoringEngine.ScoreCandidate(new("P2", 10, true, 1080, new[] { "de", "ja" }, true, true, 12, 12, "Show"), anime);
        var ja = SeerrScoringEngine.ScoreCandidate(new("P3", 20, false, 1080, new[] { "ja" }, true, true, 12, 12, "Show"), anime);

        en.TotalScore.Should().BeGreaterThan(de.TotalScore);
        de.TotalScore.Should().BeGreaterThan(ja.TotalScore);
    }
}
