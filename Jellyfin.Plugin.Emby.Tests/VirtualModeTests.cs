using FluentAssertions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Virtual;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class VirtualModeTests
{
    [Fact]
    public void CreateVirtualGuid_ShouldBeDeterministicAndKindScoped()
    {
        var g1 = EmbyVirtualStore.CreateVirtualGuid(EmbyVirtualKind.Movie, "12345");
        var g2 = EmbyVirtualStore.CreateVirtualGuid(EmbyVirtualKind.Movie, "12345");
        var g3 = EmbyVirtualStore.CreateVirtualGuid(EmbyVirtualKind.Series, "12345");

        g1.Should().Be(g2);
        g1.Should().NotBe(Guid.Empty);
        g1.Should().NotBe(g3);
    }

    [Fact]
    public void RegisterAndToBaseItemDto_ShouldPreserveFullMovieMetadata()
    {
        var store = new EmbyVirtualStore();
        var item = new EmbyItemDto
        {
            Id = "999",
            Name = "Inception",
            Type = "Movie",
            ProductionYear = 2010,
            CommunityRating = 8.8f,
            Genres = new List<string> { "Sci-Fi", "Thriller" },
            People = new List<EmbyPersonDto> { new() { Name = "Leonardo DiCaprio", Role = "Cobb", Type = "Actor" } },
            Studios = new List<EmbyStudioDto> { new() { Name = "Warner Bros." } }
        };

        var entry = store.Register(item);
        store.TryGet(entry.VirtualId, out var fetched).Should().BeTrue();

        var dto = store.ToBaseItemDto(fetched, new PluginConfiguration { EmbyServerUrl = "https://emby.example.com" }, "srv1");
        dto.Type.Should().Be(BaseItemKind.Movie);
        dto.Name.Should().Be("Inception");
        dto.Genres.Should().Contain("Sci-Fi");
        dto.People.Should().ContainSingle(p => p.Name == "Leonardo DiCaprio");
        dto.ExternalUrls.Should().ContainSingle(u => u.Name == "Emby Web");
    }
}
