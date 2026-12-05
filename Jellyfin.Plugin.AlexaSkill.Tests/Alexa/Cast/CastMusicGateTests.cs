using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// The tier A music gate (JF-923.5, design section 4): only music queues cast. Audio
/// items pass; every book-shaped or video item vetoes the WHOLE queue (never a silent
/// partial cast). The verdict-aware arm is pinned against the same fixtures the
/// audiobook climb tests use (path-bearing folder shapes), including the JF-784
/// metadata-remapped chapter typed plain Audio, whose type alone passes both cheap
/// checks and only the book-walk verdict rejects.
/// </summary>
public class CastMusicGateTests
{
    private static ILibraryManager LibraryReturning(BaseItem? parent)
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns(parent);
        return library.Object;
    }

    /// <summary>The plain-song shape of a real music library: a path-bearing Audio leaf
    /// whose ParentId resolves to its path-bearing MusicAlbum, so the verdict-aware
    /// climb ACCEPTS and the gate passes on the album being a music container, not on
    /// the climb failing.</summary>
    private static (Audio Song, MusicAlbum Album, Mock<ILibraryManager> Library) SongUnderAlbum()
    {
        Guid albumId = Guid.NewGuid();
        const string albumPath = "/data/media/music/Kinds of Blue";
        var album = new MusicAlbum { Name = "Kinds of Blue", Id = albumId, Path = albumPath };
        var song = new Audio
        {
            Name = "So What",
            Id = Guid.NewGuid(),
            ParentId = albumId,
            Path = albumPath + "/01 So What.flac",
        };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(albumId)).Returns(album);
        return (song, album, library);
    }

    /// <summary>The JF-784 metadata-remap shape: a chapter leaf typed plain Audio (so
    /// both the type gate and the AudioBook gate pass) directly inside a path-bearing
    /// plain book Folder, the shape the verified climb accepts and the tracker keys on
    /// (ResolveTrackedBookKey answers the book folder's id).</summary>
    private static (Audio Chapter, Folder Book, Mock<ILibraryManager> Library) RemappedChapterUnderBook()
    {
        Guid bookId = Guid.NewGuid();
        const string bookPath = "/data/media/audiobook/Audiobooks/Think Again";
        var book = new Folder { Name = "Think Again", Id = bookId, Path = bookPath };
        var chapter = new Audio
        {
            Name = "Chapter 01",
            Id = Guid.NewGuid(),
            ParentId = bookId,
            Path = bookPath + "/Think Again-Part01.mp3",
        };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(bookId)).Returns(book);
        return (chapter, book, library);
    }

    [Fact]
    public void PlainSong_Passes()
    {
        (Audio song, MusicAlbum album, Mock<ILibraryManager> library) = SongUnderAlbum();

        // Evidence for why the gate reads the resolved folder's KIND, not the key
        // string: the plain song's own tracked-book key IS the album id (the
        // VerifiedFolder arm of ResolveTrackedBookKey), the same shape it answers for
        // a book chapter, so a key-text rule cannot discriminate songs from chapters.
        Assert.Equal(album.Id.ToString("N"), AudiobookItems.ResolveTrackedBookKey(song, library.Object));

        // The climb ACCEPTS the song's album (SitsDirectlyInside on real paths); the
        // gate passes because the resolved folder is a MusicAlbum, a denied kind in
        // the JF-797 book-kind list, never a book folder.
        Assert.True(CastMusicGate.IsCastableMusicTrack(song, library.Object));
    }

    [Fact]
    public void PlainSong_PathlessFixture_PassesOnTheClosedClimb()
    {
        var song = new Audio { Name = "song", ParentId = Guid.NewGuid() };

        // The path-less fixture cannot verify the climb (SitsDirectlyInside fails
        // closed), which is the tracker's cold-key shape: no book key, so castable.
        Assert.True(CastMusicGate.IsCastableMusicTrack(song, LibraryReturning(new MusicAlbum { Name = "album" })));
    }

    [Fact]
    public void AudioBookLeaf_Vetoes()
    {
        var book = new AudioBook { Name = "book", ParentId = Guid.NewGuid() };

        Assert.False(CastMusicGate.IsCastableMusicTrack(book, LibraryReturning(null)));
    }

    [Fact]
    public void RemappedAudioChapter_WhoseTrackedKeyIsTheBookFolder_Vetoes()
    {
        (Audio chapter, Folder book, Mock<ILibraryManager> library) = RemappedChapterUnderBook();

        // The fixture's evidence contract first: the chapter's tracked-book key IS the
        // book folder's id (the same key the resume paths key on), so this is exactly
        // the shape the verdict-aware rejection must catch.
        Assert.Equal(book.Id.ToString("N"), AudiobookItems.ResolveTrackedBookKey(chapter, library.Object));
        Assert.True(AudiobookItems.TryResolveVerifiedParentFolder(chapter, library.Object) is Folder resolved && resolved.Id == book.Id);

        // Type checks alone would pass (Audio, not AudioBook): only the book-walk
        // verdict rejects it (JF-784/JF-799, the dead-check fix).
        Assert.False(CastMusicGate.IsCastableMusicTrack(chapter, library.Object));
    }

    [Fact]
    public void SongUnderAPlainFolder_VetoesConservatively()
    {
        // An Audio leaf directly inside a plain (non-album) Folder is structurally
        // indistinguishable from a book chapter (JF-799: book-ness is not inferable
        // from item shape): the conservative direction rejects the cast, and the Echo
        // AudioPlayer path still serves the queue unchanged.
        Guid folderId = Guid.NewGuid();
        const string folderPath = "/data/media/loose/Various";
        var folder = new Folder { Name = "Various", Id = folderId, Path = folderPath };
        var song = new Audio { Name = "loose track", Id = Guid.NewGuid(), ParentId = folderId, Path = folderPath + "/track.mp3" };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(folderId)).Returns(folder);

        Assert.False(CastMusicGate.IsCastableMusicTrack(song, library.Object));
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

    [Fact]
    public void OneRemappedChapter_VetoesTheWholeQueue()
    {
        (Audio chapter, Folder book, Mock<ILibraryManager> _) = RemappedChapterUnderBook();
        (Audio song, MusicAlbum album, Mock<ILibraryManager> _) = SongUnderAlbum();

        // The launch batch is gated whole: one remapped chapter among plain songs
        // vetoes the entire cast, the same all-tracks rule the AudioBook leaf follows.
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(chapter.ParentId)).Returns(book);
        library.Setup(l => l.GetItemById(song.ParentId)).Returns(album);

        Assert.False(CastMusicGate.IsCastableMusic(new List<BaseItem> { song, chapter }, library.Object));
    }
}
