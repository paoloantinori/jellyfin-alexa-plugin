using System.Collections.Generic;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The tier A music gate (JF-923.5, hard requirement 2, design section 4). Tier A casts
/// only music queues: every track is an <c>Audio</c> item, none is an <c>AudioBook</c>
/// leaf, and none resolves through the verdict-aware book walk (the same
/// <see cref="AudiobookItems"/> walk that keys the position tracker, so the cast gate and
/// the tracker keys cannot diverge). This is NEW classification code, deliberately not a
/// reuse of the JF-625 seek-mode playback-shape decision in <c>AlbumPlayService</c>.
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
/// reports it. Second residual: an Audio-typed chapter of a metadata-remapped book (the
/// JF-784 shape) that a BOOK launch put on a device queue is type-indistinguishable from
/// music (the JF-799 finding that book-ness is not inferable from item shape), but the
/// book builders launch through the VideoApp/concat paths or with an offset, both of
/// which the dispatcher's own preconditions (directive shape, offset 0) already gate out;
/// the flat chapter shapes that DO carry offset 0 are the AudioBook-typed leaves this
/// predicate rejects.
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
    /// AudioBook leaf and does not resolve through the verdict-aware book walk
    /// (the AudioBook-gated twin <c>AudiobookItems.TryResolveBookFolder</c> so the
    /// gate reads the SAME verdict the tracker keys on). A plain song resolves through the
    /// UNGATED seam (its MusicAlbum parent accepts the climb), so the gate uses the
    /// AudioBook-GATED form and adds the AudioBook-leaf check it needs for the
    /// single-file-book shape whose ParentId climb the gated form short-circuits on.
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

        return AudiobookItems.TryResolveBookFolder(item, libraryManager) is null;
    }
}
