using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;
using SortOrder = Jellyfin.Database.Implementations.Enums.SortOrder;

namespace Jellyfin.Plugin.AlexaSkill.Alexa;

/// <summary>
/// Helper for fetching continuation batches from the Jellyfin library.
/// </summary>
internal static class QueueContinuationFetcher
{
    /// <summary>
    /// Disc-then-track ordering (ParentIndexNumber = disc, IndexNumber = track) for album-track
    /// queries (JF-339 AC#3). DB-level sort is required because the progressive queue paginates
    /// (initial page + continuation batches) — a per-page in-memory sort cannot keep global
    /// order, so every album-track site uses this and the pages concatenate consistently.
    /// Known edge: a NULL disc number sorts ahead of disc 1 on SQLite/MySQL (ASC NULLS FIRST)
    /// — cosmetic, only affects inconsistently-tagged albums, not fixable at this layer.
    /// </summary>
    internal static readonly (ItemSortBy, SortOrder)[] AlbumTrackOrder =
    {
        (ItemSortBy.ParentIndexNumber, SortOrder.Ascending),
        (ItemSortBy.IndexNumber, SortOrder.Ascending)
    };

    /// <summary>
    /// SortName ordering for audiobook-chapter queries (JF-672), the twin of
    /// <see cref="AlbumTrackOrder"/>. Explicit, not implicit: the pre-JF-672 shape
    /// set no OrderBy and rode each server branch's empty-OrderBy default (verified
    /// at the v10.11.8, v12.0, v12.1, and v12.2 tags, the full support envelope:
    /// BaseItemRepository.ApplyOrder returns OrderBy(SortName) as an EARLY return,
    /// ahead of the tiebreaker block, so the pages concatenated on a per-branch
    /// coincidence). Naming the axis makes the head/confirm/tail/unpaged order a
    /// pinned contract; with SortName first every branch additionally appends
    /// ThenBy(Name) (the shared first-axis special case), a strict determinism gain
    /// over the old SortName-only default.
    /// PROBE-BACKED CHOICE (the live 12.2.0 box, evidence in the JF-672 task):
    /// SortName IS chapter order for the tagged class (Jellyfin derives it as
    /// '{disc:0000} - {track:0000} - name', padding makes lexicographic numeric),
    /// and the album-style (ParentIndexNumber, IndexNumber) composite was REFUTED:
    /// it fixes none of the mis-ordered books (their tags are NULL, so the order
    /// falls through to SortName anyway) and ASC NULLS FIRST front-loads untagged
    /// rows in mixed books (a stray untagged file would jump ahead of chapter 1).
    /// KNOWN LIMIT (documented status quo): rows sharing SortName AND Name (an
    /// untagged book whose chapters all carry the book-title tag) stay unordered
    /// among themselves; no query-layer key can order them (ItemSortBy has no
    /// Path/Id axis, and DateCreated matched file order in the probe only where the
    /// chapters were already distinct, tying 99-way on the book that needed it).
    /// JF-790 closed the limit on the QUEUE side (the query keeps this pinned
    /// order): when the initial page proves the DB order cannot be trusted (the
    /// untagged class or a full (SortName, Name) tie, see
    /// Util.ChapterFileNameOrder.PageDistrustsDbOrder), the resolver fetches the
    /// book once unpaged, sorts it with the ONE shared trailing-filename
    /// comparator (Util.ChapterFileNameOrder, the concat endpoint's), and pages
    /// the sorted list in memory; this order stays its tie-preserving BASE (the
    /// comparator's stable sort keeps it among numberless files).
    /// </summary>
    internal static readonly (ItemSortBy, SortOrder)[] AudiobookChapterOrder =
    {
        (ItemSortBy.SortName, SortOrder.Ascending)
    };

    /// <summary>
    /// Season-then-episode air order (ParentIndexNumber = season, IndexNumber =
    /// episode) for TV-episode queries, named per the per-domain named-order
    /// convention of the two twins above (an album disc/track order and an
    /// audiobook chapter order are deliberately separate constants, never one
    /// cross-domain composite). Consumed by TvNextUpService.GetEpisodeByAbsoluteNumberAsync
    /// (JF-843: the Nth episode of a series' whole run, the absolute-numbering
    /// fallback for PlayEpisode's per-season miss). The episode auto-advance
    /// (PlaybackNearlyFinishedEventHandler) queries the SAME order inline; its
    /// migration onto this constant is tracked as a follow-up (JF-845) because
    /// that file sat outside JF-843's surface. The coupling is user-visible: the
    /// absolute fallback ANNOUNCES the mapping it derives from this order, so a
    /// tiebreak added to one site only would make the spoken mapping diverge
    /// from next-episode succession within one session. The trailing SortName
    /// axis pins rows tying on (season, episode) (remux duplicates, multi-part
    /// files sharing a number): without it the DB emits them in engine order,
    /// so the same ask could launch and ANNOUNCE a different title on a replay.
    /// KNOWN LIMIT (code-review JF-843, same shape the album twin documents):
    /// ParentIndexNumberNotEquals-style season filters exclude NULL-season rows
    /// (SQL NULL &lt;&gt; 0 is not true), so unseasoned episodes occupy no
    /// absolute slot; ASC NULLS FIRST on SQLite rules out simply dropping the
    /// filter (a stray unseasoned row would front-load the run), so malformed
    /// unseasoned libraries mis-map absolute asks. Consumers excluding season 0
    /// carry this edge.
    /// </summary>
    internal static readonly (ItemSortBy, SortOrder)[] TvEpisodeAirOrder =
    {
        (ItemSortBy.ParentIndexNumber, SortOrder.Ascending),
        (ItemSortBy.IndexNumber, SortOrder.Ascending),
        (ItemSortBy.SortName, SortOrder.Ascending)
    };

    /// <summary>
    /// Renders a sentinel-capable total (a result total or a continuation total)
    /// for log lines: the end-unknown sentinel
    /// (<see cref="Util.SearchService.UnknownTotal"/>) renders "end-unknown" instead
    /// of a meaningless 2147483647. The ONE renderer: this dispatcher's lines, the
    /// album head's page logs, and the event handler's prefetch-window debug line
    /// share it (the JF-753 fold of the raw-TotalCount logs the JF-673 review
    /// tracked).
    /// </summary>
    /// <param name="totalCount">The total to render.</param>
    /// <returns>"end-unknown" or the total as invariant text.</returns>
    internal static string RenderTotal(int totalCount)
        => totalCount == Util.SearchService.UnknownTotal
            ? "end-unknown"
            : totalCount.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether a fetched FIRST page carries no items, in BOTH total regimes (the
    /// JF-673 audiobook / JF-753 album head check; which arms carry the sentinel is
    /// the roster on <see cref="QueueContinuation.TotalCount"/>). Known-total: a
    /// zero <c>TotalRecordCount</c> is the server's "no rows at all". End-unknown
    /// (the opted-in NRE fallback reported
    /// <see cref="Util.SearchService.UnknownTotal"/>): the total is the sentinel,
    /// never a count, so the empty PAGE is the only meaningful zero signal.
    /// NOT the tail's split-album retry: that arm derives the regime from the
    /// CONTINUATION's total (the tail's own result total never carries the sentinel
    /// under the default-off executor), see FetchAlbumTracks.
    /// </summary>
    /// <param name="page">The first-page result to check.</param>
    /// <returns>True when the page carries no items in either regime.</returns>
    internal static bool PageHasNoItems(QueryResult<BaseItem> page)
        => page.TotalRecordCount == 0
           || (page.TotalRecordCount == Util.SearchService.UnknownTotal && page.Items.Count == 0);

    /// <summary>
    /// Whether a first page leaves more items to fetch, in BOTH total regimes (the
    /// JF-673 audiobook / JF-753 album continuation-store gate). Known-total: more
    /// rows exist beyond the page (<c>TotalRecordCount &gt; Items.Count</c>).
    /// End-unknown: no total exists to compare against, so a FULL initial page
    /// means "maybe more" (the stored sentinel keeps the tail fetching; a short
    /// page there ends the source, the FetchArtistSongs shape) and a short initial
    /// page means the source is already complete.
    /// </summary>
    /// <param name="page">The first-page result to judge.</param>
    /// <returns>True when a continuation should be stored for the rest.</returns>
    internal static bool InitialPageHasMore(QueryResult<BaseItem> page)
        => page.TotalRecordCount == Util.SearchService.UnknownTotal
            ? page.Items.Count >= ProgressiveQueueConstants.GetInitialFetchSize()
            : page.TotalRecordCount > page.Items.Count;

    /// <summary>
    /// The known-total two-int form of
    /// <see cref="InitialPageHasMore(QueryResult{BaseItem})"/> for
    /// heads that hold the fetched page and its REAL total separately (the
    /// playlist head): the maybe-more bar stays the ONE named decision instead
    /// of a fifth hand-kept comparison in the minting file (the JF-753
    /// gate-marker's finding). The artist heads' always-end-unknown single-count
    /// form was folded into <see cref="MoreRawRowsRemain"/> by JF-985 (both
    /// heads now walk past all-blocked first pages, so their maybe-more bar is
    /// the offset-aware form; the former overload had no caller left).
    /// </summary>
    /// <param name="fetchedCount">The number of items the first page served.</param>
    /// <param name="totalCount">The real total the server reported.</param>
    /// <returns>True when the total exceeds the fetched page.</returns>
    internal static bool InitialPageHasMore(int fetchedCount, int totalCount)
        => totalCount > fetchedCount;

    /// <summary>
    /// JF-981: the OFFSET-aware maybe-more bar, the form the skip-to-next-playable
    /// advance loops need (the album/artist heads walking past an all-blocked
    /// first page, and the store-seed decision after that walk). Unlike the
    /// first-page forms above, the known-total arm compares against the rows
    /// ALREADY CONSUMED (the single-page forms' fetchedCount IS their consumed
    /// count, which is why they agree on the no-loop shape); the end-unknown arm
    /// keeps the full-last-page check, the only end signal that regime has.
    /// </summary>
    /// <param name="consumedCount">The raw rows consumed across every page so far.</param>
    /// <param name="lastPageCount">The raw rows the most recent page served.</param>
    /// <param name="totalRecordCount">The most recent page's total (either regime).</param>
    /// <returns>True when more raw rows may sit beyond everything consumed.</returns>
    internal static bool MoreRawRowsRemain(int consumedCount, int lastPageCount, int totalRecordCount)
        => totalRecordCount == Util.SearchService.UnknownTotal
            ? lastPageCount >= ProgressiveQueueConstants.GetInitialFetchSize()
            : totalRecordCount > consumedCount;

    /// <summary>
    /// JF-981: the ONE stop-or-continue decision of the continuation tails'
    /// all-blocked-batch loops (FetchAlbumTracks/FetchArtistSongs, joined by
    /// JF-985's FetchPlaylistItems fallback loop; the
    /// AdvanceOrMarkExhausted doctrine's second half: the advance idiom owns HOW
    /// the offset moves, this owns WHEN the fetch stops). Serve the playable
    /// batch; stop on an EMPTY RAW page (the pre-existing anomaly path: the
    /// dispatcher's zero-page WARN and the caller's removal, which also bounds
    /// the loop against a server answering nothing at a valid offset) or on
    /// exhaustion. The artist arm's empty-page disjunct is subsumed by the
    /// exhaustion check there (artist continuations are always end-unknown, so
    /// an empty page is a short page the mark-on-short already exhausted) and is
    /// kept for the twins' shape parity.
    /// </summary>
    /// <param name="playableBatchCount">The playable rows the batch carried.</param>
    /// <param name="rawBatchCount">The raw rows the batch served.</param>
    /// <param name="continuation">The continuation whose exhaustion state is read.</param>
    /// <returns>True when the fetch must return the current batch.</returns>
    private static bool BatchEndsTheFetch(int playableBatchCount, int rawBatchCount, QueueContinuation continuation)
        => playableBatchCount > 0
            || rawBatchCount == 0
            || continuation.StartIndex >= continuation.TotalCount;

    /// <summary>
    /// The ONE in-memory slice over a continuation's <see cref="QueueContinuation.CachedTracks"/>
    /// (the JF-790 hoist of the playlist arm's Skip/Take/advance block, now shared
    /// with the audiobook arm's filename-ordered shape): serve the batch from the
    /// cached list, then advance the offset through the ONE idiom
    /// (<see cref="AdvanceOrMarkExhausted"/>). Cached continuations always carry a
    /// real total (the caching site enumerated the whole source), so the idiom's
    /// advance branch runs and the entry guard ends the source at the total.
    /// </summary>
    /// <param name="continuation">The continuation whose offset the slice advances.</param>
    /// <param name="cached">The cached full list the continuation pages.</param>
    /// <returns>The batch, a slice of the cached list.</returns>
    private static List<BaseItem> SliceCachedTracks(
        QueueContinuation continuation,
        IReadOnlyList<BaseItem> cached)
    {
        var batch = cached
            .Skip(continuation.StartIndex)
            .Take(continuation.BatchSize)
            .ToList();

        AdvanceOrMarkExhausted(continuation, batch.Count);
        return batch;
    }

    /// <summary>
    /// The ONE advance-or-mark idiom after a fetched continuation page (the JF-753
    /// consolidation of the three variants the JF-673 review tracked: album plain
    /// advance, artist mark-on-short, audiobook mark-only-when-end-unknown).
    /// Known-total continuations advance the offset; the entry guard ends them at
    /// <c>StartIndex &gt;= TotalCount</c>. End-unknown continuations
    /// (<c>TotalCount == <see cref="Util.SearchService.UnknownTotal"/></c>) have no
    /// total to exhaust against, so a SHORT page is the end signal: marking
    /// <c>StartIndex = TotalCount</c> makes the NEXT FetchNextBatch terminal via the
    /// entry guard instead of querying past the end and WARNing. Artist continuations
    /// always carry the sentinel (GetItemList has no count; both mint sites store it),
    /// so their historical mark-on-short behavior IS this helper unchanged.
    /// Accepted boundary noise (JF-673 review, same for albums JF-753): a source
    /// whose item count is an exact multiple of the page sizes ends on a ZERO-item
    /// tail batch, so the dispatcher's zero-page WARN fires once for a normally
    /// completed source, and an end-unknown ALBUM additionally pays one empty
    /// JF-338 AlbumIds retry query before the mark (FetchAlbumTracks fires the
    /// retry on the empty terminal page); the audiobook tail, which has no retry,
    /// carries only the WARN.
    /// </summary>
    /// <param name="continuation">The continuation whose offset the fetch advances.</param>
    /// <param name="fetchedCount">The number of items the fetch served.</param>
    private static void AdvanceOrMarkExhausted(QueueContinuation continuation, int fetchedCount)
    {
        if (continuation.TotalCount == Util.SearchService.UnknownTotal && fetchedCount < continuation.BatchSize)
        {
            continuation.StartIndex = continuation.TotalCount;
        }
        else
        {
            continuation.StartIndex += fetchedCount;
        }
    }

    /// <summary>
    /// Fetch the next batch of items based on continuation data.
    /// Updates the continuation's StartIndex after fetching.
    /// </summary>
    /// <param name="continuation">The continuation state.</param>
    /// <param name="libraryManager">The library manager for queries.</param>
    /// <param name="userManager">The user manager for resolving Jellyfin users.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="pluginUser">The plugin user whose library scope the batch must respect, mirroring the initial fetches (null: unrestricted).</param>
    /// <returns>The fetched items, or empty list if no more items.</returns>
    public static IReadOnlyList<BaseItem> FetchNextBatch(
        QueueContinuation continuation,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILogger logger,
        Entities.User? pluginUser = null)
    {
        if (continuation.StartIndex >= continuation.TotalCount)
        {
            return Array.Empty<BaseItem>();
        }

        var jellyfinUser = userManager.GetUserById(continuation.UserId);

        // Captured before the fetchers advance StartIndex: the zero-page diagnostic
        // below must name the offset the query ran at (an end-unknown fetcher marks
        // StartIndex=TotalCount on a short page, erasing it before the log).
        int queryOffset = continuation.StartIndex;

        // One switch owns the dispatch, the source-id label, and (via a null label)
        // the zero-page anomaly gate: null marks the default arm (an unknown source
        // type), whose empty page is structural, not a library anomaly. Listed arms
        // carry labels, so their zero pages WARN; the Audiobook arm joined them in
        // JF-670 (its structural zero used to truncate books at the initial page,
        // which is exactly why a real empty page here must be loud). Known accepted
        // noise: the Playlist cached-slice arm can zero out on a stale snapshot
        // (playlist shrunk since first-play) and WARNs too; the one-dimensional
        // label cannot tell that apart from a real fetch failure, and either way
        // the caller's store Remove makes it terminal.
        (IReadOnlyList<BaseItem> Items, string? SourceId) fetched = continuation.SourceType switch
        {
            "Album" => (FetchAlbumTracks(continuation, libraryManager, jellyfinUser, pluginUser, logger), $"album {continuation.ParentId}"),
            "Artist" => (FetchArtistSongs(continuation, libraryManager, jellyfinUser, pluginUser, logger), $"artist {continuation.ArtistId}"),
            "Playlist" => (FetchPlaylistItems(continuation, libraryManager, jellyfinUser, logger), $"playlist {continuation.PlaylistId ?? continuation.ParentId}"),
            "Audiobook" => (FetchAudiobookChapters(continuation, libraryManager, jellyfinUser, pluginUser, logger), $"book {continuation.ParentId}"),
            _ => (Array.Empty<BaseItem>(), null)
        };

        // The continuation total may be the end-unknown sentinel (which arms carry
        // it is the roster on QueueContinuation.TotalCount); render it honestly
        // through the ONE renderer (see RenderTotal).
        string totalText = RenderTotal(continuation.TotalCount);

        if (fetched.Items.Count > 0)
        {
            logger.LogInformation(
                "Progressive queue: fetched {Count} items for {SourceType} (offset {StartIndex}/{Total})",
                fetched.Items.Count,
                continuation.SourceType,
                queryOffset,
                totalText);
        }
        else if (fetched.SourceId != null)
        {
            // Here StartIndex < TotalCount (the guard above owns the exhausted state)
            // yet the query returned nothing.
            logger.LogWarning(
                "Progressive queue: fetched 0 items for {SourceType} {SourceId} (offset {StartIndex}/{Total}); treating continuation as exhausted",
                continuation.SourceType,
                fetched.SourceId,
                queryOffset,
                totalText);
        }

        return fetched.Items;
    }

    private static List<BaseItem> FetchAlbumTracks(
        QueueContinuation continuation,
        ILibraryManager libraryManager,
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Entities.User? pluginUser,
        ILogger logger)
    {
        // JF-981 (the coupled-seam design): the batch filter. The advance stays on
        // the RAW row count (the store's StartIndex is a database offset, and the
        // blocked rows the filter removes keep their slots), while the batch served
        // to the queue is the playable copy. An ALL-BLOCKED batch is NOT
        // exhaustion: playable rows may remain beyond it, and the caller treats an
        // empty batch as terminal (it removes the store), so the fetch loops to the
        // next batch while the raw page was non-empty and the continuation is not
        // exhausted. An EMPTY RAW batch returns immediately (the pre-existing
        // anomaly path: the dispatcher's zero-page WARN and the caller's removal)
        // and bounds the loop against a server that answers nothing at a valid
        // offset. Two ACCEPTED costs (code-review JF-981): the loop runs one
        // bounded page query per all-blocked batch with no iteration cap, so a
        // long corrupted run delays one prefetch enqueue by that many queries
        // (a cap would silently truncate playable rows, the worse failure); and a
        // TERMINAL all-blocked batch exits through the dispatcher's zero-page WARN
        // ("treating continuation as exhausted", literally true there), joining
        // that line's existing accepted-noise list. Sibling of FetchArtistSongs'
        // twin below; the Playlist and Audiobook arms deliberately keep their
        // unfiltered shapes.
        while (true)
        {
            // Shared builder with the album head's first page (JF-757): one query shape
            // owns head and tail, both arms, see BuildAlbumTracksQuery's doc.
            var query = BuildScopedAlbumTracksQuery(
                jellyfinUser, pluginUser, libraryManager, logger,
                continuation.ParentId ?? Guid.Empty,
                continuation.StartIndex,
                continuation.BatchSize,
                byAlbumIds: false);

            // Same per-user library scope the initial album fetch runs under
            // (AlbumPlayService.BuildAlbumQuery); without it a continuation batch
            // widens the scope to every library the Jellyfin account sees.

            // Shared executor guard (the JF-670 head/tail contract the audiobook tail
            // already runs under, extended to the album tail by JF-753): the album head
            // survives NRE-class servers through SafeGetItemsResult, so the tail must
            // too or the first continuation batch would die on the same query shape the
            // head fell back on. Default-off opt-in: the tail never reads the fallback
            // total as a count (the regime rides on the continuation), and the
            // split-album retry's known-total arm keeps reading real totals.
            QueryResult<BaseItem> result = Util.SearchService.SafeGetItemsResult(libraryManager, query, logger);

            // Tolerant fallback: for split / multi-disc / malformed-folder albums the
            // folder-based ParentId query returns 0 (PlayAlbumIntentHandler's initial
            // fetch retries by AlbumIds for the same reason, JF-338). Mirror that here
            // or progressive continuation truncates the album to the initial page.
            // JF-753 end-unknown arm: in that regime the result total is the fallback's
            // page size (or the sentinel), never a library count, so the EMPTY PAGE is
            // the retry trigger; TotalRecordCount == 0 stays meaningful only in the
            // known-total regime.
            // RESIDUAL (code-review JF-753, accepted): on a PARTIALLY split album this
            // retry can switch row sets mid-stream (the head served ParentId rows; the
            // retry then serves AlbumIds rows at the same offset, a different
            // subsequence when the two link sets diverge). Already-played ids dedup out
            // (SessionQueue.AppendUnseen) and tag-linked tracks ordered below the
            // offset can be skipped. Continuing beats the alternative (truncating at
            // the exhausted parented rows), and the head carries the same JF-338
            // tolerance: it retries only on an empty FIRST page, so a partially split
            // album's tag-linked tail is invisible there too.
            if (continuation.ParentId.HasValue
                && (result.TotalRecordCount == 0
                    || (continuation.TotalCount == Util.SearchService.UnknownTotal && result.Items.Count == 0)))
            {
                var albumIdsQuery = BuildScopedAlbumTracksQuery(
                    jellyfinUser, pluginUser, libraryManager, logger,
                    continuation.ParentId.Value,
                    continuation.StartIndex,
                    continuation.BatchSize,
                    byAlbumIds: true);
                result = Util.SearchService.SafeGetItemsResult(libraryManager, albumIdsQuery, logger);
            }

            // JF-753: the ONE advance-or-mark idiom (see AdvanceOrMarkExhausted);
            // JF-981: the RAW count, per the index contract above.
            AdvanceOrMarkExhausted(continuation, result.Items.Count);

            List<BaseItem> playableBatch = Util.PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(
                result.Items, logger, logLabel: "AlbumContinuation");
            if (BatchEndsTheFetch(playableBatch.Count, result.Items.Count, continuation))
            {
                return playableBatch;
            }
        }
    }

    /// <summary>
    /// The ONE scoped album-tracks page builder (JF-763 gate-marker): builds via
    /// <see cref="BuildAlbumTracksQuery"/> then applies
    /// <c>Util.LibraryFilter.ApplyLibraryFilter</c> in the same call, so
    /// the JF-666 head/tail scope-parity pairing is structural at every paged
    /// site instead of a hand-repeated two-line convention a fifth site can
    /// forget. The executors stay at the callers (RetryAsync wrap vs direct).
    /// </summary>
    internal static InternalItemsQuery BuildScopedAlbumTracksQuery(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        AlexaSkill.Entities.User? pluginUser,
        ILibraryManager libraryManager,
        ILogger logger,
        Guid albumId,
        int startIndex,
        int limit,
        bool byAlbumIds)
    {
        InternalItemsQuery query = BuildAlbumTracksQuery(jellyfinUser, albumId, startIndex, limit, byAlbumIds);
        Util.LibraryFilter.ApplyLibraryFilter(query, pluginUser, libraryManager, logger);
        return query;
    }

    /// <summary>
    /// The ONE album-tracks query of the paged playback path (JF-757): the album
    /// head's first page (both the ParentId arm and the JF-338 AlbumIds retry in
    /// AlbumPlayService.BuildAlbumPlayResponseAsync) and the album tail's
    /// continuation batches (the same two arms in <see cref="FetchAlbumTracks"/>)
    /// MUST share one query shape so the pages concatenate in one deterministic
    /// order (the JF-670 head/tail contract; the audiobook twin is
    /// <see cref="BuildAudiobookChaptersQuery"/>). This builder replaced the four
    /// hand-kept initializers, which would drift exactly like the stale-mirror
    /// class that bit the interaction-model docs (anti-pattern 11).
    /// JF-763 closed the former accepted boundary: the album-concat endpoint
    /// (VideoAudioController) also routes its two isMusicAlbum arms through this
    /// shape via the unpaged form (<see cref="BuildAlbumTracksQueryUnpaged"/>),
    /// so field set, arms, and order are definitionally shared. JF-767 closed the
    /// row-set residual that JF-763 filed: the endpoint applies the library scope
    /// the JF-309 token now carries (minted from the launching user's
    /// AllowedLibraryIds at the URL builder), so the concat enumeration runs under
    /// the SAME per-user scope the paged path applies (JF-666 parity) and the
    /// seek-mode resume slice AlbumPlayService sums over its scoped rows lands on
    /// the timeline the endpoint encodes. Tokens minted before that change (or by
    /// an unrestricted user) carry no scope and keep enumerating unscoped, the
    /// pre-JF-767 behavior.
    /// Deliberately IncludeItemTypes=Audio (the JF-358 discipline), unlike the
    /// audiobook builder's MediaTypes: a ParentId/AlbumIds query IS constrained by
    /// IncludeItemTypes and this shape returns the tracks in production. The
    /// scoping term is the ONE arm difference: ParentId = folder children,
    /// AlbumIds = membership by album tag (the split/malformed-folder retry,
    /// JF-338). Paging is the caller's (the head passes 0 +
    /// GetInitialFetchSize, the tail StartIndex + BatchSize; the endpoint and the
    /// YesIntent confirm pass none). The UNSELECTED scoping field stays at its
    /// constructor default: an explicitly set ParentId on the membership arm (or
    /// AlbumIds on the folder arm) would AND a second constraint into the server
    /// query and break the retry's recovery.
    /// </summary>
    /// <param name="jellyfinUser">The query user (session scope).</param>
    /// <param name="albumId">The album ID, scoped by the chosen arm.</param>
    /// <param name="startIndex">Page offset (0 for the initial page).</param>
    /// <param name="limit">Page size.</param>
    /// <param name="byAlbumIds">True for the JF-338 membership arm (AlbumIds),
    /// false for the folder arm (ParentId).</param>
    /// <returns>The query (executor and per-user library filtering differ by site:
    /// head and tail both apply ApplyLibraryFilter then SafeGetItemsResult, the
    /// JF-763 head/tail scope parity; the unpaged endpoint form reads the scope
    /// off the stream token instead, having no session user).</returns>
    internal static InternalItemsQuery BuildAlbumTracksQuery(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Guid albumId,
        int startIndex,
        int limit,
        bool byAlbumIds)
        => BuildAlbumTracksQueryCore(jellyfinUser, albumId, startIndex, limit, byAlbumIds);

    /// <summary>
    /// The unpaged form of <see cref="BuildAlbumTracksQuery"/>: the album-concat
    /// endpoint (VideoAudioController, JF-763) passes <c>jellyfinUser: null</c>
    /// (that HTTP path is token-gated with no session user; its library scope now
    /// arrives on the token, JF-767), while the YesIntent MusicAlbum confirm
    /// (JF-767 Finding A) passes the session user. Enumerates the whole album in
    /// one GetItemList call (paging stays null: fetch-all; null is the SDK's
    /// no-paging value, NOT 0, which is Take(0) per JF-443). The row-set
    /// rationale and the field set live on the ONE core (see
    /// <see cref="BuildAlbumTracksQuery"/>'s doc).
    /// </summary>
    /// <param name="jellyfinUser">The query user (session scope), or null on the
    /// token-gated endpoint path.</param>
    /// <param name="albumId">The album ID, scoped by the chosen arm.</param>
    /// <param name="byAlbumIds">True for the JF-338 membership arm (AlbumIds),
    /// false for the folder arm (ParentId).</param>
    /// <returns>The unpaged query.</returns>
    internal static InternalItemsQuery BuildAlbumTracksQueryUnpaged(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Guid albumId,
        bool byAlbumIds)
        => BuildAlbumTracksQueryCore(jellyfinUser, albumId, startIndex: null, limit: null, byAlbumIds);

    /// <summary>
    /// The unpaged, session-user sibling of
    /// <see cref="BuildScopedAlbumTracksQuery"/> (JF-767 Finding A): builds via
    /// <see cref="BuildAlbumTracksQueryUnpaged"/> then applies
    /// <c>Util.LibraryFilter.ApplyLibraryFilter</c> in the same call, so the
    /// JF-666 scope pairing is structural at the YesIntent MusicAlbum confirm the
    /// same way it is at every paged site (a hand-repeated two-line convention a
    /// sixth site can forget). The executors stay at the callers.
    /// </summary>
    internal static InternalItemsQuery BuildScopedAlbumTracksQueryUnpaged(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        AlexaSkill.Entities.User? pluginUser,
        ILibraryManager libraryManager,
        ILogger logger,
        Guid albumId,
        bool byAlbumIds)
    {
        InternalItemsQuery query = BuildAlbumTracksQueryUnpaged(jellyfinUser, albumId, byAlbumIds);
        Util.LibraryFilter.ApplyLibraryFilter(query, pluginUser, libraryManager, logger);
        return query;
    }

    /// <summary>
    /// The ONE field-set owner both album-tracks entry points share (paged and
    /// unpaged); a field added here reaches every consumer of the shape.
    /// </summary>
    private static InternalItemsQuery BuildAlbumTracksQueryCore(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Guid albumId,
        int? startIndex,
        int? limit,
        bool byAlbumIds)
    {
        var query = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            DtoOptions = new DtoOptions(true),
            OrderBy = AlbumTrackOrder,
            // Nullable in the SDK: null = no paging (the unpaged form), 0 = Take(0)
            // (JF-443), so the int? params pass through untouched.
            StartIndex = startIndex,
            Limit = limit
        };

        if (byAlbumIds)
        {
            query.AlbumIds = new[] { albumId };
        }
        else
        {
            query.ParentId = albumId;
        }

        return query;
    }

    /// <summary>
    /// The ONE audiobook chapters-page query (JF-670): the head (PlayBookIntentHandler
    /// initial page) and the tail (continuation batches) MUST share one query shape so
    /// the pages concatenate in one deterministic order. This builder is the single
    /// definition; a hand-kept copy in the handler would drift exactly like the
    /// stale-mirror class that bit the interaction-model docs (anti-pattern 11).
    /// Deliberately MediaTypes, not the JF-358 IncludeItemTypes discipline: JF-358
    /// governs ArtistIds queries, which MediaTypes silently ignores; a ParentId query
    /// IS constrained by MediaTypes (this shape returns the chapters in production).
    /// JF-790: the tail's DB arm serves only continuations minted WITHOUT a cached
    /// list (the tagged class); the untagged/tie shape's continuation pages its
    /// cached sorted list in memory instead (see FetchAudiobookChapters).
    /// Order is <see cref="AudiobookChapterOrder"/> (JF-672): the probe-refuted
    /// successor of the old "the DB order for this shape IS the book's chapter
    /// order" claim (which held only for the tagged class); the constant's doc owns
    /// the choice, the known limit, and the refuted alternatives. Setting it in
    /// this ONE core is what keeps head, confirm, tail, and the unpaged endpoint
    /// form on one order.
    /// JF-784 leg 3 closed the kind-axis divergence this shape's consumers had:
    /// the concat endpoint's audiobook arm now routes through the unpaged form
    /// (<see cref="BuildAudiobookChaptersQueryUnpaged"/>) instead of its local
    /// IncludeItemTypes=AudioBook initializer, so the endpoint enumerates the
    /// SAME rows the head/confirm/tail queue (MediaTypes=Audio also matches
    /// Audio-typed chapters, the metadata-remap shape the AudioBook-kind filter
    /// 404ed).
    /// </summary>
    /// <param name="jellyfinUser">The query user (session scope).</param>
    /// <param name="bookId">The book folder ID (ParentId scope).</param>
    /// <param name="startIndex">Page offset (0 for the initial page).</param>
    /// <param name="limit">Page size.</param>
    /// <returns>The query (executor differs by site: the handler wraps in
    /// SafeGetItemsResult, the fetcher's guard mirrors it, see FetchAudiobookChapters).</returns>
    internal static InternalItemsQuery BuildAudiobookChaptersQuery(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Guid bookId,
        int startIndex,
        int limit)
        => BuildAudiobookChaptersQueryCore(jellyfinUser, bookId, startIndex, limit);

    /// <summary>
    /// The unpaged form of <see cref="BuildAudiobookChaptersQuery"/> (JF-784 leg 3):
    /// the concat endpoint (VideoAudioController) passes <c>jellyfinUser: null</c>
    /// (that HTTP path is token-gated with no session user; its library scope arrives
    /// on the token, JF-767), the same unpaged/user-less pattern
    /// <see cref="BuildAlbumTracksQueryUnpaged"/> set for the album arm (JF-763).
    /// Enumerates the whole book in one GetItemList call (paging stays null:
    /// fetch-all; null is the SDK's no-paging value, NOT 0, which is Take(0) per
    /// JF-443). The row-set rationale and the field set live on the ONE core.
    /// </summary>
    /// <param name="jellyfinUser">The query user (session scope), or null on the
    /// token-gated endpoint path.</param>
    /// <param name="bookId">The book folder ID (ParentId scope).</param>
    /// <returns>The unpaged query.</returns>
    internal static InternalItemsQuery BuildAudiobookChaptersQueryUnpaged(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Guid bookId)
        => BuildAudiobookChaptersQueryCore(jellyfinUser, bookId, startIndex: null, limit: null);

    /// <summary>
    /// The ONE field-set owner both chapters entry points share (paged and
    /// unpaged); a field added here reaches every consumer of the shape.
    /// </summary>
    private static InternalItemsQuery BuildAudiobookChaptersQueryCore(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Guid bookId,
        int? startIndex,
        int? limit)
        => new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            ParentId = bookId,
            MediaTypes = new[] { MediaType.Audio },
            DtoOptions = new DtoOptions(true),
            OrderBy = AudiobookChapterOrder,
            // Nullable in the SDK: null = no paging (the unpaged form), 0 = Take(0)
            // (JF-443), so the int? params pass through untouched.
            StartIndex = startIndex,
            Limit = limit
        };

    /// <summary>
    /// The scoped sibling of <see cref="BuildAudiobookChaptersQuery"/> (JF-767 Finding A):
    /// builds the chapters query then applies <c>Util.LibraryFilter.ApplyLibraryFilter</c>
    /// in the same call, the same structural pairing
    /// <see cref="BuildScopedAlbumTracksQuery"/> gives the album shape (one definition of
    /// the JF-666 pairing instead of a hand-repeated two-line convention per site). The
    /// executors stay at the callers.
    /// </summary>
    internal static InternalItemsQuery BuildScopedAudiobookChaptersQuery(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        AlexaSkill.Entities.User? pluginUser,
        ILibraryManager libraryManager,
        ILogger logger,
        Guid bookId,
        int startIndex,
        int limit)
    {
        InternalItemsQuery query = BuildAudiobookChaptersQuery(jellyfinUser, bookId, startIndex, limit);
        Util.LibraryFilter.ApplyLibraryFilter(query, pluginUser, libraryManager, logger);
        return query;
    }

    /// <summary>
    /// The unpaged, session-user sibling of
    /// <see cref="BuildScopedAudiobookChaptersQuery"/> (JF-672 code-review F1),
    /// mirroring <see cref="BuildScopedAlbumTracksQueryUnpaged"/>: builds the
    /// unpaged chapters form then applies <c>Util.LibraryFilter.ApplyLibraryFilter</c>
    /// in the same call, so the YesIntent NON-MusicAlbum confirm leg enumerates
    /// chapters through the ONE core's field set AND order instead of a
    /// hand-kept initializer (the pre-JF-672 local leg carried AlbumTrackOrder,
    /// the disc/track composite the chapters probe refuted: ASC NULLS FIRST
    /// front-loads untagged rows). DEFENSIVE-ONLY for that leg today (JF-672 gate-marker
    /// correction, re-confirmed by the JF-793 code-review routing fix): it
    /// has no live producer, because YesIntentHandler routes every book-shaped
    /// confirm (AudioBook leaves AND the book folders the PlayBook candidate
    /// normalization emits, via AudiobookItems.IsBookDisambiguationPayload) to
    /// PlayBook before PlayAlbum, and PlayAlbum's own disambiguation matches are
    /// MusicAlbum-only. The sibling's LIVE producer is the deep-resume fetch
    /// (AudiobookPlayResolver, JF-793) joined by the JF-790 filename-order fetch
    /// (the same resolver, when the initial page proves the DB order cannot be
    /// trusted): both enumerate the whole book through the ONE core, under the
    /// same session-user scope the paged sites apply.
    /// </summary>
    internal static InternalItemsQuery BuildScopedAudiobookChaptersQueryUnpaged(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        AlexaSkill.Entities.User? pluginUser,
        ILibraryManager libraryManager,
        ILogger logger,
        Guid bookId)
    {
        InternalItemsQuery query = BuildAudiobookChaptersQueryUnpaged(jellyfinUser, bookId);
        Util.LibraryFilter.ApplyLibraryFilter(query, pluginUser, libraryManager, logger);
        return query;
    }

    /// <summary>
    /// JF-797 item 2: the fresh-ask discriminator for the deep-resume re-slice,
    /// shared by the book twin (AudiobookPlayResolver.PlayBookAsync) and the album
    /// twin (AlbumPlayService.BuildAlbumPlayResponseAsync). The JF-793/JF-796 guard cannot tell a
    /// FRESH multi-page collection from one with progress beyond the page, so every
    /// first-ever ask used to pay the unpaged full-collection fetch (full-field
    /// DtoOptions rows plus the per-track GetUserData reads of the re-scan; on
    /// albums with hundreds of tracks that is a row-volume cost, not a query-count
    /// one, inside the Alexa window). This probe answers the gate instead with two
    /// BOUNDED queries over the SAME scoped page shape the caller's own fetches use
    /// (Limit 1, cheap DtoOptions, no images/userdata): <c>IsPlayed</c> (any row
    /// the user finished) then <c>IsResumable</c> (any row with in-progress user
    /// data), short-circuiting on the first hit. SERVER SEMANTICS, source-read at
    /// the pinned refs (v10.11.8 BaseItemRepository and v12.0
    /// BaseItemRepository.TranslateQuery): IsResumable filters the user's raw
    /// PlaybackPositionTicks &gt; 0 (no MinResumePosition threshold), exactly the
    /// in-progress predicate ResumeMath.FindResumeTrackIndex applies,
    /// so the probe can only OVER-fire (a played row with leftover ticks matches
    /// IsResumable too), never under-fire: a miss proves no row anywhere carries
    /// resume-relevant user data, which is the only condition under which the deep
    /// fetch's answer cannot differ from the page scan's. Over-firing is the safe
    /// direction: the deep fetch then runs and decides honestly.
    /// The probe checks the WHOLE collection (not a StartIndex beyond the page):
    /// a flagged query's server-side filter runs BEFORE paging, so a StartIndex-past
    /// the-page probe would ask for the Nth resumable row, not the resumable row at
    /// index N, and miss a single in-progress track. Progress within the page the
    /// scan already saw therefore re-triggers the deep fetch: the probes themselves
    /// stay bounded (one row each), but the hit releases the UNPAGED
    /// full-collection fetch and its per-track re-scan, which re-derives the SAME
    /// answer by construction when the only progress sits within the page (the
    /// masking fix makes that over-fire the price of never landing on a shallow
    /// prefix position; code-review F4, JF-797).
    /// The BOOK twin layers one more trigger beside this probe: the device queue's
    /// ItemPositions (the JF-581 UserData write-loss shape), see the caller.
    /// </summary>
    /// <param name="buildScopedPageQuery">Builds the caller's scoped page query for
    /// a (startIndex, limit) pair; the probe passes (0, 1) and the flags, so the
    /// scope, arm, and order stay the caller's ONE shape.</param>
    /// <param name="executeAsync">Executes a probe query (the caller's own retry
    /// wrapper and log label apply; the probe results are read for items only).</param>
    /// <returns>True when any row may carry resume-relevant user data (the deep
    /// fetch should run); false only when both probes come back empty.</returns>
    internal static async Task<bool> MayHaveResumeRelevantUserDataAsync(
        Func<int, int, InternalItemsQuery> buildScopedPageQuery,
        Func<InternalItemsQuery, Task<QueryResult<BaseItem>>> executeAsync)
    {
        // One probe body, two flags (the /simplify dedup): each probe is its OWN
        // fresh query (built through the caller's scoped builder), never one
        // flipped object, so logs and the lockstep pin's captured queries stay
        // per-flag honest. The cheap DTO shape is the same contract
        // AlbumPlayService.CheapDtoOptions owns on the Handler side; it is
        // restated here because this Alexa-namespace fetcher must not reference
        // the Handler namespace (AlbumPlayService's placement doc).
        async Task<bool> ProbeAsync(Action<InternalItemsQuery> setFlag)
        {
            InternalItemsQuery probe = buildScopedPageQuery(0, 1);
            setFlag(probe);
            probe.DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false, AddCurrentProgram = false };
            return (await executeAsync(probe).ConfigureAwait(false)).Items.Count > 0;
        }

        return await ProbeAsync(q => q.IsPlayed = true).ConfigureAwait(false)
               || await ProbeAsync(q => q.IsResumable = true).ConfigureAwait(false);
    }

    /// <summary>
    /// The result of ONE deep-resume re-page (JF-803): the re-sliced page (the
    /// page window starting at the deep index), the deep index into the full
    /// list, the rescan's second value, and the full list itself. The rebased
    /// continuation triple is DERIVED (computed properties), so the four stored
    /// facts are the only independent ones. INSTALL CONTRACT: every head
    /// applies the record the same way (Page becomes the page window, the
    /// page-relative start resets to 0, the continuation triple installs
    /// verbatim), each head adding only its own axes (the book head installs
    /// <see cref="DeepTicks"/> as its resume ticks; the album head sums its
    /// absolute concat prefix over <see cref="FullList"/> and, on the tracker
    /// leg, reads <see cref="DeepTicks"/> as the in-track partials; JF-981: the
    /// album head installs Page as its PLAYABLE view, the one semantic axis the
    /// book twin does not carry). The two
    /// apply locals (AudiobookPlayResolver.ApplyRePage,
    /// AlbumPlayService.ApplyAlbumRePage) are deliberate structural twins: a
    /// field added to this contract must reach both.
    /// </summary>
    internal sealed record DeepResumeRePage(
        IReadOnlyList<BaseItem> Page,
        int DeepIndex,
        long DeepTicks,
        IReadOnlyList<BaseItem> FullList)
    {
        /// <summary>How many rows the re-sliced page has consumed of the full
        /// list (page start + page count; the database offset is independent of
        /// the resume slice).</summary>
        internal int ContinuationStartIndex => DeepIndex + Page.Count;

        /// <summary>The fetch-all list's count: itself the honest total in both
        /// regimes (known-total pages and the end-unknown fallback alike).</summary>
        internal int ContinuationTotalCount => FullList.Count;

        /// <summary>Whether rows remain beyond the re-sliced page, judged by the
        /// ONE named maybe-more bar (the two-int form the playlist head
        /// uses).</summary>
        internal bool ContinuationHasMore =>
            InitialPageHasMore(ContinuationStartIndex, ContinuationTotalCount);
    }

    /// <summary>
    /// The ONE re-slice-and-rebase at an index into a fetch-all list (JF-803):
    /// the page becomes the window starting at <paramref name="deepIndex"/>, and
    /// the record derives the rebased continuation triple (its count is itself
    /// the honest total in both regimes, known-total pages and the end-unknown
    /// fallback alike, judged by the ONE named maybe-more bar, the two-int form
    /// the playlist head uses). The re-sliced page starts exactly at the
    /// position-holding row, so the page-relative resume answer is index 0 by
    /// construction in every return shape of the rescan (in-progress hit, cached
    /// position, after-last-played): no re-scan of the slice. Consumed by
    /// <see cref="TryDeepResumeRePageAsync"/> and by the JF-790 filename-order
    /// fork in PlayBookAsync, which re-pages an already-fetched full book.
    /// </summary>
    /// <param name="fullList">The fetch-all list (page order, the shared core's order).</param>
    /// <param name="deepIndex">The index to re-page at; MUST name a row of the list (0 &lt;= index &lt; count); the re-slice at a row the rescan never found would install an EMPTY page whose first-row consumers throw.</param>
    /// <param name="deepTicks">The rescan's second value (ticks/partials), carried through to the result.</param>
    /// <returns>The re-page result.</returns>
    internal static DeepResumeRePage RePageAt(IReadOnlyList<BaseItem> fullList, int deepIndex, long deepTicks)
    {
        // Structural guard (code-review JF-803 F1): the three call sites today
        // accept only found rows (the delegate predicates), but the shared
        // factory owns the invariant now: a walk-off index (the tracker walk
        // answers items.Count on fall-off) must fail loudly here, not as an
        // empty page that albumItems[startIndex] later turns into an
        // IndexOutOfRangeException.
        ArgumentOutOfRangeException.ThrowIfNegative(deepIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(deepIndex, fullList.Count);

        List<BaseItem> page = fullList
            .Skip(deepIndex)
            .Take(ProgressiveQueueConstants.GetInitialFetchSize())
            .ToList();
        return new DeepResumeRePage(page, deepIndex, deepTicks, fullList);
    }

    /// <summary>
    /// The ONE deep-resume re-page algorithm (JF-803, the third-copy lift): a
    /// page-1 resume miss on a collection with more pages beyond it resolves
    /// through ONE unpaged scoped fetch of the whole collection, a rescan of
    /// the full list, a Skip/Take re-slice of the page at the found row, and a
    /// continuation rebase onto the full list, so the launch, the queue, and
    /// the continuation all start at the position-holding row. THREE callers:
    /// the JF-793 book block (AudiobookPlayResolver.PlayBookAsync), the JF-796
    /// album head (AlbumPlayService.BuildAlbumPlayResponseAsync), and the
    /// JF-804 tracker-keyed twin (the same album head's JF-625 arm). Every
    /// divergence rides a delegate: the fetch closure carries the site's
    /// query arm, executor, and sentinel semantics (the album's
    /// ParentId/AlbumIds working arm + unknownTotalOnFallback; the book's
    /// plain unpaged fetch), the rescan closure carries the site's resume
    /// decision (the book's FindResumeTrackIndex overload with the queue tier
    /// and resumePosition true; the album's resumePosition:false overload; the
    /// tracker walk onto the track) AND its accept predicate, returning null
    /// when no re-page applies. The accept predicate is <c>deepIndex &gt; 0</c>
    /// at BOTH probe-side sites, genuinely the same predicate (the reviewer
    /// claim JF-803 verified at ResumeMath.FindResumeTrackIndex): with
    /// resumePosition false every return path answers ticks 0, so the index
    /// alone decides; the tracker walk instead accepts <c>deepIndex &lt;
    /// count</c> (index 0 is a real mapping, not a miss). Caller-side guards
    /// stay caller-side (the album's tracker veto, the book's JF-790 mooting,
    /// the JF-797 probe and queue-valve gates) and a null result means "keep
    /// the page answer". JF-797 item 3 (the pre-fetch discriminator unified
    /// inside this helper for the probe-side callers) is the filed follow-up
    /// this shape must not preclude: it lands as gate work ahead of
    /// <paramref name="fetchFullAsync"/>, behind the callers' existing probe
    /// delegates.
    /// </summary>
    /// <param name="fetchFullAsync">Fetches the whole collection once, unpaged, through the site's own scoped query and executor.</param>
    /// <param name="rescanFull">Rescans the full list with the site's resume decision; null means no re-page (the caller keeps its page answer).</param>
    /// <returns>The re-page result, or null when the rescan found nothing to re-page at.</returns>
    internal static async Task<DeepResumeRePage?> TryDeepResumeRePageAsync(
        Func<Task<QueryResult<BaseItem>>> fetchFullAsync,
        Func<IReadOnlyList<BaseItem>, (int DeepIndex, long DeepTicks)?> rescanFull)
    {
        QueryResult<BaseItem> full = await fetchFullAsync().ConfigureAwait(false);
        if (rescanFull(full.Items) is not { } hit)
        {
            return null;
        }

        return RePageAt(full.Items, hit.DeepIndex, hit.DeepTicks);
    }

    private static IReadOnlyList<BaseItem> FetchAudiobookChapters(
        QueueContinuation continuation,
        ILibraryManager libraryManager,
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Entities.User? pluginUser,
        ILogger logger)
    {
        // JF-790 cached path (the untagged/tie shape): the minting play detected
        // that the DB order cannot be trusted for this book, fetched it once and
        // sorted it with the ONE shared trailing-filename comparator, so the tail
        // pages the SORTED list in memory (the playlist arm's cached shape); the
        // DB query below would serve the wrong order again.
        if (continuation.CachedTracks is { Count: > 0 } cachedChapters)
        {
            return SliceCachedTracks(continuation, cachedChapters);
        }

        // Shared builder with PlayBookIntentHandler's initial page (JF-670): one query
        // shape owns head and tail, see the builder's doc. The scoped sibling carries
        // the JF-666 pairing structurally (JF-767): the book folder itself was resolved
        // under the same filter at PlayBook time, so its chapters cannot be scoped out;
        // the parity matters for restricted-library accounts, not for this folder's row
        // membership.
        InternalItemsQuery query = BuildScopedAudiobookChaptersQuery(
            jellyfinUser,
            pluginUser,
            libraryManager,
            logger,
            continuation.ParentId ?? Guid.Empty,
            continuation.StartIndex,
            continuation.BatchSize);

        // Shared executor guard (JF-670 review): the initial page runs this same
        // query through SearchService.SafeGetItemsResult; head and tail share the
        // ONE static core so the NRE-to-GetItemList fallback cannot drift between
        // them (catch class, log wording, fallback shape). Head surviving while
        // the tail dies would be the same mid-book truncation this arm exists to
        // fix.
        QueryResult<BaseItem> result = Util.SearchService.SafeGetItemsResult(libraryManager, query, logger);

        // JF-673: the ONE advance-or-mark idiom (see AdvanceOrMarkExhausted).
        AdvanceOrMarkExhausted(continuation, result.Items.Count);

        return result.Items;
    }

    private static List<BaseItem> FetchArtistSongs(
        QueueContinuation continuation,
        ILibraryManager libraryManager,
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        Entities.User? pluginUser,
        ILogger logger)
    {
        // JF-981 (the coupled-seam design): the artist twin of FetchAlbumTracks'
        // batch filter (the full index-contract rationale lives there): advance on
        // the RAW row count, serve the playable copy, and loop past an ALL-BLOCKED
        // batch (never past an empty raw one) while the continuation is not
        // exhausted. This arm is always end-unknown, so a short raw page marks the
        // continuation exhausted inside AdvanceOrMarkExhausted and ends the loop.
        while (true)
        {
            var query = new InternalItemsQuery
            {
                User = jellyfinUser,
                Recursive = true,
                // JF-358/JF-666: filter via IncludeItemTypes=Audio, NOT MediaTypes=Audio.
                // MediaTypes does not constrain an ArtistIds query; on the direct
                // ILibraryManager path it returned ZERO items (live 2026-09-29: offset 5
                // of a 13-track artist), silently marking the continuation exhausted.
                IncludeItemTypes = new[] { BaseItemKind.Audio },
                DtoOptions = new DtoOptions(true),
                ArtistIds = continuation.ArtistId.HasValue ? new[] { continuation.ArtistId.Value } : Array.Empty<Guid>(),
                StartIndex = continuation.StartIndex,
                Limit = continuation.BatchSize
            };

            // Same per-user library scope the initial artist fetch runs under
            // (SearchService.GetArtistSongsAsync).
            Util.LibraryFilter.ApplyLibraryFilter(query, pluginUser, libraryManager, logger);

            if (continuation.SortOrder != null)
            {
                query.OrderBy = continuation.SortOrder;
            }

            // Use GetItemList instead of GetItemsResult to avoid Jellyfin NRE in
            // dbQuery.Count() when ArtistIds + PopularitySort expressions are combined.
            IReadOnlyList<BaseItem> items = libraryManager.GetItemList(query);

            // End of results: the ONE advance-or-mark idiom (artist arms are always
            // end-unknown; see AdvanceOrMarkExhausted); JF-981: the RAW count.
            AdvanceOrMarkExhausted(continuation, items.Count);

            List<BaseItem> playableBatch = Util.PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(
                items, logger, logLabel: "ArtistContinuation");
            if (BatchEndsTheFetch(playableBatch.Count, items.Count, continuation))
            {
                return playableBatch;
            }
        }
    }

    private static IReadOnlyList<BaseItem> FetchPlaylistItems(
        QueueContinuation continuation,
        ILibraryManager libraryManager,
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        ILogger logger)
    {
        // Cached path (issue #10 efficiency): the handler already resolved the full audio
        // track list at first-play. Slice it here instead of re-resolving every linked child
        // via GetManageableItems() on each PlaybackNearlyFinished (which is O(playlist size)
        // per batch). Order is stable because both the handler and this slice operate on
        // the same cached list. The slice itself is the ONE cached-pages idiom
        // (SliceCachedTracks), shared with the audiobook arm's JF-790 shape.
        // JF-985: the ONLY production mint (AlbumPlayService's ordered playlist arm)
        // seeds this cache with the PLAYABLE copy, so every slice served here is
        // playable by the mint-site contract: the seed-side filter decision (the
        // cache is a private list with no external database offset to stay aligned
        // with, so filtering it cannot desynchronize an offset, which is why this
        // arm filters at the seed where the DB arms keep raw slots). The shared
        // slice helper stays untouched because the audiobook arm's cached shape
        // (the registry's deliberate exclusion) routes through it unfiltered.
        if (continuation.CachedTracks is { Count: > 0 } cached)
        {
            return SliceCachedTracks(continuation, cached);
        }

        // Fallback (no cache): resolve on demand. Only reached for a Playlist continuation
        // created without CachedTracks (no production mint site creates one; the
        // defensive shape stays honest). Playlist members are linked children, NOT
        // ParentId-owned rows: querying ILibraryManager with ParentId=playlist.Id always
        // returns 0 (issue #10), so resolve via PlaylistTrackResolver.
        // JF-985: the FetchAlbumTracks twin's slice discipline over the resolved
        // list. The RAW slice advances the offset (the resolved list is this
        // leg's slot space), the playable copy is served, and an ALL-BLOCKED
        // slice loops to the next rather than ending the playlist early (an
        // EMPTY RAW slice returns through the dispatcher's zero-page WARN and the
        // caller's removal, the anomaly bound, exactly as at the DB arms).
        if (continuation.PlaylistId == null)
        {
            return Array.Empty<BaseItem>();
        }

        BaseItem? playlist = libraryManager.GetItemById(continuation.PlaylistId.Value);
        if (playlist is not Playlist playlistEntity)
        {
            return Array.Empty<BaseItem>();
        }

        IReadOnlyList<BaseItem> allTracks = PlaylistTrackResolver.GetAudioTracks(playlistEntity, jellyfinUser);

        while (true)
        {
            var fallback = allTracks
                .Skip(continuation.StartIndex)
                .Take(continuation.BatchSize)
                .ToList();

            // The ONE advance-or-mark idiom (see AdvanceOrMarkExhausted); the RAW
            // slice count, per the JF-981 index contract.
            AdvanceOrMarkExhausted(continuation, fallback.Count);

            List<BaseItem> playableBatch = Util.PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(
                fallback, logger, logLabel: "PlaylistContinuation");
            if (BatchEndsTheFetch(playableBatch.Count, fallback.Count, continuation))
            {
                return playableBatch;
            }
        }
    }
}
