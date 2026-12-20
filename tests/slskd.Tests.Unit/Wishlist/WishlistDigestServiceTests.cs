// <copyright file="WishlistDigestServiceTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Wishlist;

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using slskd.Common.Security;
using slskd.Transfers;
using slskd.Transfers.Downloads;
using slskd.Wishlist;
using slskd.Wishlist.API;
using Soulseek;
using Directory = System.IO.Directory;
using File = System.IO.File;
using SlskdTransfer = slskd.Transfers.Transfer;

public sealed class WishlistDigestServiceTests : IDisposable
{
    private const string WebhookUrl = "http://homeassistant.local:8123/api/webhook/test-id";

    private static readonly DateTime T0 = new(2026, 12, 20, 7, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1 = T0.AddHours(1);
    private static readonly DateTime T2 = T0.AddHours(2);
    private static readonly DateTime T3 = T0.AddHours(3);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+1", TimeSpan.FromHours(1), "test+1", "test+1");

    private readonly SqliteConnection wishlistConnection = new("Data Source=:memory:");
    private readonly SqliteConnection transfersConnection = new("Data Source=:memory:");
    private readonly DbContextOptions<WishlistDbContext> wishlistOptions;
    private readonly DbContextOptions<TransfersDbContext> transfersOptions;
    private readonly RecordingHandler handler = new();
    private readonly Mock<IHttpClientFactory> httpClientFactory = new();
    private readonly string testRoot = Path.Combine(Path.GetTempPath(), "slskdn-digest-tests", Guid.NewGuid().ToString("N"));
    private readonly string statePath;

    public WishlistDigestServiceTests()
    {
        statePath = Path.Combine(testRoot, "wishlist-digest.json");
        wishlistConnection.Open();
        transfersConnection.Open();
        wishlistOptions = new DbContextOptionsBuilder<WishlistDbContext>().UseSqlite(wishlistConnection).Options;
        transfersOptions = new DbContextOptionsBuilder<TransfersDbContext>().UseSqlite(transfersConnection).Options;
        using var wishlist = new WishlistDbContext(wishlistOptions);
        wishlist.Database.EnsureCreated();
        using var transfers = new TransfersDbContext(transfersOptions);
        transfers.Database.EnsureCreated();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
    }

    public void Dispose()
    {
        wishlistConnection.Dispose();
        transfersConnection.Dispose();
        if (Directory.Exists(testRoot))
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Run_NoCompletionsSinceLastSent_SendsNothingAndKeepsTimestamp()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(-30));
        WriteState(T0, lastSentAt: T1);
        var before = File.ReadAllText(statePath);

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        Assert.Empty(handler.Bodies);
        Assert.Equal(before, File.ReadAllText(statePath));
    }

    [Fact]
    public async Task Run_CompletionSinceLastSent_SendsOneMessageAndMovesTimestampToRunTime()
    {
        var itemId = await AddItemAsync("Example Artist Example Track");
        await AddRequestAsync(itemId, T1.AddMinutes(10), original: @"Music\Example Artist - Example Track.flac", localFilename: "/music/Example Artist - Example Track (1).flac");
        WriteState(T0, lastSentAt: T1);

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        var body = Assert.Single(handler.Bodies);
        Assert.Equal("slskdN: 1 wishlist item completed", body.GetProperty("title").GetString());
        Assert.False(body.GetProperty("test").GetBoolean());
        var text = body.GetProperty("message_text").GetString()!;
        Assert.Contains("since the last update at 20-12-2026 09:00.", text);
        Assert.Contains("  File: Example Artist - Example Track (1).flac", text);
        Assert.DoesNotContain("<", text);
        var html = body.GetProperty("message_html").GetString()!;
        Assert.Contains("<b>Example Artist Example Track</b>", html);
        Assert.Contains("<br>", html);
        Assert.DoesNotContain("\n", html);
        Assert.Equal(T2, ReadState().GetProperty("lastSentAt").GetDateTime().ToUniversalTime());
        httpClientFactory.Verify(f => f.CreateClient(OutboundUriGuard.LocalNoRedirectHttpClientName), Times.Once);
    }

    [Fact]
    public async Task Run_WindowExcludesRequestAtSinceAndIncludesRequestAtRunTime()
    {
        var atSince = await AddItemAsync("At since");
        var atNow = await AddItemAsync("At now");
        var afterNow = await AddItemAsync("After now");
        await AddRequestAsync(atSince, T1);
        await AddRequestAsync(atNow, T2);
        await AddRequestAsync(afterNow, T2.AddSeconds(1));
        WriteState(T0, lastSentAt: T1);

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        var text = Assert.Single(handler.Bodies).GetProperty("message_text").GetString()!;
        Assert.Contains("At now", text);
        Assert.DoesNotContain("At since", text);
        Assert.DoesNotContain("After now", text);
    }

    [Fact]
    public async Task Run_NoTransferRow_FallsBackToRequestName()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(10), original: @"Music\Artist - Title.flac", localFilename: null);
        WriteState(T0, lastSentAt: T1);

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        Assert.Contains("  File: Artist - Title.flac", Assert.Single(handler.Bodies).GetProperty("message_text").GetString());
    }

    [Fact]
    public async Task Run_CorruptStateFile_ReinitializesAndSendsNothing()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(10));
        Directory.CreateDirectory(testRoot);
        File.WriteAllText(statePath, "{ not json");

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        Assert.Empty(handler.Bodies);
        Assert.Equal(T2, ReadState().GetProperty("watchingSince").GetDateTime().ToUniversalTime());
    }

    [Fact]
    public async Task Run_UnreadableStateFile_SkipsTheRunAndKeepsTheFile()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(10));
        WriteState(T0, lastSentAt: T1, completedItemIds: [Guid.NewGuid()]);
        var before = File.ReadAllText(statePath);

        using (new FileStream(statePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await CreateService().RunOnceAsync(T2, CancellationToken.None);
        }

        Assert.Empty(handler.Bodies);
        Assert.Equal(before, File.ReadAllText(statePath));
    }

    [Fact]
    public async Task InitializeIfEnabled_ExistingStateFile_IsLeftUntouched()
    {
        WriteState(T0, lastSentAt: T1);
        var before = File.ReadAllText(statePath);

        await CreateService().InitializeIfEnabledAsync(T2, CancellationToken.None);

        Assert.Equal(before, File.ReadAllText(statePath));
    }

    [Fact]
    public async Task InitializeIfEnabled_NoStateFile_CreatesItAndWatchesFromNow()
    {
        await CreateService().InitializeIfEnabledAsync(T2, CancellationToken.None);

        var state = ReadState();
        Assert.Equal(T2, state.GetProperty("watchingSince").GetDateTime().ToUniversalTime());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("lastSentAt").ValueKind);
    }

    [Fact]
    public async Task InitializeIfEnabled_Disabled_CreatesNoStateFile()
    {
        await CreateService(enabled: false).InitializeIfEnabledAsync(T2, CancellationToken.None);

        Assert.False(File.Exists(statePath));
    }

    [Fact]
    public async Task Start_NoStateFile_CreatesIt()
    {
        var service = CreateService();

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(statePath) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await service.StopAsync(CancellationToken.None);

        Assert.True(File.Exists(statePath));
        Assert.Equal(JsonValueKind.Null, ReadState().GetProperty("lastSentAt").ValueKind);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task Run_NewServiceWithSameStateFile_DoesNotResendEarlierCompletions()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(10));
        WriteState(T0, lastSentAt: T1);
        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        await CreateService().RunOnceAsync(T3, CancellationToken.None);

        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task Run_FailedCancelledOrNonWishlistRequests_AreNotListed()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(5), DownloadRequestState.Failed);
        await AddRequestAsync(itemId, T1.AddMinutes(6), DownloadRequestState.Cancelled);
        await AddRequestAsync(itemId, completedAt: null, DownloadRequestState.Active);
        await AddRequestAsync(itemId: null, T1.AddMinutes(7));
        WriteState(T0, lastSentAt: T1);

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task Run_HomeAssistantReturns500_KeepsTimestampAndRetriesNextRun()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(10));
        WriteState(T0, lastSentAt: T1);
        handler.StatusCode = HttpStatusCode.InternalServerError;

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        Assert.Single(handler.Bodies);
        Assert.Equal(T1, ReadState().GetProperty("lastSentAt").GetDateTime().ToUniversalTime());

        handler.StatusCode = HttpStatusCode.OK;
        await CreateService().RunOnceAsync(T3, CancellationToken.None);

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("Artist Title", handler.Bodies[1].GetProperty("message_text").GetString());
        Assert.Equal(T3, ReadState().GetProperty("lastSentAt").GetDateTime().ToUniversalTime());
    }

    [Fact]
    public async Task Run_Disabled_SendsNothing()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(10));
        WriteState(T0, lastSentAt: T1);
        var before = File.ReadAllText(statePath);

        await CreateService(enabled: false).RunOnceAsync(T2, CancellationToken.None);

        Assert.Empty(handler.Bodies);
        Assert.Equal(before, File.ReadAllText(statePath));
    }

    [Fact]
    public async Task Run_NoStateFile_InitializesAndSendsNothing()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T1.AddMinutes(10));

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        Assert.Empty(handler.Bodies);
        var state = ReadState();
        Assert.Equal(T2, state.GetProperty("watchingSince").GetDateTime().ToUniversalTime());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("lastSentAt").ValueKind);
        Assert.Contains(itemId, state.GetProperty("completedItemIds").EnumerateArray().Select(e => e.GetGuid()));
    }

    [Fact]
    public async Task Run_FirstDigest_UsesSwitchedOnWording()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T0.AddMinutes(5));
        WriteState(T0, lastSentAt: null);

        await CreateService().RunOnceAsync(T1, CancellationToken.None);

        var text = Assert.Single(handler.Bodies).GetProperty("message_text").GetString();
        Assert.StartsWith("Great news! The following wishlist items have completed successfully since notifications were switched on at 20-12-2026 08:00.", text);
    }

    [Fact]
    public async Task Counts_CompletedRemainingWithoutAndWithResults()
    {
        var completedInDatabase = await AddItemAsync("A completed");
        var completedAndPruned = await AddItemAsync("B pruned");
        await AddItemAsync("C never matched");
        await AddItemAsync("D matched", lastMatchCount: 3);
        await AddItemAsync("E downloaded before", totalDownloadCount: 1);
        await AddItemAsync("F disabled", enabled: false);
        var completedNow = await AddItemAsync("H completed now");
        var deleted = Guid.NewGuid();
        await AddRequestAsync(completedInDatabase, T0.AddMinutes(-30));
        await AddRequestAsync(completedNow, T1.AddMinutes(10));
        WriteState(T0, lastSentAt: T1, completedItemIds: [completedAndPruned, deleted]);

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        var text = Assert.Single(handler.Bodies).GetProperty("message_text").GetString();
        Assert.EndsWith(
            "Wishlist items completed: 3\nWishlist items remaining: 3\n  Without search results: 1\n  With results: 2",
            text);
        var stored = ReadState().GetProperty("completedItemIds").EnumerateArray().Select(e => e.GetGuid()).ToList();
        Assert.Contains(completedAndPruned, stored);
        Assert.Contains(completedNow, stored);
        Assert.Contains(completedInDatabase, stored);
    }

    [Fact]
    public void RenderHtml_BoldSearchTermSmallCountsAndEscapedNames()
    {
        var digest = new Digest(
            DigestKind.Regular,
            T1,
            [Entry("Tom & Jerry <Live>", files: ["Tom & Jerry.flac"])],
            new DigestCounts(1, 2, 1, 1));

        var html = WishlistDigestService.RenderHtml(digest, Zone);

        Assert.Contains("<br><br><b>Tom &amp; Jerry &lt;Live&gt;</b><br>&#160;&#160;Added: ", html);
        Assert.Contains("&#160;&#160;File: Tom &amp; Jerry.flac<br><br>", html);
        Assert.EndsWith("Wishlist items remaining: 2<br><small>&#160;&#160;Without search results: 1<br>&#160;&#160;With results: 1</small>", html);
        Assert.DoesNotContain("\n", html);
    }

    [Fact]
    public void RenderText_PlainTextWithoutMarkup()
    {
        var digest = new Digest(
            DigestKind.Regular,
            new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc),
            [
                Entry("Example Artist Example Track", added: new DateTime(2026, 11, 8, 3, 46, 0, DateTimeKind.Utc), tries: 12, files: ["Example Artist - Example Track.flac"]),
                Entry("Some Artist Some Record album", added: new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), tries: 3, folder: "Some Artist - Some Record (2019) [FLAC]", fileCount: 12),
            ],
            new DigestCounts(120, 300, 280, 20));

        var text = WishlistDigestService.RenderText(digest, Zone);

        Assert.Equal(
            "Great news! The following wishlist items have completed successfully since the last update at 20-12-2026 09:00.\n\n" +
            "Example Artist Example Track\n  Added: 08-11-2026 04:46 · Tries: 12\n  File: Example Artist - Example Track.flac\n\n" +
            "Some Artist Some Record album\n  Added: 01-12-2026 10:00 · Tries: 3\n  Folder: Some Artist - Some Record (2019) [FLAC] (12 files)\n\n" +
            "Wishlist items completed: 120\nWishlist items remaining: 300\n  Without search results: 280\n  With results: 20",
            text);
        Assert.Equal("slskdN: 2 wishlist items completed", WishlistDigestService.Title(digest));
    }

    [Fact]
    public async Task Render_AlbumItem_ShowsFolderAndFileCount()
    {
        var album = await AddItemAsync("Some Artist Some Record album");
        var discography = await AddItemAsync("Other Artist discography");
        foreach (var track in new[] { "01 - One.flac", "02 - Two.flac", "03 - Three.flac" })
        {
            await AddRequestAsync(album, T1.AddMinutes(10), original: $@"Music\Some Artist - Some Record (2019) [FLAC]\{track}");
        }

        await AddRequestAsync(discography, T1.AddMinutes(20), original: @"Music\Other Artist Discography\1999 - First\01 - Song.mp3");
        WriteState(T0, lastSentAt: T1);

        await CreateService().RunOnceAsync(T2, CancellationToken.None);

        var text = Assert.Single(handler.Bodies).GetProperty("message_text").GetString();
        Assert.Contains("Some Artist Some Record album\n  Added: ", text);
        Assert.Contains("  Folder: Some Artist - Some Record (2019) [FLAC] (3 files)", text);
        Assert.Contains("  Folder: Other Artist Discography (1 file)", text);
        Assert.DoesNotContain("File:", text);
        Assert.True(text.IndexOf("Other Artist discography", StringComparison.Ordinal) < text.IndexOf("Some Artist Some Record album", StringComparison.Ordinal), "newest first");
    }

    [Fact]
    public void Render_TwelveEntries_ShowsTenAndPlusTwoMore()
    {
        var entries = Enumerable.Range(1, 12).Select(i => Entry($"Item {i}", files: [$"file {i}.flac"])).ToList();
        var digest = new Digest(DigestKind.Regular, T1, entries, new DigestCounts(12, 0, 0, 0));

        var text = WishlistDigestService.RenderText(digest, Zone);

        Assert.Equal(10, text.Split("File: ").Length - 1);
        Assert.Contains("  File: file 10.flac\n\n+2 more\n\nWishlist items completed: 12", text);
        Assert.Equal("slskdN: 12 wishlist items completed", WishlistDigestService.Title(digest));
    }

    [Fact]
    public void Render_TemplateTagsInNames_CannotOpenAHomeAssistantTemplate()
    {
        var digest = new Digest(
            DigestKind.Regular,
            T1,
            [Entry("{{ states('sensor.x') }} {%raw%}", files: ["{# note #}.flac"]), Entry("Album {{x}} album", folder: "{% if %}", fileCount: 2)],
            new DigestCounts(2, 0, 0, 0));

        var html = WishlistDigestService.RenderHtml(digest, Zone);
        var text = WishlistDigestService.RenderText(digest, Zone);

        // Ordinal: a culture-aware comparison ignores the zero-width space, the Jinja lexer does not.
        Assert.DoesNotContain("{", html, StringComparison.Ordinal);
        Assert.Contains("<b>&#123;&#123; states(&#39;sensor.x&#39;) }} &#123;%raw%}</b>", html);
        Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
        Assert.DoesNotContain("{%", text, StringComparison.Ordinal);
        Assert.DoesNotContain("{#", text, StringComparison.Ordinal);
        Assert.Contains("{\u200B{ states('sensor.x') }}", text);
        Assert.DoesNotContain("{", WishlistDigestService.Title(digest));
    }

    [Fact]
    public void Render_LongMultiByteNames_StayWithinTheHtmlByteBudget()
    {
        var name = new string('音', 79);
        var entries = Enumerable.Range(1, 12).Select(i => Entry($"{name}{i}", files: [$"{name}{i}.flac"])).ToList();
        var digest = new Digest(DigestKind.Regular, T1, entries, new DigestCounts(12, 0, 0, 0));

        var shown = WishlistDigestService.CountShownEntries(digest, Zone);
        var html = WishlistDigestService.RenderHtml(digest, Zone);
        var text = WishlistDigestService.RenderText(digest, Zone);

        Assert.InRange(shown, 1, WishlistDigestService.MaxEntries - 1);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(html) <= WishlistDigestService.MaxHtmlBytes);
        Assert.Contains($"+{12 - shown} more", html);
        Assert.Contains($"+{12 - shown} more", text);
        Assert.Equal(shown, text.Split("File: ").Length - 1);
        Assert.Equal("slskdN: 12 wishlist items completed", WishlistDigestService.Title(digest));
    }

    [Fact]
    public void Render_LongNameWithEmoji_DoesNotSplitASurrogatePair()
    {
        var text = WishlistDigestService.ShortenText(new string('a', 78) + "😀😀😀");
        var file = WishlistDigestService.ShortenFileName(new string('a', 73) + "😀😀😀.flac");

        Assert.False(char.IsHighSurrogate(text[^2]));
        Assert.EndsWith("a…", text);
        Assert.EndsWith("a….flac", file);
        Assert.False(char.IsHighSurrogate(file[file.IndexOf('…') - 1]));
    }

    [Fact]
    public void Render_LongFileName_KeepsExtension()
    {
        var file = WishlistDigestService.ShortenFileName(new string('a', 100) + ".flac");
        var search = WishlistDigestService.ShortenText(new string('b', 100));

        Assert.Equal(80, file.Length);
        Assert.EndsWith("a….flac", file);
        Assert.Equal(80, search.Length);
        Assert.EndsWith("b…", search);
        Assert.Equal("short.flac", WishlistDigestService.ShortenFileName("short.flac"));
    }

    [Fact]
    public void Render_TimesUseGivenZone()
    {
        var digest = new Digest(
            DigestKind.Regular,
            new DateTime(2026, 12, 31, 23, 30, 0, DateTimeKind.Utc),
            [Entry("Artist Title", added: new DateTime(2026, 2, 3, 4, 5, 0, DateTimeKind.Unspecified), files: ["a.flac"])],
            new DigestCounts(1, 0, 0, 0));

        var text = WishlistDigestService.RenderText(digest, Zone);

        Assert.Contains("since the last update at 01-01-2027 00:30.", text);
        Assert.Contains("Added: 03-02-2026 05:05 · Tries: 1", text);
    }

    [Fact]
    public async Task SendTest_SendsTestPayloadAndDoesNotChangeStateFile()
    {
        var itemId = await AddItemAsync("Artist Title");
        await AddRequestAsync(itemId, T0.AddMinutes(-30));
        WriteState(T0, lastSentAt: T1);
        var before = File.ReadAllText(statePath);

        var result = await CreateService(enabled: false).SendTestAsync();

        Assert.Equal(new WishlistDigestSendResult(Configured: true, Sent: true, Items: 1), result);
        var body = Assert.Single(handler.Bodies);
        Assert.True(body.GetProperty("test").GetBoolean());
        Assert.Equal("slskdN: test notification", body.GetProperty("title").GetString());
        Assert.StartsWith("Test notification from slskdN. The most recently completed wishlist items:", body.GetProperty("message_text").GetString());
        Assert.Equal(before, File.ReadAllText(statePath));
    }

    [Fact]
    public async Task SendTest_HomeAssistantRefuses_ReturnsNotSent()
    {
        handler.StatusCode = HttpStatusCode.NotFound;

        var result = await CreateService().SendTestAsync();

        Assert.Equal(new WishlistDigestSendResult(Configured: true, Sent: false, Items: 0), result);
        Assert.StartsWith("Test notification from slskdN. No wishlist items have completed yet.", Assert.Single(handler.Bodies).GetProperty("message_text").GetString());
        Assert.False(File.Exists(statePath));
    }

    [Fact]
    public async Task SendTest_TwelveCompletedItems_ListsTheTenNewestNewestFirst()
    {
        for (var i = 1; i <= 12; i++)
        {
            var itemId = await AddItemAsync($"Item {i:00}");
            await AddRequestAsync(itemId, T0.AddMinutes(i));
        }

        var result = await CreateService().SendTestAsync();

        Assert.Equal(10, result.Items);
        var text = Assert.Single(handler.Bodies).GetProperty("message_text").GetString()!;
        Assert.DoesNotContain("Item 01", text);
        Assert.DoesNotContain("Item 02", text);
        Assert.DoesNotContain("more", text);
        Assert.True(text.IndexOf("Item 12", StringComparison.Ordinal) < text.IndexOf("Item 11", StringComparison.Ordinal));
        Assert.True(text.IndexOf("Item 04", StringComparison.Ordinal) < text.IndexOf("Item 03", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendTest_NetworkError_ReturnsNotSentInsteadOfThrowing()
    {
        handler.Exception = new HttpRequestException("connection refused", null, HttpStatusCode.ServiceUnavailable);

        var result = await CreateService().SendTestAsync();

        Assert.Equal(new WishlistDigestSendResult(Configured: true, Sent: false, Items: 0), result);
    }

    [Fact]
    public void SendDigestTest_IsAnAdministratorOnlyPost()
    {
        var method = typeof(WishlistController).GetMethod(nameof(WishlistController.SendDigestTest))!;

        Assert.Equal("digest/test", method.GetCustomAttribute<HttpPostAttribute>()!.Template);
        Assert.Equal(AuthRole.AdministratorOnly, method.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
    }

    [Fact]
    public async Task SendDigestTest_MapsTheResultTo200_400_And502()
    {
        var controller = new WishlistController(Mock.Of<IWishlistService>());

        Assert.IsType<OkObjectResult>(await controller.SendDigestTest(CreateService()));
        Assert.IsType<BadRequestObjectResult>(await controller.SendDigestTest(CreateService(url: null)));
        handler.StatusCode = HttpStatusCode.InternalServerError;
        Assert.Equal(502, Assert.IsType<ObjectResult>(await controller.SendDigestTest(CreateService())).StatusCode);
    }

    [Fact]
    public async Task SendTest_NoUrl_ReturnsNotConfigured()
    {
        var result = await CreateService(url: null).SendTestAsync();

        Assert.Equal(new WishlistDigestSendResult(Configured: false, Sent: false, Items: 0), result);
        Assert.Empty(handler.Bodies);
    }

    [Theory]
    [InlineData(true, null, false)]
    [InlineData(true, " ", false)]
    [InlineData(false, "ftp://homeassistant.local/api/webhook/x", false)]
    [InlineData(false, "homeassistant.local:8123/api/webhook/x", false)]
    [InlineData(true, WebhookUrl, true)]
    [InlineData(false, null, true)]
    public void HomeAssistantOptions_EnabledWithoutUrlOrNonHttpUrl_IsInvalid(bool enabled, string? url, bool valid)
    {
        var options = new slskd.Options.IntegrationOptions.HomeAssistantOptions { Enabled = enabled, WebhookUrl = url };

        var results = options.Validate(new ValidationContext(options));

        Assert.Equal(valid, !results.Any());
    }

    private static DigestEntry Entry(
        string searchText,
        DateTime? added = null,
        int tries = 1,
        IReadOnlyList<string>? files = null,
        string? folder = null,
        int fileCount = 1)
        => new(searchText, added ?? T0, tries, files ?? [], folder, fileCount, T1);

    private WishlistDigestService CreateService(bool enabled = true, string? url = WebhookUrl)
    {
        var options = new slskd.Options
        {
            Integration = new slskd.Options.IntegrationOptions
            {
                HomeAssistant = new slskd.Options.IntegrationOptions.HomeAssistantOptions { Enabled = enabled, WebhookUrl = url },
            },
        };

        return new WishlistDigestService(
            new Factory<WishlistDbContext>(() => new WishlistDbContext(wishlistOptions)),
            new Factory<TransfersDbContext>(() => new TransfersDbContext(transfersOptions)),
            httpClientFactory.Object,
            new TestOptionsMonitor<slskd.Options>(options),
            statePath,
            Zone);
    }

    private async Task<Guid> AddItemAsync(string searchText, bool enabled = true, int lastMatchCount = 0, int totalDownloadCount = 0)
    {
        var item = new WishlistItem
        {
            SearchText = searchText,
            Enabled = enabled,
            LastMatchCount = lastMatchCount,
            TotalDownloadCount = totalDownloadCount,
            TotalSearchCount = 1,
            CreatedAt = T0.AddDays(-30),
        };

        await using var context = new WishlistDbContext(wishlistOptions);
        context.WishlistItems.Add(item);
        await context.SaveChangesAsync();
        return item.Id;
    }

    private async Task AddRequestAsync(
        Guid? itemId,
        DateTime? completedAt,
        DownloadRequestState state = DownloadRequestState.Completed,
        string original = @"Music\Artist - Title.flac",
        string? localFilename = null)
    {
        var request = new DownloadRequest
        {
            Name = original[(original.LastIndexOf('\\') + 1)..],
            OriginalFilename = original,
            State = state,
            CompletedAt = completedAt,
            WishlistItemId = itemId,
        };

        await using var context = new TransfersDbContext(transfersOptions);
        context.DownloadRequests.Add(request);
        if (localFilename != null)
        {
            context.Transfers.Add(new SlskdTransfer
            {
                Id = Guid.NewGuid(),
                RequestId = request.Id,
                Username = "peer",
                Direction = TransferDirection.Download,
                Filename = original,
                Size = 1000,
                RequestedAt = completedAt ?? T0,
                EndedAt = completedAt,
                State = TransferStates.Completed | TransferStates.Succeeded,
                LocalFilename = localFilename,
            });
        }

        await context.SaveChangesAsync();
    }

    private void WriteState(DateTime watchingSince, DateTime? lastSentAt, IReadOnlyList<Guid>? completedItemIds = null)
    {
        Directory.CreateDirectory(testRoot);
        File.WriteAllText(statePath, JsonSerializer.Serialize(new { watchingSince, lastSentAt, completedItemIds = completedItemIds ?? [] }));
    }

    private JsonElement ReadState() => JsonDocument.Parse(File.ReadAllText(statePath)).RootElement;

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        public Exception? Exception { get; set; }

        public List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(WebhookUrl, request.RequestUri!.ToString());
            Bodies.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            return Exception == null ? new HttpResponseMessage(StatusCode) : throw Exception;
        }
    }

    private sealed class Factory<TContext>(Func<TContext> create) : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() => create();
    }
}
