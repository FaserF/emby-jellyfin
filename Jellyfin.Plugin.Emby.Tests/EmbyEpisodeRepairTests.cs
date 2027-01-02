using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Models;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class EmbyEpisodeRepairTests : IDisposable
{
    private readonly string _tempDir;

    public EmbyEpisodeRepairTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"emby-repair-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("S04E19 - Shaula - Hero [EmbyEpisode-episode-tvdb-305089-4-19]", "Shaula - Hero")]
    [InlineData("S1E51 - Theatrical Malice", "Theatrical Malice")]
    [InlineData("S04E01 - S1E51 - Theatrical Malice", "Theatrical Malice")]
    [InlineData("S1E78 - Episode 78", "Episode 78")]
    [InlineData("S01E26 - S1E26 - Each One's Promise", "Each One's Promise")]
    [InlineData("Plain Title", "Plain Title")]
    [InlineData("S01E05", "")]
    public void CleanEpisodeTitle_StripsPrefixesAndEmbyTags(string raw, string expected)
    {
        Assert.Equal(expected, EmbyNfoFormatter.CleanEpisodeTitle(raw));
    }

    [Fact]
    public void IsGenericEpisodeTitle_DetectsPrefixedGenericTitle()
    {
        Assert.True(EmbyNfoFormatter.IsGenericEpisodeTitle("S1E78 - Episode 78"));
        Assert.True(EmbyNfoFormatter.IsGenericEpisodeTitle("S04E28 - S1E78 - Episode 78"));
        Assert.False(EmbyNfoFormatter.IsGenericEpisodeTitle("S04E19 - Shaula - Hero [EmbyEpisode-episode-tvdb-305089-4-19]"));
    }

    [Fact]
    public void FormatEpisodeNfo_CleansTitleAndOmitsFragileRemoteItemThumb()
    {
        var ep = new EmbyItemDto
        {
            Id = "5be60fea38892624df65733d6b7c44e8",
            Name = "S04E14 - Five Obstacles [EmbyEpisode-5be60fea38892624df65733d6b7c44e8]",
            ParentIndexNumber = 4,
            IndexNumber = 14,
            ImageTags = new Dictionary<string, string> { ["Primary"] = "tag123" }
        };

        var nfo = EmbyNfoFormatter.FormatEpisodeNfo(ep, baseUrl: "https://remote.example");
        Assert.Contains("<title>Five Obstacles</title>", nfo);
        Assert.DoesNotContain("/Items/5be60fea38892624df65733d6b7c44e8/Images/Primary", nfo);
    }

    [Fact]
    public void FormatEpisodeNfo_OmitsExpiringSignedThumbAndGenericTitle()
    {
        var ep = new EmbyItemDto
        {
            Id = "abc123",
            Name = "S1E78 - Episode 78",
            ParentIndexNumber = 4,
            IndexNumber = 12,
            RemotePrimaryImageUrl = "https://cdn.example/img.jpg?exp=9999&sig=secret"
        };

        var nfo = EmbyNfoFormatter.FormatEpisodeNfo(ep);
        Assert.DoesNotContain("<title>", nfo);
        Assert.DoesNotContain("<thumb>", nfo);
    }

    [Fact]
    public void EmbyAbsoluteRemapper_DoesNotShiftAcrossGapsOrMissingSeasons()
    {
        // Mimics Re:Zero local MKVs: S01 E03..E09 (gap at E01..E02), S02 E01..E25, S03 missing locally.
        var gapped = new HashSet<(int, int)>();
        for (var e = 3; e <= 9; e++) gapped.Add((1, e));
        for (var e = 1; e <= 25; e++) gapped.Add((2, e));

        Assert.False(EmbyAbsoluteRemapper.TryRemapAbsoluteEpisode(1, 51, gapped, out _, out _));

        // Contiguous S01 (1..12) and S02 (1..12): S1E14 -> S02E02
        var contiguous = new HashSet<(int, int)>();
        for (var e = 1; e <= 12; e++) contiguous.Add((1, e));
        for (var e = 1; e <= 12; e++) contiguous.Add((2, e));

        Assert.True(EmbyAbsoluteRemapper.TryRemapAbsoluteEpisode(1, 14, contiguous, out var ms, out var me));
        Assert.Equal(2, ms);
        Assert.Equal(2, me);

        // Beyond contiguous S01+S02 (E25) with no S03 present -> do not guess.
        Assert.False(EmbyAbsoluteRemapper.TryRemapAbsoluteEpisode(1, 25, contiguous, out _, out _));
    }

    [Fact]
    public void RepairSeriesDirectory_FixesBrokenTitlesAndRemovesDuplicateAbsoluteLeaks()
    {
        var showDir = Path.Combine(_tempDir, "Re - ZERO");
        var s1Dir = Path.Combine(showDir, "Season 01");
        var s3Dir = Path.Combine(showDir, "Season 03");
        var s4Dir = Path.Combine(showDir, "Season 04");
        Directory.CreateDirectory(s1Dir);
        Directory.CreateDirectory(s3Dir);
        Directory.CreateDirectory(s4Dir);

        // Canonical S03E01 (non-Emby STRM)
        var s3Ep1 = Path.Combine(s3Dir, "Re - ZERO - S03E01 - Theatrical Malice.strm");
        File.WriteAllText(s3Ep1, "https://example/s3e1");
        File.WriteAllText(Path.ChangeExtension(s3Ep1, ".nfo"), "<episodedetails><title>Theatrical Malice</title><season>3</season><episode>1</episode></episodedetails>");

        // Leaked duplicate S04E01 - S1E51 - Theatrical Malice
        var leakS4 = Path.Combine(s4Dir, "S04E01 - S1E51 - Theatrical Malice [EmbyEpisode-34d8].strm");
        File.WriteAllText(leakS4, "https://example/leak");
        File.WriteAllText(Path.ChangeExtension(leakS4, ".nfo"), "<episodedetails><title>S1E51 - Theatrical Malice</title><season>1</season><episode>51</episode></episodedetails>");

        // Leaked duplicate S01E51 - S1E51 - Theatrical Malice
        var leakS1 = Path.Combine(s1Dir, "S01E51 - S1E51 - Theatrical Malice [EmbyEpisode-34d8].strm");
        File.WriteAllText(leakS1, "https://example/leak");
        File.WriteAllText(Path.ChangeExtension(leakS1, ".nfo"), "<episodedetails><title>S1E51 - Theatrical Malice</title><season>1</season><episode>51</episode></episodedetails>");

        // Valid S04E19 with corrupted filename-stem title
        var s4Ep19 = Path.Combine(s4Dir, "S04E19 - Shaula - Hero [EmbyEpisode-episode-tvdb-305089-4-19].strm");
        File.WriteAllText(s4Ep19, "https://example/s4e19");
        var s4Ep19Nfo = Path.ChangeExtension(s4Ep19, ".nfo");
        File.WriteAllText(s4Ep19Nfo, "<episodedetails><title>S04E19 - Shaula - Hero [EmbyEpisode-episode-tvdb-305089-4-19]</title><season>4</season><episode>19</episode></episodedetails>");

        var (repaired, removed) = EmbyLibraryRepairHelper.RepairSeriesDirectory(showDir);

        Assert.True(repaired >= 1);
        Assert.Equal(2, removed);
        Assert.False(File.Exists(leakS4));
        Assert.False(File.Exists(leakS1));
        Assert.True(File.Exists(s3Ep1));
        Assert.True(File.Exists(s4Ep19));

        var doc = XDocument.Load(s4Ep19Nfo);
        Assert.Equal("Shaula - Hero", doc.Root?.Element("title")?.Value);
    }

    [Fact]
    public void RepairMovieNfo_StripsEmbyTagSuffix()
    {
        var movieNfo = Path.Combine(_tempDir, "movie.nfo");
        File.WriteAllText(movieNfo, "<movie><title>Some Movie [EmbyMovie-abc123]</title></movie>");

        var count = EmbyLibraryRepairHelper.RepairMovieNfo(movieNfo);

        Assert.Equal(1, count);
        var doc = XDocument.Load(movieNfo);
        Assert.Equal("Some Movie", doc.Root?.Element("title")?.Value);
    }

    [Fact]
    public void DeduplicateChapters_AndRepairNfo_RemovesRepeatedChapterEntries()
    {
        var input = new List<Jellyfin.Plugin.Emby.Models.EmbyChapterDto>
        {
            new() { Name = "Kapitel 1", StartPositionTicks = 0 },
            new() { Name = "Kapitel 2", StartPositionTicks = 0 },
            new() { Name = "Kapitel 2", StartPositionTicks = 0 },
            new() { Name = "Kapitel 2", StartPositionTicks = 0 },
            new() { Name = "Kapitel 3", StartPositionTicks = 6_000_000_000 },
            new() { Name = "Kapitel 3", StartPositionTicks = 6_000_000_000 },
            new() { Name = null, StartPositionTicks = 9_000_000_000 },
        };

        var dedup = EmbyNfoFormatter.DeduplicateChapters(input);
        Assert.Equal(4, dedup.Count);
        Assert.Equal("Kapitel 1", dedup[0].Name);
        Assert.Equal("Kapitel 2", dedup[1].Name);
        Assert.Equal("Kapitel 3", dedup[2].Name);
        Assert.Equal(9_000_000_000, dedup[3].StartPositionTicks);

        var epNfo = Path.Combine(_tempDir, "ep.nfo");
        File.WriteAllText(
            epNfo,
            "<episodedetails><title>The Hammer</title><season>6</season><episode>2</episode><chapters>"
            + "<chapter><name>Kapitel 1</name><startpositionticks>0</startpositionticks></chapter>"
            + "<chapter><name>Kapitel 2</name><startpositionticks>0</startpositionticks></chapter>"
            + "<chapter><name>Kapitel 2</name><startpositionticks>0</startpositionticks></chapter>"
            + "<chapter><name>Kapitel 3</name><startpositionticks>6000000000</startpositionticks></chapter>"
            + "</chapters></episodedetails>");

        var (changed, _, _) = EmbyLibraryRepairHelper.RepairEpisodeNfo(epNfo, 6, 2);
        Assert.True(changed);
        var doc = XDocument.Load(epNfo);
        Assert.Equal(3, doc.Root?.Element("chapters")?.Elements("chapter").Count());

        var (changedAgain, _, _) = EmbyLibraryRepairHelper.RepairEpisodeNfo(epNfo, 6, 2);
        Assert.False(changedAgain);
    }
}
