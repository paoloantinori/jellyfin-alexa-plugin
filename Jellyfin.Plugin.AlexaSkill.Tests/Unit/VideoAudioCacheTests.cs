using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using static Jellyfin.Plugin.AlexaSkill.Tests.Unit.TestHelpers;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// Tests for the VideoAudioCache — file-based MP4 cache service.
/// </summary>
[Collection("Plugin")]
public class VideoAudioCacheTests : PluginTestBase, IDisposable
{
    private readonly string _tempDir;
    private readonly VideoAudioCache _cache;
    private readonly ILogger<VideoAudioCache> _logger;

    public VideoAudioCacheTests()
    {
        _tempDir = TestHelpers.CreateRegisteredTempDir("va-cache-test");

        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.CachePath).Returns(_tempDir);

        _logger = LoggerFactory.Create(b => { }).CreateLogger<VideoAudioCache>();
        _cache = new VideoAudioCache(appPaths.Object, _logger);

        // Ensure plugin instance exists for config access in EvictIfNeeded
        EnsurePluginInstance(
            new PluginConfiguration(),
            LoggerFactory.Create(b => { }),
            cfg => { },
            "va-cache-test");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch (IOException)
        {
            // Temp dir cleanup best-effort
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void GetCacheFilePath_ContainsItemIdAndTicks()
    {
        string path = _cache.GetCacheFilePath("abc123", 637500000000000000);

        Assert.Contains("abc123", Path.GetFileName(path));
        Assert.Contains("637500000000000000", Path.GetFileName(path));
        Assert.EndsWith(".mp4", path);
        Assert.Contains("alexaskill-video-audio", path);
    }

    [Fact]
    public void GetCacheFilePath_DifferentTicks_DifferentPaths()
    {
        string path1 = _cache.GetCacheFilePath("item1", 100);
        string path2 = _cache.GetCacheFilePath("item1", 200);

        Assert.NotEqual(path1, path2);
    }

    [Fact]
    public async Task GetCachedFile_NoFile_ReturnsNull()
    {
        FileInfo? result = await _cache.GetCachedFile("nonexistent", 0);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetCachedFile_FileExists_ReturnsFileInfo()
    {
        string path = _cache.GetCacheFilePath("item1", 12345);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Write enough data to exceed the minimum valid file size (10 KB)
        await File.WriteAllTextAsync(path, new string('x', 12 * 1024));

        FileInfo? result = await _cache.GetCachedFile("item1", 12345);

        Assert.NotNull(result);
        Assert.Equal(path, result!.FullName);
        Assert.True(result.Length > 0);
    }

    [Fact]
    public async Task GetCachedFile_EmptyFile_ReturnsNull()
    {
        string path = _cache.GetCacheFilePath("item1", 12345);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, string.Empty);

        FileInfo? result = await _cache.GetCachedFile("item1", 12345);

        Assert.Null(result);
    }

    /// <summary>
    /// Verify that a corrupt stub file (36 bytes) is treated as a cache miss
    /// by GetCachedFile, and deleted by DeleteStubIfPresent.
    /// </summary>
    [Fact]
    public async Task GetCachedFile_StubFile_36Bytes_ReturnsNullWithoutDeleting()
    {
        string path = _cache.GetCacheFilePath("item1", 12345);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Exactly 36 bytes — real production case: empty ftyp+moov boxes
        await File.WriteAllTextAsync(path, new string('x', 36));
        Assert.True(File.Exists(path));

        // GetCachedFile returns null but does NOT delete (may be actively written)
        FileInfo? result = await _cache.GetCachedFile("item1", 12345);
        Assert.Null(result);
        Assert.True(File.Exists(path), "GetCachedFile should not delete stubs");

        // DeleteStubIfPresent (called inside the lock) does the cleanup
        _cache.DeleteStubIfPresent("item1", 12345);
        Assert.False(File.Exists(path), "DeleteStubIfPresent should delete the stub");
    }

    /// <summary>
    /// Verify that a small file (just under 10 KB threshold) is treated as
    /// a cache miss but not deleted by GetCachedFile.
    /// </summary>
    [Fact]
    public async Task GetCachedFile_BoundarySize_ReturnsNullUnderThreshold()
    {
        // File just under 10 KB — should be treated as miss but NOT deleted
        string path = _cache.GetCacheFilePath("small-item", 12345);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, new string('x', 10 * 1024 - 1));

        FileInfo? result = await _cache.GetCachedFile("small-item", 12345);

        Assert.Null(result);
        Assert.True(File.Exists(path), "GetCachedFile should not delete files");
    }

    /// <summary>
    /// Verify that a file exactly at the 10 KB threshold is a valid cache hit.
    /// </summary>
    [Fact]
    public async Task GetCachedFile_ExactlyMinSize_IsValidHit()
    {
        string path = _cache.GetCacheFilePath("exact-item", 12345);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, new string('x', 10 * 1024));

        FileInfo? result = await _cache.GetCachedFile("exact-item", 12345);

        Assert.NotNull(result);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task GetCachedFile_WrongTicks_ReturnsNull()
    {
        string path = _cache.GetCacheFilePath("item1", 12345);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "content");

        FileInfo? result = await _cache.GetCachedFile("item1", 99999);

        Assert.Null(result);
    }

    [Fact]
    public async Task EvictIfNeeded_UnderLimit_DoesNothing()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 2048;

        // Create a small file
        string path = _cache.GetCacheFilePath("item1", 1);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "small");

        await _cache.EvictIfNeeded();

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task EvictIfNeeded_OverLimit_DeletesOldestFiles()
    {
        // Set limit to 1 MB so only one small file survives
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        // Create two files with different access times
        // Make the first file large enough that deleting it brings us under limit
        string path1 = _cache.GetCacheFilePath("old-item", 1);
        string path2 = _cache.GetCacheFilePath("new-item", 2);
        Directory.CreateDirectory(Path.GetDirectoryName(path1)!);

        // Write 1.5 MB for old file (will be evicted)
        await File.WriteAllTextAsync(path1, new string('x', 1536 * 1024));
        File.SetLastAccessTimeUtc(path1, DateTime.UtcNow.AddHours(-2));

        // Write 100 KB for new file (will survive)
        await File.WriteAllTextAsync(path2, new string('y', 100 * 1024));
        File.SetLastAccessTimeUtc(path2, DateTime.UtcNow);

        await _cache.EvictIfNeeded();

        // Oldest file should be deleted, newest should survive
        Assert.False(File.Exists(path1), "Oldest file should have been evicted");
        Assert.True(File.Exists(path2), "Newest file should survive eviction");
    }

    /// <summary>
    /// A file served recently (in-memory RecordAccess via a cache hit) survives eviction even
    /// when its filesystem atime is older than a cold file's -- the in-memory recency overrides
    /// the stale atime that relatime/noatime mounts would otherwise freeze (JF-320 part 2).
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_RecentlyServedFile_SurvivesDespiteStaleAtime()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string servedPath = _cache.GetCacheFilePath("served-item", 1);
        string coldPath = _cache.GetCacheFilePath("cold-item", 2);
        Directory.CreateDirectory(Path.GetDirectoryName(servedPath)!);

        await File.WriteAllTextAsync(servedPath, new string('x', 100 * 1024));
        await File.WriteAllTextAsync(coldPath, new string('y', 1536 * 1024));

        // Serve the smaller file -> RecordAccess marks it recently used in memory.
        await _cache.GetCachedFile("served-item", 1);

        // Make the SERVED file's atime OLDER than the cold file's -- without the in-memory
        // recency, atime-based eviction would evict the served file first.
        File.SetLastAccessTimeUtc(servedPath, DateTime.UtcNow.AddHours(-5));
        File.SetLastAccessTimeUtc(coldPath, DateTime.UtcNow.AddHours(-1));

        await _cache.EvictIfNeeded();

        Assert.True(File.Exists(servedPath), "Recently-served file should survive (in-memory recency overrides stale atime)");
        Assert.False(File.Exists(coldPath), "Cold file should be evicted");
    }

    // --- JF-428: eviction floor + in-use pinning ---

    /// <summary>
    /// JF-428: a pre-encode headroom larger than the configured cap must floor the eviction
    /// target at half the cap, never zero. The old clamp-to-0 targeted zero and wiped EVERY
    /// entry, including the HLS directory of the audiobook currently being encoded/streamed.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_HeadroomExceedsCap_FloorsAtHalfCap_NotZero()
    {
        // Cap 1MB; entries 0.7MB total; headroom 2MB (> cap).
        // Floor = 0.5MB: the oldest 0.2MB entry is evicted (0.7 > 0.5), the newest 0.5MB survives.
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string oldestPath = _cache.GetCacheFilePath("old-item", 1);
        string newestPath = _cache.GetCacheFilePath("new-item", 2);
        Directory.CreateDirectory(Path.GetDirectoryName(oldestPath)!);

        await File.WriteAllTextAsync(oldestPath, new string('x', 200 * 1024));
        File.SetLastAccessTimeUtc(oldestPath, DateTime.UtcNow.AddHours(-2));
        await File.WriteAllTextAsync(newestPath, new string('y', 512 * 1024));
        File.SetLastAccessTimeUtc(newestPath, DateTime.UtcNow);

        await _cache.EnsureDiskBudgetBeforeEncodeAsync(2L * 1024 * 1024);

        Assert.False(File.Exists(oldestPath), "Oldest entry is still evictable pressure (0.7MB total > 0.5MB floor)");
        Assert.True(File.Exists(newestPath), "Newest entry must SURVIVE: the floor is half the cap, not zero");
    }

    /// <summary>
    /// JF-428: an entry pinned as in-use (its directory is being encoded and streamed)
    /// is never evicted, even when it is the oldest over-limit entry.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_PinnedEntry_NeverEvictedEvenWhenOldest()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string pinnedPath = _cache.GetCacheFilePath("in-use-item", 1);
        string coldPath = _cache.GetCacheFilePath("cold-item", 2);
        Directory.CreateDirectory(Path.GetDirectoryName(pinnedPath)!);

        await File.WriteAllTextAsync(pinnedPath, new string('x', 1536 * 1024));
        File.SetLastAccessTimeUtc(pinnedPath, DateTime.UtcNow.AddHours(-2));
        await File.WriteAllTextAsync(coldPath, new string('y', 100 * 1024));
        File.SetLastAccessTimeUtc(coldPath, DateTime.UtcNow);

        _cache.Pin(pinnedPath);
        try
        {
            await _cache.EvictIfNeeded();

            Assert.True(File.Exists(pinnedPath), "Pinned (in-use) entry must never be evicted mid-encode/mid-stream");
            Assert.False(File.Exists(coldPath), "Cold unpinned entry should still be evicted");
        }
        finally
        {
            _cache.Unpin(pinnedPath);
        }
    }

    /// <summary>
    /// JF-428: when a pinned entry alone exceeds the target, the sweep stops instead of
    /// deleting everything else trying to reach an unreachable target.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_SinglePinnedOverLimit_DeletesNothing()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string pinnedPath = _cache.GetCacheFilePath("in-use-item", 1);
        Directory.CreateDirectory(Path.GetDirectoryName(pinnedPath)!);
        await File.WriteAllTextAsync(pinnedPath, new string('x', 1536 * 1024));
        File.SetLastAccessTimeUtc(pinnedPath, DateTime.UtcNow.AddHours(-2));

        _cache.Pin(pinnedPath);
        try
        {
            await _cache.EvictIfNeeded();

            Assert.True(File.Exists(pinnedPath), "Nothing is deleted when the only entry is pinned");
        }
        finally
        {
            _cache.Unpin(pinnedPath);
        }
    }

    /// <summary>
    /// JF-428: pins are refcounted. A retrying encode can re-pin the same path while
    /// the previous attempt's delayed exit-poll release (up to 500ms) is still pending;
    /// that late release must not expose the new encode's entry to eviction.
    /// </summary>
    [Fact]
    public async Task Pin_IsRefcounted_LateReleaseDoesNotExposeRePinnedEntry()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string path = _cache.GetCacheFilePath("in-use-item", 1);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, new string('x', 1536 * 1024));
        File.SetLastAccessTimeUtc(path, DateTime.UtcNow.AddHours(-2));

        _cache.Pin(path);      // encode A
        _cache.Pin(path);      // retrying encode B, same path
        _cache.Unpin(path);    // A's delayed exit-poll release
        try
        {
            await _cache.EvictIfNeeded();
            Assert.True(File.Exists(path), "B's pin must still protect the entry after A's release");

            _cache.Unpin(path);    // B finishes
            await _cache.EvictIfNeeded();
            Assert.False(File.Exists(path), "Entry is evictable once the last pin is released");
        }
        finally
        {
            _cache.Unpin(path);    // cleanup if an assert failed; no-op when unpinned
        }
    }

    // --- JF-498 review C1: playback pin (serve-recency eviction exemption) ---

    /// <summary>
    /// C1: an HLS directory the client is ACTIVELY WATCHING (playlist + segment fetches
    /// inside the TTL window) is never the eviction victim, even when it alone exceeds
    /// the cap. The JF-428 write pin releases when ffmpeg exits, minutes into a
    /// multi-hour watch; without the serve-recency exemption the post-encode sweep
    /// (targeting the full cap) then deleted the just-encoded directory mid-playback,
    /// stalling the stream with 404s and forcing a from-zero re-encode. Over budget is
    /// relieved from non-watching entries first, and tolerated when the watched entry
    /// alone is over cap.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_RecentlyServedHlsDir_SurvivesEvenWhenAloneOverCap()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string watchedItemId = "eeeeeeee-1111-1111-1111-111111111111";
        string coldItemId = "ffffffff-2222-2222-2222-222222222222";
        string watchedDir = _cache.GetHlsDirectoryPath(watchedItemId, 1);
        string coldDir = _cache.GetHlsDirectoryPath(coldItemId, 2);
        Directory.CreateDirectory(watchedDir);
        Directory.CreateDirectory(coldDir);

        // Watched entry: playlist + a 1.5MB segment (alone over the 1MB cap)
        await File.WriteAllTextAsync(Path.Combine(watchedDir, "stream.m3u8"), "#EXTM3U\n#EXTINF:4.000,\nseg_0000.ts\n");
        await File.WriteAllBytesAsync(Path.Combine(watchedDir, "seg_0000.ts"), new byte[1536 * 1024]);
        // Cold entry: playlist + a small segment
        await File.WriteAllTextAsync(Path.Combine(coldDir, "stream.m3u8"), "#EXTM3U\n#EXTINF:4.000,\nseg_0000.ts\n");
        await File.WriteAllBytesAsync(Path.Combine(coldDir, "seg_0000.ts"), new byte[100 * 1024]);

        // A playing client: playlist fetch + segment fetch refresh the serve record
        // (the shared RecordAccess hooks used by the episode, song, and audiobook paths).
        Assert.NotNull(await _cache.GetCachedHlsPlaylist(watchedItemId, 1, ownGenerationLiveOrRegistering: false));
        Assert.NotNull(_cache.FindSegmentPath(watchedItemId, "seg_0000.ts"));

        // Filesystem atime ancient on BOTH sides: the survival must come from the
        // serve record, not from atime ordering.
        foreach (string dir in new[] { watchedDir, coldDir })
        {
            File.SetLastAccessTimeUtc(dir, DateTime.UtcNow.AddHours(-5));
            foreach (string file in Directory.GetFiles(dir))
            {
                File.SetLastAccessTimeUtc(file, DateTime.UtcNow.AddHours(-5));
            }
        }

        await _cache.EvictIfNeeded();

        Assert.True(Directory.Exists(watchedDir), "An entry served inside the TTL window is never the eviction victim, even alone over cap");
        Assert.False(Directory.Exists(coldDir), "Over-budget pressure is relieved from non-watching entries");
    }

    /// <summary>
    /// C1: the playback pin is a TTL, not a lifetime lease: once the serve record ages
    /// past the window (the client stopped fetching), the entry is evictable again.
    /// Uses the internal TTL seam to avoid a wall-clock 10-minute wait.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_ServeRecordPastTtl_EntryEvictedNormally()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string itemId = "10101010-3333-3333-3333-333333333333";
        string dir = _cache.GetHlsDirectoryPath(itemId, 1);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "stream.m3u8"), "#EXTM3U\n#EXTINF:4.000,\nseg_0000.ts\n");
        await File.WriteAllBytesAsync(Path.Combine(dir, "seg_0000.ts"), new byte[1536 * 1024]);

        // Serve (records now), then age the record past the shrunk window.
        Assert.NotNull(await _cache.GetCachedHlsPlaylist(itemId, 1, ownGenerationLiveOrRegistering: false));
        _cache.PlaybackEvictionExemptionTtl = TimeSpan.FromMilliseconds(30);
        await Task.Delay(200);

        await _cache.EvictIfNeeded();

        Assert.False(Directory.Exists(dir), "Past the TTL window the entry is an ordinary eviction candidate");
    }

    // --- JF-498 review I1: pre-encode debris deletion (append_list doubled playlist) ---

    /// <summary>
    /// I1: DeleteHlsEncodeDebris removes the playlist and segment files of the item's
    /// HLS directory (the append_list doubled-playlist hazard) while leaving unrelated
    /// files and the directory itself alone.
    /// </summary>
    [Fact]
    public void DeleteHlsEncodeDebris_RemovesPlaylistAndSegments_KeepsOtherFiles()
    {
        string itemId = "20202020-3333-3333-3333-333333333333";
        string dir = _cache.GetHlsDirectoryPath(itemId, 7);
        Directory.CreateDirectory(dir);
        string playlist = Path.Combine(dir, "stream.m3u8");
        File.WriteAllText(playlist, "#EXTM3U\n#EXTINF:4.000,\nseg_0000.ts\n");
        File.WriteAllBytes(Path.Combine(dir, "seg_0000.ts"), new byte[16]);
        File.WriteAllBytes(Path.Combine(dir, "seg_0001.ts"), new byte[16]);
        File.WriteAllText(Path.Combine(dir, "encode-metadata.json"), "{}");

        _cache.DeleteHlsEncodeDebris(_cache.GetHlsDirectoryPath(itemId, 7));

        Assert.False(File.Exists(playlist), "the stale playlist must be gone so append_list starts from an empty target");
        Assert.False(File.Exists(Path.Combine(dir, "seg_0000.ts")), "stale segments must be gone");
        Assert.False(File.Exists(Path.Combine(dir, "seg_0001.ts")), "stale segments must be gone");
        Assert.True(File.Exists(Path.Combine(dir, "encode-metadata.json")), "unrelated files are not this method's business");
        Assert.True(Directory.Exists(dir), "the directory itself is kept (ffmpeg recreates the files)");
    }

    /// <summary>I1: no directory yet (fresh encode) is a no-op, not a throw.</summary>
    [Fact]
    public void DeleteHlsEncodeDebris_MissingDirectory_IsNoOp()
    {
        _cache.DeleteHlsEncodeDebris(_cache.GetHlsDirectoryPath("30303030-3333-3333-3333-333333333333", 7));

        // Reaching here without throwing IS the assertion.
    }

    /// <summary>
    /// I1: when deletion is denied (owner loses write on the directory, the
    /// root-owned-file shape a podman cp can leave behind), the method warns and
    /// returns instead of throwing: the encode must proceed, degraded, rather than
    /// fail the play.
    /// </summary>
    [Fact]
    public async Task DeleteHlsEncodeDebris_DeniedDeletion_WarnsAndDoesNotThrow()
    {
        if (!PermissionBitsDenyDelete())
        {
            return; // privileges bypass permission bits (root): no denial to simulate
        }

        string itemId = "40404040-3333-3333-3333-333333333333";
        string dir = _cache.GetHlsDirectoryPath(itemId, 7);
        Directory.CreateDirectory(dir);
        string playlist = Path.Combine(dir, "stream.m3u8");
        await File.WriteAllTextAsync(playlist, "#EXTM3U\n");
        await File.WriteAllBytesAsync(Path.Combine(dir, "seg_0000.ts"), new byte[16]);

        File.SetAttributes(dir, FileAttributes.ReadOnly);
        try
        {
            _cache.DeleteHlsEncodeDebris(_cache.GetHlsDirectoryPath(itemId, 7));

            Assert.True(File.Exists(playlist), "Deletion was denied; the file survives");
            Assert.True(File.Exists(Path.Combine(dir, "seg_0000.ts")), "Deletion was denied; the file survives");
        }
        finally
        {
            File.SetAttributes(dir, FileAttributes.Normal);
        }
    }

    // --- review 2026-09-02: permission-denied entries must not wedge the sweep ---

    /// <summary>
    /// Review fix (2026-09-02): a cache entry that cannot be deleted (access denied,
    /// e.g. a root-owned subdir left by a podman cp incident) must be skipped with a
    /// warning while the remaining entries still evict. Before the fix the
    /// UnauthorizedAccessException from Directory.Delete escaped EvictIfNeededCore onto
    /// the Alexa play path and, with the cache left over cap, failed every subsequent
    /// encode until restart.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_UndeletableEntry_IsSkippedAndOthersStillEvicted()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        if (!PermissionBitsDenyDelete())
        {
            return; // privileges bypass permission bits (root): no denial to simulate
        }

        string stuckDir = _cache.GetHlsDirectoryPath("aaaaaaaa-1111-1111-1111-111111111111", 1);
        string freshDir = _cache.GetHlsDirectoryPath("bbbbbbbb-2222-2222-2222-222222222222", 2);
        Directory.CreateDirectory(stuckDir);
        Directory.CreateDirectory(freshDir);
        await File.WriteAllTextAsync(Path.Combine(stuckDir, "stream.m3u8"), "#EXTM3U\n");
        await File.WriteAllBytesAsync(Path.Combine(stuckDir, "seg_000.ts"), new byte[1200 * 1024]);
        await File.WriteAllTextAsync(Path.Combine(freshDir, "stream.m3u8"), "#EXTM3U\n");
        await File.WriteAllBytesAsync(Path.Combine(freshDir, "seg_000.ts"), new byte[100 * 1024]);

        // Entry recency is max(dir atime, contained files' atimes): age BOTH sides so the
        // undeletable dir is deterministically the oldest (first eviction candidate).
        File.SetLastAccessTimeUtc(stuckDir, DateTime.UtcNow.AddHours(-2));
        File.SetLastAccessTimeUtc(Path.Combine(stuckDir, "stream.m3u8"), DateTime.UtcNow.AddHours(-2));
        File.SetLastAccessTimeUtc(Path.Combine(stuckDir, "seg_000.ts"), DateTime.UtcNow.AddHours(-2));
        File.SetLastAccessTimeUtc(freshDir, DateTime.UtcNow);
        File.SetLastAccessTimeUtc(Path.Combine(freshDir, "stream.m3u8"), DateTime.UtcNow);
        File.SetLastAccessTimeUtc(Path.Combine(freshDir, "seg_000.ts"), DateTime.UtcNow);

        // Owner loses write (mode 555 on Linux): enumeration still works, recursive
        // delete is denied.
        File.SetAttributes(stuckDir, FileAttributes.ReadOnly);
        try
        {
            await _cache.EvictIfNeeded();

            Assert.True(Directory.Exists(stuckDir), "The undeletable entry must be skipped, not crash the sweep");
            Assert.True(File.Exists(Path.Combine(stuckDir, "seg_000.ts")), "The undeletable entry's contents must be untouched");
            Assert.False(Directory.Exists(freshDir), "Other entries must still evict after the undeletable one is skipped");
        }
        finally
        {
            File.SetAttributes(stuckDir, FileAttributes.Normal);
        }
    }

    /// <summary>
    /// Review fix (2026-09-02): an HLS directory whose contents cannot be enumerated
    /// (search permission only) is skipped during the scan while sibling entries are
    /// still collected and evicted. Before the fix the UnauthorizedAccessException from
    /// GetFiles escaped EvictIfNeededCore.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_UnreadableHlsDir_ScanSkipsItAndStillEvictsOthers()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // the mode-bit setup below needs chmod; BCL attributes cannot drop read
        }

        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string lockedDir = _cache.GetHlsDirectoryPath("cccccccc-3333-3333-3333-333333333333", 1);
        string freshDir = _cache.GetHlsDirectoryPath("dddddddd-4444-4444-4444-444444444444", 2);
        Directory.CreateDirectory(lockedDir);
        Directory.CreateDirectory(freshDir);
        await File.WriteAllTextAsync(Path.Combine(lockedDir, "stream.m3u8"), "#EXTM3U\n");
        await File.WriteAllBytesAsync(Path.Combine(lockedDir, "seg_000.ts"), new byte[1200 * 1024]);
        await File.WriteAllTextAsync(Path.Combine(freshDir, "stream.m3u8"), "#EXTM3U\n");
        await File.WriteAllBytesAsync(Path.Combine(freshDir, "seg_000.ts"), new byte[1200 * 1024]);
        File.SetLastAccessTimeUtc(freshDir, DateTime.UtcNow);
        File.SetLastAccessTimeUtc(Path.Combine(freshDir, "seg_000.ts"), DateTime.UtcNow);

        // Owner keeps search (x) but loses read (r): the playlist stat still works, the
        // GetFiles enumeration inside is denied.
        Chmod(lockedDir, "111");
        try
        {
            try
            {
                _ = Directory.GetFiles(lockedDir);
                return; // privileges bypass mode bits (root): no denial to simulate
            }
            catch (UnauthorizedAccessException)
            {
                // expected under a normal (non-root) user
            }

            await _cache.EvictIfNeeded();

            Assert.True(Directory.Exists(lockedDir), "The unreadable entry must be skipped, not crash the scan");
            Assert.True(File.Exists(Path.Combine(lockedDir, "seg_000.ts")), "The unreadable entry's contents must be untouched");
            Assert.False(Directory.Exists(freshDir), "The readable sibling entry must still be evicted");
        }
        finally
        {
            Chmod(lockedDir, "755");
        }
    }

    /// <summary>
    /// Review fix (2026-09-02): a cache directory the process cannot read must not
    /// throw out of the sweep (the throw lands on the Alexa play path and leaks the
    /// pre-encode pin); the scan logs and returns without evicting.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_UnreadableCacheDir_DoesNotThrow()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // the mode-bit setup below needs chmod; BCL attributes cannot drop read
        }

        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        Directory.CreateDirectory(Path.GetDirectoryName(_cache.GetCacheFilePath("item1", 1))!);
        string path = _cache.GetCacheFilePath("item1", 1);
        await File.WriteAllTextAsync(path, new string('x', 1536 * 1024));

        Chmod(Path.GetDirectoryName(path)!, "000");
        try
        {
            try
            {
                _ = Directory.GetFiles(Path.GetDirectoryName(path)!);
                return; // privileges bypass mode bits (root): no denial to simulate
            }
            catch (UnauthorizedAccessException)
            {
                // expected under a normal (non-root) user
            }

            await _cache.EvictIfNeeded();
        }
        finally
        {
            Chmod(Path.GetDirectoryName(path)!, "755");
        }

        // Assert AFTER restoring permissions: through a mode-000 dir even stat is
        // denied, so File.Exists would report false for a file that is still there.
        Assert.True(File.Exists(path), "An unreadable cache dir means no sweep, not a crash");
    }

    /// <summary>
    /// True when permission bits actually deny THIS process a recursive delete of a
    /// read-only directory (the normal case for a non-root test user; root bypasses the
    /// bits, and the denial the callers simulate does not exist).
    /// </summary>
    private bool PermissionBitsDenyDelete()
    {
        string probeDir = Path.Combine(_tempDir, "perm-probe");
        Directory.CreateDirectory(probeDir);
        File.WriteAllText(Path.Combine(probeDir, "f"), "x");
        File.SetAttributes(probeDir, FileAttributes.ReadOnly);
        try
        {
            Directory.Delete(probeDir, true);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            File.SetAttributes(probeDir, FileAttributes.Normal);
            Directory.Delete(probeDir, true);
            return true;
        }
    }

    /// <summary>Applies a permission mode via chmod (Linux-only, permission-denial tests).</summary>
    private static void Chmod(string path, string mode)
    {
        var psi = new ProcessStartInfo("chmod") { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add(path);
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("chmod is not available");
        process.WaitForExit();
    }

    [Fact]
    public async Task EvictIfNeeded_NoCacheDir_DoesNotThrow()
    {
        // Use a cache pointing at a non-existent subdirectory that won't be created
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.CachePath).Returns(Path.Combine(_tempDir, "nonexistent-path"));
        var cache = new VideoAudioCache(appPaths.Object, _logger);

        // Should not throw
        await cache.EvictIfNeeded();
    }

    [Fact]
    public void Cleanup_RemovesAllVariantsForItem()
    {
        // Create multiple cache entries for same item (different art ticks)
        string path1 = _cache.GetCacheFilePath("item1", 100);
        string path2 = _cache.GetCacheFilePath("item1", 200);
        string path3 = _cache.GetCacheFilePath("item1", 300);
        Directory.CreateDirectory(Path.GetDirectoryName(path1)!);

        File.WriteAllText(path1, "v1");
        File.WriteAllText(path2, "v2");
        File.WriteAllText(path3, "v3");

        // Create a different item's cache file — should NOT be deleted
        string otherPath = _cache.GetCacheFilePath("item2", 100);
        File.WriteAllText(otherPath, "other");

        _cache.Cleanup("item1");

        Assert.False(File.Exists(path1));
        Assert.False(File.Exists(path2));
        Assert.False(File.Exists(path3));
        Assert.True(File.Exists(otherPath), "Other item's cache should not be touched");
    }

    [Fact]
    public void Cleanup_NoCacheDir_DoesNotThrow()
    {
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.CachePath).Returns(Path.Combine(_tempDir, "no-such-dir"));
        var cache = new VideoAudioCache(appPaths.Object, _logger);

        // Should not throw
        cache.Cleanup("any-item");
    }

    [Fact]
    public void CacheDir_UsesCorrectSubdirectory()
    {
        Assert.Contains("alexaskill-video-audio", _cache.CacheDir);
    }

    /// <summary>
    /// Verify that LockItemAsync returns a disposable that can be awaited and released.
    /// </summary>
    [Fact]
    public async Task LockItemAsync_CanAcquireAndRelease()
    {
        using (await _cache.LockItemAsync("item1", 100))
        {
            // Lock held — should succeed
        }

        // Lock released — should be able to acquire again
        using (await _cache.LockItemAsync("item1", 100))
        {
            // Re-acquired successfully
        }
    }

    /// <summary>
    /// Verify that different items can be locked concurrently (parallel generation).
    /// </summary>
    [Fact]
    public async Task LockItemAsync_DifferentItems_CanLockConcurrently()
    {
        var releaser1 = await _cache.LockItemAsync("item1", 100);
        var releaser2 = await _cache.LockItemAsync("item2", 100);

        // Both locks held simultaneously — different items, no contention
        releaser1.Dispose();
        releaser2.Dispose();
    }

    /// <summary>
    /// Verify that the same item cannot be locked concurrently — second locker waits.
    /// </summary>
    [Fact]
    public async Task LockItemAsync_SameItem_SecondLockerWaits()
    {
        var releaser1 = await _cache.LockItemAsync("item1", 100);

        bool secondAcquired = false;
        var secondTask = Task.Run(async () =>
        {
            await _cache.LockItemAsync("item1", 100);
            secondAcquired = true;
        });

        // Give the second task time to start waiting
        await Task.Delay(50);
        Assert.False(secondAcquired, "Second locker should be waiting");

        // Release first lock — second should proceed
        releaser1.Dispose();
        await secondTask;
        Assert.True(secondAcquired, "Second locker should have acquired after first released");
    }

    /// <summary>
    /// Verify that SemaphoreSlim objects are cleaned up from the dictionary after use
    /// (no memory leak on repeated lock/release cycles).
    /// </summary>
    [Fact]
    public async Task LockItemAsync_ReleasesAndCleansUp()
    {
        // Acquire and release multiple times
        for (int i = 0; i < 5; i++)
        {
            using (await _cache.LockItemAsync("cleanup-item", 100))
            {
                // Lock held
            }
        }

        // After all releases, internal dictionary should be empty or very small.
        // We can't directly inspect the dictionary, but we verify no deadlock occurs.
        using (await _cache.LockItemAsync("cleanup-item", 100))
        {
            // Clean re-acquire after multiple cycles
        }
    }

    // --- JF-537.1: the transient root and its idle reaper ---

    /// <summary>
    /// Seed a transient-root generation directory (the oversize transcode
    /// encode's target, JF-537.1) with a playlist and a segment, optionally
    /// aging its mtimes past the reap TTL. Returns the directory path.
    /// </summary>
    private string SeedTransientGeneration(string itemId, long ticks, bool agePastTtl)
    {
        string dir = _cache.GetTransientHlsDirectoryPath(itemId, ticks);
        Directory.CreateDirectory(dir);
        string playlist = Path.Combine(dir, "stream.m3u8");
        File.WriteAllText(playlist, "#EXTM3U\n#EXTINF:4.000,\nseg_0000.ts\n#EXT-X-ENDLIST\n");
        File.WriteAllBytes(Path.Combine(dir, "seg_0000.ts"), new byte[16]);
        if (agePastTtl)
        {
            // Age BOTH the directory and its files: the reaper's no-serve
            // fallback reads the newest file write time.
            DateTime old = DateTime.UtcNow - _cache.TransientIdleReapTtl - TimeSpan.FromMinutes(5);
            File.SetLastWriteTimeUtc(playlist, old);
            File.SetLastWriteTimeUtc(Path.Combine(dir, "seg_0000.ts"), old);
            Directory.SetLastWriteTimeUtc(dir, old);
        }

        return dir;
    }

    /// <summary>
    /// Seed a cache-root HLS generation directory (the JF-783 pins' fixture):
    /// a playlist plus a caller-sized segment, with the directory's and its
    /// files' access times backdated together (the eviction sweep's recency
    /// read is the max of the two). The cache-root twin of
    /// <see cref="SeedTransientGeneration"/>. Returns the directory path.
    /// </summary>
    private string SeedCacheGenerationDir(string itemId, long ticks, int segmentBytes, DateTime age)
    {
        string dir = _cache.GetHlsDirectoryPath(itemId, ticks);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "stream.m3u8"), "#EXTM3U\n#EXTINF:4.000,\nseg_0000.ts\n#EXT-X-ENDLIST\n");
        File.WriteAllBytes(Path.Combine(dir, "seg_0000.ts"), new byte[segmentBytes]);
        File.SetLastAccessTimeUtc(dir, age);
        File.SetLastAccessTimeUtc(Path.Combine(dir, "stream.m3u8"), age);
        File.SetLastAccessTimeUtc(Path.Combine(dir, "seg_0000.ts"), age);
        return dir;
    }

    /// <summary>
    /// JF-537.1: the idle reaper (riding the eviction sweep) deletes a transient
    /// directory idle beyond the TTL, keeps a fresh one, keeps a PINNED one (the
    /// JF-428 in-flight-encode protection extends to the reaper), and never
    /// touches the capped cache root's own entries.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_ReapsIdleTransientDir_KeepsFreshAndPinned_KeepsCacheRoot()
    {
        string oldDir = SeedTransientGeneration("11111111-1111-1111-1111-111111111111", 1, agePastTtl: true);
        string freshDir = SeedTransientGeneration("22222222-2222-2222-2222-222222222222", 1, agePastTtl: false);
        string pinnedDir = SeedTransientGeneration("33333333-3333-3333-3333-333333333333", 1, agePastTtl: true);
        string cacheRootFile = _cache.GetCacheFilePath("44444444-4444-4444-4444-444444444444", 1);
        Directory.CreateDirectory(Path.GetDirectoryName(cacheRootFile)!);
        File.WriteAllText(cacheRootFile, "real cache entry");

        _cache.Pin(pinnedDir);
        try
        {
            await _cache.EvictIfNeeded();
        }
        finally
        {
            _cache.Unpin(pinnedDir);
        }

        Assert.False(Directory.Exists(oldDir), "an idle transient dir past the TTL must be reaped");
        Assert.True(Directory.Exists(freshDir), "a fresh transient dir (inside the TTL) must survive");
        Assert.True(Directory.Exists(pinnedDir), "a pinned transient dir (an in-flight encode) must never be reaped");
        Assert.True(File.Exists(cacheRootFile), "the reaper must never touch the capped cache root");
    }

    /// <summary>
    /// JF-537.1: a recorded SERVE beats stale file mtimes: a transient directory
    /// whose files were aged past the TTL survives the sweep when its playlist
    /// was just served (the playback-recency liveness signal, refreshed by every
    /// playlist/segment fetch, is what an active watch keeps alive).
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_RecentlyServedTransientDir_SurvivesDespiteStaleMtimes()
    {
        string dir = SeedTransientGeneration("55555555-5555-5555-5555-555555555555", 1, agePastTtl: true);

        FileInfo? served = await _cache.GetCachedHlsPlaylist("55555555-5555-5555-5555-555555555555", 1, ownGenerationLiveOrRegistering: false);

        Assert.NotNull(served);
        Assert.Contains("transient", served!.FullName, StringComparison.Ordinal);
        await _cache.EvictIfNeeded();
        Assert.True(Directory.Exists(dir), "a served transient dir is being watched; recency must keep it alive past stale mtimes");
    }

    /// <summary>
    /// JF-537.1: transient bytes NEVER count against the cap and are never
    /// deleted by cap pressure: a cache root over the cap evicts its own entry,
    /// while a multi-MB transient directory (fresh, inside the TTL) survives the
    /// same sweep untouched. This is the invisibility the transient root exists
    /// to give oversize encodes.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_TransientBytesNeverCount_CacheRootEvictsItsOwn()
    {
        int originalCap = Plugin.Instance!.Configuration.VideoAudioCacheSizeMB;
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;
        try
        {
            string cacheFile = _cache.GetCacheFilePath("66666666-6666-6666-6666-666666666666", 1);
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            File.WriteAllBytes(cacheFile, new byte[1536 * 1024]); // 1.5MB: over the 1MB cap ALONE, so the sweep must evict it
            // Age its atime past the playback-exemption window so the sweep may
            // evict it (a fresh file's atime reads as recently served).
            File.SetLastAccessTimeUtc(cacheFile, DateTime.UtcNow.AddHours(-2));

            string transientDir = SeedTransientGeneration("77777777-7777-7777-7777-777777777777", 1, agePastTtl: false);
            File.WriteAllBytes(Path.Combine(transientDir, "seg_0001.ts"), new byte[2 * 1024 * 1024]); // 2MB: over the cap, invisible

            await _cache.EvictIfNeeded();

            Assert.False(File.Exists(cacheFile), "the cache root is over its cap and must evict its own entry");
            Assert.True(Directory.Exists(transientDir), "the transient root must survive the same sweep");
            Assert.True(File.Exists(Path.Combine(transientDir, "seg_0001.ts")), "transient bytes must not be deleted by cap pressure");
        }
        finally
        {
            Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = originalCap;
        }
    }

    /// <summary>
    /// JF-537.1: after a simulated restart (a fresh cache instance over the same
    /// cache path, so the in-memory directory lookup is empty), segment
    /// resolution still finds a transient generation through the scan fallback:
    /// FindHlsDirectoryByScan scans the cache root, then the transient root.
    /// </summary>
    [Fact]
    public void FindSegmentPath_AfterRestart_ScanFallbackFindsTransientDir()
    {
        string dir = SeedTransientGeneration("88888888-8888-8888-8888-888888888888", 3, agePastTtl: false);

        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.CachePath).Returns(_tempDir);
        var restarted = new VideoAudioCache(appPaths.Object, _logger);

        string? segmentPath = restarted.FindSegmentPath("88888888-8888-8888-8888-888888888888", "seg_0000.ts");

        Assert.NotNull(segmentPath);
        Assert.Equal(Path.Combine(dir, "seg_0000.ts"), segmentPath);
    }

    /// <summary>
    /// JF-537.1: the cache root WINS a scan tie for a key with generations in
    /// both roots (the preferred permanent home), and GetCachedHlsPlaylist
    /// serves the cache-root playlist when both roots hold one.
    /// </summary>
    [Fact]
    public async Task GetCachedHlsPlaylist_BothRootsExist_CacheRootWins()
    {
        string itemId = "99999999-9999-9999-9999-999999999999";
        string cacheDir = _cache.GetHlsDirectoryPath(itemId, 1);
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "stream.m3u8"), "#EXTM3U\ncache-root\n#EXT-X-ENDLIST\n");
        _ = SeedTransientGeneration(itemId, 1, agePastTtl: false);

        FileInfo? served = await _cache.GetCachedHlsPlaylist(itemId, 1, ownGenerationLiveOrRegistering: false);

        Assert.NotNull(served);
        Assert.Equal(Path.Combine(cacheDir, "stream.m3u8"), served!.FullName);
    }

    /// <summary>
    /// JF-775 resolver rule 1 (the exclusive arm): while the caller's own
    /// generation is live-or-registering AND the registered directory is one of
    /// that (key, ticks)'s generation dirs, the resolver returns the registered
    /// dir ALONE, so the ordered probe never reaches the other root's same-key
    /// file (the JF-774 exclusive rule, now covering the mid-registration
    /// window; the cache-root containment arm included, not just the transient
    /// one the hand-rolled JF-774 override checked, which is why the Theory
    /// covers BOTH roots).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveHlsGenerationDirPaths_OwnLiveRegistrationContained_ReturnsRegisteredDirExclusively(bool registeredAtCacheRoot)
    {
        string itemId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        string registeredDir = registeredAtCacheRoot
            ? _cache.GetHlsDirectoryPath(itemId, 1)
            : _cache.GetTransientHlsDirectoryPath(itemId, 1);
        Directory.CreateDirectory(registeredDir);
        _cache.RegisterHlsDirectoryPath(itemId, 1, registeredDir);

        string[] resolved = _cache.ResolveHlsGenerationDirPaths(itemId, 1, ownGenerationLiveOrRegistering: true);

        Assert.Equal(new[] { registeredDir }, resolved);
    }

    /// <summary>
    /// Plant a FOREIGN-ticks generation registration for the key (JF-782
    /// arrange, extracted at the second copy): the transient-root dir of
    /// ANOTHER generation of the same key, created and registered the way a
    /// real foreign-ticks encode does. Returns the planted dir.
    /// </summary>
    private string PlantForeignGenerationRegistration(string itemId, long ticks = 999)
    {
        string foreignDir = _cache.GetTransientHlsDirectoryPath(itemId, ticks);
        Directory.CreateDirectory(foreignDir);
        _cache.RegisterHlsDirectoryPath(itemId, ticks, foreignDir);
        return foreignDir;
    }

    /// <summary>
    /// JF-775 resolver rule 2 (the containment arm): a registration for a
    /// DIFFERENT generation of the same key (a concurrent foreign-ticks encode
    /// sharing the per-key registration slot) never redirects: the liveness
    /// answer with no contained registration is the static root-preference
    /// order (cache root first), the foreign dir absent from the answer.
    /// </summary>
    [Fact]
    public void ResolveHlsGenerationDirPaths_RegistrationForForeignGeneration_FallsBackToStaticOrder()
    {
        string itemId = "cccccccc-cccc-cccc-cccc-cccccccccccc";
        string foreignDir = PlantForeignGenerationRegistration(itemId);

        string[] resolved = _cache.ResolveHlsGenerationDirPaths(itemId, 1, ownGenerationLiveOrRegistering: true);

        Assert.Equal(
            new[] { _cache.GetHlsDirectoryPath(itemId, 1), _cache.GetTransientHlsDirectoryPath(itemId, 1) },
            resolved);
        Assert.DoesNotContain(foreignDir, resolved);
    }

    /// <summary>
    /// JF-775 resolver rule 3 (the not-live arm): a false liveness answer
    /// ignores the registration entirely and returns the static order, so a
    /// dead generation serves its resting entry (cache root preferred) and
    /// every not-live probe is byte-identical to the pre-JF-775 behavior.
    /// </summary>
    [Fact]
    public void ResolveHlsGenerationDirPaths_NotLive_IgnoresRegistration()
    {
        string itemId = "dddddddd-dddd-dddd-dddd-dddddddddddd";
        string transientDir = _cache.GetTransientHlsDirectoryPath(itemId, 1);
        Directory.CreateDirectory(transientDir);
        _cache.RegisterHlsDirectoryPath(itemId, 1, transientDir);

        string[] resolved = _cache.ResolveHlsGenerationDirPaths(itemId, 1, ownGenerationLiveOrRegistering: false);

        Assert.Equal(
            new[] { _cache.GetHlsDirectoryPath(itemId, 1), transientDir },
            resolved);
    }

    /// <summary>
    /// JF-782 leg 3 resolver rule (the generation-scoped arm): a concurrent
    /// FOREIGN-ticks encode's registration displaces the PER-KEY slot (the
    /// art-change-mid-flight shape) while the caller's own generation is fully
    /// live; the exclusive arm reads the (key, ticks) generation entry the
    /// foreign registration cannot touch, so the own generation's registered
    /// dir still answers EXCLUSIVELY. On the per-key-reading resolver this
    /// exact state fell back to the static order (rule 2's shape over a live
    /// own slot), which is the exposure the controller-level pin red-proved.
    /// </summary>
    [Fact]
    public void ResolveHlsGenerationDirPaths_ForeignPerKeyOverwrite_OwnGenerationEntryStillExclusive()
    {
        string itemId = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee";
        string ownRegisteredDir = _cache.GetTransientHlsDirectoryPath(itemId, 1);
        Directory.CreateDirectory(ownRegisteredDir);
        _cache.RegisterHlsDirectoryPath(itemId, 1, ownRegisteredDir);

        // The foreign-ticks encode's registration displaces the per-key slot.
        string foreignDir = PlantForeignGenerationRegistration(itemId);

        string[] resolved = _cache.ResolveHlsGenerationDirPaths(itemId, 1, ownGenerationLiveOrRegistering: true);

        Assert.Equal(new[] { ownRegisteredDir }, resolved);
        Assert.DoesNotContain(foreignDir, resolved);
    }

    /// <summary>
    /// JF-782 leg 2 discriminator tri-state: the per-key registration is
    /// "foreign" for the caller's ticks only when one is PRESENT and names a
    /// dir outside the caller's (key, ticks) generation dirs; absent answers
    /// not-foreign (the JF-681 zero-slot state keeps its conservative
    /// acceptance), and both of the caller's own root forms answer contained.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HasForeignHlsDirectoryRegistration_AbsentOrContained_AnswersFalse(bool registeredAtCacheRoot)
    {
        string itemId = "ffffffff-ffff-ffff-ffff-ffffffffffff";
        string ownDir = registeredAtCacheRoot
            ? _cache.GetHlsDirectoryPath(itemId, 1)
            : _cache.GetTransientHlsDirectoryPath(itemId, 1);
        Directory.CreateDirectory(ownDir);

        // Absent: not foreign.
        Assert.False(_cache.HasForeignHlsDirectoryRegistration(itemId, 1));

        // Contained (either root form): not foreign.
        _cache.RegisterHlsDirectoryPath(itemId, 1, ownDir);
        Assert.False(_cache.HasForeignHlsDirectoryRegistration(itemId, 1));
    }

    /// <summary>
    /// JF-782 leg 2 discriminator, the foreign arm: a registration for another
    /// generation of the same key (present, not one of the caller's dirs)
    /// answers TRUE, which is the verdict's signal to narrow its zero-slot
    /// acceptance.
    /// </summary>
    [Fact]
    public void HasForeignHlsDirectoryRegistration_ForeignGenerationDirectory_AnswersTrue()
    {
        string itemId = "abababab-abab-abab-abab-abababababab";
        _ = PlantForeignGenerationRegistration(itemId);

        Assert.True(_cache.HasForeignHlsDirectoryRegistration(itemId, 1));
    }

    /// <summary>
    /// JF-537.1: CleanupHlsGenerationAt (the verdict's scoped cleanup) deletes
    /// EXACTLY the directory it is handed: a key with a live cache-root
    /// generation and a debris transient generation loses only the transient
    /// one when the verdict was served from there.
    /// </summary>
    [Fact]
    public void CleanupHlsGenerationAt_DeletesExactlyTheGivenDir()
    {
        string itemId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        string cacheDir = _cache.GetHlsDirectoryPath(itemId, 1);
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, "stream.m3u8"), "#EXTM3U\n#EXT-X-ENDLIST\n");
        string transientDir = SeedTransientGeneration(itemId, 1, agePastTtl: false);

        _cache.CleanupHlsGenerationAt(transientDir);

        Assert.False(Directory.Exists(transientDir), "the named transient dir is deleted");
        Assert.True(Directory.Exists(cacheDir), "the same-key cache-root dir must survive the scoped cleanup");
    }

    // --- JF-783: the generation map's bounded growth (removal with the delete owners) ---

    /// <summary>
    /// JF-783 red-proof pin (the eviction arm): seeding several generations of
    /// ONE key and driving the eviction of the old generation's directory must
    /// remove that generation's entry from the (key, ticks) registration map;
    /// the map may not keep one inert entry per evicted generation for the
    /// process lifetime. The surviving generation's registration must still
    /// resolve through the exclusive-arm reader (removal spares neighbors),
    /// and the removed one must read exactly like the pre-removal inert entry
    /// (null through the existence re-check), so the removal is observably
    /// invisible to serve paths.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_EvictedGenerationDir_ItsRegistrationIsRemoved()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string itemId = "cacacaca-caca-caca-caca-cacacacacaca";

        // Old generation: big and ancient (the eviction victim); new: small and fresh.
        string oldDir = SeedCacheGenerationDir(itemId, 1, 1536 * 1024, DateTime.UtcNow.AddHours(-5));
        string newDir = SeedCacheGenerationDir(itemId, 2, 16 * 1024, DateTime.UtcNow);

        _cache.RegisterHlsDirectoryPath(itemId, 1, oldDir);
        _cache.RegisterHlsDirectoryPath(itemId, 2, newDir);
        Assert.Equal(2, _cache.HlsGenerationRegistrationCount);

        await _cache.EvictIfNeeded();

        Assert.False(Directory.Exists(oldDir), "the old generation's directory is the eviction victim");
        Assert.True(Directory.Exists(newDir), "the fresh generation survives");
        Assert.Equal(1, _cache.HlsGenerationRegistrationCount);
        Assert.Equal(newDir, _cache.TryGetRegisteredGenerationHlsDirectory(itemId, 2));
        Assert.Null(_cache.TryGetRegisteredGenerationHlsDirectory(itemId, 1));
    }

    /// <summary>
    /// JF-783 pin (the scoped-delete arm): <see cref="VideoAudioCache.CleanupHlsGenerationAt"/>,
    /// the debris verdicts' and the transient reaper's delete owner (and the
    /// transient root's ONLY one: the cap sweep skips that subtree), must
    /// likewise drop the deleted directory's generation registration, or every
    /// oversize transcode generation would keep its entry for the process
    /// lifetime.
    /// </summary>
    [Fact]
    public void CleanupHlsGenerationAt_DeletedDir_ItsRegistrationIsRemoved()
    {
        string itemId = "cbcbcbcb-cbcb-cbcb-cbcb-cbcbcbcbcbcb";
        string transientDir = SeedTransientGeneration(itemId, 7, agePastTtl: false);
        _cache.RegisterHlsDirectoryPath(itemId, 7, transientDir);
        Assert.Equal(1, _cache.HlsGenerationRegistrationCount);

        _cache.CleanupHlsGenerationAt(transientDir);

        Assert.False(Directory.Exists(transientDir), "the named transient dir is deleted");
        Assert.Equal(0, _cache.HlsGenerationRegistrationCount);
    }

    /// <summary>
    /// JF-783 pin (the removal contract's live half): a delete that FAILS
    /// (undeletable directory) keeps the registration. The directory still
    /// exists and can still serve, so pruning its entry would remove a LIVE
    /// generation's registration (the zero-slot window would read it). Mirrors
    /// the undeletable-entry fixture: read-only permission bits deny the
    /// recursive delete to a non-root process.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_UndeletableGenerationDir_RegistrationRetained()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        if (!PermissionBitsDenyDelete())
        {
            return; // privileges bypass permission bits (root): no denial to simulate
        }

        string itemId = "cdcdcdcd-cdcd-cdcd-cdcd-cdcdcdcdcdcd";
        string stuckDir = SeedCacheGenerationDir(itemId, 1, 1200 * 1024, DateTime.UtcNow.AddHours(-2));
        string freshDir = SeedCacheGenerationDir(itemId, 2, 100 * 1024, DateTime.UtcNow);

        _cache.RegisterHlsDirectoryPath(itemId, 1, stuckDir);
        _cache.RegisterHlsDirectoryPath(itemId, 2, freshDir);

        File.SetAttributes(stuckDir, FileAttributes.ReadOnly);
        try
        {
            await _cache.EvictIfNeeded();

            Assert.True(Directory.Exists(stuckDir), "the undeletable entry is skipped, not crashed");
            Assert.False(Directory.Exists(freshDir), "the deletable generation still evicts");
            Assert.Equal(1, _cache.HlsGenerationRegistrationCount);
            Assert.Equal(stuckDir, _cache.TryGetRegisteredGenerationHlsDirectory(itemId, 1));
        }
        finally
        {
            File.SetAttributes(stuckDir, FileAttributes.Normal);
        }
    }

    /// <summary>
    /// JF-783 pin (the stub arm, code-review F2): CleanupHlsStub's deletion of
    /// a stub directory (empty playlist) drops that generation's registration
    /// too. The in-lock early-return serve branch (a valid playlist in the
    /// OTHER root returns without ever re-registering) would otherwise strand
    /// the dead entry for the process lifetime.
    /// </summary>
    [Fact]
    public void CleanupHlsStub_RemovedStubDir_ItsRegistrationIsRemoved()
    {
        string itemId = "cfcfcfcf-cfcf-cfcf-cfcf-cfcfcfcfcfcf";
        string stubDir = _cache.GetHlsDirectoryPath(itemId, 9);
        Directory.CreateDirectory(stubDir);
        // A 0-byte playlist is the stub signature CleanupHlsStub deletes on.
        File.WriteAllText(Path.Combine(stubDir, "stream.m3u8"), string.Empty);
        _cache.RegisterHlsDirectoryPath(itemId, 9, stubDir);
        Assert.Equal(1, _cache.HlsGenerationRegistrationCount);

        _cache.CleanupHlsStub(itemId, 9);

        Assert.False(Directory.Exists(stubDir), "the empty-playlist stub directory is deleted");
        Assert.Equal(0, _cache.HlsGenerationRegistrationCount);
    }

    /// <summary>
    /// JF-783 pin (the manual-wipe arm, code-review F3): the key-wide Cleanup
    /// wipe is the third deterministic delete owner; its directory arm must
    /// drop every deleted generation's registration (all ticks of the key),
    /// or a manual invalidation would leave the map holding the wiped key's
    /// dead entries.
    /// </summary>
    [Fact]
    public void Cleanup_KeyWideWipe_RemovesAllGenerationRegistrations()
    {
        string itemId = "cececece-cece-cece-cece-cececececece";
        string dir1 = SeedCacheGenerationDir(itemId, 1, 16 * 1024, DateTime.UtcNow);
        string dir2 = SeedCacheGenerationDir(itemId, 2, 16 * 1024, DateTime.UtcNow);
        _cache.RegisterHlsDirectoryPath(itemId, 1, dir1);
        _cache.RegisterHlsDirectoryPath(itemId, 2, dir2);
        Assert.Equal(2, _cache.HlsGenerationRegistrationCount);

        _cache.Cleanup(itemId);

        Assert.False(Directory.Exists(dir1), "the key-wide wipe deletes both generations' directories");
        Assert.False(Directory.Exists(dir2), "the key-wide wipe deletes both generations' directories");
        Assert.Equal(0, _cache.HlsGenerationRegistrationCount);
    }

    // --- JF-1018 Architecture B: the progressive speed-MP3 cache entries ---

    /// <summary>
    /// The eviction sweep counts a variant directory whose only cache artifact
    /// is the COMPLETED progressive speed MP3 (JF-1018): without the
    /// sweep-extension, a completed speed encode's bytes would live under the
    /// cap's radar forever (the directory-validity check used to require a
    /// stream.m3u8 playlist, which the progressive generation never writes).
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_CountsCompletedProgressiveMp3Directories()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string completedDir = _cache.GetHlsDirectoryPath("speed-item-1", 0);
        Directory.CreateDirectory(completedDir);
        // 1.5MB completed encode: over the 1MB cap alone, so its eviction is
        // the sweep's only way under the limit.
        await File.WriteAllTextAsync(Path.Combine(completedDir, VideoAudioCache.SpeedMp3FileName), new string('x', 1536 * 1024));
        File.SetLastAccessTimeUtc(completedDir, DateTime.UtcNow.AddHours(-2));

        await _cache.EvictIfNeeded();

        Assert.False(Directory.Exists(completedDir), "a completed progressive speed MP3 directory must count toward the cap and evict");
    }

    /// <summary>
    /// The coexistence guard (JF-1018): the legacy HLS route's no-playlist
    /// stub rule NEVER deletes a progressive generation of the same key, live
    /// or completed (the .part and the renamed file are both real cache
    /// artifacts, not stub debris).
    /// </summary>
    [Fact]
    public async Task CleanupHlsStub_SparesProgressiveSpeedMp3Generations()
    {
        string itemId = "abababab-abab-abab-abab-abababababab";

        // The LIVE shape: only the growing partial.
        string liveDir = _cache.GetHlsDirectoryPath(itemId, 0);
        Directory.CreateDirectory(liveDir);
        await File.WriteAllTextAsync(Path.Combine(liveDir, VideoAudioCache.SpeedMp3PartialFileName), new string('x', 4096));

        // The COMPLETED shape: only the renamed file.
        string completedDir = _cache.GetHlsDirectoryPath(itemId, 5);
        Directory.CreateDirectory(completedDir);
        await File.WriteAllTextAsync(Path.Combine(completedDir, VideoAudioCache.SpeedMp3FileName), new string('y', 4096));

        // The legacy stub rule would see BOTH as "no playlist" debris.
        _cache.CleanupHlsStub(itemId, 0);
        _cache.CleanupHlsStub(itemId, 5);

        Assert.True(Directory.Exists(liveDir), "the stub cleanup must spare a live progressive generation (its .part is not debris)");
        Assert.True(Directory.Exists(completedDir), "the stub cleanup must spare a completed progressive generation");
    }

    /// <summary>
    /// JF-1018 merge-round B2: a directory holding only a DEAD .part (the
    /// debris the supersede kill, the failed-exit, and the stall-kill paths
    /// leave behind) COUNTS toward the cap and evicts under it, so abandoned
    /// partials cannot accumulate silently inside the capped root.
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_DeadPartDebris_CountsAndEvicts()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string deadPartDir = _cache.GetHlsDirectoryPath("speed-debris-item", 0);
        Directory.CreateDirectory(deadPartDir);
        // 1.5MB dead partial: over the 1MB cap alone, so its eviction is the
        // sweep's only way under the limit.
        await File.WriteAllTextAsync(Path.Combine(deadPartDir, VideoAudioCache.SpeedMp3PartialFileName), new string('x', 1536 * 1024));
        File.SetLastAccessTimeUtc(deadPartDir, DateTime.UtcNow.AddHours(-2));

        await _cache.EvictIfNeeded();

        Assert.False(Directory.Exists(deadPartDir), "a dead speed.mp3.part directory must count toward the cap and evict (B2: abandoned partials are not invisible debris)");
    }

    /// <summary>
    /// JF-1018 merge-round B2: counting .part directories must NOT evict a
    /// LIVE encode's directory. The writer holds the JF-428 pin from before
    /// the process start and the sweep never deletes a pinned entry; the
    /// pinned entry's size still counts toward the total (the documented
    /// JF-428 tolerance of an exempt entry alone exceeding the cap).
    /// </summary>
    [Fact]
    public async Task EvictIfNeeded_PinnedLivePartDir_NeverEvictsDespiteOverCap()
    {
        Plugin.Instance!.Configuration.VideoAudioCacheSizeMB = 1;

        string liveDir = _cache.GetHlsDirectoryPath("speed-live-item", 0);
        Directory.CreateDirectory(liveDir);
        await File.WriteAllTextAsync(Path.Combine(liveDir, VideoAudioCache.SpeedMp3PartialFileName), new string('x', 1536 * 1024));
        File.SetLastAccessTimeUtc(liveDir, DateTime.UtcNow.AddHours(-2));

        try
        {
            // The live encode's pin: held from before the process start
            // (StartFfmpegProcessGatedAsync's pin-before-sweep ordering).
            _cache.Pin(liveDir);

            await _cache.EvictIfNeeded();

            Assert.True(Directory.Exists(liveDir), "the sweep must never delete a pinned live encode's directory, however far over cap it sits");
        }
        finally
        {
            _cache.Unpin(liveDir);
        }
    }

    /// <summary>
    /// The completed-progressive probe (JF-1018): a hit returns the renamed
    /// file and records the directory serve (the playback-pin recency the
    /// eviction exemption reads); a miss (only the .part) returns null.
    /// </summary>
    [Fact]
    public async Task GetCompletedProgressiveMp3_HitReturnsFile_MissOnPartialOnly()
    {
        string key = "cdcdcdcd-cdcd-cdcd-cdcd-cdcdcdcdcdcd";
        Assert.Null(_cache.GetCompletedProgressiveMp3(key, 0));

        string dir = _cache.GetHlsDirectoryPath(key, 0);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, VideoAudioCache.SpeedMp3PartialFileName), new string('x', 1024));
        Assert.Null(_cache.GetCompletedProgressiveMp3(key, 0));

        await File.WriteAllTextAsync(Path.Combine(dir, VideoAudioCache.SpeedMp3FileName), new string('y', 2048));
        FileInfo? hit = _cache.GetCompletedProgressiveMp3(key, 0);
        Assert.NotNull(hit);
        Assert.Equal(2048, hit!.Length);
    }
}
