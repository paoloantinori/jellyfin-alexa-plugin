using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using static Jellyfin.Plugin.AlexaSkill.Tests.Unit.TestHelpers;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-997: the genre vocabulary index, the third
/// DebouncedLibraryIndexService derivation. These tests pin the LOAD contract
/// (both genre item kinds, the shared SearchService.MaxGenreVocabulary bound,
/// name dedup, the per-candidate top-parent map), the READ contract (the
/// per-request library-scope filter, the warming refusal, the disabled
/// degrade), and the family's structural invariants (single published
/// snapshot field; failed-load self-recovery through the shared base).
/// </summary>
[Collection("Plugin")]
public class GenreVocabularyIndexServiceTests : PluginTestBase
{
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly ILogger<GenreVocabularyIndexService> _logger;

    public GenreVocabularyIndexServiceTests()
    {
        _libraryManagerMock = new Mock<ILibraryManager>();
        _logger = LoggerFactory.Create(b => { }).CreateLogger<GenreVocabularyIndexService>();
    }

    private GenreVocabularyIndexService CreateService(List<BaseItem>? genres = null)
        => IndexServiceTestSetup.Create(_libraryManagerMock, lm => new GenreVocabularyIndexService(lm, _logger), genres);

    /// <summary>
    /// Service over a controllable load function, with a fast retry interval so
    /// the recovery and give-up tests run in milliseconds (the sibling indexes'
    /// CreateServiceWithLoad shape).
    /// </summary>
    private GenreVocabularyIndexService CreateServiceWithLoad(Func<List<BaseItem>> load, TimeSpan? retryInterval = null)
        => IndexServiceTestSetup.CreateWithLoad(
            _libraryManagerMock,
            lm => new GenreVocabularyIndexService(lm, _logger),
            load,
            s => s.FailedLoadRetryInterval = retryInterval ?? TimeSpan.FromMilliseconds(50));

    [Fact]
    public async Task StartAsync_LoadsGenreVocabulary_AndSuggestsShortestNames()
    {
        var genres = new List<BaseItem>
        {
            new Genre { Name = "Blues", Id = Guid.NewGuid() },
            new MusicGenre { Name = "Jazz", Id = Guid.NewGuid() },
            new MusicGenre { Name = "Rock", Id = Guid.NewGuid() },
            new MusicGenre { Name = "Ambient Electronica Explorations", Id = Guid.NewGuid() }
        };

        var service = CreateService(genres);
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.IsReady);
        Assert.Equal("Jazz, Rock, Blues", service.SuggestGenreNames());
    }

    [Fact]
    public async Task StartAsync_EmptyLibrary_ReadyWithNullSuggestion()
    {
        var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.IsReady);
        Assert.Null(service.SuggestGenreNames());
    }

    // The kana tier's build contract, mirrored by the index load: Genre and
    // MusicGenre twins for one tag name collapse to ONE candidate.
    [Fact]
    public async Task StartAsync_DedupsGenreAndMusicGenreTwinsByName()
    {
        var genres = new List<BaseItem>
        {
            new Genre { Name = "Jazz", Id = Guid.NewGuid() },
            new MusicGenre { Name = "jazz", Id = Guid.NewGuid() },
            new MusicGenre { Name = "JAZZ", Id = Guid.NewGuid() },
            new MusicGenre { Name = "Rock", Id = Guid.NewGuid() },
            new MusicGenre { Name = "", Id = Guid.NewGuid() },
            new MusicGenre { Name = null!, Id = Guid.NewGuid() }
        };

        var service = CreateService(genres);
        await service.StartAsync(CancellationToken.None);

        Assert.Equal(2, service.CurrentSnapshot.Candidates.Count);
        Assert.Equal("Jazz, Rock", service.SuggestGenreNames());
    }

    // The GLOBAL read (the 2026-12-01 code-review decision): genre rows carry
    // no top parent in Jellyfin's layout (production-verified 359/359), so any
    // library-scope filter would empty the vocabulary for scoped users; the
    // read ignores scopes and the retry query enforces access.
    [Fact]
    public async Task SuggestGenreNames_IsGlobal_RegardlessOfParentShape()
    {
        var folderId1 = Guid.NewGuid();
        var folderId2 = Guid.NewGuid();
        var parentedGenre = new MusicGenre { Name = "Jazz", Id = Guid.NewGuid(), ParentId = folderId1 };
        var parentlessGenre = new MusicGenre { Name = "Rock", Id = Guid.NewGuid() };

        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { parentedGenre, parentlessGenre });
        _libraryManagerMock
            .Setup(l => l.GetItemById(folderId1))
            .Returns(new Folder { Id = folderId1 });
        _libraryManagerMock
            .Setup(l => l.GetItemById(folderId2))
            .Returns(new Folder { Id = folderId2 });

        var service = new GenreVocabularyIndexService(_libraryManagerMock.Object, _logger);
        await service.StartAsync(CancellationToken.None);

        // Parented and parentless candidates alike: the picker sees them all.
        Assert.Equal("Jazz, Rock", service.SuggestGenreNames());
    }

    // The Layer-2 choke point: a present-but-cold index THROWS (the one caller
    // is enrichment-only and catches; pinned at the handler in
    // GenreMissSuggestionTests).
    [Fact]
    public void SuggestGenreNames_WhileWarming_Throws()
    {
        var service = CreateService();
        Assert.False(service.IsReady);

        Assert.Throws<SkillWarmingUpException>(() => service.SuggestGenreNames());
    }

    // The give-up path: a self-disabled index degrades to null instead of
    // throwing (gates treat it as absent).
    [Fact]
    public async Task StartAsync_PersistentFailure_DisablesAndReadDegradesToNull()
    {
        var service = CreateServiceWithLoad(() => throw new InvalidOperationException("db down"), TimeSpan.FromMilliseconds(5));
        try
        {
            await service.StartAsync(CancellationToken.None);

            Assert.True(
                await WaitUntilAsync(() => service.IsDisabled),
                "index should disable itself after the failed-load give-up threshold");
            Assert.False(service.IsReady);
            Assert.Null(service.SuggestGenreNames()); // no throw, no suggestion
        }
        finally
        {
            service.Dispose();
        }
    }

    // The base's shared failed-load recovery, proven against THIS load body.
    [Fact]
    public async Task StartAsync_FailedInitialLoad_RetriesAndRecovers()
    {
        var genres = new List<BaseItem> { new MusicGenre { Name = "Jazz", Id = Guid.NewGuid() } };

        int callCount = 0;
        var service = CreateServiceWithLoad(() =>
        {
            callCount++;
            if (callCount == 1)
            {
                throw new InvalidOperationException("db still migrating");
            }

            return genres;
        });
        try
        {
            await service.StartAsync(CancellationToken.None);
            Assert.False(service.IsReady);

            Assert.True(
                await WaitUntilAsync(() => service.IsReady),
                "index should recover via background retry");
            Assert.Equal("Jazz", service.SuggestGenreNames());
        }
        finally
        {
            service.Dispose();
        }
    }

    // The load rides the SAME bound as the kana tier's vocabulary query
    // (single-sourced on SearchService.MaxGenreVocabulary) and asks for both
    // genre item kinds.
    [Fact]
    public async Task StartAsync_UsesTheSharedVocabularyBoundAndBothKinds()
    {
        InternalItemsQuery? seenQuery = null;
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>())
            .Callback<InternalItemsQuery>(q => seenQuery = q);

        var service = new GenreVocabularyIndexService(_libraryManagerMock.Object, _logger);
        await service.StartAsync(CancellationToken.None);

        Assert.NotNull(seenQuery);
        Assert.Equal(SearchService.MaxGenreVocabulary, seenQuery!.Limit);
        // MusicGenre ONLY: the audio-side kind (the video-side Genre rows speak tags the audio retry cannot play).
        Assert.Equal(new[] { BaseItemKind.MusicGenre }, seenQuery.IncludeItemTypes);
        Assert.Contains(BaseItemKind.MusicGenre, seenQuery.IncludeItemTypes);
    }

    // Audio is a qualifying refresh trigger (a scan introducing a new genre tag
    // persists audio items first; the genre item's own event cannot be leaned on).
    [Fact]
    public async Task Refresh_OnAudioAdded_ReloadsDebounced()
    {
        int loadCount = 0;
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(() => { loadCount++; return new List<BaseItem> { new MusicGenre { Name = "Jazz", Id = Guid.NewGuid() } }; });
        _libraryManagerMock
            .Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => null as BaseItem);

        var service = new GenreVocabularyIndexService(_libraryManagerMock.Object, _logger);
        service.RefreshDebounceInterval = TimeSpan.FromMilliseconds(20);
        try
        {
            await service.StartAsync(CancellationToken.None);
            Assert.Equal(1, loadCount);

            _libraryManagerMock.Raise(
                l => l.ItemAdded += null,
                _libraryManagerMock.Object,
                new ItemChangeEventArgs { Item = new Audio { Name = "New Track", Id = Guid.NewGuid() } });

            Assert.True(
                await WaitUntilAsync(() => loadCount >= 2),
                "an Audio add must trigger the debounced reload");
        }
        finally
        {
            service.Dispose();
        }
    }

    // JF-432 structural invariant, shared by every index service.
    [Fact]
    public void PublishedState_IsOneSnapshotField_StructuralInvariant()
    {
        IndexSnapshotAssertions.AssertSingleSnapshotField<GenreVocabularyIndexService, GenreVocabularyIndexSnapshot>();
    }

    // JF-448 (review F5): the snapshot copies the loader's build locals, so a
    // mutation of the mock's list after the publish cannot change the read.
    [Fact]
    public async Task PublishedSnapshot_IsFrozenAgainstLoaderLocals()
    {
        var genres = new List<BaseItem> { new MusicGenre { Name = "Jazz", Id = Guid.NewGuid() } };
        var service = CreateService(genres);
        await service.StartAsync(CancellationToken.None);
        Assert.Equal("Jazz", service.SuggestGenreNames());

        genres.Add(new MusicGenre { Name = "Rock", Id = Guid.NewGuid() });

        Assert.Equal("Jazz", service.SuggestGenreNames()); // frozen copy, not a view of the loader's list
    }
}
