using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// The tier A music gate (JF-923.5, design section 4): only music queues cast. Audio
/// items pass; every book-shaped or video item vetoes the WHOLE queue (never a silent
/// partial cast).
/// </summary>
public class CastMusicGateTests
{
    private static ILibraryManager LibraryReturning(BaseItem? parent)
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns(parent);
        return library.Object;
    }

    [Fact]
    public void PlainSong_Passes()
    {
        var song = new Audio { Name = "song", ParentId = Guid.NewGuid() };

        // A song's parent resolves to its MusicAlbum folder and it sits directly inside:
        // the VERDICT-AWARE climb would accept it, so the gate must use the AudioBook-gated
        // twin, which stays null for a plain song.
        var album = new MusicAlbum { Name = "album" };
        Assert.True(CastMusicGate.IsCastableMusicTrack(song, LibraryReturning(album)));
    }

    [Fact]
    public void AudioBookLeaf_Vetoes()
    {
        var book = new AudioBook { Name = "book", ParentId = Guid.NewGuid() };

        Assert.False(CastMusicGate.IsCastableMusicTrack(book, LibraryReturning(null)));
    }

    [Fact]
    public void VideoItem_Vetoes()
    {
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Name = "movie" };

        Assert.False(CastMusicGate.IsCastableMusicTrack(movie, LibraryReturning(null)));
    }

    [Fact]
    public void NonAudioContainer_Vetoes()
    {
        var folder = new Folder { Name = "f" };

        Assert.False(CastMusicGate.IsCastableMusicTrack(folder, LibraryReturning(null)));
    }

    [Fact]
    public void NullItem_Vetoes()
    {
        Assert.False(CastMusicGate.IsCastableMusicTrack(null, LibraryReturning(null)));
    }

    [Fact]
    public void OneBookShapedItem_VetoesTheWholeQueue()
    {
        var song1 = new Audio { Name = "s1" };
        var song2 = new Audio { Name = "s2" };
        var book = new AudioBook { Name = "book" };

        Assert.False(CastMusicGate.IsCastableMusic(new List<BaseItem> { song1, song2, book }, LibraryReturning(null)));
        Assert.True(CastMusicGate.IsCastableMusic(new List<BaseItem> { song1, song2 }, LibraryReturning(null)));
    }
}
