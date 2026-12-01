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
    {
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(genres ?? new List<BaseItem>());

        // Default: GetItemById returns null (no parent resolution)
        _libraryManagerMock
            .Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => null as BaseItem);

        return new GenreVocabularyIndexService(_libraryManagerMock.Object, _logger);
    }

    /// <summary>
    /// Service over a controllable load function, with a fast retry interval so
    /// the recovery and give-up tests run in milliseconds (the sibling indexes'
    /// CreateServiceWithLoad shape).
    /// </summary>
    private GenreVocabularyIndexService CreateServiceWithLoad(Func<List<BaseItem>> load, TimeSpan? retryInterval = null)
    {
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(() => load());

        _libraryManagerMock
            .Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => null as BaseItem);

        var service = new GenreVocabularyIndexService(_libraryManagerMock.Object, _logger);
        service.FailedLoadRetryInterval = retryInterval ?? TimeSpan.FromMilliseconds(50);
        return service;
    }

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
        Assert.Equal("Jazz, Rock, Blues", service.SuggestGenreNames(null));
    }

    [Fact]
    public async Task StartAsync_EmptyLibrary_ReadyWithNullSuggestion()
    {
        var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.IsReady);
        Assert.Null(service.SuggestGenreNames(null));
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
        Assert.Equal("Jazz, Rock", service.SuggestGenreNames(null));
    }

    // The per-request scope filter (the data-shape decision): the load is
    // server-wide, and the read keeps only the genres whose resolved top parent
    // is in the caller's scope; a null scope passes everything.
    [Fact]
    public async Task SuggestGenreNames_WithTopParentIds_FiltersToScope()
    {
        var folderId1 = Guid.NewGuid();
        var folderId2 = Guid.NewGuid();
        var scopedGenre = new MusicGenre { Name = "Jazz", Id = Guid.NewGuid(), ParentId = folderId1 };
        var otherGenre = new MusicGenre { Name = "Rock", Id = Guid.NewGuid(), ParentId = folderId2 };

        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { scopedGenre, otherGenre });
        _libraryManagerMock
            .Setup(l => l.GetItemById(folderId1))
            .Returns(new Folder { Id = folderId1 });
        _libraryManagerMock
            .Setup(l => l.GetItemById(folderId2))
            .Returns(new Folder { Id = folderId2 });

        var service = new GenreVocabularyIndexService(_libraryManagerMock.Object, _logger);
        await service.StartAsync(CancellationToken.None);

        Assert.Equal("Jazz", service.SuggestGenreNames(new[] { folderId1 }));
        Assert.Equal("Rock", service.SuggestGenreNames(new[] { folderId2 }));
        Assert.Equal("Jazz, Rock", service.SuggestGenreNames(null));
        Assert.Equal("Jazz, Rock", service.SuggestGenreNames(Array.Empty<Guid>()));
    }

    // The Layer-2 choke point: a present-but-cold index THROWS (the one caller
    // is enrichment-only and catches; pinned at the handler in
    // GenreMissSuggestionTests).
    [Fact]
    public void SuggestGenreNames_WhileWarming_Throws()
    {
        var service = CreateService();
        Assert.False(service.IsReady);

        Assert.Throws<SkillWarmingUpException>(() => service.SuggestGenreNames(null));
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
            Assert.Null(service.SuggestGenreNames(null)); // no throw, no suggestion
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
            Assert.Equal("Jazz", service.SuggestGenreNames(null));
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
        Assert.Contains(BaseItemKind.Genre, seenQuery.IncludeItemTypes);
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
        Assert.Equal("Jazz", service.SuggestGenreNames(null));

        genres.Add(new MusicGenre { Name = "Rock", Id = Guid.NewGuid() });

        Assert.Equal("Jazz", service.SuggestGenreNames(null)); // frozen copy, not a view of the loader's list
    }
}
