// <copyright file="StreamsControllerTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Streaming.API;

using System;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Mvc;
using Moq;
using slskd;
using slskd.Authentication;
using slskd.Streaming;
using Xunit;
using TestOptionsMonitor = slskd.Tests.Unit.TestOptionsMonitor<slskd.Options>;

public class StreamsControllerTests
{
    private readonly Mock<IContentLocator> _locatorMock = new();
    private readonly Mock<IStreamSessionLimiter> _limiterMock = new();
    private readonly StreamTicketService _tickets = new();
    private IOptionsMonitor<slskd.Options> _options = new TestOptionsMonitor(new slskd.Options
    {
        Feature = new slskd.Options.FeatureOptions { Streaming = true },
        Soulseek = new slskd.Options.SoulseekOptions { Username = "alice" }
    });

    private StreamsController CreateController()
    {
        return new StreamsController(
            _locatorMock.Object,
            _limiterMock.Object,
            _tickets,
            _options);
    }

    private void SetContext(StreamsController c, string? range = null, string? authBearer = null, bool authenticated = false, string? ticket = null)
    {
        c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        c.HttpContext.Request.Method = "GET";
        if (ticket != null) c.HttpContext.Request.QueryString = QueryString.Create("ticket", ticket);
        if (range != null) c.HttpContext.Request.Headers.Range = range;
        if (authBearer != null) c.HttpContext.Request.Headers.Authorization = "Bearer " + authBearer;
        if (authenticated)
            c.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.Name, "alice"),
                    new Claim(ClaimTypes.Role, Role.ReadWrite.ToString()),
                },
                "Test"));
    }

    [Fact]
    public void Get_FeatureStreamingDisabled_ReturnsNotFound()
    {
        _options = new TestOptionsMonitor(new slskd.Options
        {
            Feature = new slskd.Options.FeatureOptions { Streaming = false },
            Soulseek = new slskd.Options.SoulseekOptions { Username = "alice" }
        });
        var c = CreateController();
        SetContext(c, authenticated: true);

        var r = c.Get("c1", CancellationToken.None);

        Assert.IsType<NotFoundResult>(r);
        _locatorMock.Verify(x => x.Resolve(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Get_WithBlankContentId_ReturnsBadRequest()
    {
        var controller = CreateController();
        SetContext(controller, authenticated: true);

        var r = controller.Get("   ", CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(r);
        Assert.Equal("ContentId is required.", bad.Value);
        _locatorMock.Verify(x => x.Resolve(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Get_MultiRange_ReturnsBadRequest()
    {
        var controller = CreateController();
        SetContext(controller, range: "bytes=0-499,500-999", authenticated: true);

        var r = controller.Get("c1", CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(r);
        Assert.Equal("Multiple byte ranges are not supported.", bad.Value);
        _locatorMock.Verify(x => x.Resolve(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Get_NoAuth_ReturnsUnauthorized()
    {
        var controller = CreateController();
        SetContext(controller);

        var r = controller.Get("c1", CancellationToken.None);

        Assert.IsType<UnauthorizedResult>(r);
    }

    [Fact]
    public void Get_ShareTokenWithoutNormalAuth_ReturnsUnauthorizedWithoutResolvingContent()
    {
        var controller = CreateController();
        SetContext(controller, authBearer: "share:tok");

        var r = controller.Get("c1", CancellationToken.None);

        Assert.IsType<UnauthorizedResult>(r);
        _locatorMock.Verify(x => x.Resolve(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Get_ResolveReturnsNull_ReturnsNotFound()
    {
        var controller = CreateController();
        SetContext(controller, authenticated: true);
        _locatorMock.Setup(x => x.Resolve("c1", It.IsAny<CancellationToken>())).Returns((ResolvedContent?)null);

        var r = controller.Get("c1", CancellationToken.None);

        Assert.IsType<NotFoundResult>(r);
    }

    [Fact]
    public void Get_LimiterRejects_Returns429()
    {
        var controller = CreateController();
        SetContext(controller, authenticated: true);
        _locatorMock.Setup(x => x.Resolve("c1", It.IsAny<CancellationToken>()))
            .Returns(new ResolvedContent("/tmp/x", 100, "audio/mpeg"));
        _limiterMock.Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<int>())).Returns(false);

        var r = controller.Get("c1", CancellationToken.None);

        var sc = Assert.IsType<ObjectResult>(r);
        Assert.Equal(429, sc.StatusCode);
        Assert.Equal("Too many concurrent streams.", sc.Value);
    }

    [Fact]
    public void Get_StreamSetupThrows_ReleasesLimiter()
    {
        var controller = CreateController();
        SetContext(controller, authenticated: true);
        _locatorMock.Setup(x => x.Resolve("c1", It.IsAny<CancellationToken>()))
            .Returns(new ResolvedContent("\0", 100, "audio/mpeg"));
        _limiterMock.Setup(x => x.TryAcquire("user:alice", 5)).Returns(true);

        Assert.Throws<ArgumentException>(() => controller.Get("c1", CancellationToken.None));

        _limiterMock.Verify(x => x.Release("user:alice"), Times.Once);
    }

    [Fact]
    public async Task Get_NormalAuth_Success_ReturnsFileWithRange()
    {
        var path = Path.Combine(Path.GetTempPath(), "StreamsCtrl_" + Guid.NewGuid().ToString("N")[..8] + ".bin");
        try
        {
            await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });
            var controller = CreateController();
            SetContext(controller, authenticated: true);
            _locatorMock.Setup(x => x.Resolve("c1", It.IsAny<CancellationToken>()))
                .Returns(new ResolvedContent(path, 3, "application/octet-stream"));
            _limiterMock.Setup(x => x.TryAcquire("user:alice", 5)).Returns(true);

            var r = controller.Get("c1", CancellationToken.None);

            var file = Assert.IsType<FileStreamResult>(r);
            Assert.Equal("application/octet-stream", file.ContentType);
            Assert.True(file.EnableRangeProcessing);
            var buf = new byte[4];
            var n = file.FileStream.Read(buf, 0, 4);
            Assert.Equal(3, n);
            Assert.Equal(1, buf[0]);
            Assert.Equal(2, buf[1]);
            Assert.Equal(3, buf[2]);
            file.FileStream.Dispose();
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task Get_ValidTicketWithoutAuthorization_StreamsWholeFileWithoutRangeSupport()
    {
        var path = Path.Combine(Path.GetTempPath(), "StreamsCtrl_" + Guid.NewGuid().ToString("N")[..8] + ".bin");
        try
        {
            await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });
            _locatorMock.Setup(x => x.Resolve("c1", It.IsAny<CancellationToken>()))
                .Returns(new ResolvedContent(path, 3, "audio/flac"));
            _limiterMock.Setup(x => x.TryAcquire("user:alice", 5)).Returns(true);
            var ticket = _tickets.Create("c1", "user:alice", TimeSpan.FromMinutes(2));

            // The ticket is not consumed: a browser may issue more than one GET for the same URL.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var controller = CreateController();
                SetContext(controller, range: "bytes=1-", ticket: ticket);

                var r = controller.Get("c1", CancellationToken.None);

                var file = Assert.IsType<FileStreamResult>(r);
                Assert.Equal("audio/flac", file.ContentType);
                Assert.False(file.EnableRangeProcessing);
                Assert.Equal("none", controller.Response.Headers.AcceptRanges.ToString());
                Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
                var buf = new byte[4];
                Assert.Equal(3, file.FileStream.Read(buf, 0, 4));
                file.FileStream.Dispose();
            }

            _limiterMock.Verify(x => x.Release("user:alice"), Times.Exactly(2));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("expired")]
    [InlineData("other-content")]
    public void Get_InvalidTicket_ReturnsUnauthorizedWithoutResolvingContent(string kind)
    {
        var ticket = kind switch
        {
            "expired" => _tickets.Create("c1", "user:alice", TimeSpan.FromSeconds(-1)),
            "other-content" => _tickets.Create("c2", "user:alice", TimeSpan.FromMinutes(2)),
            _ => "not-a-ticket",
        };
        var controller = CreateController();

        // Even a normally authenticated caller is refused when the ticket it sends is bad.
        SetContext(controller, authenticated: true, ticket: ticket);

        var r = controller.Get("c1", CancellationToken.None);

        Assert.IsType<UnauthorizedResult>(r);
        _locatorMock.Verify(x => x.Resolve(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
