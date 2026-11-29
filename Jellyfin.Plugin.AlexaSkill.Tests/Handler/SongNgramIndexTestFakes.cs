using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using Moq;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// Shared token-aware song-index fakes for the joined-phrase suites (the
/// third-copy hoist: JoinedPhraseTitleRetryTests, JoinedPhrasePhoneticCoverageTests
/// and PlaySongPostFilterCollapseGateTests each grew the same fake before this
/// class existed).
/// </summary>
internal static class SongNgramIndexTestFakes
{
    /// <summary>
    /// A phonetic-stage token-aware song index fake: the exact stage records its
    /// tokens and ALWAYS misses (nothing in the library covers both join tokens,
    /// KeywordMatcher.Score's 100% veto); the phonetic stage records its tokens
    /// and returns the staged hits ONLY when the tokens equal
    /// <paramref name="matchingTokens"/>, so a hit proves the production join
    /// tokenized to the expected words AND reached the phonetic stage (the exact
    /// stage's empty verdict is part of the proven shape).
    /// </summary>
    public static (Mock<ISongNgramIndex> Index, List<string[]> ExactReceived, List<string[]> PhoneticReceived) PhoneticStageSongIndex(
        string[] matchingTokens,
        params (Audio Song, double Score)[] phoneticHits)
    {
        var exactReceived = new List<string[]>();
        var phoneticReceived = new List<string[]>();
        var songIndex = new Mock<ISongNgramIndex>();
        songIndex.SetupGet(s => s.IsReady).Returns(true);
        songIndex.Setup(s => s.Search(It.IsAny<string[]>(), It.IsAny<string>(), It.IsAny<Guid[]>()))
            .Callback<string[], string, Guid[]>((tokens, _, _) => exactReceived.Add(tokens))
            .Returns(new List<(BaseItem Item, double Score)>());
        songIndex.Setup(s => s.SearchPhonetic(It.IsAny<string[]>(), It.IsAny<string>(), It.IsAny<Guid[]>()))
            .Callback<string[], string, Guid[]>((tokens, _, _) => phoneticReceived.Add(tokens))
            .Returns<string[], string, Guid[]>((tokens, _, _) =>
                tokens.SequenceEqual(matchingTokens)
                    ? phoneticHits.Select(h => ((BaseItem)h.Song, h.Score)).ToList()
                    : new List<(BaseItem Item, double Score)>());
        return (songIndex, exactReceived, phoneticReceived);
    }
}
