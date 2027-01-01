using FluentAssertions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class EmbyLibraryQueryHelperTests
{
    [Fact]
    public void GetItemsPaged_PaginatesAndSetsLightweightDto()
    {
        var all = Enumerable.Range(0, 5)
            .Select(i => (BaseItem)new Movie { Id = Guid.NewGuid(), Name = $"Movie {i}" })
            .ToList();

        var libMock = new Mock<ILibraryManager>();
        var calls = 0;
        libMock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                calls++;
                q.EnableTotalRecordCount.Should().BeFalse();
                q.DtoOptions.Should().NotBeNull();
                return all.Skip(q.StartIndex ?? 0).Take(q.Limit ?? all.Count).ToList();
            });

        var result = EmbyLibraryQueryHelper.GetItemsPaged(
            libMock.Object,
            new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie] },
            pageSize: 2);

        result.Select(i => i.Id).Should().Equal(all.Select(i => i.Id));
        calls.Should().Be(3);
    }
}
