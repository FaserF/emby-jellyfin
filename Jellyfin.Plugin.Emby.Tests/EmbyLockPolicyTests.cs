using System.Collections.Generic;
using FluentAssertions;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Models;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class EmbyLockPolicyTests
{
    [Fact]
    public void FormatMovieNfo_NeverLocksSoImageProvidersCanFetchCovers()
    {
        var complete = new EmbyItemDto
        {
            Id = "m1",
            Name = "Inception",
            ProductionYear = 2010,
            Overview = "A thief who steals corporate secrets through dream-sharing technology.",
            ProviderIds = new Dictionary<string, string> { { "Tmdb", "27205" } }
        };
        EmbyNfoFormatter.FormatMovieNfo(complete, "https://example.com", "srv1")
            .Should().Contain("<lockdata>false</lockdata>");

        var missingOverview = new EmbyItemDto
        {
            Id = "m2",
            Name = "Inception",
            ProductionYear = 2010,
            Overview = null,
            ProviderIds = new Dictionary<string, string> { { "Tmdb", "27205" } }
        };
        EmbyNfoFormatter.FormatMovieNfo(missingOverview, "https://example.com", "srv1")
            .Should().Contain("<lockdata>false</lockdata>");

        var missingId = new EmbyItemDto
        {
            Id = "m3",
            Name = "Inception",
            ProductionYear = 2010,
            Overview = "A thief who steals corporate secrets through dream-sharing technology."
        };
        EmbyNfoFormatter.FormatMovieNfo(missingId, "https://example.com", "srv1")
            .Should().Contain("<lockdata>false</lockdata>");
    }

    [Fact]
    public void FormatEpisodeNfo_NeverLocksSoImageProvidersCanFetchCovers()
    {
        var complete = new EmbyItemDto
        {
            Id = "ep1",
            Name = "The Beginning",
            ParentIndexNumber = 1,
            IndexNumber = 1,
            Overview = "A detailed synopsis of the first episode.",
            ProviderIds = new Dictionary<string, string> { { "Tvdb", "99999" } }
        };
        EmbyNfoFormatter.FormatEpisodeNfo(complete).Should().Contain("<lockdata>false</lockdata>");

        var genericTitle = new EmbyItemDto
        {
            Id = "ep2",
            Name = "Episode 2",
            ParentIndexNumber = 1,
            IndexNumber = 2,
            Overview = "A detailed synopsis of the second episode.",
            ProviderIds = new Dictionary<string, string> { { "Tvdb", "99998" } }
        };
        EmbyNfoFormatter.FormatEpisodeNfo(genericTitle).Should().Contain("<lockdata>false</lockdata>");
    }

    [Fact]
    public void FormatSeriesNfo_NeverLocksSoImageProvidersCanFetchCovers()
    {
        var complete = new EmbyItemDto
        {
            Id = "s1",
            Name = "Dark",
            ProductionYear = 2017,
            Overview = "A family saga with a supernatural twist set in a German town.",
            ProviderIds = new Dictionary<string, string> { { "Tvdb", "334824" } }
        };
        EmbyNfoFormatter.FormatSeriesNfo(complete, "https://example.com", "srv1")
            .Should().Contain("<lockdata>false</lockdata>");
    }
}
