using System;
using System.Collections.Generic;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Moq;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// The standard index-service mock setup shared by the three derivation suites
/// (ArtistIndexServiceTests, SongNgramIndexServiceTests,
/// GenreVocabularyIndexServiceTests): GetItemList returns the staged list (or a
/// controllable load function), GetItemById returns null (no parent resolution).
/// Hoisted on the third copy the JF-997 round added; the service construction and
/// any per-service tuning (FailedLoadRetryInterval) stay with the caller via the
/// factory/configure delegates.
/// </summary>
internal static class IndexServiceTestSetup
{
    internal static T Create<T>(Mock<ILibraryManager> libraryManager, Func<ILibraryManager, T> factory, List<BaseItem>? items = null)
    {
        libraryManager
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(items ?? new List<BaseItem>());

        libraryManager
            .Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => null as BaseItem);

        return factory(libraryManager.Object);
    }

    internal static T CreateWithLoad<T>(Mock<ILibraryManager> libraryManager, Func<ILibraryManager, T> factory, Func<List<BaseItem>> load, Action<T>? configure = null)
    {
        libraryManager
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(() => load());

        libraryManager
            .Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => null as BaseItem);

        var service = factory(libraryManager.Object);
        configure?.Invoke(service);
        return service;
    }
}
