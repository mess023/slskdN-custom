// <copyright file="SearchActionsControllerTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Search.API;

using System;
using System.IO;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using slskd.Mesh;
using slskd.Search;
using slskd.Search.Providers;
using slskd.Streaming;
using slskd.Transfers.Downloads;
using slskd.Search.API;
using Xunit;

public class SearchActionsControllerTests
{
    [Fact]
    public async Task DownloadItem_WhenSearchMissing_ReturnsSanitizedNotFound()
    {
        var searchId = Guid.NewGuid();
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync((slskd.Search.Search?)null);

        var controller = CreateController(searchService: searchService);

        var result = await controller.DownloadItem(searchId, "0", CancellationToken.None);

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(notFound.Value);
        Assert.Equal("Search not found", details.Detail);
        Assert.DoesNotContain(searchId.ToString(), details.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadItem_WhenResponseMissing_ReturnsSanitizedNotFound()
    {
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = Guid.NewGuid(),
                Responses = Array.Empty<slskd.Search.Response>()
            });

        var controller = CreateController(searchService: searchService);

        var result = await controller.DownloadItem(Guid.NewGuid(), "3", CancellationToken.None);

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(notFound.Value);
        Assert.Equal("Search result item not found", details.Detail);
        Assert.DoesNotContain("3", details.Detail ?? string.Empty);
    }

    [Fact]
    public async Task DownloadItem_WhenFileMissing_ReturnsSanitizedNotFound()
    {
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = Guid.NewGuid(),
                Responses = new[]
                {
                    new slskd.Search.Response
                    {
                        Username = "alice",
                        Files = new[] { new slskd.Search.File { Filename = "song.flac", Size = 123 } },
                        PrimarySource = "scene",
                        SceneContentRef = new SceneContentRef { Username = "alice", Filename = "song.flac", Size = 123 }
                    }
                }
            });

        var controller = CreateController(searchService: searchService);

        var result = await controller.DownloadItem(Guid.NewGuid(), "0:9", CancellationToken.None);

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(notFound.Value);
        Assert.Equal("Search result file not found", details.Detail);
        Assert.DoesNotContain("9", details.Detail ?? string.Empty);
    }

    [Fact]
    public async Task DownloadItem_WhenSourceCannotBeDetermined_ReturnsSanitizedBadRequest()
    {
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = Guid.NewGuid(),
                Responses = new[]
                {
                    new slskd.Search.Response
                    {
                        Username = "alice",
                        Files = new[] { new slskd.Search.File { Filename = "song.flac", Size = 123 } },
                        PrimarySource = string.Empty
                    }
                }
            });

        var controller = CreateController(searchService: searchService);

        var result = await controller.DownloadItem(Guid.NewGuid(), "0", CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal("Cannot determine download source", details.Detail);
        Assert.DoesNotContain("0", details.Detail ?? string.Empty);
    }

    [Fact]
    public async Task DownloadItem_WhenMeshFileHasNoContentId_EnqueuesSelectedFileThroughSoulseek()
    {
        var searchId = Guid.NewGuid();
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = searchId,
                Responses = new[]
                {
                    new slskd.Search.Response
                    {
                        Username = "mesh-peer",
                        PrimarySource = "mesh",
                        SourceProviders = new List<string> { "mesh" },
                        Files = new[]
                        {
                            new slskd.Search.File { Filename = "Music/first.flac", Size = 123 },
                            new slskd.Search.File { Filename = "Music/selected.flac", Size = 456 },
                        },
                    },
                },
            });

        DownloadEnqueueRequest[] captured = Array.Empty<DownloadEnqueueRequest>();
        var downloadService = new Mock<IDownloadService>();
        downloadService
            .Setup(service => service.EnqueueAsync(
                "mesh-peer",
                It.IsAny<IEnumerable<DownloadEnqueueRequest>>(),
                It.IsAny<CancellationToken>()))
            .Callback((string _, IEnumerable<DownloadEnqueueRequest> files, CancellationToken _) => captured = files.ToArray())
            .ReturnsAsync((
                new List<slskd.Transfers.Transfer> { new() { Id = Guid.NewGuid() } },
                new List<string>()));

        var controller = CreateController(searchService: searchService, downloadService: downloadService);
        var result = await controller.DownloadItem(searchId, "0:1", CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var request = Assert.Single(captured);
        Assert.Equal("Music/selected.flac", request.Filename);
        Assert.Equal(456, request.Size);
    }

    [Fact]
    public async Task DownloadItem_WhenMeshFileHasContentId_FetchesItFromTheMeshPeer()
    {
        var searchId = Guid.NewGuid();
        var contentId = "content:test:mesh-download";
        var filename = $"slskdn-mesh-download-{Guid.NewGuid():N}.bin";
        var bytes = new byte[] { 7, 8, 9, 10 };
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = searchId,
                Responses = new[]
                {
                    new slskd.Search.Response
                    {
                        Username = "mesh-peer",
                        PrimarySource = "mesh",
                        SourceProviders = new List<string> { "mesh" },
                        Files = new[]
                        {
                            new slskd.Search.File
                            {
                                ContentId = contentId,
                                Filename = filename,
                                Size = bytes.Length,
                            },
                        },
                    },
                },
            });

        var meshFetcher = new Mock<IMeshContentFetcher>();
        meshFetcher
            .Setup(fetcher => fetcher.FetchAsync(
                "mesh-peer",
                contentId,
                bytes.Length,
                null,
                0,
                bytes.Length,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MeshContentFetchResult
            {
                Data = new MemoryStream(bytes),
                Size = bytes.Length,
            });

        var controller = CreateController(searchService: searchService, meshFetcher: meshFetcher);
        var result = await controller.DownloadItem(searchId, "0:0", CancellationToken.None);

        try
        {
            var ok = Assert.IsType<OkObjectResult>(result);
            var pathProperty = ok.Value!.GetType().GetProperty("path");
            Assert.NotNull(pathProperty);
            var localPath = Assert.IsType<string>(pathProperty!.GetValue(ok.Value));
            Assert.Equal(bytes, await System.IO.File.ReadAllBytesAsync(localPath));
            meshFetcher.Verify(fetcher => fetcher.FetchAsync(
                "mesh-peer",
                contentId,
                bytes.Length,
                null,
                0,
                bytes.Length,
                It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            var localPath = Path.Combine("/tmp", filename);
            if (System.IO.File.Exists(localPath))
            {
                System.IO.File.Delete(localPath);
            }
        }
    }

    [Fact]
    public async Task DownloadItem_WhenDestinationIsNotConfigured_ReturnsBadRequest()
    {
        var controller = CreateController();

        var result = await controller.DownloadItem(
            Guid.NewGuid(),
            "0",
            CancellationToken.None,
            "/not-configured");

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal("invalid_destination", details.Type);
    }

    [Fact]
    public async Task HandlePodDownloadAsync_WhenNoFallbackPeerExists_ReturnsSanitizedNotFound()
    {
        var meshDirectory = new Mock<IMeshDirectory>();
        meshDirectory
            .Setup(directory => directory.FindPeersByContentAsync("sha256:test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<MeshPeerDescriptor>());

        var controller = CreateController(meshDirectory: meshDirectory);
        var method = typeof(SearchActionsController).GetMethod("HandlePodDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        var task = (Task<IActionResult>)method!.Invoke(
            controller,
            new object[]
            {
                "sha256:test",
                new slskd.Search.File { Filename = "song.flac", Size = 1234 },
                string.Empty,
                null!,
                CancellationToken.None
            })!;

        var result = await task;
        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(notFound.Value);
        Assert.Equal("No pod peers found hosting content", details.Detail);
        Assert.DoesNotContain("sha256:test", details.Detail ?? string.Empty);
    }

    [Theory]
    [InlineData("0", true, 0, 0)]
    [InlineData("2:3", true, 2, 3)]
    [InlineData(" 2 : 3 ", true, 2, 3)]
    [InlineData("0:-1", false, 0, 0)]
    [InlineData("-1", false, 0, 0)]
    [InlineData("-1:0", false, 0, 0)]
    [InlineData("abc", false, 0, 0)]
    [InlineData("1:two", false, 0, 0)]
    public void TryParseItemId_ValidatesResponseAndNonNegativeFileIndex(string itemId, bool expectedResult, int expectedResponseIndex, int expectedFileIndex)
    {
        var method = typeof(SearchActionsController).GetMethod("TryParseItemId", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var args = new object[] { itemId, 0, 0 };
        var result = (bool)method!.Invoke(null, args)!;

        Assert.Equal(expectedResult, result);
        if (expectedResult)
        {
            Assert.Equal(expectedResponseIndex, (int)args[1]);
            Assert.Equal(expectedFileIndex, (int)args[2]);
        }
    }

    [Fact]
    public async Task HandlePodDownloadAsync_WhenFetcherThrows_DoesNotLeakExceptionMessage()
    {
        var meshFetcher = new Mock<IMeshContentFetcher>();
        meshFetcher
            .Setup(fetcher => fetcher.FetchAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<string?>(),
                It.IsAny<long>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("sensitive detail"));

        var controller = CreateController(meshFetcher: meshFetcher);
        var method = typeof(SearchActionsController).GetMethod("HandlePodDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        var task = (Task<IActionResult>)method!.Invoke(
            controller,
            new object[]
            {
                "sha256:test",
                new slskd.Search.File { Filename = "song.flac", Size = 1234 },
                "peer-1",
                null!,
                CancellationToken.None
            })!;

        var result = await task;
        var error = Assert.IsType<ObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(error.Value);
        Assert.DoesNotContain("sensitive detail", details.Detail ?? string.Empty);
        Assert.Equal("Pod download failed", details.Detail);
    }

    [Fact]
    public async Task HandlePodDownloadAsync_WhenFetcherReturnsError_DoesNotLeakErrorMessage()
    {
        var meshFetcher = new Mock<IMeshContentFetcher>();
        meshFetcher
            .Setup(fetcher => fetcher.FetchAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<string?>(),
                It.IsAny<long>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MeshContentFetchResult
            {
                Error = "sensitive detail",
                Data = null
            });

        var controller = CreateController(meshFetcher: meshFetcher);
        var method = typeof(SearchActionsController).GetMethod("HandlePodDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        var task = (Task<IActionResult>)method!.Invoke(
            controller,
            new object[]
            {
                "sha256:test",
                new slskd.Search.File { Filename = "song.flac", Size = 1234 },
                "peer-1",
                null!,
                CancellationToken.None
            })!;

        var result = await task;
        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(502, error.StatusCode);
        var details = Assert.IsType<ProblemDetails>(error.Value);
        Assert.DoesNotContain("sensitive detail", details.Detail ?? string.Empty);
        Assert.Equal("Failed to fetch content from pod peer", details.Detail);
    }

    [Fact]
    public async Task HandlePodDownloadAsync_FetchesPodContentInBoundedChunks()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "slskdn-search-actions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var calls = new List<(long Offset, int Length)>();
        var meshFetcher = new Mock<IMeshContentFetcher>();
        meshFetcher
            .Setup(fetcher => fetcher.FetchAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<string?>(),
                It.IsAny<long>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string peerId, string contentId, long? expectedSize, string? expectedHash, long offset, int length, CancellationToken ct) =>
            {
                calls.Add((offset, length));
                var content = new byte[length];
                if (offset == 0)
                {
                    content[0] = 0x66;
                    content[1] = 0x4C;
                    content[2] = 0x61;
                    content[3] = 0x43;
                }

                return new MeshContentFetchResult
                {
                    Data = new MemoryStream(content),
                    Size = length,
                    SizeValid = true,
                    HashValid = true,
                };
            });

        try
        {
            var controller = CreateController(meshFetcher: meshFetcher, incompleteDir: tempDir);
            var method = typeof(SearchActionsController).GetMethod("HandlePodDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);

            var task = (Task<IActionResult>)method!.Invoke(
                controller,
                new object[]
                {
                    "sha256:test",
                    new slskd.Search.File { Filename = "song.flac", Size = 4097 },
                    "peer-1",
                    null!,
                    CancellationToken.None
                })!;

            var result = await task;

            Assert.IsType<OkObjectResult>(result);
            Assert.Equal(new[] { 0L, 2048L, 4096L }, calls.Select(call => call.Offset).ToArray());
            Assert.Equal(new[] { 2048, 2048, 1 }, calls.Select(call => call.Length).ToArray());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task HandlePodDownloadAsync_WhenCancelledAfterFetch_CleansStagingFileAndPropagatesCancellation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "slskdn-search-actions-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var cancellation = new CancellationTokenSource();
        var meshFetcher = new Mock<IMeshContentFetcher>();
        meshFetcher
            .Setup(fetcher => fetcher.FetchAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<string?>(),
                It.IsAny<long>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MeshContentFetchResult
            {
                Data = new CancellationOnEofStream(new byte[] { 0x66, 0x4C, 0x61, 0x43, 0x00 }, cancellation),
                Size = 5,
                SizeValid = true,
                HashValid = true,
            });

        try
        {
            var controller = CreateController(meshFetcher: meshFetcher, incompleteDir: tempDir);
            var method = typeof(SearchActionsController).GetMethod("HandlePodDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);

            var task = (Task<IActionResult>)method!.Invoke(
                controller,
                new object[]
                {
                    "sha256:test",
                    new slskd.Search.File { Filename = "song.flac", Size = 5 },
                    "peer-1",
                    null!,
                    cancellation.Token
                })!;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

            Assert.False(System.IO.File.Exists(Path.Combine(tempDir, "song.flac")));
            Assert.Empty(Directory.Exists(Path.Combine(tempDir, ".partial"))
                ? Directory.GetFiles(Path.Combine(tempDir, ".partial"), "*", SearchOption.AllDirectories)
                : Array.Empty<string>());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TryDeletePartialPodDownload_WhenCleanupFails_LogsAndPreservesUnexpectedFailures()
    {
        var trustedRoot = Path.Combine(Path.GetTempPath(), "slskdn-search-actions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(trustedRoot);
        var logger = new Mock<ILogger<SearchActionsController>>();
        var controller = CreateController(logger: logger.Object);
        var method = typeof(SearchActionsController).GetMethod("TryDeletePartialPodDownload", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        try
        {
            method!.Invoke(controller, new object[] { Path.Combine(trustedRoot, "outside.flac"), trustedRoot });

            logger.Verify(x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) =>
                    state.ToString()!.Contains("Failed to remove staged pod download", StringComparison.Ordinal) &&
                    state.ToString()!.Contains("IOException", StringComparison.Ordinal) &&
                    !state.ToString()!.Contains(trustedRoot, StringComparison.Ordinal) &&
                    !state.ToString()!.Contains("outside.flac", StringComparison.Ordinal)),
                It.Is<Exception?>(exception => exception == null),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);

            var unexpected = Assert.Throws<TargetInvocationException>(() => method.Invoke(controller, new object[] { "", null! }));
            Assert.IsType<ArgumentNullException>(unexpected.InnerException);
        }
        finally
        {
            Directory.Delete(trustedRoot, recursive: true);
        }
    }

    [Fact]
    public async Task HandlePodDownloadAsync_RejectsDestinationSymlinkBeforeFetching()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "slskdn-pod-path-" + Guid.NewGuid().ToString("N"));
        var downloadRoot = Path.Combine(tempRoot, "downloads");
        var outsideRoot = Path.Combine(tempRoot, "outside");
        var linkedDirectory = Path.Combine(downloadRoot, "Music");
        var outsideFile = Path.Combine(outsideRoot, "outside-track.flac");
        Directory.CreateDirectory(downloadRoot);
        Directory.CreateDirectory(outsideRoot);
        Directory.CreateSymbolicLink(linkedDirectory, outsideRoot);

        var meshFetcher = new Mock<IMeshContentFetcher>();
        meshFetcher
            .Setup(fetcher => fetcher.FetchAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<string?>(),
                It.IsAny<long>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MeshContentFetchResult
            {
                Data = new MemoryStream(new byte[] { 1 }),
                Size = 1,
            });

        try
        {
            var controller = CreateController(meshFetcher: meshFetcher, incompleteDir: downloadRoot);
            var method = typeof(SearchActionsController).GetMethod("HandlePodDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);

            var task = (Task<IActionResult>)method!.Invoke(
                controller,
                new object[]
                {
                    "sha256:test",
                    new slskd.Search.File { Filename = "Music/outside-track.flac", Size = 1 },
                    "peer-1",
                    null!,
                    CancellationToken.None
                })!;

            var result = await task;

            Assert.False(System.IO.File.Exists(outsideFile));
            meshFetcher.Verify(fetcher => fetcher.FetchAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<long?>(),
                It.IsAny<string?>(),
                It.IsAny<long>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()), Times.Never);
            Assert.IsType<BadRequestObjectResult>(result);
        }
        finally
        {
            Directory.Delete(linkedDirectory);
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task HandleSceneDownloadAsync_WhenEnqueueThrows_DoesNotLeakExceptionMessage()
    {
        var downloadService = new Mock<IDownloadService>();
        downloadService
            .Setup(service => service.EnqueueAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<DownloadEnqueueRequest>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("sensitive detail"));

        var controller = CreateController(downloadService: downloadService);
        var method = typeof(SearchActionsController).GetMethod("HandleSceneDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        var task = (Task<IActionResult>)method!.Invoke(
            controller,
            new object[]
            {
                new SceneContentRef { Username = "alice", Filename = "Music/song.flac", Size = 1234 },
                new slskd.Search.File { Filename = "song.flac", Size = 1234 },
                null!,
                CancellationToken.None,
                null,
                null
            })!;

        var result = await task;
        var error = Assert.IsType<ObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(error.Value);
        Assert.DoesNotContain("sensitive detail", details.Detail ?? string.Empty);
        Assert.Equal("Scene download failed", details.Detail);
    }

    [Fact]
    public async Task HandleSceneDownloadAsync_WhenEnqueueReturnsFailedReasons_DoesNotLeakFailureDetails()
    {
        var downloadService = new Mock<IDownloadService>();
        downloadService
            .Setup(service => service.EnqueueAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<DownloadEnqueueRequest>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((new List<slskd.Transfers.Transfer>(), new List<string> { "alice: sensitive detail" }));

        var controller = CreateController(downloadService: downloadService);
        var method = typeof(SearchActionsController).GetMethod("HandleSceneDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        var task = (Task<IActionResult>)method!.Invoke(
            controller,
            new object[]
            {
                new SceneContentRef { Username = "alice", Filename = "Music/song.flac", Size = 1234 },
                new slskd.Search.File { Filename = "song.flac", Size = 1234 },
                null!,
                CancellationToken.None,
                null,
                null
            })!;

        var result = await task;
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal("Failed to enqueue scene download", details.Detail);
        Assert.DoesNotContain("sensitive detail", details.Detail ?? string.Empty);
        Assert.DoesNotContain("alice", details.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleSceneDownloadAsync_PreservesExplicitDestination()
    {
        var captured = Array.Empty<DownloadEnqueueRequest>();
        var searchId = Guid.NewGuid();
        const string searchText = "Artist Album";
        var downloadService = new Mock<IDownloadService>();
        downloadService
            .Setup(service => service.EnqueueAsync(
                "alice",
                It.IsAny<IEnumerable<DownloadEnqueueRequest>>(),
                It.IsAny<CancellationToken>()))
            .Callback((string _, IEnumerable<DownloadEnqueueRequest> requests, CancellationToken _) =>
                captured = requests.ToArray())
            .ReturnsAsync((
                new List<slskd.Transfers.Transfer>
                {
                    new slskd.Transfers.Transfer { Id = Guid.NewGuid() },
                },
                new List<string>()));

        var controller = CreateController(downloadService: downloadService);
        var method = typeof(SearchActionsController).GetMethod("HandleSceneDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        var task = (Task<IActionResult>)method!.Invoke(
            controller,
            new object[]
            {
                new SceneContentRef { Username = "alice", Filename = "Music/song.flac", Size = 1234 },
                new slskd.Search.File { Filename = "song.flac", Size = 1234 },
                "/tmp/music",
                CancellationToken.None,
                searchId,
                searchText
            })!;

        Assert.IsType<OkObjectResult>(await task);
        Assert.Single(captured);
        Assert.Equal("/tmp/music", captured[0].DestinationDirectory);
        Assert.Equal(searchId, captured[0].SearchId);
        Assert.Equal(searchText, captured[0].SearchText);
    }

    [Fact]
    public async Task StreamItem_WhenPodContentIsLocal_ReturnsTicketedUrlThatStreamsWithoutAuthorization()
    {
        var searchId = Guid.NewGuid();
        var contentId = "content:test:pod/local";
        var path = Path.Combine(Path.GetTempPath(), $"slskdn-pod-stream-{Guid.NewGuid():N}.flac");
        await System.IO.File.WriteAllBytesAsync(path, new byte[] { 4, 5, 6 });
        try
        {
            var searchService = new Mock<ISearchService>();
            searchService
                .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
                .ReturnsAsync(new slskd.Search.Search
                {
                    Id = searchId,
                    Responses = new[]
                    {
                        new slskd.Search.Response
                        {
                            Username = "pod-peer",
                            PrimarySource = "pod",
                            PodContentRef = new PodContentRef { ContentId = contentId },
                            Files = new[] { new slskd.Search.File { Filename = "track.flac", Size = 3 } },
                        },
                    },
                });
            var locator = new Mock<IContentLocator>();
            locator.Setup(service => service.Resolve(contentId, It.IsAny<CancellationToken>()))
                .Returns(new ResolvedContent(path, 3, "audio/flac"));
            var tickets = new StreamTicketService();
            var controller = CreateController(searchService: searchService, contentLocator: locator, streamTickets: tickets);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "alice") }, "Test")),
                },
            };

            var result = await controller.StreamItem(searchId, "0:0", CancellationToken.None);

            var ok = Assert.IsType<OkObjectResult>(result);
            var streamUrl = Assert.IsType<string>(ok.Value!.GetType().GetProperty("stream_url")!.GetValue(ok.Value));
            var prefix = $"/api/v0/streams/{Uri.EscapeDataString(contentId)}?ticket=";
            Assert.StartsWith(prefix, streamUrl);
            var ticket = Uri.UnescapeDataString(streamUrl[prefix.Length..]);
            Assert.Equal("user:alice", tickets.Validate(ticket, contentId)?.OwnerKey);

            // Redeem the URL the way a new browser tab does: no Authorization header, no user.
            var limiter = new StreamSessionLimiter();
            var streams = new StreamsController(
                locator.Object,
                limiter,
                tickets,
                new TestOptionsMonitor<slskd.Options>(new slskd.Options
                {
                    Feature = new slskd.Options.FeatureOptions { Streaming = true },
                }));
            streams.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            streams.HttpContext.Request.QueryString = QueryString.Create("ticket", ticket);

            var file = Assert.IsType<FileStreamResult>(streams.Get(contentId, CancellationToken.None));
            using (file.FileStream)
            {
                var buffer = new byte[4];
                Assert.Equal(3, file.FileStream.Read(buffer, 0, 4));
                Assert.Equal(new byte[] { 4, 5, 6 }, buffer[..3]);
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // The response-level PodContentRef is derived from the first file, so it must not stand in for another file.
    [Fact]
    public async Task PodItem_WhenNonFirstFileHasNoContentId_RefusesInsteadOfUsingTheFirstFilesId()
    {
        var searchId = Guid.NewGuid();
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = searchId,
                Responses = new[]
                {
                    new slskd.Search.Response
                    {
                        Username = "pod-peer",
                        PrimarySource = "pod",
                        PodContentRef = new PodContentRef { ContentId = "content:first" },
                        Files = new[]
                        {
                            new slskd.Search.File { Filename = "Music/first.flac", Size = 1 },
                            new slskd.Search.File { Filename = "Music/second.flac", Size = 2 },
                        },
                    },
                },
            });
        var locator = new Mock<IContentLocator>();
        var controller = CreateController(searchService: searchService, contentLocator: locator);

        var stream = Assert.IsType<BadRequestObjectResult>(await controller.StreamItem(searchId, "0:1", CancellationToken.None));
        Assert.Equal("pod_content_id_missing", Assert.IsType<ProblemDetails>(stream.Value).Type);

        var download = Assert.IsType<BadRequestObjectResult>(await controller.DownloadItem(searchId, "0:1", CancellationToken.None));
        Assert.Equal("pod_content_id_missing", Assert.IsType<ProblemDetails>(download.Value).Type);

        locator.Verify(service => service.Resolve(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Server order is alice, bob, carol. The web sorts and filters its own copy, so a client row index such as
    // "0:0" can point at any of these; the key must still select the file the user picked.
    private const string UnicodeFilename = "Music\\Bob: Live\\02 - Ünïcode ☃.flac";
    private const string LockedFilename = "Music\\Bob\\03 - locked.flac";

    [Theory]
    [InlineData("alice", "Music\\Alice\\02 song.flac", 12)]
    [InlineData("bob", "Music\\Bob\\01 - a.flac", 21)]
    [InlineData("bob", UnicodeFilename, 22)]
    [InlineData("carol", "Music\\Carol\\01.flac", 31)]
    public async Task DownloadItem_WithKey_EnqueuesTheKeyedFileWhateverTheClientOrder(string username, string filename, long size)
    {
        var searchId = Guid.NewGuid();
        var searchService = CreateKeyedSearchService(searchId, withContentIds: false);
        string? capturedUsername = null;
        DownloadEnqueueRequest[] captured = Array.Empty<DownloadEnqueueRequest>();
        var downloadService = new Mock<IDownloadService>();
        downloadService
            .Setup(service => service.EnqueueAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<DownloadEnqueueRequest>>(),
                It.IsAny<CancellationToken>()))
            .Callback((string user, IEnumerable<DownloadEnqueueRequest> files, CancellationToken _) =>
            {
                capturedUsername = user;
                captured = files.ToArray();
            })
            .ReturnsAsync((
                new List<slskd.Transfers.Transfer> { new() { Id = Guid.NewGuid() } },
                new List<string>()));
        var controller = CreateController(searchService: searchService, downloadService: downloadService);

        // "0:0" is a stale client row index; with a key it must be ignored.
        var result = await controller.DownloadItem(
            searchId,
            "0:0",
            CancellationToken.None,
            key: new SearchItemKey { Username = username, Filename = filename });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(username, capturedUsername);
        var request = Assert.Single(captured);
        Assert.Equal(filename, request.Filename);
        Assert.Equal(size, request.Size);
    }

    [Theory]
    [InlineData("alice", "Music\\Alice\\02 song.flac", 12)]
    [InlineData("bob", "Music\\Bob\\01 - a.flac", 21)]
    [InlineData("bob", UnicodeFilename, 22)]
    [InlineData("carol", "Music\\Carol\\01.flac", 31)]
    public async Task StreamItem_WithKey_TicketsTheKeyedFileWhateverTheClientOrder(string username, string filename, long size)
    {
        var searchId = Guid.NewGuid();
        MeshStreamTicketRequest? captured = null;
        var meshTickets = new Mock<IMeshStreamTicketService>();
        meshTickets
            .Setup(service => service.Create(It.IsAny<MeshStreamTicketRequest>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
            .Callback((MeshStreamTicketRequest request, string _, TimeSpan _) => captured = request)
            .Returns((MeshStreamTicketRequest request, string owner, TimeSpan _) => new MeshStreamTicket(
                "ticket-1", request.ContentId, request.Filename, request.PeerId, request.ExpectedSize, request.ExpectedHash, owner, DateTimeOffset.UtcNow.AddMinutes(2), "audio/flac"));
        var controller = CreateController(
            searchService: CreateKeyedSearchService(searchId, withContentIds: true),
            meshStreamTickets: meshTickets.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var result = await controller.StreamItem(
            searchId,
            "0:0",
            CancellationToken.None,
            new SearchItemKey { Username = username, Filename = filename });

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal("/api/v0/mesh-streams/ticket-1", ok.Value!.GetType().GetProperty("stream_url")!.GetValue(ok.Value));
        Assert.NotNull(captured);
        Assert.Equal("content:" + filename, captured!.ContentId);
        Assert.Equal(filename, captured.Filename);
        Assert.Equal(username, captured.PeerId);
        Assert.Equal(size, captured.ExpectedSize);
    }

    [Fact]
    public async Task DownloadItem_WithKeyOnSceneResponse_EnqueuesTheKeyedFileNotTheFirstFile()
    {
        var searchId = Guid.NewGuid();
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = searchId,
                Responses = new[]
                {
                    new slskd.Search.Response
                    {
                        Username = "alice",
                        PrimarySource = "scene",
                        SourceProviders = new List<string> { "scene" },
                        SceneContentRef = new SceneContentRef { Username = "alice", Filename = "Music\\Alice\\01.flac", Size = 11 },
                        Files = new[] { new slskd.Search.File { Filename = "Music\\Alice\\01.flac", Size = 11 } },
                    },
                    new slskd.Search.Response
                    {
                        Username = "bob",
                        PrimarySource = "scene",
                        SourceProviders = new List<string> { "scene" },
                        SceneContentRef = new SceneContentRef { Username = "bob", Filename = "Music\\Bob\\01 - first.flac", Size = 21 },
                        Files = new[]
                        {
                            new slskd.Search.File { Filename = "Music\\Bob\\01 - first.flac", Size = 21 },
                            new slskd.Search.File { Filename = UnicodeFilename, Size = 22 },
                            new slskd.Search.File { Filename = "Music\\Bob\\03 - third.flac", Size = 23 },
                        },
                    },
                },
            });
        string? capturedUsername = null;
        DownloadEnqueueRequest[] captured = Array.Empty<DownloadEnqueueRequest>();
        var downloadService = new Mock<IDownloadService>();
        downloadService
            .Setup(service => service.EnqueueAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<DownloadEnqueueRequest>>(),
                It.IsAny<CancellationToken>()))
            .Callback((string user, IEnumerable<DownloadEnqueueRequest> files, CancellationToken _) =>
            {
                capturedUsername = user;
                captured = files.ToArray();
            })
            .ReturnsAsync((
                new List<slskd.Transfers.Transfer> { new() { Id = Guid.NewGuid() } },
                new List<string>()));
        var controller = CreateController(searchService: searchService, downloadService: downloadService);

        var result = await controller.DownloadItem(
            searchId,
            "0:0",
            CancellationToken.None,
            key: new SearchItemKey { Username = "bob", Filename = UnicodeFilename });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("bob", capturedUsername);
        var request = Assert.Single(captured);
        Assert.Equal(UnicodeFilename, request.Filename);
        Assert.Equal(22, request.Size);
    }

    [Fact]
    public async Task DownloadItem_WithKeyOnSceneResponse_AppliesExclusionToTheKeyedFileNotTheFirstFile()
    {
        const string blocked = "Music\\Bob\\01 - blocked.flac";
        const string allowed = "Music\\Bob\\02 - allowed.flac";
        var searchId = Guid.NewGuid();
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = searchId,
                Responses = new[]
                {
                    new slskd.Search.Response
                    {
                        Username = "bob",
                        PrimarySource = "scene",
                        SourceProviders = new List<string> { "scene" },
                        SceneContentRef = new SceneContentRef { Username = "bob", Filename = blocked, Size = 21 },
                        Files = new[]
                        {
                            new slskd.Search.File { Filename = blocked, Size = 21 },
                            new slskd.Search.File { Filename = allowed, Size = 22 },
                        },
                    },
                },
            });
        DownloadEnqueueRequest[] captured = Array.Empty<DownloadEnqueueRequest>();
        var downloadService = new Mock<IDownloadService>();
        downloadService
            .Setup(service => service.EnqueueAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<DownloadEnqueueRequest>>(),
                It.IsAny<CancellationToken>()))
            .Callback((string _, IEnumerable<DownloadEnqueueRequest> files, CancellationToken _) => captured = files.ToArray())
            .ReturnsAsync((
                new List<slskd.Transfers.Transfer> { new() { Id = Guid.NewGuid() } },
                new List<string>()));
        var controller = CreateController(
            searchService: searchService,
            downloadService: downloadService,
            downloadExclusions: new[] { "blocked" });

        var allowedResult = await controller.DownloadItem(
            searchId,
            "key",
            CancellationToken.None,
            key: new SearchItemKey { Username = "bob", Filename = allowed });

        Assert.IsType<OkObjectResult>(allowedResult);
        Assert.Equal(allowed, Assert.Single(captured).Filename);

        var blockedResult = await controller.DownloadItem(
            searchId,
            "key",
            CancellationToken.None,
            key: new SearchItemKey { Username = "bob", Filename = blocked });

        var forbidden = Assert.IsType<ObjectResult>(blockedResult);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        var details = Assert.IsType<ProblemDetails>(forbidden.Value);
        Assert.Equal("download_blocked", details.Type);
        Assert.Equal(blocked, details.Extensions["filename"]);
        downloadService.Verify(
            service => service.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("dave", "Music\\Bob\\01 - a.flac")]
    [InlineData("bob", "Music\\Alice\\02 song.flac")]
    [InlineData("bob", "music\\bob\\01 - a.flac")]
    [InlineData("Bob", "Music\\Bob\\01 - a.flac")]
    [InlineData("bob", "Music/Bob/01 - a.flac")]
    public async Task Actions_WithUnknownKey_ReturnFileNotFound(string username, string filename)
    {
        var searchId = Guid.NewGuid();
        var downloadService = new Mock<IDownloadService>();
        var meshTickets = new Mock<IMeshStreamTicketService>();
        var controller = CreateController(
            searchService: CreateKeyedSearchService(searchId, withContentIds: true),
            downloadService: downloadService,
            meshStreamTickets: meshTickets.Object);
        var key = new SearchItemKey { Username = username, Filename = filename };

        foreach (var result in new[]
        {
            await controller.DownloadItem(searchId, "0:0", CancellationToken.None, key: key),
            await controller.StreamItem(searchId, "0:0", CancellationToken.None, key),
        })
        {
            var notFound = Assert.IsType<NotFoundObjectResult>(result);
            Assert.Equal("file_not_found", Assert.IsType<ProblemDetails>(notFound.Value).Type);
        }

        downloadService.VerifyNoOtherCalls();
        meshTickets.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Actions_WithLockedFileKey_RefuseWithFileLocked()
    {
        var searchId = Guid.NewGuid();
        var downloadService = new Mock<IDownloadService>();
        var meshTickets = new Mock<IMeshStreamTicketService>();
        var controller = CreateController(
            searchService: CreateKeyedSearchService(searchId, withContentIds: true),
            downloadService: downloadService,
            meshStreamTickets: meshTickets.Object);
        var key = new SearchItemKey { Username = "bob", Filename = LockedFilename };

        foreach (var result in new[]
        {
            await controller.DownloadItem(searchId, "1:0", CancellationToken.None, key: key),
            await controller.StreamItem(searchId, "1:0", CancellationToken.None, key),
        })
        {
            var forbidden = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
            var details = Assert.IsType<ProblemDetails>(forbidden.Value);
            Assert.Equal("file_locked", details.Type);
            Assert.Equal("File locked", details.Title);
        }

        downloadService.VerifyNoOtherCalls();
        meshTickets.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null, "Music\\Bob\\01 - a.flac")]
    [InlineData("bob", null)]
    [InlineData("bob", " ")]
    public async Task Actions_WithIncompleteKey_ReturnBadRequest(string? username, string? filename)
    {
        var searchId = Guid.NewGuid();
        var controller = CreateController(searchService: CreateKeyedSearchService(searchId, withContentIds: true));
        var key = new SearchItemKey { Username = username, Filename = filename };

        foreach (var result in new[]
        {
            await controller.DownloadItem(searchId, "0:0", CancellationToken.None, key: key),
            await controller.StreamItem(searchId, "0:0", CancellationToken.None, key),
        })
        {
            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal("invalid_item_key", Assert.IsType<ProblemDetails>(badRequest.Value).Type);
        }
    }

    private static Mock<ISearchService> CreateKeyedSearchService(Guid searchId, bool withContentIds)
    {
        slskd.Search.File File(string filename, long size) => new()
        {
            Filename = filename,
            Size = size,
            ContentId = withContentIds ? "content:" + filename : null,
        };

        slskd.Search.Response Response(string username, slskd.Search.File[] files, params slskd.Search.File[] locked) => new()
        {
            Username = username,
            PrimarySource = "mesh",
            SourceProviders = new List<string> { "mesh" },
            Files = files,
            LockedFiles = locked,
        };

        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.FindAsync(It.IsAny<System.Linq.Expressions.Expression<Func<slskd.Search.Search, bool>>>(), true))
            .ReturnsAsync(new slskd.Search.Search
            {
                Id = searchId,
                Responses = new[]
                {
                    Response("alice", new[] { File("Music\\Alice\\01 intro.flac", 11), File("Music\\Alice\\02 song.flac", 12) }),
                    Response("bob", new[] { File("Music\\Bob\\01 - a.flac", 21), File(UnicodeFilename, 22) }, File(LockedFilename, 23)),
                    Response("carol", new[] { File("Music\\Carol\\01.flac", 31) }),
                },
            });
        return searchService;
    }

    private static SearchActionsController CreateController(
        Mock<ISearchService>? searchService = null,
        Mock<IMeshContentFetcher>? meshFetcher = null,
        Mock<IDownloadService>? downloadService = null,
        Mock<IMeshDirectory>? meshDirectory = null,
        string? incompleteDir = null,
        ILogger<SearchActionsController>? logger = null,
        slskd.Common.Security.SecurityOptions? security = null,
        Mock<IContentLocator>? contentLocator = null,
        IStreamTicketService? streamTickets = null,
        IMeshStreamTicketService? meshStreamTickets = null,
        string[]? downloadExclusions = null)
    {
        var options = new Mock<IOptionsMonitor<slskd.Options>>();
        options.SetupGet(x => x.CurrentValue).Returns(new slskd.Options
        {
            Directories = new slskd.Options.DirectoriesOptions
            {
                Downloads = incompleteDir ?? "/tmp",
                Incomplete = incompleteDir ?? "/tmp",
            },
            Security = security ?? new slskd.Common.Security.SecurityOptions(),
            Filters = new slskd.Options.FiltersOptions
            {
                Download = new slskd.Options.FiltersOptions.DownloadFilterOptions { Exclude = downloadExclusions ?? Array.Empty<string>() },
            },
        });

        return new SearchActionsController(
            (searchService ?? new Mock<ISearchService>()).Object,
            (downloadService ?? new Mock<IDownloadService>()).Object,
            (contentLocator ?? new Mock<IContentLocator>()).Object,
            (meshFetcher ?? new Mock<IMeshContentFetcher>()).Object,
            meshStreamTickets ?? Mock.Of<IMeshStreamTicketService>(),
            streamTickets ?? new StreamTicketService(),
            (meshDirectory ?? new Mock<IMeshDirectory>()).Object,
            options.Object,
            logger ?? NullLogger<SearchActionsController>.Instance);
    }

    private sealed class CancellationOnEofStream : Stream
    {
        private readonly MemoryStream _inner;
        private readonly CancellationTokenSource _cancellation;

        public CancellationOnEofStream(byte[] content, CancellationTokenSource cancellation)
        {
            _inner = new MemoryStream(content, writable: false);
            _cancellation = cancellation;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            CancelAtEndOfStream(read);
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ReadAsyncMemory(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsyncArray(buffer, offset, count, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private async ValueTask<int> ReadAsyncMemory(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken);
            CancelAtEndOfStream(read);
            return read;
        }

        private async Task<int> ReadAsyncArray(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken);
            CancelAtEndOfStream(read);
            return read;
        }

        private void CancelAtEndOfStream(int read)
        {
            if (read == 0)
            {
                _cancellation.Cancel();
            }
        }
    }
}
