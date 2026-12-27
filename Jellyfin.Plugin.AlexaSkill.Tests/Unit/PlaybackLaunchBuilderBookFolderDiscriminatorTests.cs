using System;
using System.Linq;
using System.Threading.Tasks;
using global::Alexa.NET;
using global::Alexa.NET.Request;
using global::Alexa.NET.Response;
using global::Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-794: the VideoApp builders' ParentId concat shares the ONE JF-793
/// shared-container discriminator. The live minix census (2026-10-06, recorded in
/// JF-793) proved the shape REAL: the "Audiobooks" library container directly
/// holds 6 collapsed single-file books, each an AudioBook leaf whose ParentId IS
/// the container, so the builders' raw climb minted
/// <c>audiobook/{containerId}</c> and the concat endpoint served every sibling
/// book as one timeline. The pins here drive the two builder sites
/// (<see cref="PlaybackLaunchBuilder.BuildVideoAppAudioResponse"/> and
/// <see cref="PlaybackLaunchBuilder.BuildAudiobookResumeResponse"/>) plus the
/// AudioPlayer chokepoint's native-controls delegation edge with THREE fixture
/// shapes: a VERIFIED chapter (its file sits directly inside the resolved book
/// folder: the concat must keep flowing, byte-identical to the raw climb since
/// the discriminator only ever rejects, never redirects), the CENSUS collapsed
/// book (file one directory deeper than the ParentId container: the single-item
/// stream / the flat AudioPlayer resume, never the container concat), and an
/// UNRESOLVABLE parent (a dangling ParentId: the leaf plays alone instead of the
/// dead <c>audiobook/{dangling}</c> URL the raw climb minted).
/// In the Plugin collection (like its StreamTokenSecret/CapabilityGate siblings):
/// the chokepoint pins install a Plugin.Instance config and the stale-mark pin
/// swaps the position tracker, both shared process state no parallel class may race.
/// </summary>
[Collection("Plugin")]
public class PlaybackLaunchBuilderBookFolderDiscriminatorTests : PluginTestBase
{
    private static PlaybackLaunchBuilder CreatePlainBuilder()
        => TestHelpers.CreateLocalhostLaunchBuilder();

    /// <summary>
    /// The chokepoint pin's builder: the native-controls flag rides the CONFIG object
    /// (EnsurePluginInstance's syncFlag runs only when a shared instance already
    /// exists) because the chokepoint's delegation reads Plugin.Instance.Configuration.
    /// </summary>
    private static PlaybackLaunchBuilder CreateNativeControlsBuilder()
    {
        var config = new PluginConfiguration { ServerAddress = "http://localhost:8096/", NativeControlsForBooks = true };
        TestHelpers.EnsurePluginInstance(config, LoggerFactory.Create(b => { }), c => c.NativeControlsForBooks = true, "jf794-builder-tests");
        return TestHelpers.CreateLaunchBuilder(config);
    }

    /// <summary>The flat multi-chapter shape rides the ONE shared verified fixture
    /// (<see cref="TestHelpers.CreateVerifiedBookChapter"/>): the chapter file sits
    /// DIRECTLY inside the resolved parent, so the parent IS the book folder.</summary>
    private static (AudioBook Chapter, Folder BookFolder, Mock<ILibraryManager> Library) VerifiedChapterShape(string name = "Chapter 1")
        => TestHelpers.CreateVerifiedBookChapter(name);

    /// <summary>The census shape: a collapsed single-file book whose ParentId is the
    /// SHARED container while its file sits inside its own subfolder below it (the
    /// ONE shared fixture, <see cref="TestHelpers.CreateCollapsedBookUnderContainer"/>).</summary>
    private static (AudioBook Book, Folder Container, Mock<ILibraryManager> Library) CollapsedBookShape()
        => TestHelpers.CreateCollapsedBookUnderContainer();

    [Fact]
    public void FreshLaunch_VerifiedChapterFolder_ConcatsUnderFolderId()
    {
        // The flat-book true negative: the concat keeps flowing under the FOLDER id,
        // byte-identical to the pre-JF-794 raw climb (the discriminator accepts).
        var (chapter, folder, library) = VerifiedChapterShape();
        var builder = CreatePlainBuilder();

        SkillResponse response = builder.BuildVideoAppAudioResponse(
            chapter.Id.ToString(), chapter, TestHelpers.CreateTestUser(jellyfinToken: "tok"), context: TestHelpers.CreateContextWithVideoApp(), libraryManager: library.Object);

        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/audiobook/{folder.Id}/stream.m3u8", directive.VideoItem.Source, StringComparison.Ordinal);
        Assert.DoesNotContain($"video-audio/{chapter.Id}", directive.VideoItem.Source, StringComparison.Ordinal);

        // The JF-694 tracker-key coherence: the URL's parent id is exactly the key
        // the segment requests record under and every resume read resolves through
        // ResumeMath.GetAudiobookBookKey, so the concat and the tracker cannot
        // disagree on the book they name.
        Assert.Equal(folder.Id, Guid.Parse(ResumeMath.GetAudiobookBookKey(chapter)));
    }

    [Fact]
    public void FreshLaunch_CollapsedBookUnderContainer_PlaysSingleItemUrl()
    {
        // RED on the unmodified tree: the raw climb minted the CONTAINER concat
        // (the whole-library merge); the discriminator must reject it and serve the
        // leaf's own single-item stream instead.
        var (book, container, library) = CollapsedBookShape();
        var builder = CreatePlainBuilder();

        SkillResponse response = builder.BuildVideoAppAudioResponse(
            book.Id.ToString(), book, TestHelpers.CreateTestUser(jellyfinToken: "tok"), context: TestHelpers.CreateContextWithVideoApp(), libraryManager: library.Object);

        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/{book.Id}/stream.m3u8", directive.VideoItem.Source, StringComparison.Ordinal);
        Assert.DoesNotContain($"audiobook/{container.Id}", directive.VideoItem.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void FreshLaunch_UnresolvableParent_PlaysSingleItemUrl()
    {
        // RED on the unmodified tree: the raw climb minted audiobook/{dangling}, a
        // URL whose children query 404s; the verified climb degrades to the leaf.
        var chapter = new AudioBook
        {
            Name = "Chapter 01",
            Id = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            Path = "/audiobooks/some-book/ch01.mp3"
        };
        var library = new Mock<ILibraryManager>();
        var builder = CreatePlainBuilder();

        SkillResponse response = builder.BuildVideoAppAudioResponse(
            chapter.Id.ToString(), chapter, TestHelpers.CreateTestUser(jellyfinToken: "tok"), context: TestHelpers.CreateContextWithVideoApp(), libraryManager: library.Object);

        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/{chapter.Id}/stream.m3u8", directive.VideoItem.Source, StringComparison.Ordinal);
        Assert.DoesNotContain("video-audio/audiobook/", directive.VideoItem.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void FreshLaunch_NoLibraryManager_FailsClosed_PlaysSingleItemUrl()
    {
        // The JF-793 gate-marker F1 direction, applied to the builders' seam: a
        // climb that CANNOT be verified (no library manager threaded; in production
        // every book-reachable site threads one) fails CLOSED to the leaf, never
        // the potentially-merged container.
        var (book, container, _) = CollapsedBookShape();
        var builder = CreatePlainBuilder();

        SkillResponse response = builder.BuildVideoAppAudioResponse(
            book.Id.ToString(), book, TestHelpers.CreateTestUser(jellyfinToken: "tok"), context: TestHelpers.CreateContextWithVideoApp());

        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/{book.Id}/stream.m3u8", directive.VideoItem.Source, StringComparison.Ordinal);
        Assert.DoesNotContain($"audiobook/{container.Id}", directive.VideoItem.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void TrackedResume_VerifiedChapterFolder_SlicesUnderFolderId()
    {
        var (chapter, folder, library) = VerifiedChapterShape();
        long startTicks = TimeSpan.FromMinutes(5).Ticks;
        var builder = CreatePlainBuilder();

        SkillResponse response = builder.BuildAudiobookResumeResponse(
            chapter, startTicks, TestHelpers.CreateTestUser(jellyfinToken: "tok"), TestHelpers.CreateContextWithVideoApp(), library.Object);

        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/audiobook/{folder.Id}/stream.m3u8?start={startTicks}", directive.VideoItem.Source, StringComparison.Ordinal);
        Assert.Equal(folder.Id, Guid.Parse(ResumeMath.GetAudiobookBookKey(chapter)));
    }

    [Fact]
    public void TrackedResume_CollapsedBookUnderContainer_DegradesToFlatAudioPlayerResume()
    {
        // RED on the unmodified tree: the raw climb minted the CONTAINER playlist
        // sliced at the book's tracker ticks (resuming the merged-library
        // timeline); the discriminator must reject the climb and degrade to the
        // flat chapter resume (the same shape the screenless branch serves), with
        // the tracked position clamped to the leaf's runtime.
        var (book, _, library) = CollapsedBookShape();
        long startTicks = TimeSpan.FromMinutes(5).Ticks;
        var builder = CreatePlainBuilder();

        SkillResponse response = builder.BuildAudiobookResumeResponse(
            book, startTicks, TestHelpers.CreateTestUser(jellyfinToken: "tok"), TestHelpers.CreateContextWithVideoApp(), library.Object);

        var directive = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Empty(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Equal(book.Id.ToString(), directive.AudioItem.Stream.Token);
        Assert.Equal((int)TimeSpan.FromMinutes(5).TotalMilliseconds, directive.AudioItem.Stream.OffsetInMilliseconds);
    }

    [Fact]
    public void TrackedResume_CollapsedBookUnderContainer_StaleBeyondRuntimeTicks_RestartsFromZeroAndClearsKey()
    {
        // Code-review F2 + gate-marker finding 5: a pre-JF-794 merged-container play
        // left a CONTAINER-timeline high-water mark under the census book's read key,
        // which the monotonic tracker never lowers and the single-item serves cannot
        // displace. Saturating it at the leaf runtime minted an offset == EOF: a dead
        // resume that never heals. The JF-565 doctrine applies (beyond-runtime is
        // stale): restart from 0 and CLEAR the verdict-aware key. PRODUCTION CONFIG
        // (gate-marker finding 5): the books flag is ON and the device capable - the
        // clamped-to-0 flat build then DELEGATES through the chokepoint to the
        // single-item VideoApp launch, which is the shape this pin asserts.
        var (book, _, library) = CollapsedBookShape();
        var builder = CreateNativeControlsBuilder();
        var tracker = TestHelpers.CreatePositionTracker("jf794-stale-container-mark");
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        // The mark sits under the book's READ key (post-blocker-2 the verdict-aware
        // key for a census book is its OWN leaf id) at a beyond-runtime value.
        tracker.RecordSegment(book.Id.ToString(), 90_000);
        long staleTicks = tracker.GetPositionTicks(book.Id.ToString());
        Assert.True(staleTicks > book.RunTimeTicks!.Value, "fixture setup: the stale mark is beyond the leaf runtime");

        SkillResponse response = builder.BuildAudiobookResumeResponse(
            book, staleTicks, TestHelpers.CreateTestUser(jellyfinToken: "tok"), TestHelpers.CreateContextWithVideoApp(), library.Object);

        // The flag-on capable-device shape: the flat resume's 0 offset delegates to
        // the VideoApp single-item launch (the same surface a fresh single-file
        // book ask takes), never the container concat.
        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/{book.Id}/stream.m3u8", directive.VideoItem.Source, StringComparison.Ordinal);
        Assert.DoesNotContain("start=", directive.VideoItem.Source, StringComparison.Ordinal);

        // The poison mark is cleared under the verdict-aware key (the book's OWN
        // leaf key), so the book's fresh listening re-arms it.
        Assert.Equal(0, tracker.GetPositionTicks(book.Id.ToString()));
    }

    [Fact]
    public void FreshLaunch_AudioBookWithEmptyParentId_RidingAlbumCollection_KeepsAlbumConcat()
    {
        // Gate-marker finding 6: an AudioBook with an EMPTY ParentId riding an album
        // collection kept the album-concat arm pre-JF-794, and the restore keeps it
        // (the reroute is reserved for the rejected NON-EMPTY-ParentId climb).
        // JF-898 route pin: this is the ONE arm-reachable shape where the book
        // discriminator is vouched (isAudioBook) yet the serve is NOT the
        // rejected-climb single-item arm, so the ledger must keep the bare
        // VideoApp route - collapsing the JF-898 mint condition to the bare
        // discriminator (dropping the singleItemBookServe arm flag) would mint
        // the book route here and flip every seek-mode album pause to the book
        // line with no other red test.
        Guid albumId = Guid.NewGuid();
        var bookTrack = new AudioBook { Name = "Book Track", Id = Guid.NewGuid() };
        var ledger = TestHelpers.CreateDeviceQueueManager("jf898-album-concat-route");
        using var pluginLedger = TestHelpers.SwapPluginLedgerScope(
            new PluginConfiguration(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ledger,
            "jf898-album-concat-route");
        var builder = TestHelpers.CreateLaunchBuilder(new PluginConfiguration { ServerAddress = "http://localhost:8096/" });

        SkillResponse response = builder.BuildVideoAppAudioResponse(
            bookTrack.Id.ToString(),
            bookTrack,
            TestHelpers.CreateTestUser(jellyfinToken: "tok"),
            context: TestHelpers.CreateContextWithVideoApp(),
            collectionParentId: albumId);

        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/audiobook/{albumId}/stream.m3u8", directive.VideoItem.Source, StringComparison.Ordinal);
        Assert.DoesNotContain($"video-audio/{bookTrack.Id}/", directive.VideoItem.Source, StringComparison.Ordinal);
        (string? itemId, DeviceQueueManager.LaunchRoute? route, _) = ledger.GetLastPlayedSnapshot("echo-show");
        Assert.Equal(bookTrack.Id.ToString(), itemId);
        Assert.Equal(DeviceQueueManager.LaunchRoute.VideoApp, route);
    }

    [Fact]
    public void ChokepointDelegation_VerifiedChapterFolder_StillConcats()
    {
        // The no-regression pin for the AudioPlayer chokepoint's native-controls
        // delegation edge: a LEGIT multi-chapter book chapter delegated from
        // BuildAudioPlayerResponse (flag on, capable device, offset 0) keeps the
        // concat launch.
        var (chapter, folder, library) = VerifiedChapterShape();
        var builder = CreateNativeControlsBuilder();

        SkillResponse response = builder.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll,
            $"http://localhost:8096/Audio/{chapter.Id}/stream?static=true&api_key=tok",
            chapter.Id.ToString(),
            chapter,
            TestHelpers.CreateTestUser(jellyfinToken: "tok"),
            TestHelpers.CreateContextWithVideoApp(),
            libraryManager: library.Object);

        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/audiobook/{folder.Id}/stream.m3u8", directive.VideoItem.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void ChokepointDelegation_CollapsedBookUnderContainer_PlaysSingleItemUrl()
    {
        // RED on the unmodified tree: the delegation edge concat'd the container
        // for the census shape; the threaded manager must carry the discriminator
        // through the chokepoint too.
        var (book, container, library) = CollapsedBookShape();
        var builder = CreateNativeControlsBuilder();

        SkillResponse response = builder.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll,
            $"http://localhost:8096/Audio/{book.Id}/stream?static=true&api_key=tok",
            book.Id.ToString(),
            book,
            TestHelpers.CreateTestUser(jellyfinToken: "tok"),
            TestHelpers.CreateContextWithVideoApp(),
            libraryManager: library.Object);

        var directive = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
        Assert.Contains($"alexaskill/api/video-audio/{book.Id}/stream.m3u8", directive.VideoItem.Source, StringComparison.Ordinal);
        Assert.DoesNotContain($"audiobook/{container.Id}", directive.VideoItem.Source, StringComparison.Ordinal);
    }
}
