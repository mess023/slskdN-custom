// <copyright file="AutoReplaceFormatTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Transfers.AutoReplace;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using slskd.Search;
using slskd.Transfers;
using slskd.Transfers.AutoReplace;
using slskd.Transfers.Ranking;
using Soulseek;
using Xunit;
using SearchFile = slskd.Search.File;
using SearchModel = slskd.Search.Search;
using SlskdOptions = slskd.Options;

// When a WAV or AIFF cannot be had, a FLAC of the same recording is the next best lossless source. Its size says
// nothing (a FLAC is roughly half its WAV), so the old "same extension, size within the threshold" rule refused it.
public class AutoReplaceFormatTests
{
    private const long Wav = 50_000_000;

    [Theory]

    // same format: the size rule as it was (twice the threshold)
    [InlineData("a.wav", Wav, 300, "b.wav", 52_000_000, 300, 40, true)]
    [InlineData("a.wav", Wav, 300, "b.wav", 95_000_000, 300, 40, false)]
    [InlineData("a.mp3", 8_000_000, 300, "b.mp3", 8_100_000, null, 5, true)]

    // WAV and AIFF hold the same samples: sizes are comparable
    [InlineData("a.wav", Wav, 300, "b.aiff", 50_100_000, null, 5, true)]
    [InlineData("a.aif", Wav, 300, "b.wav", 80_000_000, null, 5, false)]

    // FLAC for WAV/AIFF: the playing time decides, whatever the size and the threshold
    [InlineData("a.wav", Wav, 300, "b.flac", 30_000_000, 300, 40, true)]
    [InlineData("a.aiff", Wav, 300, "b.flac", 27_000_000, 302, 5, true)]
    [InlineData("a.wav", Wav, 300, "b.flac", 30_000_000, 190, 40, false)] // radio edit of an extended mix
    [InlineData("a.flac", 30_000_000, 300, "b.wav", Wav, 299, 5, true)]

    // no playing time on one side: only a size that fits the other format
    [InlineData("a.wav", Wav, null, "b.flac", 30_000_000, 300, 5, true)]
    [InlineData("a.wav", Wav, 300, "b.flac", 30_000_000, null, 5, true)]
    [InlineData("a.wav", Wav, null, "b.flac", 49_000_000, null, 40, false)] // as large as the WAV: not a FLAC of it
    [InlineData("a.wav", Wav, null, "b.flac", 9_000_000, null, 40, false)] // far too small
    [InlineData("a.flac", 30_000_000, null, "b.wav", 31_000_000, null, 40, false)]

    // lossy never stands in for lossless, nor the other way round, nor one lossy format for another
    [InlineData("a.wav", Wav, 300, "b.mp3", 30_000_000, 300, 40, false)]
    [InlineData("a.mp3", 8_000_000, 300, "b.flac", 8_000_000, 300, 40, false)]
    [InlineData("a.mp3", 8_000_000, 300, "b.m4a", 8_000_000, 300, 40, false)]
    [InlineData("a.wav", Wav, 300, "b.m4a", 30_000_000, 300, 40, false)] // m4a may be lossy
    public void TryGetSizeDeviation_AcceptsAnotherLosslessFormatOnPlayingTimeNotOnSize(
        string wanted, long wantedSize, int? wantedLength, string candidate, long candidateSize, int? candidateLength, double threshold, bool expected)
    {
        var accepted = AutoReplaceService.TryGetSizeDeviation(wanted, wantedSize, wantedLength, candidate, candidateSize, candidateLength, threshold, out var deviation);

        Assert.Equal(expected, accepted);
        if (accepted)
        {
            // the caller keeps only candidates within the threshold: an accepted one must pass that
            Assert.InRange(deviation, 0, threshold * 2);
        }
    }

    [Fact]
    public async Task FindAlternativesAsync_OffersTheFlacWhenTheWavCannotBeHad_AndPrefersAnotherWavWhenThereIsOne()
    {
        var wanted = new FindAlternativeRequest
        {
            Username = "original",
            Filename = @"Music\Hidden Empire - Hot Girls Hot Boys.wav",
            Size = Wav,
            Length = 271,
            Threshold = 40,
        };

        // only a FLAC of the same recording: 58% of the WAV's size
        var flacOnly = await FindAsync(wanted, ("flac-peer", @"Shared\Hidden Empire - Hot Girls Hot Boys.flac", 29_000_000L, 272));
        var offered = Assert.Single(flacOnly);
        Assert.Equal("flac-peer", offered.Username);
        Assert.True(offered.SizeDiffPercent <= wanted.Threshold, "the replacement step keeps only candidates within the threshold");

        // a WAV elsewhere comes first, the FLAC stays available behind it
        var both = await FindAsync(
            wanted,
            ("flac-peer", @"Shared\Hidden Empire - Hot Girls Hot Boys.flac", 29_000_000L, 272),
            ("wav-peer", @"Stuff\Hidden Empire - Hot Girls Hot Boys.wav", 50_200_000L, 271));
        Assert.Equal(new[] { "wav-peer", "flac-peer" }, both.Select(candidate => candidate.Username));

        // a FLAC of another edit (same words in the name, other playing time) is not offered
        Assert.Empty(await FindAsync(wanted, ("flac-peer", @"Shared\Hidden Empire - Hot Girls Hot Boys.flac", 20_000_000L, 195)));
    }

    [Fact]
    public async Task FindAlternativesAsync_AnotherVersionOrAnotherTrackInTheRightFolder_IsNeverAReplacement()
    {
        var wanted = new FindAlternativeRequest
        {
            Username = "original",
            Filename = @"Music\Artist - Title.wav",
            Size = Wav,
            Length = 300,
            Threshold = 40,
        };

        var offered = await FindAsync(
            wanted,
            ("remix-peer", @"Shared\Artist - Title (Somebody Remix).wav", 50_100_000L, 300),
            ("edit-peer", @"Shared\Artist - Title (Radio Edit).wav", 49_900_000L, 300),
            ("folder-peer", @"Artist - Title\Other Song.wav", 50_200_000L, 300),
            ("good-peer", @"Stuff\Artist - Title.wav", 50_050_000L, 300));

        Assert.Equal(new[] { "good-peer" }, offered.Select(candidate => candidate.Username));
    }

    private static async Task<List<AlternativeCandidate>> FindAsync(FindAlternativeRequest wanted, params (string Username, string Filename, long Size, int Length)[] results)
    {
        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(service => service.StartAsync(It.IsAny<Guid>(), It.IsAny<SearchQuery>(), SearchScope.Network, It.IsAny<SearchOptions>(), It.IsAny<List<string>>(), "auto-replace", It.IsAny<Guid?>()))
            .ReturnsAsync((Guid id, SearchQuery _, SearchScope _, SearchOptions _, List<string> _, string _, Guid? _) => new SearchModel { Id = id, State = SearchStates.Requested });
        searchService
            .Setup(service => service.FindAsync(It.IsAny<Expression<Func<SearchModel, bool>>>(), It.IsAny<bool>()))
            .ReturnsAsync(new SearchModel
            {
                State = SearchStates.Completed,
                Responses = results
                    .Select(result => new Response
                    {
                        Username = result.Username,
                        HasFreeUploadSlot = true,
                        Files = new[] { new SearchFile { Filename = result.Filename, Size = result.Size, Length = result.Length } },
                    })
                    .ToList(),
            });

        // the ranking keeps the order of the search results, so the test shows what the format rule itself does
        var rankingService = new Mock<ISourceRankingService>();
        rankingService
            .Setup(service => service.RankSourcesAsync(It.IsAny<IEnumerable<SourceCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<SourceCandidate> candidates, CancellationToken _) => candidates.Select(candidate => new RankedSource
            {
                Username = candidate.Username,
                Filename = candidate.Filename,
                Size = candidate.Size,
                SizeDiffPercent = candidate.SizeDiffPercent,
                SmartScore = 100,
            }));

        using var service = new AutoReplaceService(
            Mock.Of<ITransferService>(),
            searchService.Object,
            Mock.Of<ISoulseekClient>(),
            Mock.Of<IOptionsMonitor<SlskdOptions>>(),
            rankingService.Object,
            searchCompletionTimeout: TimeSpan.FromMilliseconds(50),
            searchPollInterval: TimeSpan.FromMilliseconds(1),
            minimumSearchInterval: TimeSpan.Zero);

        return await service.FindAlternativesAsync(wanted);
    }
}
