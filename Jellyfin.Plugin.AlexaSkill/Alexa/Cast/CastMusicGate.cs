using System.Collections.Generic;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The tier A music gate (JF-923.5, hard requirement 2, design section 4). Tier A casts
/// only music queues: every track is an <c>Audio</c> item, none is an <c>AudioBook</c>
/// leaf, and none resolves through the verdict-aware book walk to a BOOK folder (the
/// same <see cref="AudiobookItems"/> climb whose accepted folder
/// <c>AudiobookItems.ResolveTrackedBookKey</c> mints as the position tracker's key, so
/// the cast gate and the tracker keys cannot diverge). This is NEW classification code,
/// deliberately not a reuse of the JF-625 seek-mode playback-shape decision in
/// <c>AlbumPlayService</c>.
/// </summary>
/// <remarks>
/// STAGED GATING: the dispatcher gates the LAUNCH BATCH whole (one non-music item there
/// vetoes the entire cast), then gates every background tail PAGE page-wise (a non-music
/// row aborts the tail; what already plays is music by construction). This is the
/// documented cost of the launch-batch cap: a book-shaped row deep past the cap cannot
/// veto the whole cast up front without paying the full-queue resolution on the request
/// path, which the cap exists to bound.
/// Known residual (design section 4, R2-F7, accepted for an opt-in experimental tier):
/// Jellyfin has no podcast type (JF-373/JF-599); the MusicAlbum-of-Audio shape used by
/// community podcast plugins is indistinguishable from music by this predicate, so
/// MusicAlbum-shaped podcasts CAST and play from the speaker's queue. The Series/Episode
/// podcast shape does not reach a music queue and is unaffected. Revisited if a tester
/// reports it. Second residual: an Audio leaf that sits DIRECTLY inside a plain Folder
/// which is not a book (a non-album music folder) is structurally indistinguishable from
/// a book chapter (the JF-799 finding that book-ness is not inferable from item shape)
/// and rejects conservatively; the Echo AudioPlayer path still serves it unchanged, so
/// the cost of the conservative direction is one cast that does not happen, never a
/// wrong queue.
/// </remarks>
internal static class CastMusicGate
{
    /// <summary>
    /// Whether every item in the queue is music this tier may cast (the predicate is
    /// all-tracks: one book-shaped or video item vetoes the whole queue, never a silent
    /// partial cast).
    /// </summary>
    /// <param name="tracks">The queue items, in play order (non-empty).</param>
    /// <param name="libraryManager">The library manager the book walk resolves through.</param>
    /// <returns>True when the whole queue is castable music.</returns>
    internal static bool IsCastableMusic(IReadOnlyList<BaseItem> tracks, MediaBrowser.Controller.Library.ILibraryManager? libraryManager)
    {
        for (int i = 0; i < tracks.Count; i++)
        {
            if (!IsCastableMusicTrack(tracks[i], libraryManager))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether ONE item is a castable music track: an Audio item that is not an
    /// AudioBook leaf and whose verdict-aware book-ancestor climb
    /// (<see cref="AudiobookItems.TryResolveVerifiedParentFolder(BaseItem?, MediaBrowser.Controller.Library.ILibraryManager?)"/>, the type-agnostic
    /// seam, because a metadata-remapped chapter is typed plain Audio) resolves to a
    /// MUSIC container rather than a book folder. The resolver's STRING key cannot
    /// discriminate here: for a plain song the accepted climb resolves the MusicAlbum,
    /// so <c>ResolveTrackedBookKey</c> answers the ALBUM id exactly as it answers the
    /// BOOK folder id for a chapter (plain songs are never recorded by the book
    /// tracker; the album path keys separately, JF-694). The discriminator is the
    /// RESOLVED folder's kind, classified by the ONE JF-797 book-kind list
    /// (<see cref="AudiobookItems.IsBookDisambiguationPayload"/>): a MusicAlbum (or any
    /// other denied container kind) is music, a plain Folder is the book-folder shape
    /// and rejects. A climb that fails closed (null manager, empty ParentId, a dangling
    /// or path-less leaf) resolves no folder: those are the tracker's cold-key shapes,
    /// which the write gate never arms, so the track is not identifiable as a book
    /// chapter and casts.
    /// </summary>
    /// <param name="item">The queue item.</param>
    /// <param name="libraryManager">The library manager the book walk resolves through.</param>
    /// <returns>True when the item is castable music.</returns>
    internal static bool IsCastableMusicTrack(BaseItem? item, MediaBrowser.Controller.Library.ILibraryManager? libraryManager)
    {
        if (item is not Audio)
        {
            // Not-Audio covers every video item and all containers: they never cast.
            return false;
        }

        if (AudiobookItems.IsAudioBook(item))
        {
            return false;
        }

        // The verdict-aware rejection (design section 4): this is what catches the
        // metadata-remapped audiobook chapter typed Audio (the JF-784/JF-799 shape),
        // whose type alone passes both checks above while the climb accepts on its
        // plain book Folder.
        Folder? bookAncestor = AudiobookItems.TryResolveVerifiedParentFolder(item, libraryManager);
        return bookAncestor is null || !AudiobookItems.IsBookDisambiguationPayload(bookAncestor);
    }
}
