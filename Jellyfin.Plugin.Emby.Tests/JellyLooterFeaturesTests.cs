using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class JellyLooterFeaturesTests : IDisposable
{
    private readonly string _tempDir;

    public JellyLooterFeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"emby-looter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private EmbyTransferService CreateService(string statePath)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());
        var coordinator = new EmbyMultiServerCoordinator(factory.Object, NullLoggerFactory.Instance, NullLogger<EmbyMultiServerCoordinator>.Instance);
        return new EmbyTransferService(factory.Object, coordinator, NullLoggerFactory.Instance, NullLogger<EmbyTransferService>.Instance, stateFilePath: statePath);
    }

    [Fact]
    public void GetStats_ComputesAggregateCountsAndEta()
    {
        var statePath = Path.Combine(_tempDir, "state.json");
        var envelope = new TransferStateEnvelope
        {
            BytesTransferredAllTime = 5000,
            Jobs =
            {
                new EmbyTransferJob
                {
                    JobId = "active1",
                    Title = "Movie A",
                    Status = TransferStatus.Downloading,
                    TotalBytes = 1000,
                    DownloadedBytes = 400,
                    BytesPerSecond = 200
                },
                new EmbyTransferJob
                {
                    JobId = "queued1",
                    Title = "Movie B",
                    Status = TransferStatus.Queued,
                    TotalBytes = 400,
                    DownloadedBytes = 0
                },
                new EmbyTransferJob
                {
                    JobId = "done1",
                    Title = "Movie C",
                    Status = TransferStatus.Completed,
                    TotalBytes = 1000,
                    DownloadedBytes = 1000
                }
            }
        };
        File.WriteAllText(statePath, JsonSerializer.Serialize(envelope));

        var svc = CreateService(statePath);
        var stats = svc.GetStats();

        Assert.Equal(1, stats.ActiveCount);
        Assert.Equal(1, stats.QueuedCount);
        Assert.Equal(1, stats.CompletedCount);
        Assert.Equal(1400, stats.TotalBytesDone);
        Assert.Equal(1000, stats.TotalBytesQueued);
        Assert.Equal(200, stats.AvgBytesPerSecond);
        Assert.Equal(5.0, stats.EtaSeconds);
        Assert.Equal(5000, stats.BytesTransferredAllTime);
    }

    [Fact]
    public void LoadState_SupportsLegacyRawJobArray()
    {
        var statePath = Path.Combine(_tempDir, "legacy.json");
        var jobs = new[]
        {
            new EmbyTransferJob { JobId = "leg1", Title = "Legacy Movie", Status = TransferStatus.Completed, DownloadedBytes = 777 }
        };
        File.WriteAllText(statePath, JsonSerializer.Serialize(jobs));

        var svc = CreateService(statePath);
        Assert.Single(svc.GetJobs());
        Assert.Equal(0, svc.GetStats().BytesTransferredAllTime);
    }
}
