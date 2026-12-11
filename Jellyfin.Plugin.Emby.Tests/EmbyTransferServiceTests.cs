using System.Net;
using System.Text;
using FluentAssertions;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class EmbyTransferServiceTests
{
    [Fact]
    public async Task ProcessJobAsync_ShouldResumeFromPartFileAndRemoveStrmOnCompletion()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "emby_transfer_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var targetPath = Path.Combine(tempDir, "Inception (2010).mkv");
            var partPath = $"{targetPath}.part";
            var strmPath = Path.Combine(tempDir, "Inception (2010).strm");
            var statePath = Path.Combine(tempDir, "transfers.json");

            await File.WriteAllBytesAsync(partPath, Encoding.UTF8.GetBytes("HELLO-"), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(strmPath, "https://emby.example.com/stream", TestContext.Current.CancellationToken);

            var handler = new FakeRangeHandler("WORLD!");
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient("Emby")).Returns(() => new HttpClient(handler, disposeHandler: false));

            var config = new PluginConfiguration
            {
                AutoRemoveStrmOnDownload = true,
                ServerProfiles = new List<EmbyServerProfile>
                {
                    new()
                    {
                        Id = "srv1",
                        Name = "Test Emby",
                        Enabled = true,
                        ServerUrl = "https://emby.example.com",
                        ApiKey = "tok",
                        UserId = "u1"
                    }
                }
            };
            var coordinator = new EmbyMultiServerCoordinator(factory.Object, NullLoggerFactory.Instance, NullLogger<EmbyMultiServerCoordinator>.Instance, () => config);
            var service = new EmbyTransferService(factory.Object, coordinator, NullLoggerFactory.Instance, NullLogger<EmbyTransferService>.Instance, null, statePath);

            var job = service.EnqueueJob(new EmbyTransferJob
            {
                JobId = "job1",
                ServerProfileId = "srv1",
                ServerName = "Test Emby",
                EmbyItemId = "item1",
                Title = "Inception",
                TargetPath = targetPath,
                TempPartPath = partPath,
                StrmPathToRemove = strmPath
            });

            // Verify deduplication
            var dup = service.EnqueueJob(new EmbyTransferJob
            {
                ServerProfileId = "srv1",
                EmbyItemId = "item1",
                TargetPath = targetPath
            });
            dup.JobId.Should().Be("job1");

            // Test Cancel & Retry transitions
            service.CancelJob("job1").Should().BeTrue();
            job.Status.Should().Be(TransferStatus.Cancelled);
            service.RetryJob("job1").Should().BeTrue();
            job.Status.Should().Be(TransferStatus.Queued);

            // Execute resumable HTTP 206 transfer end-to-end
            await service.ProcessJobAsync("job1", TestContext.Current.CancellationToken);

            job.Status.Should().Be(TransferStatus.Completed);
            File.Exists(targetPath).Should().BeTrue();
            File.Exists(partPath).Should().BeFalse();
            File.Exists(strmPath).Should().BeFalse();
            (await File.ReadAllTextAsync(targetPath, TestContext.Current.CancellationToken)).Should().Be("HELLO-WORLD!");
            File.Exists(statePath).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FakeRangeHandler : HttpMessageHandler
    {
        private readonly byte[] _tail;

        public FakeRangeHandler(string tail)
        {
            _tail = Encoding.UTF8.GetBytes(tail);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(request.Headers.Range != null ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_tail)
            };
            resp.Content.Headers.ContentLength = _tail.Length;
            return Task.FromResult(resp);
        }
    }
}
