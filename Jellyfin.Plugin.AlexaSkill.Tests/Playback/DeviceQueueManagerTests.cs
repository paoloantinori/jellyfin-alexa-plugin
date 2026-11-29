using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Tests.Handler;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Playback;

/// <summary>
/// Tests for DeviceQueueManager: per-device queue management with persistence.
/// Covers creation, advancement, multi-device isolation, persistence, and cleanup.
/// </summary>
[Collection("TimingSolo")]
public class DeviceQueueManagerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DeviceQueueManager _manager;
    private readonly ILogger<DeviceQueueManager> _logger;

    public DeviceQueueManagerTests()
    {
        _tempDir = TestHelpers.CreateRegisteredTempDir("dq-test");
        _logger = LoggerFactory.Create(b => { }).CreateLogger<DeviceQueueManager>();
        _manager = new DeviceQueueManager(_tempDir, _logger);
    }

    public void Dispose()
    {
        _manager.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
            // Cleanup best effort
        }

        GC.SuppressFinalize(this);
    }

    // =====================================================================
    // GetOrCreateQueue
    // =====================================================================

    [Fact]
    public void GetOrCreateQueue_CreatesNewForUnknownDevice()
    {
        DeviceQueue queue = _manager.GetOrCreateQueue("device-1");

        Assert.NotNull(queue);
        Assert.Empty(queue.ItemIds);
        Assert.Equal(-1, queue.CurrentIndex);
    }

    // =====================================================================
    // ShuffleRemaining / RestoreOrder (issue #10 follow-up: playlist shuffle)
    // =====================================================================

    [Fact]
    public void ShuffleRemaining_KeepsCurrentFirst_RandomizesTail_StoresOriginal()
    {
        List<string> ids = Enumerable.Range(0, 20).Select(i => i.ToString()).ToList();
        _manager.SetQueue("dev", ids, currentIndex: 0);
        _manager.ShuffleRemaining("dev", currentItemId: "0");
        DeviceQueue q = _manager.GetOrCreateQueue("dev");

        Assert.Equal("Shuffle", q.PlaybackOrder);
        Assert.NotNull(q.OriginalItemIds);
        Assert.Equal(ids, q.OriginalItemIds);       // original preserved for un-shuffle
        Assert.Equal("0", q.ItemIds[0]);            // currently-playing stays first
        Assert.Equal(ids.Count, q.ItemIds.Count);   // no items lost or duplicated
        Assert.NotEqual(ids, q.ItemIds);            // tail was reordered
    }

    [Fact]
    public void ShuffleRemaining_NoOp_WhenQueueTooShort()
    {
        _manager.SetQueue("dev", new List<string> { "a", "b" }, 0);
        _manager.ShuffleRemaining("dev", "a");
        DeviceQueue q = _manager.GetOrCreateQueue("dev");

        Assert.Null(q.OriginalItemIds);             // not shuffled
        Assert.Equal("Default", q.PlaybackOrder);
    }

    [Fact]
    public void ShuffleRemaining_NoOp_WhenCurrentItemIsLast()
    {
        List<string> ids = Enumerable.Range(0, 5).Select(i => i.ToString()).ToList();
        _manager.SetQueue("dev", ids, currentIndex: 4);
        _manager.ShuffleRemaining("dev", "4");
        DeviceQueue q = _manager.GetOrCreateQueue("dev");

        Assert.Null(q.OriginalItemIds);             // nothing after current to shuffle
    }

    [Fact]
    public void RestoreOrder_RevertsToOriginal_WhenShuffled()
    {
        List<string> ids = Enumerable.Range(0, 20).Select(i => i.ToString()).ToList();
        _manager.SetQueue("dev", ids, 0);
        _manager.ShuffleRemaining("dev", "0");
        _manager.RestoreOrder("dev");
        DeviceQueue q = _manager.GetOrCreateQueue("dev");

        Assert.Equal("Default", q.PlaybackOrder);
        Assert.Null(q.OriginalItemIds);
        Assert.Equal(ids, q.ItemIds);               // back to original sequence
    }

    [Fact]
    public void RestoreOrder_NoOp_WhenNotShuffled()
    {
        List<string> ids = Enumerable.Range(0, 5).Select(i => i.ToString()).ToList();
        _manager.SetQueue("dev", ids, 0);
        _manager.RestoreOrder("dev");
        DeviceQueue q = _manager.GetOrCreateQueue("dev");

        Assert.Equal(ids, q.ItemIds);
        Assert.Equal("Default", q.PlaybackOrder);
    }


    [Fact]
    public void GetOrCreateQueue_ReturnsSameInstanceForSameDevice()
    {
        DeviceQueue queue1 = _manager.GetOrCreateQueue("device-1");
        DeviceQueue queue2 = _manager.GetOrCreateQueue("device-1");

        Assert.Same(queue1, queue2);
    }

    // =====================================================================
    // SetQueue
    // =====================================================================

    [Fact]
    public void SetQueue_StoresItemsCorrectly()
    {
        var items = new List<string> { "item1", "item2", "item3" };
        _manager.SetQueue("device-1", items, 0);

        DeviceQueue queue = _manager.GetOrCreateQueue("device-1");
        Assert.Equal(3, queue.ItemIds.Count);
        Assert.Equal("item1", queue.ItemIds[0]);
        Assert.Equal("item2", queue.ItemIds[1]);
        Assert.Equal("item3", queue.ItemIds[2]);
        Assert.Equal(0, queue.CurrentIndex);
    }

    [Fact]
    public void SetQueue_OverwritesExistingQueue()
    {
        _manager.SetQueue("device-1", new List<string> { "old1", "old2" }, 0);
        _manager.SetQueue("device-1", new List<string> { "new1", "new2", "new3" }, 1);

        DeviceQueue queue = _manager.GetOrCreateQueue("device-1");
        Assert.Equal(3, queue.ItemIds.Count);
        Assert.Equal("new1", queue.ItemIds[0]);
        Assert.Equal(1, queue.CurrentIndex);
    }

    [Fact]
    public void SetQueue_SetsRepeatAndShuffleState()
    {
        var items = new List<string> { "item1", "item2" };
        _manager.SetQueue("device-1", items, 0, repeatMode: "All", playbackOrder: "Shuffle");

        DeviceQueue queue = _manager.GetOrCreateQueue("device-1");
        Assert.Equal("All", queue.RepeatMode);
        Assert.Equal("Shuffle", queue.PlaybackOrder);
    }

    /// <summary>
    /// JF-693 (code-review finding 1): the last-played record is a LAUNCH fact, not
    /// queue content, so a queue reset carries it. The PlayBook paths call SetQueue
    /// AFTER the launch builder (the refusal-before-phantom-state ordering); before
    /// this contract the reset wiped the record the builder had just written on every
    /// successful book launch, blinding the medium classifiers (SleepTimer /
    /// SetPlaybackSpeed JF-632 gates) and resume arbitration.
    /// JF-693 review (coordinator F1): ALL THREE fields assert, id, route AND the
    /// freshness stamp: a carried record without its stamp reads as a legacy entry in
    /// GetDeviceResumePointer's tie rule (either stamp null => queue pointer wins), so
    /// the just-launched item would lose resume arbitration to the old song's
    /// stop-event pointer on the displaced-stop shape.
    /// </summary>
    [Fact]
    public void SetQueue_PreservesTheLastPlayedRecord()
    {
        _manager.RecordLastPlayed("device-1", "launched-item", DeviceQueueManager.LaunchRoute.VideoApp);
        DateTime? writtenAt = _manager.GetQueue("device-1").LastPlayedWrittenAt;
        Assert.NotNull(writtenAt);

        _manager.SetQueue("device-1", new List<string> { "q1", "q2" }, 0);

        Assert.Equal("launched-item", _manager.GetLastPlayedItemId("device-1"));
        (string? itemId, DeviceQueueManager.LaunchRoute? route, DateTime? writtenAtOut) = _manager.GetLastPlayedSnapshot("device-1");
        Assert.Equal("launched-item", itemId);
        Assert.Equal(DeviceQueueManager.LaunchRoute.VideoApp, route);
        Assert.Equal(writtenAt, _manager.GetQueue("device-1").LastPlayedWrittenAt);
        Assert.Equal(writtenAt, writtenAtOut);
    }

    // =====================================================================
    // Advance
    // =====================================================================

    [Fact]
    public void Advance_MovesToNextItem()
    {
        var items = new List<string> { "item1", "item2", "item3" };
        _manager.SetQueue("device-1", items, 0);

        string? next = _manager.Advance("device-1");
        Assert.Equal("item2", next);
    }

    [Fact]
    public void Advance_ReturnsNullAtEndOfQueue()
    {
        var items = new List<string> { "item1", "item2" };
        _manager.SetQueue("device-1", items, 1);

        string? next = _manager.Advance("device-1");
        Assert.Null(next);
    }

    [Fact]
    public void Advance_RepeatAll_WrapsAround()
    {
        var items = new List<string> { "item1", "item2" };
        _manager.SetQueue("device-1", items, 1, repeatMode: "All");

        string? next = _manager.Advance("device-1");
        Assert.Equal("item1", next);
    }

    [Fact]
    public void Advance_RepeatOne_StaysOnSameTrack()
    {
        var items = new List<string> { "item1", "item2", "item3" };
        _manager.SetQueue("device-1", items, 1, repeatMode: "One");

        string? next = _manager.Advance("device-1");
        Assert.Equal("item2", next);
    }

    [Fact]
    public void Advance_ReturnsNullForUnknownDevice()
    {
        string? next = _manager.Advance("unknown-device");
        Assert.Null(next);
    }

    [Fact]
    public void Advance_ReturnsNullForEmptyQueue()
    {
        _manager.GetOrCreateQueue("device-1");
        string? next = _manager.Advance("device-1");
        Assert.Null(next);
    }

    [Fact]
    public void Advance_Sequential_AdvancesThroughAll()
    {
        var items = new List<string> { "track1", "track2", "track3" };
        _manager.SetQueue("device-1", items, 0);

        Assert.Equal("track2", _manager.Advance("device-1"));
        Assert.Equal("track3", _manager.Advance("device-1"));
        Assert.Null(_manager.Advance("device-1"));
    }

    // =====================================================================
    // Multi-device isolation
    // =====================================================================

    [Fact]
    public void MultipleDevices_HaveIndependentQueues()
    {
        var items1 = new List<string> { "device1-item1", "device1-item2" };
        var items2 = new List<string> { "device2-item1", "device2-item2", "device2-item3" };

        _manager.SetQueue("device-A", items1, 0);
        _manager.SetQueue("device-B", items2, 1);

        DeviceQueue queueA = _manager.GetOrCreateQueue("device-A");
        DeviceQueue queueB = _manager.GetOrCreateQueue("device-B");

        Assert.Equal(2, queueA.ItemIds.Count);
        Assert.Equal(3, queueB.ItemIds.Count);
        Assert.Equal(0, queueA.CurrentIndex);
        Assert.Equal(1, queueB.CurrentIndex);

        // Advance on device A should not affect device B
        _manager.Advance("device-A");
        Assert.Equal(1, queueA.CurrentIndex);
        Assert.Equal(1, queueB.CurrentIndex);
    }

    [Fact]
    public void ActiveQueueCount_ReflectsActiveDevices()
    {
        Assert.Equal(0, _manager.ActiveQueueCount);

        _manager.SetQueue("device-1", new List<string> { "item1" }, 0);
        Assert.Equal(1, _manager.ActiveQueueCount);

        _manager.SetQueue("device-2", new List<string> { "item1" }, 0);
        Assert.Equal(2, _manager.ActiveQueueCount);
    }

    // =====================================================================
    // MoveTo
    // =====================================================================

    [Fact]
    public void MoveTo_UpdatesCurrentIndex()
    {
        var items = new List<string> { "item1", "item2", "item3" };
        _manager.SetQueue("device-1", items, 0);

        bool result = _manager.MoveTo("device-1", "item3");
        Assert.True(result);

        DeviceQueue queue = _manager.GetOrCreateQueue("device-1");
        Assert.Equal(2, queue.CurrentIndex);
    }

    [Fact]
    public void MoveTo_ReturnsFalseForMissingItem()
    {
        var items = new List<string> { "item1", "item2" };
        _manager.SetQueue("device-1", items, 0);

        bool result = _manager.MoveTo("device-1", "item999");
        Assert.False(result);
    }

    [Fact]
    public void MoveTo_ReturnsFalseForUnknownDevice()
    {
        bool result = _manager.MoveTo("unknown-device", "item1");
        Assert.False(result);
    }

    // =====================================================================
    // Clear
    // =====================================================================

    [Fact]
    public void Clear_RemovesDeviceQueue()
    {
        _manager.SetQueue("device-1", new List<string> { "item1", "item2" }, 0);
        Assert.Equal(1, _manager.ActiveQueueCount);

        _manager.Clear("device-1");
        Assert.Equal(0, _manager.ActiveQueueCount);

        // GetOrCreateQueue should return a fresh empty queue
        DeviceQueue queue = _manager.GetOrCreateQueue("device-1");
        Assert.Empty(queue.ItemIds);
    }

    // =====================================================================
    // Persistence
    // =====================================================================

    [Fact]
    public void Persistence_QueueSurvivesManagerRecreation()
    {
        var items = new List<string> { "track1", "track2", "track3" };
        _manager.SetQueue("device-1", items, 1, repeatMode: "All", playbackOrder: "Shuffle");

        // Force persist to disk
        _manager.PersistAll();
        _manager.Dispose();

        // Create a new manager from the same directory
        using var manager2 = new DeviceQueueManager(_tempDir, _logger);
        DeviceQueue restored = manager2.GetOrCreateQueue("device-1");

        Assert.Equal(3, restored.ItemIds.Count);
        Assert.Equal("track1", restored.ItemIds[0]);
        Assert.Equal("track2", restored.ItemIds[1]);
        Assert.Equal("track3", restored.ItemIds[2]);
        Assert.Equal(1, restored.CurrentIndex);
        Assert.Equal("All", restored.RepeatMode);
        Assert.Equal("Shuffle", restored.PlaybackOrder);
    }

    [Fact]
    public void SchedulePersist_AfterDispose_DoesNotWriteFile()
    {
        _manager.Dispose();

        // Arm-after-dispose race (JF-429): a queue write arriving after
        // Dispose must not arm the debounce timer and persist after cleanup.
        // Deterministic proof without wall-clock sleeps (JF-449 test-speed
        // note): fire the maximally late straggler manually; a rejected arm
        // leaves the gate nothing to run.
        _manager.SetQueue("device-1", new List<string> { "item1" }, 0);
        _manager.FirePersistForTest("device-1");
        string file = Path.Combine(_tempDir, "queue_device-1.json");

        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Persistence_ClearRemovesFile()
    {
        _manager.SetQueue("device-1", new List<string> { "item1" }, 0);
        _manager.PersistAll();

        string file = Path.Combine(_tempDir, "queue_device-1.json");
        Assert.True(File.Exists(file));

        _manager.Clear("device-1");
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Clear_WithInFlightPersistCallback_LeavesNoQueueFile()
    {
        // JF-449 interleaving (a), AC #1: the debounce persist callback has
        // ALREADY STARTED when Clear runs; its write must not resurrect the
        // deleted queue file. Forced deterministically: BeforeCallbackGate
        // parks a fired payload inside the debounce gate (started, holding the
        // gate), then Clear runs on another thread and must barrier on it.
        _manager.TestDebounce.Interval = TimeSpan.FromSeconds(30); // no natural fire
        _manager.SetQueue("device-1", new List<string> { "item1", "item2" }, 0);
        string file = Path.Combine(_tempDir, "queue_device-1.json");

        var started = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        // The park bound is 60s, not 5s: the assembly parallel phase (JF-792) can starve
        // the test thread past 5s, and an expired park corrupts the ordering witness.
        _manager.TestDebounce.BeforeCallbackGate = () => { started.Set(); release.Wait(TimeSpan.FromSeconds(60)); };

        Task callback = Task.Run(() => _manager.FirePersistForTest("device-1"));
        Assert.True(started.Wait(TimeSpan.FromSeconds(2))); // callback in flight, parked before its write

        Task clear = Task.Run(() => _manager.Clear("device-1"));
        Assert.False(await TestHelpers.CompletedWithinAsync(clear, TimeSpan.FromMilliseconds(100)), "Clear completed while the persist callback was still in flight");
        Assert.False(File.Exists(file), "the parked callback cannot have written yet");

        release.Set(); // the callback completes its write now; Clear's barrier then deletes it
        await clear.WaitAsync(TimeSpan.FromSeconds(2));
        await callback.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(_manager.GetQueue("device-1"));
        Assert.False(File.Exists(file)); // no resurrect
    }

    [Fact]
    public void Clear_ThenLateStragglerPersistCallback_DoesNotResurrectFile()
    {
        // JF-449 interleaving (a), straggler arm: the debounce fires after the
        // Clear already returned (Timer.Dispose does not recall a queued
        // callback). Entry removal in Clear's Disarm is what invalidates the
        // stale pre-Clear payload.
        _manager.TestDebounce.Interval = TimeSpan.FromMilliseconds(25);
        _manager.SetQueue("device-1", new List<string> { "item1" }, 0);
        string file = Path.Combine(_tempDir, "queue_device-1.json");
        _manager.PersistAll();
        Assert.True(File.Exists(file));

        _manager.Clear("device-1"); // disarms well inside the 25ms delay
        Thread.Sleep(150); // the natural fire window passes: nothing may run
        _manager.FirePersistForTest("device-1"); // and the maximally late straggler is a no-op

        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Dispose_TearsDownDebounce_BeforeFinalFlush()
    {
        // JF-449 interleaving (c) order pin: DQM.Dispose must tear the debounce
        // down BEFORE the final flush (the unified order, previously the DQM
        // ran PersistAll first). Witness: with a persist callback parked
        // mid-flight (holding the debounce gate), the flush is ordered after
        // the teardown that is blocked on that gate, so no queue file can
        // exist until the callback is released.
        _manager.TestDebounce.Interval = TimeSpan.FromSeconds(30); // no natural fire
        _manager.SetQueue("device-1", new List<string> { "item1" }, 0);
        string file1 = Path.Combine(_tempDir, "queue_device-1.json");

        var started = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        // The park bound is 60s, not 5s: the assembly parallel phase (JF-792) can starve
        // the test thread past 5s, and an expired park corrupts the ordering witness.
        _manager.TestDebounce.BeforeCallbackGate = () => { started.Set(); release.Wait(TimeSpan.FromSeconds(60)); };

        Task callback = Task.Run(() => _manager.FirePersistForTest("device-1"));
        Assert.True(started.Wait(TimeSpan.FromSeconds(2)));

        Task dispose = Task.Run(() => _manager.Dispose());
        Assert.False(await TestHelpers.CompletedWithinAsync(dispose, TimeSpan.FromMilliseconds(150)), "Dispose completed while a persist callback was still in flight");
        Assert.False(File.Exists(file1), "final flush ran before the debounce teardown (old Dispose order)");

        release.Set(); // teardown drains the callback, then the final flush runs
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));
        await callback.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(File.Exists(file1)); // the final flush wrote it after teardown
    }

    [Fact]
    public void Persistence_MultipleDevicesPersistIndependently()
    {
        _manager.SetQueue("device-A", new List<string> { "a1", "a2" }, 0);
        _manager.SetQueue("device-B", new List<string> { "b1", "b2", "b3" }, 1);
        _manager.PersistAll();
        _manager.Dispose();

        using var manager2 = new DeviceQueueManager(_tempDir, _logger);

        DeviceQueue queueA = manager2.GetOrCreateQueue("device-A");
        DeviceQueue queueB = manager2.GetOrCreateQueue("device-B");

        Assert.Equal(2, queueA.ItemIds.Count);
        Assert.Equal(3, queueB.ItemIds.Count);
        Assert.Equal(0, queueA.CurrentIndex);
        Assert.Equal(1, queueB.CurrentIndex);
    }

    // =====================================================================
    // SetRepeatMode / SetPlaybackOrder
    // =====================================================================

    [Fact]
    public void SetRepeatMode_UpdatesExistingQueue()
    {
        _manager.SetQueue("device-1", new List<string> { "item1", "item2" }, 0);
        _manager.SetRepeatMode("device-1", "One");

        DeviceQueue queue = _manager.GetOrCreateQueue("device-1");
        Assert.Equal("One", queue.RepeatMode);
    }

    [Fact]
    public void SetPlaybackOrder_UpdatesExistingQueue()
    {
        _manager.SetQueue("device-1", new List<string> { "item1", "item2" }, 0);
        _manager.SetPlaybackOrder("device-1", "Shuffle");

        DeviceQueue queue = _manager.GetOrCreateQueue("device-1");
        Assert.Equal("Shuffle", queue.PlaybackOrder);
    }

    // =====================================================================
    // Enqueue (JF-578, the queue-membership writer for the non-play paths)
    // =====================================================================

    [Fact]
    public void Enqueue_End_AppendsItem_KeepsCurrentIndex()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var added = Guid.NewGuid();
        _manager.SetQueue("device-1", new List<string> { a.ToString(), b.ToString(), c.ToString() }, 1);

        _manager.Enqueue("device-1", added, DeviceQueueManager.QueueInsertPlacement.End);

        DeviceQueue queue = _manager.GetQueue("device-1")!;
        Assert.Equal(
            new[] { a, b, c, added }.Select(g => g.ToString()),
            queue.ItemIds);
        Assert.Equal(1, queue.CurrentIndex);
    }

    [Fact]
    public void Enqueue_AfterCurrent_InsertsBehindCurrent_PointerUnchanged()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var added = Guid.NewGuid();
        _manager.SetQueue("device-1", new List<string> { a.ToString(), b.ToString(), c.ToString() }, 0);

        DeviceQueue pre = _manager.GetQueue("device-1")!;
        long? preTicks = pre.CurrentPositionTicks;
        string? preItemId = pre.CurrentItemId;

        _manager.Enqueue("device-1", added, DeviceQueueManager.QueueInsertPlacement.AfterCurrent, a);

        DeviceQueue queue = _manager.GetQueue("device-1")!;
        Assert.Equal(
            new[] { a, added, b, c }.Select(g => g.ToString()),
            queue.ItemIds);
        Assert.Equal(0, queue.CurrentIndex);
        // Review finding 3: the playback pointers are DELIBERATELY untouched by an
        // add (owned by the event writers); a future edit that "helpfully" updates
        // them would silently break the Resume/PlaybackStopped token guards.
        Assert.Equal(preItemId, queue.CurrentItemId);
        Assert.Equal(preTicks, queue.CurrentPositionTicks);
    }

    [Fact]
    public void Enqueue_AfterCurrent_InsertBeforePointer_AdvancesPointer()
    {
        // The pointer keeps naming the same PHYSICAL item: an insert at or before
        // it shifted that item right (here the resolved current [a] sits before
        // the pointer [c], the restart pointer-lag shape).
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var added = Guid.NewGuid();
        _manager.SetQueue("device-1", new List<string> { a.ToString(), b.ToString(), c.ToString() }, 2);

        _manager.Enqueue("device-1", added, DeviceQueueManager.QueueInsertPlacement.AfterCurrent, a);

        DeviceQueue queue = _manager.GetQueue("device-1")!;
        Assert.Equal(
            new[] { a, added, b, c }.Select(g => g.ToString()),
            queue.ItemIds);
        Assert.Equal(3, queue.CurrentIndex);
        Assert.Equal(c.ToString(), queue.ItemIds[queue.CurrentIndex]);
    }

    [Fact]
    public void Enqueue_AfterCurrent_NoCurrentItem_InsertsAtFront()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var added = Guid.NewGuid();
        _manager.SetQueue("device-1", new List<string> { a.ToString(), b.ToString() }, 1);

        _manager.Enqueue("device-1", added, DeviceQueueManager.QueueInsertPlacement.AfterCurrent);

        DeviceQueue queue = _manager.GetQueue("device-1")!;
        Assert.Equal(
            new[] { added, a, b }.Select(g => g.ToString()),
            queue.ItemIds);
        Assert.Equal(2, queue.CurrentIndex);
    }

    [Fact]
    public void Enqueue_MissingQueue_SeedsSingleItem_WithNoCurrentPointer()
    {
        var added = Guid.NewGuid();

        _manager.Enqueue("unknown-device", added, DeviceQueueManager.QueueInsertPlacement.AfterCurrent);

        DeviceQueue queue = _manager.GetQueue("unknown-device")!;
        Assert.Equal(new[] { added.ToString() }, queue.ItemIds);
        Assert.Equal(-1, queue.CurrentIndex);
    }

    [Fact]
    public void Enqueue_OnShuffledQueue_AppendsToOriginalSnapshot_RestoreOrderKeepsIt()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var added = Guid.NewGuid();
        _manager.CommitShuffledQueue("device-1", _manager.DeriveShuffledQueue(new List<string> { a.ToString(), b.ToString(), c.ToString() }, new Random(9)));

        _manager.Enqueue("device-1", added, DeviceQueueManager.QueueInsertPlacement.End);
        Assert.Contains(added.ToString(), _manager.GetQueue("device-1")!.OriginalItemIds!);

        // Shuffle-off restores the original order WITHOUT dropping the user's
        // added item (membership survives; its restored position is the end).
        _manager.RestoreOrder("device-1");
        DeviceQueue queue = _manager.GetQueue("device-1")!;
        Assert.Equal(added.ToString(), queue.ItemIds[^1]);
        Assert.Null(queue.OriginalItemIds);
    }

    [Fact]
    public void Enqueue_SurvivesManagerRecreation()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var added = Guid.NewGuid();
        _manager.SetQueue("device-1", new List<string> { a.ToString(), b.ToString() }, 0);

        _manager.Enqueue("device-1", added, DeviceQueueManager.QueueInsertPlacement.AfterCurrent, a);
        _manager.FirePersistForTest("device-1");

        using var manager2 = new DeviceQueueManager(_tempDir, _logger);
        DeviceQueue restored = manager2.GetQueue("device-1")!;
        Assert.Equal(
            new[] { a, added, b }.Select(g => g.ToString()),
            restored.ItemIds);
        Assert.Equal(0, restored.CurrentIndex);
    }

    // =====================================================================
    // Edge cases
    // =====================================================================

    [Fact]
    public void DeviceIdWithSpecialCharacters_SanitizedInFilename()
    {
        _manager.SetQueue("device:special/chars", new List<string> { "item1" }, 0);
        _manager.PersistAll();

        string file = Path.Combine(_tempDir, "queue_device_special_chars.json");
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void EmptyDataDirectory_StartsWithNoQueues()
    {
        Assert.Equal(0, _manager.ActiveQueueCount);
    }

    // =====================================================================
    // Shuffle-at-start (JF-305; JF-713 split the write into
    // DeriveShuffledQueue + CommitShuffledQueue around the launch build)
    // =====================================================================

    /// <summary>
    /// Non-shuffle playlist-play baseline (JF-305 Chunk 2 regression).
    /// This is the counterpart to <see cref="DeriveAndCommit_ShufflesAllItems_StoresOriginal_SetsShuffleState"/>:
    /// the non-shuffle arm of the playlist play flow (<c>AlbumPlayService.BuildPlaylistPlayResponseAsync</c>)
    /// (shuffle: false) persists the queue via <see cref="DeviceQueueManager.SetQueue"/>
    /// and serves the first ordered track. The persisted <see cref="DeviceQueue"/> MUST
    /// be in <c>Default</c> order with no stored original (pre-shuffle) id list; that is
    /// the distinguishable state that makes Chunk 3's <c>shuffle:true</c> caller safe to add.
    /// </summary>
    /// <remarks>
    /// The full handler path (<c>PlayPlaylistIntentHandler → BuildPlaylistPlayResponseAsync</c>)
    /// cannot be exercised here: <c>Playlist.GetManageableItems()</c> is non-virtual and
    /// delegates to <c>BaseItem.GetLinkedChildrenInfos()</c>, which requires the static
    /// <c>BaseItem.LibraryManager</c> set up during server startup (DB-coupled, returns
    /// empty in a unit-test host). The persistence contract — the part of the non-shuffle
    /// arm whose state could silently regress — is therefore asserted at the
    /// <see cref="DeviceQueueManager"/> level, mirroring the exact call the arm makes
    /// (<c>SetQueue(deviceId, idList, 0)</c>).
    /// </remarks>
    [Fact]
    public void NonShufflePlaylistPlay_SetQueue_YieldsOrderedFirst_DefaultOrder_NoOriginal()
    {
        // Ordered playlist track ids, as BuildPlaylistPlayResponseAsync builds them from
        // PlaylistTrackResolver.GetAudioTracks(...).Take(initialFetchSize) — the ordering
        // contract PlaylistTrackResolverTests.Preserves_order guards upstream.
        List<string> playlistTrackIds = new() { "track-A", "track-B", "track-C", "track-D" };

        // Mirrors the non-shuffle arm exactly: queueManager?.SetQueue(deviceId, idList, 0)
        _manager.SetQueue("device-playlist", playlistTrackIds, currentIndex: 0);

        DeviceQueue q = _manager.GetOrCreateQueue("device-playlist");

        // (a) ordered-first: the served/persisted first item is the playlist's first track
        Assert.Equal("track-A", q.ItemIds[0]);
        Assert.Equal(playlistTrackIds, q.ItemIds);          // full original order preserved

        // (b) non-shuffled state: Default order, no stored original id list
        Assert.Equal("Default", q.PlaybackOrder);
        Assert.Null(q.OriginalItemIds);
    }

    [Fact]
    public void DeriveAndCommit_ShufflesAllItems_StoresOriginal_SetsShuffleState()
    {
        List<string> ids = Enumerable.Range(0, 20).Select(i => i.ToString()).ToList();
        _manager.CommitShuffledQueue("dev", _manager.DeriveShuffledQueue(ids, new Random(42)));

        DeviceQueue q = _manager.GetOrCreateQueue("dev");

        Assert.Equal("Shuffle", q.PlaybackOrder);
        Assert.Equal(0, q.CurrentIndex);
        Assert.NotNull(q.OriginalItemIds);
        Assert.Equal(ids, q.OriginalItemIds);                                   // pre-shuffle order preserved
        Assert.Equal(ids.Count, q.ItemIds.Count);                              // no loss/duplication
        Assert.Equal(new HashSet<string>(ids), new HashSet<string>(q.ItemIds));    // same set of ids
        Assert.NotEqual(ids, q.ItemIds);                                       // order changed (full list, incl pos 0)
    }

    [Fact]
    public void DeriveAndCommit_MatchesSeededFisherYates()
    {
        List<string> ids = Enumerable.Range(0, 20).Select(i => i.ToString()).ToList();
        List<string> expected = ExpectedSeededShuffle(ids);

        _manager.CommitShuffledQueue("dev", _manager.DeriveShuffledQueue(ids, new Random(42)));
        DeviceQueue q = _manager.GetOrCreateQueue("dev");

        Assert.Equal(expected, q.ItemIds);
        Assert.Equal(ids, q.OriginalItemIds);
        Assert.NotEqual(ids[0], q.ItemIds[0]);   // position 0 changed, the FR's core requirement
    }

    [Fact]
    public void DeriveAndCommit_SmallQueue_StillSetsState_PreservesItems()
    {
        var ids = new List<string> { "a", "b" };
        _manager.CommitShuffledQueue("dev", _manager.DeriveShuffledQueue(ids, new Random(1)));

        DeviceQueue q = _manager.GetOrCreateQueue("dev");

        Assert.Equal("Shuffle", q.PlaybackOrder);
        Assert.NotNull(q.OriginalItemIds);
        Assert.Equal(ids, q.OriginalItemIds);
        Assert.Equal(2, q.ItemIds.Count);
    }

    [Fact]
    public void DeriveAndCommit_PreservesItemPositionStateAcrossReset()
    {
        _manager.SetQueue("dev", new List<string> { "a", "b", "c" }, 0);
        _manager.GetOrCreateQueue("dev").ItemPositions["a"] = new ItemPositionRecord { Ticks = 1234L };

        _manager.CommitShuffledQueue("dev", _manager.DeriveShuffledQueue(new List<string> { "a", "b", "c" }, new Random(9)));

        DeviceQueue q = _manager.GetOrCreateQueue("dev");
        Assert.Equal(1234L, q.ItemPositions["a"].Ticks);
    }

    // =====================================================================
    // DeriveShuffledQueue / CommitShuffledQueue split pins (JF-713
    // derive-then-commit; the tests above drive the two as a pair)
    // =====================================================================

    /// <summary>
    /// JF-713: the derive step produces the seeded Fisher-Yates order, stores
    /// NOTHING (the device-queue dictionary stays empty), and hands the caller
    /// both the shuffled order and the pre-shuffle snapshot.
    /// </summary>
    [Fact]
    public void DeriveShuffledQueue_MatchesSeededFisherYates_NothingStored()
    {
        List<string> ids = Enumerable.Range(0, 20).Select(i => i.ToString()).ToList();
        List<string> expected = ExpectedSeededShuffle(ids);

        PendingShuffledQueue pending = _manager.DeriveShuffledQueue(ids, new Random(42));

        Assert.Equal(expected, pending.ShuffledItemIds);
        Assert.Equal(expected[0], pending.FirstItemId);
        Assert.Equal(ids, pending.OriginalItemIds);   // pre-shuffle order snapshotted
        Assert.NotEqual(ids[0], pending.ShuffledItemIds[0]);   // position 0 changed (random first track)

        // Derivation alone writes no queue: the playlist shuffle arm derives BEFORE
        // the launch build and commits only on success (JF-713).
        Assert.Equal(0, _manager.ActiveQueueCount);
    }

    /// <summary>
    /// JF-713: the commit step stores the snapshot VERBATIM. Committing the same
    /// snapshot twice yields identical orders on both devices: the snapshot
    /// answer to the old in-code objection (shuffling AGAIN at commit would
    /// re-shuffle and disagree with the stored order). The stored queues own
    /// DEFENSIVE COPIES (the code-review aliasing finding): a second commit and
    /// any later in-place queue mutation cannot reach through the snapshot.
    /// </summary>
    [Fact]
    public void CommitShuffledQueue_StoresSnapshotVerbatim_NeverReshuffles()
    {
        List<string> ids = Enumerable.Range(0, 20).Select(i => i.ToString()).ToList();
        PendingShuffledQueue pending = _manager.DeriveShuffledQueue(ids, new Random(42));
        List<string> snapshotBefore = pending.ShuffledItemIds.ToList();

        DeviceQueue q1 = _manager.CommitShuffledQueue("dev-a", pending);
        DeviceQueue q2 = _manager.CommitShuffledQueue("dev-b", pending);

        Assert.Equal("Shuffle", q1.PlaybackOrder);
        Assert.Equal(0, q1.CurrentIndex);
        Assert.Equal(snapshotBefore, q1.ItemIds);            // the snapshot's order, not a re-derivation
        Assert.Equal(ids, q1.OriginalItemIds);
        Assert.Equal(q1.ItemIds, q2.ItemIds);                // a second commit of the same snapshot cannot re-shuffle

        // No aliasing (the code-review failure scenario): an AddToQueue on dev-a
        // mutates only dev-a's copy, never dev-b's queue...
        _manager.Enqueue("dev-a", Guid.NewGuid(), DeviceQueueManager.QueueInsertPlacement.End);
        Assert.Equal(snapshotBefore, q2.ItemIds);
        // ...and the commit does not mutate the snapshot it stored from.
        Assert.Equal(snapshotBefore, pending.ShuffledItemIds);
        Assert.Equal(ids, pending.OriginalItemIds);
    }

    /// <summary>
    /// JF-713 (the JF-712 PendingContinuation structural-guard idiom): a snapshot
    /// with an empty shuffled list is a derive-site bug; <see cref="PendingShuffledQueue.FirstItemId"/>
    /// fails with the contract named instead of a distant index error.
    /// </summary>
    [Fact]
    public void PendingShuffledQueue_EmptyList_FirstItemIdThrowsContract()
    {
        var pending = new PendingShuffledQueue(new List<string>(), new List<string>());

        var ex = Record.Exception(() => pending.FirstItemId);

        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("JF-713", ex.Message, StringComparison.Ordinal);
    }

    // =====================================================================
    // Launch-scope trim pins (JF-723: the derive-to-commit window's fresh entry
    // is never its own trim's evictee; MaxLaunchBaseEntries cap pressure)
    // =====================================================================

    /// <summary>
    /// JF-723 pin: the entry <see cref="DeviceQueueManager.RecordLaunchBase"/> just
    /// wrote is NEVER the evictee of that same call's trim, even at full cap
    /// pressure. Seeded shape (<see cref="SeedQueuedScopeResidents"/> with "N"
    /// membership, which matches the map keys per the documented
    /// <c>TrimPositionMap</c> contract): every resident is queued, so the only
    /// evictable key at this cap pressure is the fresh one, which is precisely the
    /// eviction the guard forbids. The fresh launch carries the nonzero base and
    /// non-identity rate whose silent loss JF-723 files (reads base 0 / rate
    /// identity at every reader). The window narrative lives on
    /// <c>TrimLaunchBaseIfNeeded</c>'s doc.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_NonZeroBaseEntry_SurvivesOwnTrimAtQueuedCapPressure()
    {
        SeedQueuedScopeResidents("dev-jf723", DeviceQueueManager.MaxLaunchBaseEntries, "N");

        string freshId = Guid.NewGuid().ToString();
        long baseMs = MinutesToMs(20);
        _manager.RecordLaunchBase("dev-jf723", freshId, baseMs, enqueued: false, ratePerMille: 1500);

        (long? recordedBase, int? recordedRate) = _manager.GetActiveLaunchScope("dev-jf723", freshId);
        Assert.Equal(baseMs, recordedBase);
        Assert.Equal(1500, recordedRate);
    }

    /// <summary>
    /// JF-723 guard scope: the exemption belongs to the entry recorded in the SAME
    /// call only. The previous launch's entry (protected while it was fresh) is an
    /// ordinary aged entry at the NEXT launch's trim: with the map pinned over cap
    /// by queued residents, the next fresh launch evicts it. The trim keeps
    /// trimming; the guard never disables it. JF-739: "aged" now means past the
    /// freshness window too, and the pin proves that expiry with the rule ON (a
    /// fake clock advanced past the window before the next launch), rather than
    /// disabling the mechanism; the sibling pins below prove the within-window
    /// half.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_PreviousFreshEntry_IsEvictedByTheNextLaunchAtCapPressure()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fake);
        SeedQueuedScopeResidents("dev-jf723-aging", DeviceQueueManager.MaxLaunchBaseEntries, "N");

        string firstFreshId = Guid.NewGuid().ToString();
        long firstBaseMs = MinutesToMs(5);
        _manager.RecordLaunchBase("dev-jf723-aging", firstFreshId, firstBaseMs, enqueued: false);

        // While fresh: present (the JF-723 guard's own claim, re-asserted on the aging path).
        Assert.Equal(firstBaseMs, _manager.GetActiveLaunchScope("dev-jf723-aging", firstFreshId).BaseMs);

        // The clock crosses the freshness window: the first entry's stamp expires,
        // rule ON, so the next launch's trim may evict it again.
        fake.Advance(DeviceQueueManager.RecentRecordFreshnessWindow.Add(TimeSpan.FromSeconds(1)));

        string secondFreshId = Guid.NewGuid().ToString();
        _manager.RecordLaunchBase("dev-jf723-aging", secondFreshId, 0, enqueued: false);

        Assert.Null(_manager.GetActiveLaunchScope("dev-jf723-aging", firstFreshId).BaseMs);
        Assert.Equal(0, _manager.GetActiveLaunchScope("dev-jf723-aging", secondFreshId).BaseMs);
    }

    /// <summary>
    /// JF-738 pin (the FLIPPED characterization: green-on-arrival evidence of the
    /// format mismatch until the JF-738 fix, red the moment the membership set
    /// went through NormalizeToMapKeyFormat, now pinning the RESTORED contract):
    /// production <see cref="DeviceQueueManager.SetQueue"/> callers store DASHED
    /// <c>Guid.ToString()</c> ids while the four launch-scope maps are keyed "N",
    /// and the trim's membership set re-keys the queue ids to "N", so a QUEUED
    /// resident's entry is protected at cap pressure. Signature asserted: at cap
    /// pressure (every resident queued) a non-queued launch evicts nothing
    /// queued, the fresh non-queued entry survives its own trim via the JF-723
    /// freshness guard, and the NEXT launch ages it into the evictee (the trim
    /// still trims; membership never disables it).
    /// DETERMINISM: order-independent, unlike the characterization it replaced
    /// (residents are excluded from eviction by membership, not enumeration
    /// order, and the aging step's only evictable candidate is the single aged
    /// non-queued entry). JF-739: the aging half proves expiry with the rule ON
    /// (a fake clock advanced past the freshness window before the second
    /// launch), rather than disabling the mechanism; the within-window sibling
    /// half is pinned separately below.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_DashedQueueMembership_QueuedSeedsSurviveAndAgedNonQueuedEntryIsEvicted_JF738()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fake);
        List<string> queuedIds = SeedQueuedScopeResidents("dev-jf738", DeviceQueueManager.MaxLaunchBaseEntries, "D");

        // The first non-queued launch pushes the map over cap: every resident is
        // membership-protected (the dashed queue ids match the "N" map keys through
        // the normalization) and the fresh entry carries the JF-723 guard.
        string firstVictimId = Guid.NewGuid().ToString();
        _manager.RecordLaunchBase("dev-jf738", firstVictimId, 0, enqueued: false);

        // The FLIP (pre-fix exactly inverted: the first QUEUED seed was the
        // evictee and the non-queued 201st record survived): every seeded
        // resident keeps its entry, and the fresh non-queued entry survives its
        // own trim (the JF-723 guard, not membership).
        Assert.All(queuedIds, id => Assert.True(_manager.GetActiveLaunchScope("dev-jf738", id).BaseMs.HasValue));
        Assert.NotNull(_manager.GetActiveLaunchScope("dev-jf738", firstVictimId).BaseMs);

        // The clock crosses the freshness window: the first victim's stamp
        // expires (rule ON), so the next launch ages it: no longer fresh, still
        // non-queued, the trim's evictee.
        fake.Advance(DeviceQueueManager.RecentRecordFreshnessWindow.Add(TimeSpan.FromSeconds(1)));

        string secondVictimId = Guid.NewGuid().ToString();
        _manager.RecordLaunchBase("dev-jf738", secondVictimId, 0, enqueued: false);

        Assert.Null(_manager.GetActiveLaunchScope("dev-jf738", firstVictimId).BaseMs);
        Assert.NotNull(_manager.GetActiveLaunchScope("dev-jf738", secondVictimId).BaseMs);
        Assert.All(queuedIds, id => Assert.True(_manager.GetActiveLaunchScope("dev-jf738", id).BaseMs.HasValue));
    }

    /// <summary>
    /// JF-738 helper pin: <see cref="DeviceQueueManager.NormalizeToMapKeyFormat(IEnumerable{string})"/>
    /// re-keys every parseable GUID (the dashed production ItemIds format, "N",
    /// brace formats) into the bounded maps' "N" key format and passes non-GUID
    /// entries through raw, so a non-GUID map key still compares equal to itself.
    /// </summary>
    [Fact]
    public void NormalizeToMapKeyFormat_RekeysAnyGuidFormatToN_PassesNonGuidRaw()
    {
        Guid id = Guid.NewGuid();

        List<string> normalized = DeviceQueueManager.NormalizeToMapKeyFormat(
            new[] { id.ToString(), id.ToString("N"), id.ToString("B"), "not-a-guid" }).ToList();

        Assert.Equal(
            new[] { id.ToString("N"), id.ToString("N"), id.ToString("N"), "not-a-guid" },
            normalized);
    }

    /// <summary>
    /// JF-741 structural pin, DeviceQueueManager side (the tracker twin lives in
    /// AudiobookPositionTrackerTests): the enumerable overload delegates per
    /// element to the single-string core and carries no parse of its own, so
    /// re-inlining the parse-or-raw expression here (what a future /simplify
    /// pass would write for a one-line wrapper) reds both legs and the two-copy
    /// state JF-741 closed cannot return silently on THIS side either. The type's
    /// OTHER Guid.TryParse sites (RecordLaunchBase and friends) are
    /// parse-and-reject gates feeding Guid-typed ToString("N") writes, a
    /// different rule, and are deliberately outside this pin's scope. The
    /// overload is an ITERATOR: its own body only allocates the compiler
    /// generated state machine, and both the delegation call and any re-inlined
    /// parse compile onto that machine's MoveNext, so the scan attributes the
    /// machine to the overload by the scanner's own naming convention
    /// (<c>&lt;NormalizeToMapKeyFormat&gt;d__N</c>).
    /// </summary>
    [Fact]
    public void NormalizeToMapKeyFormat_EnumerableDelegatesToCore_NoInlineParseCopy_JF741()
    {
        MethodInfo? enumerable = typeof(DeviceQueueManager).GetMethod(
            "NormalizeToMapKeyFormat",
            BindingFlags.NonPublic | BindingFlags.Static,
            binder: null,
            types: new[] { typeof(IEnumerable<string>) },
            modifiers: null);
        Assert.True(
            enumerable != null,
            "NormalizeToMapKeyFormat(IEnumerable<string>) must still exist (this pin's lookup target)");

        Module module = typeof(DeviceQueueManager).Module;
        var overloadBodies = new List<MethodBase> { enumerable };
        foreach (Type nested in typeof(DeviceQueueManager).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (IlCallScanner.ExtractCompilerGeneratedOwner(nested.Name) == "NormalizeToMapKeyFormat")
            {
                overloadBodies.AddRange(IlCallScanner.DeclaredCallableMethods(nested));
            }
        }

        foreach (MethodBase body in overloadBodies)
        {
            Assert.False(
                IlCallScanner.CallsNamedMethod(body, module, "TryParse", typeof(Guid)),
                $"{body.Name} must not call Guid.TryParse: the enumerable overload delegates per element to NormalizeToMapKeyFormat(string) (JF-741)");
        }

        Assert.True(
            overloadBodies.Any(body => IlCallScanner.CallsNamedMethod(body, module, "NormalizeToMapKeyFormat", typeof(DeviceQueueManager))),
            "The enumerable overload (its body or its iterator state machine) must call the single-string core NormalizeToMapKeyFormat(string)");
    }

    /// <summary>
    /// JF-723 pin, ENQUEUED arm: the guard protects a freshly-written PENDING pair
    /// (the pending scope write) exactly like the active one; a regression that
    /// drops the exemption from only the pending-map trim reds here. The residents
    /// are seeded as PENDING entries so the pending map sits at the cap and the
    /// fresh enqueued record actually crosses it (the trim's count gate is an OR
    /// across the two scope maps). The pending entry is observed through its promotion
    /// (the only public read path): after
    /// <see cref="DeviceQueueManager.PromotePendingLaunchBase"/> the ACTIVE scope
    /// must carry the recorded base and rate. Without the guard, the fresh pending
    /// pair is the only evictable key at this cap pressure and dies mid-window, so
    /// the promotion no-ops and the scope reads empty.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_EnqueuedFreshPair_SurvivesOwnTrimAndPromotesAtQueuedCapPressure()
    {
        SeedQueuedScopeResidents("dev-jf723-pending", DeviceQueueManager.MaxLaunchBaseEntries, "N", enqueued: true);

        string freshId = Guid.NewGuid().ToString();
        long baseMs = MinutesToMs(9);
        _manager.RecordLaunchBase("dev-jf723-pending", freshId, baseMs, enqueued: true, ratePerMille: 750);

        _manager.PromotePendingLaunchBase("dev-jf723-pending", freshId);

        (long? recordedBase, int? recordedRate) = _manager.GetActiveLaunchScope("dev-jf723-pending", freshId);
        Assert.Equal(baseMs, recordedBase);
        Assert.Equal(750, recordedRate);
    }

    /// <summary>
    /// JF-723 pin (the saturated-churn shape; seeded under the JF-738 mismatch and
    /// kept verbatim after the JF-738 fix, where the same seeding still exercises
    /// the guard through the disjoint-membership route): with NO map key in the
    /// queue's membership, a saturated map churns by slot order, and a fresh
    /// insert that reuses the just-freed lowest slot is evicted by its OWN
    /// record's trim (the 201st record frees the oldest slot; the next insert lands
    /// there and becomes the oldest occupied entry). That self-evicted entry is the
    /// launch-scope record of the track the device is about to play; the guard must
    /// keep it observable. DETERMINISM NOTE: this pin rests on .NET Dictionary
    /// enumeration and free-list slot reuse (implementation details the production
    /// trim already relies on for its "oldest" semantics); a BCL change there
    /// degrades this pin to vacuously green rather than red, and the
    /// format-independent anchors for the guard are the two queued-cap-pressure
    /// pins above (active and enqueued). JF-739: the fake clock advances past the
    /// freshness window between records, so the mid-loop trims keep evicting
    /// (slot churn, rule ON) and the pin keeps exercising the freshKey GUARD
    /// under slot reuse rather than vacuously riding the freshness stamps.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_SaturatedMapFreshInsert_SurvivesOwnTrimUnderDashedMembership()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fake);

        // Old-queue membership (dashed, production format), no scope entries tied to it.
        _manager.SetQueue("dev-jf723-sat", Enumerable.Range(0, DeviceQueueManager.MaxLaunchBaseEntries).Select(_ => Guid.NewGuid().ToString()).ToList(), currentIndex: 0);

        // Cap-filling distinct previously-launched items (no trim fires at count <= cap);
        // each step crosses the freshness window so the NEXT record's trim sees every
        // earlier entry as expired.
        TimeSpan windowPlus = DeviceQueueManager.RecentRecordFreshnessWindow.Add(TimeSpan.FromSeconds(1));
        foreach (int i in Enumerable.Range(0, DeviceQueueManager.MaxLaunchBaseEntries))
        {
            _manager.RecordLaunchBase("dev-jf723-sat", Guid.NewGuid().ToString(), 0, enqueued: false);
            fake.Advance(windowPlus);
        }

        // The 201st distinct launch: pushes the map over cap, its trim frees the oldest slot.
        _manager.RecordLaunchBase("dev-jf723-sat", Guid.NewGuid().ToString(), 0, enqueued: false);

        // The fresh nonzero-base launch lands in the freed slot; its own trim must not evict it.
        string freshId = Guid.NewGuid().ToString();
        long baseMs = MinutesToMs(20);
        _manager.RecordLaunchBase("dev-jf723-sat", freshId, baseMs, enqueued: false, ratePerMille: 1500);

        (long? recordedBase, int? recordedRate) = _manager.GetActiveLaunchScope("dev-jf723-sat", freshId);
        Assert.Equal(baseMs, recordedBase);
        Assert.Equal(1500, recordedRate);
    }

    /// <summary>
    /// JF-739 pin (the launch-scope arm, the derive-to-commit sibling): seeded
    /// queued-cap-pressure on the OLD queue (dashed ids, the production format),
    /// the play path's launch record F (nonzero base + non-identity rate, the
    /// JF-723 silent-loss shape) survives its OWN trim, then a SIBLING
    /// <see cref="DeviceQueueManager.RecordLaunchBase"/> interleaves BEFORE the
    /// queue commit (a PlaybackNearlyFinished enqueue or a queue-editing launch
    /// on another thread; F's item is still absent from the STORED queue, so
    /// membership does not reach it, and the sibling's trim exempts only ITS
    /// key). Pre-fix a DETERMINISTIC eviction: F was the only non-queued key and
    /// the sibling trim needed one removal. The freshness stamp must keep F
    /// observable through the sibling's trim AND the commit that follows
    /// (SetQueue of the queue that finally contains F's item). The fake clock
    /// stays FROZEN: everything the pin drives happens inside the window, so no
    /// stamp may expire under it.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_SiblingRecordInDeriveToCommitWindow_FreshEntrySurvivesToCommit_JF739()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fake);
        SeedQueuedScopeResidents("dev-jf739", DeviceQueueManager.MaxLaunchBaseEntries, "D");

        string freshId = Guid.NewGuid().ToString();
        long baseMs = MinutesToMs(20);
        _manager.RecordLaunchBase("dev-jf739", freshId, baseMs, enqueued: false, ratePerMille: 1500);

        // F survives its own trim (the JF-723 identity guard).
        Assert.Equal(baseMs, _manager.GetActiveLaunchScope("dev-jf739", freshId).BaseMs);

        // The sibling, inside the window, before any commit.
        string siblingId = Guid.NewGuid().ToString();
        _manager.RecordLaunchBase("dev-jf739", siblingId, 0, enqueued: false);

        Assert.Equal(baseMs, _manager.GetActiveLaunchScope("dev-jf739", freshId).BaseMs);
        Assert.Equal(1500, _manager.GetActiveLaunchScope("dev-jf739", freshId).RatePerMille);
        Assert.NotNull(_manager.GetActiveLaunchScope("dev-jf739", siblingId).BaseMs);

        // The commit lands (the play path's SetQueue/CommitShuffledQueue): F's
        // item finally queued, and the scope it kept through the window is the
        // one the playback events compose against.
        _manager.SetQueue("dev-jf739", new List<string> { freshId, siblingId }, 0);
        Assert.Equal(baseMs, _manager.GetActiveLaunchScope("dev-jf739", freshId).BaseMs);
        Assert.Equal(1500, _manager.GetActiveLaunchScope("dev-jf739", freshId).RatePerMille);
    }

    /// <summary>
    /// JF-739 pin (the ENQUEUED arm): the sibling trim's pressure can come from
    /// the OTHER map family (the trim's count gate is an OR across the four
    /// maps), so a fresh PENDING pair must survive a sibling ACTIVE record in
    /// the window too. Seeded pending residents pin the pending maps at cap;
    /// F's enqueued record crosses them; the sibling's ACTIVE record trips the
    /// shared gate, and its trim would evict F's pending pair pre-fix (F
    /// non-queued, only the sibling's key exempt). Observed through the
    /// promotion (the only public read path; the JF-723 enqueued pin's route).
    /// The fake clock stays FROZEN (within-window determinism). The seeded
    /// pending residents are asserted too (GM-F2): the sibling's trim must not
    /// have bought F's survival by evicting a resident.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_EnqueuedFreshPair_SurvivesSiblingActiveTrimInWindow_JF739()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fake);
        List<string> queuedIds = SeedQueuedScopeResidents("dev-jf739-pend", DeviceQueueManager.MaxLaunchBaseEntries, "D", enqueued: true);

        string freshId = Guid.NewGuid().ToString();
        long baseMs = MinutesToMs(9);
        _manager.RecordLaunchBase("dev-jf739-pend", freshId, baseMs, enqueued: true, ratePerMille: 750);

        // A sibling launch on the ACTIVE family; the shared OR gate fires its trim.
        string siblingId = Guid.NewGuid().ToString();
        _manager.RecordLaunchBase("dev-jf739-pend", siblingId, 0, enqueued: false);

        // Every seeded pending resident survived the sibling's trim (GM-F2; the
        // pending map has no public reader, so the pin reads the queue store
        // directly, the EventHandlerTests JF-738 idiom).
        DeviceQueue queue = _manager.GetQueue("dev-jf739-pend")!;
        Assert.All(queuedIds, id => Assert.True(queue.PendingLaunchScopes.ContainsKey(Guid.Parse(id).ToString("N"))));

        _manager.PromotePendingLaunchBase("dev-jf739-pend", freshId);

        (long? recordedBase, int? recordedRate) = _manager.GetActiveLaunchScope("dev-jf739-pend", freshId);
        Assert.Equal(baseMs, recordedBase);
        Assert.Equal(750, recordedRate);
    }

    /// <summary>
    /// JF-739 pin (gate-marker GM-F1, the replace-then-promote arm): the
    /// promotion is the launch family's THIRD bounded-map write, and it fires
    /// LONG after the enqueue's stamp expired. Seeded queued-cap-pressure, E
    /// enqueued (stamped), the clock crosses the window, the queue is REPLACED
    /// with the same residents (E's pending pair carried by
    /// CopySurvivingStores, E's id absent from it), PlaybackStarted promotes
    /// E, and a sibling launch trims at cap pressure. Without the promote's
    /// stamp the just-promoted ACTIVE scope is non-queued and the sibling
    /// deterministically evicts it (the JF-723 silent-loss class: base/rate
    /// gone while the stream plays). Asserted: E's promoted scope survives
    /// with its base and rate, every resident survives, the sibling is
    /// recorded.
    /// </summary>
    [Fact]
    public void PromotePendingLaunchBase_AfterQueueReplace_SurvivesSiblingTrimInWindow_JF739()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fake);
        List<string> queuedIds = SeedQueuedScopeResidents("dev-jf739-promo", DeviceQueueManager.MaxLaunchBaseEntries, "D");

        string enqueuedId = Guid.NewGuid().ToString();
        long baseMs = MinutesToMs(11);
        _manager.RecordLaunchBase("dev-jf739-promo", enqueuedId, baseMs, enqueued: true, ratePerMille: 750);

        // The enqueue-then-start gap: the enqueue's stamp expires, then the
        // play path's commit replaces the queue WITHOUT the enqueued item.
        fake.Advance(DeviceQueueManager.RecentRecordFreshnessWindow.Add(TimeSpan.FromSeconds(1)));
        _manager.SetQueue("dev-jf739-promo", queuedIds, 0);

        // PlaybackStarted promotes the carried-over pending pair to active.
        _manager.PromotePendingLaunchBase("dev-jf739-promo", enqueuedId);

        // The sibling launch, inside the promote's window.
        string siblingId = Guid.NewGuid().ToString();
        _manager.RecordLaunchBase("dev-jf739-promo", siblingId, 0, enqueued: false);

        (long? promotedBase, int? promotedRate) = _manager.GetActiveLaunchScope("dev-jf739-promo", enqueuedId);
        Assert.Equal(baseMs, promotedBase);
        Assert.Equal(750, promotedRate);
        Assert.NotNull(_manager.GetActiveLaunchScope("dev-jf739-promo", siblingId).BaseMs);
        Assert.All(queuedIds, id => Assert.True(_manager.GetActiveLaunchScope("dev-jf739-promo", id).BaseMs.HasValue));
    }

    /// <summary>
    /// JF-739 pin (the position-store arm, DoD #2): the same sibling shape on
    /// ItemPositionState. Two stops on one device; at queued cap pressure the
    /// first stop's fresh entry is the only non-queued key, and the sibling
    /// stop's trim evicts it pre-fix, losing the JF-581 resume seed the store
    /// exists to hold. The stop-path write-then-trim is
    /// <see cref="DeviceQueueManager.RecordStoppedPositionAndTrim"/> (the
    /// JF-738 fresh-entry guard covers only the entry's OWN trim); the
    /// freshness stamp must keep the first entry through the sibling's trim.
    /// Seeding is direct (the shared SeedStoredPosition helper and the
    /// EventHandlerTests JF-738 pin idiom) so the seeds themselves carry no
    /// stamps, and the fake clock stays FROZEN (within-window determinism).
    /// </summary>
    [Fact]
    public void RecordStoppedPositionAndTrim_SiblingStopInWindow_FreshPositionSurvives_JF739()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fake);
        DeviceQueue queue = _manager.GetOrCreateQueue("dev-jf739-pos");
        List<Guid> residentIds = Enumerable.Range(0, DeviceQueueManager.MaxItemPositionStateEntries)
            .Select(_ => Guid.NewGuid()).ToList();
        queue.ItemIds = residentIds.Select(g => g.ToString()).ToList();
        foreach (Guid id in residentIds)
        {
            SeedStoredPosition("dev-jf739-pos", id, 1234);
        }

        Guid firstId = Guid.NewGuid();
        long firstTicks = TimeSpan.FromMinutes(3).Ticks;
        _manager.RecordStoppedPositionAndTrim("dev-jf739-pos", queue, firstId, firstTicks, bookShaped: null);

        // Survives its own trim (the JF-738 fresh-entry guard).
        Assert.Equal(firstTicks, _manager.GetStoredPositionTicks("dev-jf739-pos", firstId.ToString()));

        // The sibling stop, inside the window.
        Guid siblingId = Guid.NewGuid();
        long siblingTicks = TimeSpan.FromMinutes(4).Ticks;
        _manager.RecordStoppedPositionAndTrim("dev-jf739-pos", queue, siblingId, siblingTicks, bookShaped: null);

        Assert.Equal(firstTicks, _manager.GetStoredPositionTicks("dev-jf739-pos", firstId.ToString()));
        Assert.Equal(siblingTicks, _manager.GetStoredPositionTicks("dev-jf739-pos", siblingId.ToString()));
        Assert.All(residentIds, id => Assert.Equal((long?)1234, _manager.GetStoredPositionTicks("dev-jf739-pos", id.ToString())));
    }

    // =====================================================================
    // Position kind stamps (JF-812: the JF-797 deep-resume valve's discriminator)
    // =====================================================================

    /// <summary>
    /// JF-812 tightening pin: a store holding ONLY song-shaped entries (each
    /// stamped Other at write time) does NOT release the deep-resume valve. The
    /// pre-JF-812 valve keyed on any positive entry, so a household that had
    /// played any song held a permanently-true valve and every first-ever
    /// multi-page book ask paid the unconditional unpaged fetch.
    /// </summary>
    [Fact]
    public void HasAnyBookShapedStoredPosition_SongShapedOnlyStore_IsFalse()
    {
        DeviceQueue queue = _manager.GetOrCreateQueue("dev-kinds");
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, Guid.NewGuid(), TimeSpan.FromMinutes(1).Ticks, bookShaped: false);
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, Guid.NewGuid(), TimeSpan.FromMinutes(2).Ticks, bookShaped: false);

        Assert.False(_manager.HasAnyBookShapedStoredPosition("dev-kinds"));
    }

    /// <summary>
    /// JF-812 release pin: a book-stamped entry still releases the valve (the
    /// JF-581 write-loss shape stays covered for stores written since the kind
    /// stamps landed).
    /// </summary>
    [Fact]
    public void HasAnyBookShapedStoredPosition_BookStampedEntry_IsTrue()
    {
        DeviceQueue queue = _manager.GetOrCreateQueue("dev-kinds");
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, Guid.NewGuid(), TimeSpan.FromMinutes(3).Ticks, bookShaped: true);

        Assert.True(_manager.HasAnyBookShapedStoredPosition("dev-kinds"));
    }

    /// <summary>
    /// JF-812 kindless-legacy pin (the deliberate semantics): an entry with NO
    /// kind stamp (a pre-JF-812 store, or a write whose item could not be
    /// resolved) still releases the valve. Old stores' book positions must keep
    /// the JF-581 guarantee, and the ambiguity of a missing stamp resolves toward
    /// the resume.
    /// </summary>
    [Fact]
    public void HasAnyBookShapedStoredPosition_KindlessLegacyEntry_IsTrue()
    {
        // Direct seed (the SeedStoredPosition idiom): a pre-JF-812 entry carries
        // no kind stamp by construction.
        Guid itemId = Guid.NewGuid();
        SeedStoredPosition("dev-kinds", itemId, TimeSpan.FromMinutes(4).Ticks);

        Assert.True(_manager.HasAnyBookShapedStoredPosition("dev-kinds"));
    }

    /// <summary>
    /// JF-812 code-review F2 pin: a re-stop whose item resolution fails (null
    /// kind) keeps the entry's earlier truthful stamp; the doc-promised
    /// preservation clause ("a failed lookup is not evidence the item changed
    /// kind") is pinned behavior, not comment.
    /// </summary>
    [Fact]
    public void RecordStoppedPositionAndTrim_UnresolvedReStop_KeepsEarlierTruthfulKindStamp()
    {
        Guid itemId = Guid.NewGuid();
        DeviceQueue queue = _manager.GetOrCreateQueue("dev-kinds");
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, itemId, TimeSpan.FromMinutes(3).Ticks, bookShaped: true);

        // The transient-resolution re-stop: the position updates, the stamp
        // survives it.
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, itemId, TimeSpan.FromMinutes(4).Ticks, bookShaped: null);

        // JF-860: ticks and stamp are ONE record now; both assertions read the
        // same entry, so the pair cannot drift apart in storage.
        Assert.Equal(TimeSpan.FromMinutes(4).Ticks, queue.ItemPositions[itemId.ToString("N")].Ticks);
        Assert.Equal(DeviceQueueManager.PositionKindBook, queue.ItemPositions[itemId.ToString("N")].Kind);
        Assert.Equal(TimeSpan.FromMinutes(4).Ticks, _manager.GetStoredPositionTicks("dev-kinds", itemId.ToString()));
    }

    /// <summary>
    /// JF-812 mixed pin: one song-shaped entry does not mask a book-shaped
    /// sibling; the valve is an any-predicate over releasable entries.
    /// </summary>
    [Fact]
    public void HasAnyBookShapedStoredPosition_MixedStore_ReleasesOnTheBookEntry()
    {
        DeviceQueue queue = _manager.GetOrCreateQueue("dev-kinds");
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, Guid.NewGuid(), TimeSpan.FromMinutes(1).Ticks, bookShaped: false);
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, Guid.NewGuid(), TimeSpan.FromMinutes(2).Ticks, bookShaped: true);

        Assert.True(_manager.HasAnyBookShapedStoredPosition("dev-kinds"));
    }

    /// <summary>
    /// JF-812/JF-860 round-trip pin for the NEW shape: records (ticks + kind,
    /// and a kindless null-kind entry preserved as null) survive the
    /// persist/reload cycle (Dispose flushes, a fresh manager on the same dir
    /// reloads), so the valve discriminates after a restart too, and the
    /// written file carries the NEW member only (the legacy
    /// itemPositionState/itemPositionKinds members are gone from the persisted
    /// shape; the next load needs no fold).
    /// </summary>
    [Fact]
    public void RecordStoppedPositionAndTrim_KindStampsRoundTripThroughDisk()
    {
        Guid bookId = Guid.NewGuid();
        Guid songId = Guid.NewGuid();
        Guid kindlessId = Guid.NewGuid();
        DeviceQueue queue = _manager.GetOrCreateQueue("dev-kinds");
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, bookId, TimeSpan.FromMinutes(3).Ticks, bookShaped: true);
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, songId, TimeSpan.FromMinutes(1).Ticks, bookShaped: false);

        // The designed kindless shape (an unresolved write's product): it must
        // round-trip as null Kind, not silently gain a stamp on disk.
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, kindlessId, TimeSpan.FromMinutes(2).Ticks, bookShaped: null);
        _manager.Dispose();
        string fileText = File.ReadAllText(Path.Combine(_tempDir, "queue_dev-kinds.json"));

        // The persisted shape: the NEW member, none of the legacy parallel pair.
        Assert.Contains("\"itemPositions\":", fileText, StringComparison.Ordinal);
        Assert.DoesNotContain("itemPositionState", fileText, StringComparison.Ordinal);
        Assert.DoesNotContain("itemPositionKinds", fileText, StringComparison.Ordinal);
        Assert.Null(JsonSerializer.Deserialize<DeviceQueue>(fileText, DeviceQueueManager.JsonOptions)!.LegacyAndUnknownMembers);

        using var reloaded = new DeviceQueueManager(_tempDir, _logger);
        DeviceQueue reloadedQueue = reloaded.GetOrCreateQueue("dev-kinds");
        Assert.Equal(DeviceQueueManager.PositionKindBook, reloadedQueue.ItemPositions[bookId.ToString("N")].Kind);
        Assert.Equal(DeviceQueueManager.PositionKindOther, reloadedQueue.ItemPositions[songId.ToString("N")].Kind);
        Assert.Null(reloadedQueue.ItemPositions[kindlessId.ToString("N")].Kind);
        Assert.True(reloaded.HasAnyBookShapedStoredPosition("dev-kinds"));

        // The song-only shape must ALSO discriminate after the reload (both
        // stamps truly persisted, not just the book one): drop the book entry
        // and the KINDLESS entry (which conservatively releases the valve by
        // design, so it must not sit in the store under test) and only the
        // Other-stamped song remains.
        reloadedQueue.ItemPositions.Remove(bookId.ToString("N"));
        reloadedQueue.ItemPositions.Remove(kindlessId.ToString("N"));
        Assert.False(reloaded.HasAnyBookShapedStoredPosition("dev-kinds"));
    }

    /// <summary>
    /// JF-812/JF-860 backward-compat pin, OLD file folds to the NEW shape: a
    /// pre-JF-812 queue file (positions persisted with no itemPositionKinds
    /// member) loads with its entries folded as KINDLESS records (null Kind, the
    /// designed state) whose ticks stay readable, and the entries still release
    /// the valve (today's behavior for existing stores).
    /// </summary>
    [Fact]
    public void LoadAllFromDisk_PreJf812QueueFile_KindlessEntriesStillReleaseValve()
    {
        Guid songId = Guid.NewGuid();
        // A pre-JF-812 file: camelCase members, no itemPositionKinds property.
        File.WriteAllText(
            Path.Combine(_tempDir, "queue_dev-legacy.json"),
            "{\"itemPositionState\":{\"" + songId.ToString("N") + "\":" + TimeSpan.FromMinutes(1).Ticks + "}}");
        _manager.Dispose();

        using var reloaded = new DeviceQueueManager(_tempDir, _logger);
        DeviceQueue legacyQueue = reloaded.GetOrCreateQueue("dev-legacy");
        Assert.Null(legacyQueue.ItemPositions[songId.ToString("N")].Kind);
        Assert.Equal(TimeSpan.FromMinutes(1).Ticks, reloaded.GetStoredPositionTicks("dev-legacy", songId.ToString()));
        Assert.True(reloaded.HasAnyBookShapedStoredPosition("dev-legacy"));
    }

    /// <summary>
    /// JF-860 migration pin, a JF-812-era file (BOTH legacy parallel members)
    /// folds with the PAIRS INTACT: every position key becomes ONE record
    /// carrying its kind when the kind map names it (Book and Other alike),
    /// a position with no kind entry folds KINDLESS (null Kind), an orphan kind
    /// (a kind key with NO position key, the old subset invariant's forbidden
    /// direction a torn file could carry) is DROPPED rather than resurrected,
    /// and a torn number entry (does not parse as a whole long) is skipped with
    /// the rest of the file intact (the JF-648 total-fold rule).
    /// </summary>
    [Fact]
    public void LoadAllFromDisk_LegacyParallelMapFile_FoldsPairsIntoRecords_JF860()
    {
        Guid bookId = Guid.NewGuid();
        Guid songId = Guid.NewGuid();
        Guid kindlessId = Guid.NewGuid();
        Guid orphanKindId = Guid.NewGuid();
        Guid tornId = Guid.NewGuid();

        // The file is hand-written (not the typed fixture writer, which cannot
        // serialize a non-long) so the TORN entry (1.5, not a whole long) can
        // ride the same member as the good ones, exactly like the JF-648
        // torn-entry pin's file.
        File.WriteAllText(
            Path.Combine(_tempDir, "queue_dev-jf860-fold.json"),
            "{\"itemPositionState\":{\"" + bookId.ToString("N") + "\":" + TimeSpan.FromMinutes(3).Ticks
                + ",\"" + songId.ToString("N") + "\":" + TimeSpan.FromMinutes(1).Ticks
                + ",\"" + kindlessId.ToString("N") + "\":" + TimeSpan.FromMinutes(2).Ticks
                + ",\"" + tornId.ToString("N") + "\":1.5},"
                + "\"itemPositionKinds\":{\"" + bookId.ToString("N") + "\":\"" + DeviceQueueManager.PositionKindBook + "\""
                + ",\"" + songId.ToString("N") + "\":\"" + DeviceQueueManager.PositionKindOther + "\""
                + ",\"" + orphanKindId.ToString("N") + "\":\"" + DeviceQueueManager.PositionKindBook + "\"}}");
        _manager.Dispose();

        using var reloaded = new DeviceQueueManager(_tempDir, _logger);

        // Book and song kinds fold INTO their records; kindless stays null.
        DeviceQueue folded = reloaded.GetQueue("dev-jf860-fold")!;
        Assert.Equal(DeviceQueueManager.PositionKindBook, folded.ItemPositions[bookId.ToString("N")].Kind);
        Assert.Equal(TimeSpan.FromMinutes(3).Ticks, folded.ItemPositions[bookId.ToString("N")].Ticks);
        Assert.Equal(DeviceQueueManager.PositionKindOther, folded.ItemPositions[songId.ToString("N")].Kind);
        Assert.Null(folded.ItemPositions[kindlessId.ToString("N")].Kind);

        // The orphan kind (no position) is dropped, not resurrected.
        Assert.DoesNotContain(orphanKindId.ToString("N"), folded.ItemPositions.Keys);

        // The torn entry is skipped; the good entries survive.
        Assert.DoesNotContain(tornId.ToString("N"), folded.ItemPositions.Keys);
        Assert.True(reloaded.HasAnyBookShapedStoredPosition("dev-jf860-fold"));

        // The fold consumed the buffer: nothing legacy rides a later persist.
        Assert.Null(folded.LegacyAndUnknownMembers);
    }

    /// <summary>
    /// JF-860 migration pin, conflict BY INSPECTION: a file carrying BOTH the
    /// legacy parallel members and the itemPositions member (only possible from
    /// a hand-edited or foreign-written file; the plugin writes exactly one
    /// shape per version) resolves per key toward the RECORD entry, written by
    /// strictly newer code than the parallel members (the JF-648 conflict
    /// rule), while a key only the legacy members name still folds in (no data
    /// loss on the legacy-only tail of a hybrid file).
    /// </summary>
    [Fact]
    public void LoadAllFromDisk_BothShapesPresent_RecordEntryWinsPerKey_JF860()
    {
        Guid contestedId = Guid.NewGuid();
        Guid legacyOnlyId = Guid.NewGuid();

        WriteLegacyPositionMapQueueFile(
            _tempDir,
            "dev-jf860-conflict",
            positions: new Dictionary<string, long>
            {
                [contestedId.ToString("N")] = TimeSpan.FromMinutes(20).Ticks,
                [legacyOnlyId.ToString("N")] = TimeSpan.FromMinutes(4).Ticks,
            },
            kinds: new Dictionary<string, string> { [contestedId.ToString("N")] = DeviceQueueManager.PositionKindBook },
            itemPositions: new Dictionary<string, ItemPositionRecord>
            {
                [contestedId.ToString("N")] = new ItemPositionRecord
                {
                    Ticks = TimeSpan.FromMinutes(7).Ticks,
                    Kind = DeviceQueueManager.PositionKindOther,
                },
            });
        _manager.Dispose();

        using var reloaded = new DeviceQueueManager(_tempDir, _logger);
        DeviceQueue folded = reloaded.GetQueue("dev-jf860-conflict")!;

        // The contested key reads the RECORD entry (newer shape wins), whole.
        Assert.Equal(TimeSpan.FromMinutes(7).Ticks, folded.ItemPositions[contestedId.ToString("N")].Ticks);
        Assert.Equal(DeviceQueueManager.PositionKindOther, folded.ItemPositions[contestedId.ToString("N")].Kind);

        // ...and a key only the legacy members name still folds in; it carries
        // no kind entry in the fixture, so it folds KINDLESS (null Kind, the
        // designed state; the JF-648 analog's null-rate leg).
        Assert.Equal(TimeSpan.FromMinutes(4).Ticks, folded.ItemPositions[legacyOnlyId.ToString("N")].Ticks);
        Assert.Null(folded.ItemPositions[legacyOnlyId.ToString("N")].Kind);
    }

    /// <summary>
    /// JF-812/JF-860 structural-invariant pin (the collapse's own regression
    /// guard): at cap pressure the trim evicts WHOLE records. Under the
    /// pre-JF-860 parallel maps the failure mode was a kind stamp orphaned by
    /// its position's eviction (unbounded growth in the persisted file,
    /// preventable only by the hand evicted-key mirror); with ONE map the
    /// evicted key has NO entry at all (no ticks readable, no kind held) and
    /// every survivor carries its ticks and kind in the SAME entry. Seeds are
    /// direct (the JF-739 idiom: no freshness stamps), so the single crossing
    /// write's trim is free to evict the oldest seeded entries.
    /// </summary>
    [Fact]
    public void RecordStoppedPositionAndTrim_CapTrimEvictsWholeRecords_JF860()
    {
        DeviceQueue queue = _manager.GetOrCreateQueue("dev-kinds");
        List<Guid> residentIds = Enumerable.Range(0, DeviceQueueManager.MaxItemPositionStateEntries)
            .Select(_ => Guid.NewGuid())
            .ToList();
        foreach (Guid id in residentIds)
        {
            SeedStoredPosition("dev-kinds", id, 1234, DeviceQueueManager.PositionKindOther);
        }

        Guid crossingId = Guid.NewGuid();
        long crossingTicks = TimeSpan.FromMinutes(1).Ticks;
        _manager.RecordStoppedPositionAndTrim("dev-kinds", queue, crossingId, crossingTicks, bookShaped: false);

        // Back at the cap, one aged seed evicted WHOLE: its key is simply gone
        // (a revert to parallel maps or a half-aware eviction reds the count or
        // the survivor assertions below). Single throws unless EXACTLY one
        // resident is missing, which pins the eviction count too.
        Assert.Equal(DeviceQueueManager.MaxItemPositionStateEntries, queue.ItemPositions.Count);
        Guid evictedId = residentIds.Single(id => !queue.ItemPositions.ContainsKey(id.ToString("N")));
        Assert.Null(_manager.GetStoredPositionTicks("dev-kinds", evictedId.ToString()));

        // Every survivor is a WHOLE record: ticks and kind in the same entry
        // (key identity, not tick value, separates the crossing record from
        // the seeds, so a coincidental tick collision cannot exempt a seed).
        string crossingKey = crossingId.ToString("N");
        Assert.All(
            queue.ItemPositions,
            kvp => Assert.Equal(DeviceQueueManager.PositionKindOther, kvp.Value.Kind));
        Assert.All(
            queue.ItemPositions.Where(kvp => !string.Equals(kvp.Key, crossingKey, StringComparison.Ordinal)),
            kvp => Assert.Equal(1234, kvp.Value.Ticks));

        // The fresh entry kept its whole record through its own trim (the
        // JF-738 guard); its kind half is covered by the All above.
        Assert.Equal(crossingTicks, queue.ItemPositions[crossingKey].Ticks);
    }

    // =====================================================================
    // Launch-scope atomicity (JF-648: the four half-maps collapse into the
    // scope-per-key maps, so a scope's base and rate halves can never be
    // trimmed apart)
    // =====================================================================

    /// <summary>
    /// JF-648 red proof + atomic-trim pin, planted through PRODUCTION paths on
    /// the legacy four-map persisted shape: a pre-JF-648 queue file whose
    /// split-prone key S carries the OLDEST base-map entry and the NEWEST
    /// rate-map entry (the halves entered the two half-maps at different
    /// times; the exact "legacy mixed-age file near the cap" shape the
    /// JF-637 review named), with 199 filler pairs holding both half-maps AT
    /// the cap and nothing queued. One fresh non-queued launch crosses the
    /// cap and its trim must remove ONE entry per over-cap map. Pre-fix the
    /// four maps evicted INDEPENDENTLY: the base half-map evicted S (oldest
    /// base) while the rate half-map evicted the OLDEST FILLER's rate (S's
    /// rate, newest, survived), so S read (null, 1500), a rate orphaned over
    /// no base, and the first filler read (0, null). Post-fix the fold put
    /// S's halves into ONE scope (the oldest), the trim evicts that WHOLE
    /// scope, and every survivor keeps both halves.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_LegacyMixedAgeFileAtCap_TrimsWholeScopesNeverOneHalf_JF648()
    {
        Guid splitId = Guid.NewGuid();
        List<Guid> fillerIds = Enumerable.Range(0, DeviceQueueManager.MaxLaunchBaseEntries - 1)
            .Select(_ => Guid.NewGuid())
            .ToList();

        // The mixed-age legacy file: S's base enters the base half-map FIRST,
        // its rate enters the rate half-map LAST, fillers keep both at cap.
        var legacyBase = new Dictionary<string, long> { [splitId.ToString("N")] = MinutesToMs(20) };
        var legacyRate = new Dictionary<string, int>();
        foreach (Guid filler in fillerIds)
        {
            legacyBase[filler.ToString("N")] = 0;
            legacyRate[filler.ToString("N")] = 1000;
        }

        legacyRate[splitId.ToString("N")] = 1500;

        WriteLegacyFourMapQueueFile(
            _tempDir,
            "dev-jf648",
            legacyBase,
            legacyRate,
            pendingBase: new Dictionary<string, long>(),
            pendingRate: new Dictionary<string, int>());
        _manager.Dispose();

        using var loaded = new DeviceQueueManager(_tempDir, _logger);

        // The crossing launch (fresh, non-queued): pushes the launch-scope
        // store over cap; its trim must evict exactly one aged scope.
        string freshId = Guid.NewGuid().ToString();
        loaded.RecordLaunchBase("dev-jf648", freshId, 0, enqueued: false, ratePerMille: 1000);

        // S lived and died as ONE scope: the whole scope (the oldest) is gone,
        // never the base half alone (pre-fix RED: the rate read 1500 over a
        // null base, the forbidden orphan direction).
        (long? splitBase, int? splitRate) = loaded.GetActiveLaunchScope("dev-jf648", splitId.ToString());
        Assert.Null(splitBase);
        Assert.Null(splitRate);

        // The oldest filler kept BOTH halves (pre-fix RED here too: its rate
        // half was the rate half-map's evictee while its base survived).
        (long? fillerBase, int? fillerRate) = loaded.GetActiveLaunchScope("dev-jf648", fillerIds[0].ToString());
        Assert.Equal(0, fillerBase);
        Assert.Equal(1000, fillerRate);

        // The crossing launch itself survived its own trim (the JF-723 guard).
        Assert.Equal(0, loaded.GetActiveLaunchScope("dev-jf648", freshId).BaseMs);
    }

    /// <summary>
    /// JF-648 post-fix atomic-trim pin on the PURE new shape (no legacy file:
    /// production RecordLaunchBase writes only, aged past the freshness window
    /// with the fake clock so the trim is free to evict them): at cap pressure
    /// the trim removes the OLDEST scope WHOLE, and every survivor keeps BOTH
    /// halves (base and non-identity rate together). This is the regression
    /// guard for the collapse itself: a future revert to half-maps or a
    /// half-aware eviction reds here even without a legacy file in play.
    /// </summary>
    [Fact]
    public void RecordLaunchBase_CapTrimOnScopeMaps_EvictsWholeScopes_JF648()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fake);

        // Cap-filling distinct non-queued launches (no trim fires at count <= cap);
        // each step crosses the freshness window so the NEXT record's trim sees
        // every earlier entry as expired (the JF-723 saturated-churn idiom).
        TimeSpan windowPlus = DeviceQueueManager.RecentRecordFreshnessWindow.Add(TimeSpan.FromSeconds(1));
        Guid oldestId = Guid.NewGuid();
        Guid midId = Guid.NewGuid();
        _manager.RecordLaunchBase("dev-jf648-atomic", oldestId.ToString(), MinutesToMs(1), enqueued: false, ratePerMille: 1500);
        fake.Advance(windowPlus);
        foreach (int _ in Enumerable.Range(0, DeviceQueueManager.MaxLaunchBaseEntries - 2))
        {
            _manager.RecordLaunchBase("dev-jf648-atomic", Guid.NewGuid().ToString(), 0, enqueued: false, ratePerMille: 1250);
            fake.Advance(windowPlus);
        }

        _manager.RecordLaunchBase("dev-jf648-atomic", midId.ToString(), MinutesToMs(2), enqueued: false, ratePerMille: 1750);
        fake.Advance(windowPlus);

        // The crossing launch: one over-cap trim, evicting exactly the oldest scope.
        string crossingId = Guid.NewGuid().ToString();
        _manager.RecordLaunchBase("dev-jf648-atomic", crossingId, 0, enqueued: false, ratePerMille: 1000);

        // The oldest scope died WHOLE: no base half left behind, and (the
        // pre-JF-648 failure direction) no orphaned rate half either.
        (long? evictedBase, int? evictedRate) = _manager.GetActiveLaunchScope("dev-jf648-atomic", oldestId.ToString());
        Assert.Null(evictedBase);
        Assert.Null(evictedRate);

        // A survivor keeps BOTH halves together.
        (long? midBase, int? midRate) = _manager.GetActiveLaunchScope("dev-jf648-atomic", midId.ToString());
        Assert.Equal(MinutesToMs(2), midBase);
        Assert.Equal(1750, midRate);

        // The map is back at the cap and the crossing launch survived its own trim.
        Assert.Equal(DeviceQueueManager.MaxLaunchBaseEntries, _manager.GetQueue("dev-jf648-atomic")!.ActiveLaunchScopes.Count);
        Assert.Equal(0, _manager.GetActiveLaunchScope("dev-jf648-atomic", crossingId).BaseMs);
    }

    /// <summary>
    /// JF-648 migration pin, old XML folds with the PAIRS INTACT: an old-shape
    /// queue file (the four half-map members, no scope members) loads so that
    /// every base+rate pair reads as one scope in BOTH families, the ONE
    /// tolerated legacy direction (a base persisted with NO rate, the
    /// pre-JF-636 shape) folds with a null rate and promotes at the default
    /// 1000, and an orphan legacy rate (a rate key with NO base key, the
    /// invariant's forbidden direction a torn file could carry) is DROPPED
    /// rather than resurrected as a half-scope. The fixture writer leaves the
    /// scope members null, so the file also carries explicit null scope
    /// members: the load must survive them (the fold re-materializes a null
    /// map instead of losing the queue to the load path's warn-and-skip).
    /// </summary>
    [Fact]
    public void LoadAllFromDisk_LegacyFourMapFile_FoldsPairsIntoScopeMaps_JF648()
    {
        Guid activePairedId = Guid.NewGuid();
        Guid activeBaseOnlyId = Guid.NewGuid();
        Guid pendingPairedId = Guid.NewGuid();
        Guid pendingBaseOnlyId = Guid.NewGuid();
        Guid orphanRateId = Guid.NewGuid();

        WriteLegacyFourMapQueueFile(
            _tempDir,
            "dev-jf648-fold",
            activeBase: new Dictionary<string, long>
            {
                [activePairedId.ToString("N")] = MinutesToMs(20),
                [activeBaseOnlyId.ToString("N")] = MinutesToMs(5),
            },
            activeRate: new Dictionary<string, int>
            {
                [activePairedId.ToString("N")] = 1500,
                [orphanRateId.ToString("N")] = 1250,
            },
            pendingBase: new Dictionary<string, long>
            {
                [pendingPairedId.ToString("N")] = MinutesToMs(9),
                [pendingBaseOnlyId.ToString("N")] = MinutesToMs(3),
            },
            pendingRate: new Dictionary<string, int> { [pendingPairedId.ToString("N")] = 750 });
        _manager.Dispose();

        using var loaded = new DeviceQueueManager(_tempDir, _logger);

        // Active pair folded as ONE scope.
        (long? pairedBase, int? pairedRate) = loaded.GetActiveLaunchScope("dev-jf648-fold", activePairedId.ToString());
        Assert.Equal(MinutesToMs(20), pairedBase);
        Assert.Equal(1500, pairedRate);

        // The tolerated pre-JF-636 direction: base with NO rate reads null rate
        // (readers treat null and 1000 identically).
        (long? baseOnlyBase, int? baseOnlyRate) = loaded.GetActiveLaunchScope("dev-jf648-fold", activeBaseOnlyId.ToString());
        Assert.Equal(MinutesToMs(5), baseOnlyBase);
        Assert.Null(baseOnlyRate);

        // Pending pair promotes with BOTH halves (the only public pending read).
        loaded.PromotePendingLaunchBase("dev-jf648-fold", pendingPairedId.ToString());
        (long? promotedBase, int? promotedRate) = loaded.GetActiveLaunchScope("dev-jf648-fold", pendingPairedId.ToString());
        Assert.Equal(MinutesToMs(9), promotedBase);
        Assert.Equal(750, promotedRate);

        // The pending base-only half promotes at the documented 1000 default.
        loaded.PromotePendingLaunchBase("dev-jf648-fold", pendingBaseOnlyId.ToString());
        (long? defaultedBase, int? defaultedRate) = loaded.GetActiveLaunchScope("dev-jf648-fold", pendingBaseOnlyId.ToString());
        Assert.Equal(MinutesToMs(3), defaultedBase);
        Assert.Equal(1000, defaultedRate);

        // The orphan rate (no base) is dropped, not resurrected as a half-scope.
        Assert.Null(loaded.GetActiveLaunchScope("dev-jf648-fold", orphanRateId.ToString()).RatePerMille);

        // The fold consumed the buffer: nothing legacy rides a later persist.
        Assert.Null(loaded.GetQueue("dev-jf648-fold")!.LegacyAndUnknownMembers);
    }

    /// <summary>
    /// JF-648 migration pin, the fold is TOTAL (code-review F2): a torn legacy
    /// entry whose number does not parse as a whole long (a fraction; the
    /// pre-JF-648 deserializer let the bind exception drop the WHOLE queue
    /// file at load) is SKIPPED by the fold, and every other member of the
    /// file (the good launch-scope entry, the queue items, the last-played
    /// record) survives the load.
    /// </summary>
    [Fact]
    public void LoadAllFromDisk_TornLegacyNumberEntry_SkippedNotFileDropping_JF648()
    {
        Guid goodId = Guid.NewGuid();
        Guid lastPlayedId = Guid.NewGuid();
        File.WriteAllText(
            Path.Combine(_tempDir, "queue_dev-jf648-torn.json"),
            "{\"itemIds\":[\"track-1\"],\"lastPlayedItemId\":\"" + lastPlayedId + "\","
                + "\"activeLaunchBaseMs\":{\"" + goodId.ToString("N") + "\":" + MinutesToMs(20) + ",\"torn-entry\":1.5}}");
        _manager.Dispose();

        using var loaded = new DeviceQueueManager(_tempDir, _logger);

        // The good entry folded; the torn one skipped; nothing else lost.
        Assert.Equal(MinutesToMs(20), loaded.GetActiveLaunchScope("dev-jf648-torn", goodId.ToString()).BaseMs);
        Assert.Equal(new List<string> { "track-1" }, loaded.GetQueue("dev-jf648-torn")!.ItemIds);
        Assert.Equal(lastPlayedId.ToString(), loaded.GetLastPlayedItemId("dev-jf648-torn"));
    }

    /// <summary>
    /// JF-648 migration pin, conflict BY INSPECTION: a file carrying BOTH the
    /// legacy half-map members and the scope members (only possible from a
    /// hand-edited or foreign-written file; the plugin writes exactly one
    /// shape per version) resolves per key toward the SCOPE entry, written by
    /// strictly newer code than the half-map members, in BOTH families. The
    /// pending family is observed through the promote (its only public read;
    /// code-review F5: without this leg a regression in the pending fold leg's
    /// scope-wins skip could not redden any pin).
    /// </summary>
    [Fact]
    public void LoadAllFromDisk_BothShapesPresent_ScopeEntryWinsPerKey_JF648()
    {
        Guid contestedId = Guid.NewGuid();
        Guid legacyOnlyId = Guid.NewGuid();

        WriteLegacyFourMapQueueFile(
            _tempDir,
            "dev-jf648-conflict",
            activeBase: new Dictionary<string, long>
            {
                [contestedId.ToString("N")] = MinutesToMs(20),
                [legacyOnlyId.ToString("N")] = MinutesToMs(4),
            },
            activeRate: new Dictionary<string, int> { [contestedId.ToString("N")] = 1500 },
            pendingBase: new Dictionary<string, long> { [contestedId.ToString("N")] = MinutesToMs(30) },
            pendingRate: new Dictionary<string, int> { [contestedId.ToString("N")] = 2000 },
            activeScopes: new Dictionary<string, LaunchScope>
            {
                [contestedId.ToString("N")] = new LaunchScope { BaseMs = MinutesToMs(7), RatePerMille = 1750 },
            },
            pendingScopes: new Dictionary<string, LaunchScope>
            {
                [contestedId.ToString("N")] = new LaunchScope { BaseMs = MinutesToMs(8), RatePerMille = 1250 },
            });
        _manager.Dispose();

        using var loaded = new DeviceQueueManager(_tempDir, _logger);

        // The contested key reads the SCOPE entry (newer shape wins)...
        (long? contestedBase, int? contestedRate) = loaded.GetActiveLaunchScope("dev-jf648-conflict", contestedId.ToString());
        Assert.Equal(MinutesToMs(7), contestedBase);
        Assert.Equal(1750, contestedRate);

        // ...in the PENDING family too: the promote carries the pending SCOPE's
        // base and rate, never the legacy half-maps' (30min/2000).
        loaded.PromotePendingLaunchBase("dev-jf648-conflict", contestedId.ToString());
        (long? promotedBase, int? promotedRate) = loaded.GetActiveLaunchScope("dev-jf648-conflict", contestedId.ToString());
        Assert.Equal(MinutesToMs(8), promotedBase);
        Assert.Equal(1250, promotedRate);

        // ...and a key only the legacy members name still folds in (no data loss
        // on the legacy-only tail of a hybrid file).
        (long? legacyOnlyBase, int? legacyOnlyRate) = loaded.GetActiveLaunchScope("dev-jf648-conflict", legacyOnlyId.ToString());
        Assert.Equal(MinutesToMs(4), legacyOnlyBase);
        Assert.Null(legacyOnlyRate);
    }

    /// <summary>
    /// JF-648 round-trip pin, NEW shape: scopes (base + rate, and a legacy
    /// null-rate entry preserved as null) survive the persist/reload cycle as
    /// ATOMIC pairs, and the written file carries the NEW members only (the
    /// four legacy half-map members are gone from the persisted shape; the
    /// next load needs no fold).
    /// </summary>
    [Fact]
    public void LaunchScopes_RoundTripThroughDisk_PairsStayAtomic_JF648()
    {
        Guid activeId = Guid.NewGuid();
        Guid pendingId = Guid.NewGuid();
        Guid nullRateId = Guid.NewGuid();

        _manager.RecordLaunchBase("dev-jf648-rt", activeId.ToString(), MinutesToMs(20), enqueued: false, ratePerMille: 1500);
        _manager.RecordLaunchBase("dev-jf648-rt", pendingId.ToString(), MinutesToMs(9), enqueued: true, ratePerMille: 750);

        // The tolerated null-rate shape, seeded the fold's own way (an old-file
        // fold is its only producer): it must round-trip as null, not silently
        // become 1000 on disk.
        _manager.GetQueue("dev-jf648-rt")!.ActiveLaunchScopes[nullRateId.ToString("N")] = new LaunchScope { BaseMs = MinutesToMs(2) };

        _manager.Dispose();
        string fileText = File.ReadAllText(Path.Combine(_tempDir, "queue_dev-jf648-rt.json"));

        // The persisted shape: the NEW members, none of the legacy four.
        Assert.Contains("\"activeLaunchScopes\":", fileText, StringComparison.Ordinal);
        Assert.Contains("\"pendingLaunchScopes\":", fileText, StringComparison.Ordinal);
        Assert.DoesNotContain("LaunchBaseMs", fileText, StringComparison.Ordinal);
        Assert.DoesNotContain("PlaybackRatePerMille", fileText, StringComparison.Ordinal);
        Assert.Null(JsonSerializer.Deserialize<DeviceQueue>(fileText, DeviceQueueManager.JsonOptions)!.LegacyAndUnknownMembers);

        using var reloaded = new DeviceQueueManager(_tempDir, _logger);
        (long? activeBase, int? activeRate) = reloaded.GetActiveLaunchScope("dev-jf648-rt", activeId.ToString());
        Assert.Equal(MinutesToMs(20), activeBase);
        Assert.Equal(1500, activeRate);

        // The pending pair is still atomic after the reload (promote carries both).
        reloaded.PromotePendingLaunchBase("dev-jf648-rt", pendingId.ToString());
        (long? pendingBase, int? pendingRate) = reloaded.GetActiveLaunchScope("dev-jf648-rt", pendingId.ToString());
        Assert.Equal(MinutesToMs(9), pendingBase);
        Assert.Equal(750, pendingRate);

        (long? nullRateBase, int? nullRateRate) = reloaded.GetActiveLaunchScope("dev-jf648-rt", nullRateId.ToString());
        Assert.Equal(MinutesToMs(2), nullRateBase);
        Assert.Null(nullRateRate);
    }

    /// <summary>
    /// Seeds the JF-648 legacy four-map queue file (the red-proof fixture's
    /// writer, parameterized): writes the OLD persisted shape's members (plus
    /// optional pre-populated scope members per family, the both-shapes
    /// conflict pin's hybrid) through the manager's own persistence options,
    /// so the fixtures' member naming can never drift from the loader's
    /// contract.
    /// </summary>
    private static void WriteLegacyFourMapQueueFile(
        string dir,
        string deviceId,
        Dictionary<string, long>? activeBase,
        Dictionary<string, int>? activeRate,
        Dictionary<string, long>? pendingBase,
        Dictionary<string, int>? pendingRate,
        Dictionary<string, LaunchScope>? activeScopes = null,
        Dictionary<string, LaunchScope>? pendingScopes = null)
    {
        File.WriteAllText(
            Path.Combine(dir, $"queue_{deviceId}.json"),
            JsonSerializer.Serialize(
                new
                {
                    itemIds = new List<string>(),
                    activeLaunchBaseMs = activeBase,
                    activePlaybackRatePerMille = activeRate,
                    pendingLaunchBaseMs = pendingBase,
                    pendingPlaybackRatePerMille = pendingRate,
                    activeLaunchScopes = activeScopes,
                    pendingLaunchScopes = pendingScopes
                },
                DeviceQueueManager.JsonOptions));
    }

    /// <summary>
    /// Seeds the JF-860 legacy parallel-map queue file (the position fold pins'
    /// fixture writer, parameterized; the JF-648 four-map writer's idiom):
    /// writes the OLD persisted shape's members (plus an optional pre-populated
    /// itemPositions member, the both-shapes conflict pin's hybrid) through the
    /// manager's own persistence options, so the fixtures' member naming can
    /// never drift from the loader's contract.
    /// </summary>
    private static void WriteLegacyPositionMapQueueFile(
        string dir,
        string deviceId,
        Dictionary<string, long>? positions,
        Dictionary<string, string>? kinds,
        Dictionary<string, ItemPositionRecord>? itemPositions = null)
    {
        File.WriteAllText(
            Path.Combine(dir, $"queue_{deviceId}.json"),
            JsonSerializer.Serialize(
                new
                {
                    itemIds = new List<string>(),
                    itemPositionState = positions,
                    itemPositionKinds = kinds,
                    itemPositions = itemPositions
                },
                DeviceQueueManager.JsonOptions));
    }

    /// <summary>
    /// Seeds the JF-723/JF-738 cap-pressure shape: a queue of
    /// <paramref name="count"/> ids in the given GUID format, each with a
    /// launch-scope entry (active or pending per <paramref name="enqueued"/>), so
    /// that map family sits exactly at the trim cap with every resident queued
    /// ("N" matches the map keys directly; "D" is the production dashed format,
    /// which matched NOTHING pre-JF-738 and matches through
    /// NormalizeToMapKeyFormat since). Returns the seeded ids.
    /// </summary>
    private List<string> SeedQueuedScopeResidents(string deviceId, int count, string guidFormat, bool enqueued = false)
    {
        List<string> ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid().ToString(guidFormat)).ToList();
        _manager.SetQueue(deviceId, ids, currentIndex: 0);
        foreach (string id in ids)
        {
            _manager.RecordLaunchBase(deviceId, id, 0, enqueued);
        }

        return ids;
    }

    /// <summary>The minutes-to-milliseconds idiom shared by the launch-scope pins
    /// (the same per-file helper shape as PlaybackPositionProvenanceTests).</summary>
    private static long MinutesToMs(double minutes) => (long)TimeSpan.FromMinutes(minutes).TotalMilliseconds;

    // =====================================================================
    // ResolveResumeTicks (JF-581 seed resolution, shared by the JF-565 slice)
    // =====================================================================

    /// <summary>
    /// UserData-first: a healthy UserData position wins over anything the plugin
    /// store holds.
    /// </summary>
    [Fact]
    public void ResolveResumeTicks_UserDataPositive_WinsOverStore()
    {
        var itemId = Guid.NewGuid();
        long userDataTicks = TimeSpan.FromMinutes(10).Ticks;
        SeedStoredPosition("dev", itemId, TimeSpan.FromMinutes(99).Ticks);

        long resolved = DeviceQueueManager.ResolveResumeTicks(_manager, "dev", itemId.ToString(), userDataTicks, userDataPlayed: false);

        Assert.Equal(userDataTicks, resolved);
    }

    /// <summary>
    /// The JF-581 Played guard: a completed item legitimately reads UserData 0, and
    /// the stale stored mid-listen position must not resurrect over the finished
    /// listen.
    /// </summary>
    [Fact]
    public void ResolveResumeTicks_PlayedItem_DoesNotResurrectStoredPosition()
    {
        var itemId = Guid.NewGuid();
        long staleTicks = TimeSpan.FromMinutes(60).Ticks;
        SeedStoredPosition("dev", itemId, staleTicks);

        long resolved = DeviceQueueManager.ResolveResumeTicks(_manager, "dev", itemId.ToString(), 0, userDataPlayed: true);

        Assert.Equal(0, resolved);
    }

    /// <summary>
    /// The live write-loss shape: UserData reads 0 while the plugin-owned store holds
    /// the real stop position; the store seeds the resume.
    /// </summary>
    [Fact]
    public void ResolveResumeTicks_UserDataZero_SeedsFromStore()
    {
        var itemId = Guid.NewGuid();
        long storedTicks = 3641180000; // the JF-581 incident's real stop position
        SeedStoredPosition("dev", itemId, storedTicks);

        long resolved = DeviceQueueManager.ResolveResumeTicks(_manager, "dev", itemId.ToString(), 0, userDataPlayed: false);

        Assert.Equal(storedTicks, resolved);
    }

    /// <summary>
    /// Cold-manager and cold-store shapes resolve 0 (no manager reference, unknown
    /// device, or nothing recorded): callers treat 0 as "play from the start".
    /// </summary>
    [Fact]
    public void ResolveResumeTicks_NoManagerOrNoStoredPosition_Zero()
    {
        var itemId = Guid.NewGuid();

        Assert.Equal(0, DeviceQueueManager.ResolveResumeTicks(null, "dev", itemId.ToString(), 0, userDataPlayed: false));
        Assert.Equal(0, DeviceQueueManager.ResolveResumeTicks(_manager, "dev", itemId.ToString(), 0, userDataPlayed: false));
        Assert.Equal(0, DeviceQueueManager.ResolveResumeTicks(_manager, null, itemId.ToString(), 0, userDataPlayed: false));
    }

    /// <summary>
    /// Seeds a stored position directly ("N"-keyed, no freshness stamps; the
    /// JF-739 direct-seed idiom). JF-812/JF-860: pass <paramref name="kind"/> to
    /// seed the kind stamp inside the record; the default leaves it KINDLESS
    /// (null Kind, the designed state).
    /// </summary>
    private void SeedStoredPosition(string deviceId, Guid itemId, long ticks, string? kind = null)
    {
        DeviceQueue queue = _manager.GetOrCreateQueue(deviceId);
        queue.ItemPositions[itemId.ToString("N")] = new ItemPositionRecord { Ticks = ticks, Kind = kind };
    }

    /// <summary>
    /// The seeded Fisher-Yates oracle shared by the shuffle tests: an independent
    /// in-place shuffle of a copy with <c>new Random(42)</c>, so the derive/commit
    /// order is checked against the algorithm recomputed here, never against the
    /// production <see cref="DeviceQueueManager"/> code under test.
    /// </summary>
    private static List<string> ExpectedSeededShuffle(List<string> ids)
    {
        List<string> expected = new(ids);
        var rngExpected = new Random(42);
        for (int i = expected.Count - 1; i > 0; i--)
        {
            int j = rngExpected.Next(i + 1);
            (expected[i], expected[j]) = (expected[j], expected[i]);
        }

        return expected;
    }

    // =====================================================================
    // Last-played launch route (JF-568)
    // =====================================================================

    /// <summary>
    /// JF-568: the route recorded beside the last-played item survives the
    /// persist/reload cycle (Dispose flushes, a fresh manager on the same dir
    /// reloads), so the classification reads it after a restart too.
    /// </summary>
    [Fact]
    public void RecordLastPlayed_RouteRoundTripsThroughDisk()
    {
        var itemId = Guid.NewGuid();
        _manager.RecordLastPlayed("dev", itemId.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);
        _manager.Dispose();

        using var reloaded = new DeviceQueueManager(_tempDir, _logger);
        Assert.Equal(itemId.ToString(), reloaded.GetLastPlayedItemId("dev"));
        Assert.Equal(DeviceQueueManager.LaunchRoute.VideoApp, reloaded.GetLastPlayedSnapshot("dev").Route);
    }

    /// <summary>
    /// JF-568 short-circuit pin: the unchanged-item short-circuit must compare the
    /// ROUTE too. The same item re-launched on the other route (the
    /// BuildAudioPlayerResponse native-controls delegation re-records inside
    /// BuildVideoAppAudioResponse, a screenless-degrade play followed by a VideoApp
    /// play of the same item) must flip the stored route, not keep the first one.
    /// </summary>
    [Fact]
    public void RecordLastPlayed_SameItemDifferentRoute_UpdatesRoute()
    {
        var itemId = Guid.NewGuid();
        _manager.RecordLastPlayed("dev", itemId.ToString(), DeviceQueueManager.LaunchRoute.Audio);
        _manager.RecordLastPlayed("dev", itemId.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);

        Assert.Equal(itemId.ToString(), _manager.GetLastPlayedItemId("dev"));
        Assert.Equal(DeviceQueueManager.LaunchRoute.VideoApp, _manager.GetLastPlayedSnapshot("dev").Route);
    }

    /// <summary>
    /// JF-984 (code-review finding 1): the current-item pointer triple survives a
    /// SetQueue reset, mirroring the JF-693 last-played carry. Every queue-building
    /// caller SetQueues AFTER the launch builder (the JF-687 ordering), so a reset
    /// that dropped the triple would null the directive-time pointer the launch
    /// just wrote and re-open the JF-447 exposure on exactly those paths.
    /// </summary>
    [Fact]
    public void SetQueue_CarriesCurrentItemPointerAcrossReset_JF984()
    {
        var launched = Guid.NewGuid();
        var other = Guid.NewGuid();
        _manager.SetQueue("dev", new List<string> { other.ToString(), launched.ToString() }, 0);
        _manager.RecordLaunchCurrentItem("dev", launched.ToString(), TimeSpan.FromSeconds(42).Ticks);
        DeviceQueue before = _manager.GetOrCreateQueue("dev");
        Assert.NotNull(before.CurrentItemWrittenAt);
        DateTime stamp = before.CurrentItemWrittenAt!.Value;

        // The queue-building tail: the reset that follows the launch (a third
        // member so the replacement is a genuinely different list instance).
        _manager.SetQueue("dev", new List<string> { other.ToString(), launched.ToString(), Guid.NewGuid().ToString() }, 1);

        DeviceQueue after = _manager.GetOrCreateQueue("dev");
        Assert.Equal(launched.ToString(), after.CurrentItemId);
        Assert.Equal(TimeSpan.FromSeconds(42).Ticks, after.CurrentPositionTicks);
        Assert.Equal(stamp, after.CurrentItemWrittenAt);
    }

    /// <summary>
    /// JF-990: the queue-replacement skip. A VideoApp queue launch records its
    /// last-played entry with a VideoApp-family route and never writes the pointer
    /// (no AudioPlayer queue identity), so the reset that follows must DROP the dead
    /// AudioPlayer stream's triple instead of carrying it; that is the pre-JF-984
    /// shape the JF-984 carry accidentally destroyed. The resume truth-source then
    /// falls to the launch's own last-played record.
    /// </summary>
    [Fact]
    public void SetQueue_VideoAppLaunchRecord_DropsPointerTriple_JF990()
    {
        var deadSong = Guid.NewGuid();
        var launched = Guid.NewGuid();
        _manager.SetQueue("dev", new List<string> { deadSong.ToString() }, 0);
        DeviceQueue queue = _manager.GetOrCreateQueue("dev");
        queue.CurrentItemId = deadSong.ToString();
        queue.CurrentPositionTicks = TimeSpan.FromSeconds(30).Ticks;
        queue.CurrentItemWrittenAt = DateTime.UtcNow.AddMinutes(-1);

        // The VideoApp queue launch: builder-recorded last-played entry, no pointer write.
        _manager.RecordLastPlayed("dev", launched.ToString(), DeviceQueueManager.LaunchRoute.VideoAppAudiobook);

        // The queue-building tail (the JF-687 ordering: SetQueue AFTER the builder).
        _manager.SetQueue("dev", new List<string> { Guid.NewGuid().ToString() }, 0);

        DeviceQueue after = _manager.GetOrCreateQueue("dev");
        Assert.Null(after.CurrentItemId);
        Assert.Equal(0, after.CurrentPositionTicks);
        Assert.Null(after.CurrentItemWrittenAt);

        (string? itemId, DeviceQueueManager.DeviceResumeSource source) = _manager.GetDeviceResumePointer("dev");
        Assert.Equal(launched.ToString(), itemId);
        Assert.Equal(DeviceQueueManager.DeviceResumeSource.LastPlayed, source);
    }

    /// <summary>
    /// JF-990 final-review round: the LEGACY pointer shape (pre-JF-619 persisted
    /// queue: CurrentItemId set, CurrentItemWrittenAt NULL, per DeviceQueue's own
    /// doc) must skip the carry too. The first gate's both-stamps property pattern
    /// let this shape escape, and the carried null-stamp pointer then resurfaced
    /// the dead song through GetDeviceResumePointer's audio-biased legacy tie.
    /// A null pointer stamp counts as older than the record.
    /// </summary>
    [Fact]
    public void SetQueue_VideoAppLaunchRecord_LegacyNullStampPointer_DropsTriple_JF990()
    {
        var deadSong = Guid.NewGuid();
        var launched = Guid.NewGuid();
        _manager.SetQueue("dev", new List<string> { deadSong.ToString() }, 0);
        DeviceQueue queue = _manager.GetOrCreateQueue("dev");
        queue.CurrentItemId = deadSong.ToString();
        queue.CurrentPositionTicks = TimeSpan.FromSeconds(30).Ticks;
        queue.CurrentItemWrittenAt = null; // the pre-JF-619 legacy shape

        _manager.RecordLastPlayed("dev", launched.ToString(), DeviceQueueManager.LaunchRoute.VideoAppAudiobook);
        _manager.SetQueue("dev", new List<string> { Guid.NewGuid().ToString() }, 0);

        DeviceQueue after = _manager.GetOrCreateQueue("dev");
        Assert.Null(after.CurrentItemId);
        Assert.Equal(0, after.CurrentPositionTicks);
        Assert.Null(after.CurrentItemWrittenAt);

        (string? itemId, DeviceQueueManager.DeviceResumeSource source) = _manager.GetDeviceResumePointer("dev");
        Assert.Equal(launched.ToString(), itemId);
        Assert.Equal(DeviceQueueManager.DeviceResumeSource.LastPlayed, source);
    }

    /// <summary>
    /// JF-990 shuffle-arm twin: CommitShuffledQueue routes through the same
    /// ReplaceQueue/CopySurvivingStores tail, so a VideoApp-delegated shuffle launch
    /// (the album/playlist shuffle arm on a native-controls-audio device) drops the
    /// dead triple exactly like the ordered SetQueue tail.
    /// </summary>
    [Fact]
    public void CommitShuffledQueue_VideoAppLaunchRecord_DropsPointerTriple_JF990()
    {
        var deadSong = Guid.NewGuid();
        var launched = Guid.NewGuid();
        _manager.SetQueue("dev", new List<string> { deadSong.ToString() }, 0);
        DeviceQueue queue = _manager.GetOrCreateQueue("dev");
        queue.CurrentItemId = deadSong.ToString();
        queue.CurrentItemWrittenAt = DateTime.UtcNow.AddMinutes(-1);
        _manager.RecordLastPlayed("dev", launched.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);

        PendingShuffledQueue pending = _manager.DeriveShuffledQueue(new List<string> { launched.ToString(), Guid.NewGuid().ToString() });
        _manager.CommitShuffledQueue("dev", pending);

        DeviceQueue after = _manager.GetOrCreateQueue("dev");
        Assert.Null(after.CurrentItemId);
        Assert.Null(after.CurrentItemWrittenAt);
    }

    /// <summary>
    /// JF-990 negative control: an AUDIO-route launch record on the outgoing queue
    /// keeps the JF-984 carry intact (the directive-time pointer the Audio chokepoint
    /// wrote survives the reset), so the skip is a genuine route discrimination, not a
    /// blanket drop.
    /// </summary>
    [Fact]
    public void SetQueue_AudioLaunchRecord_StillCarriesPointerTriple_JF990()
    {
        var launched = Guid.NewGuid();
        _manager.SetQueue("dev", new List<string> { launched.ToString() }, 0);
        _manager.RecordLaunchCurrentItem("dev", launched.ToString(), TimeSpan.FromSeconds(42).Ticks);
        _manager.RecordLastPlayed("dev", launched.ToString(), DeviceQueueManager.LaunchRoute.Audio);

        _manager.SetQueue("dev", new List<string> { launched.ToString(), Guid.NewGuid().ToString() }, 0);

        DeviceQueue after = _manager.GetOrCreateQueue("dev");
        Assert.Equal(launched.ToString(), after.CurrentItemId);
        Assert.Equal(TimeSpan.FromSeconds(42).Ticks, after.CurrentPositionTicks);
        Assert.NotNull(after.CurrentItemWrittenAt);
    }

    // JF-619: the ONE device resume truth-source. The scenario that motivated it:
    // an AudioPlayer stop writes the queue pointer (X), a later VideoApp play writes
    // the last-played record (M); both resume entry points must name the SAME item.

    [Fact]
    public void GetDeviceResumePointer_LastPlayedNewer_WinsLastPlayed()
    {
        var stopped = Guid.NewGuid();
        var watched = Guid.NewGuid();
        var queue = _manager.GetOrCreateQueue("dev");
        queue.CurrentItemId = stopped.ToString();
        queue.CurrentPositionTicks = TimeSpan.FromSeconds(30).Ticks;
        queue.CurrentItemWrittenAt = DateTime.UtcNow.AddMinutes(-10);
        _manager.RecordLastPlayed("dev", watched.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);

        var (itemId, source) = _manager.GetDeviceResumePointer("dev");

        Assert.Equal(watched.ToString(), itemId);
        Assert.Equal(DeviceQueueManager.DeviceResumeSource.LastPlayed, source);
    }

    [Fact]
    public void GetDeviceResumePointer_QueuePointerNewer_WinsQueuePointer()
    {
        var stopped = Guid.NewGuid();
        var watched = Guid.NewGuid();
        _manager.RecordLastPlayed("dev", watched.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);
        var queue = _manager.GetOrCreateQueue("dev");
        queue.CurrentItemId = stopped.ToString();
        queue.CurrentPositionTicks = TimeSpan.FromSeconds(30).Ticks;
        // Beyond the delayed-stop grace window, so the stop genuinely outranks the launch.
        queue.LastPlayedWrittenAt = DateTime.UtcNow.AddSeconds(-45);
        queue.CurrentItemWrittenAt = DateTime.UtcNow;

        var (itemId, source) = _manager.GetDeviceResumePointer("dev");

        Assert.Equal(stopped.ToString(), itemId);
        Assert.Equal(DeviceQueueManager.DeviceResumeSource.QueuePointer, source);
    }

    [Fact]
    public void GetDeviceResumePointer_StopJustAfterLaunch_LaunchWinsGrace()
    {
        // JF-619 review K4: the voice request pauses the song, the episode launch
        // lands, THEN the paused song's delayed PlaybackStopped stamps the pointer a
        // few seconds later. The launch-time record must keep winning: delayed stops
        // are bookkeeping, launches are intent.
        var song = Guid.NewGuid();
        var episode = Guid.NewGuid();
        _manager.RecordLastPlayed("dev", episode.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);
        var queue = _manager.GetOrCreateQueue("dev");
        queue.CurrentItemId = song.ToString();
        queue.CurrentPositionTicks = TimeSpan.FromSeconds(30).Ticks;
        queue.CurrentItemWrittenAt = DateTime.UtcNow.AddSeconds(5);
        queue.LastPlayedWrittenAt = DateTime.UtcNow;

        var (itemId, source) = _manager.GetDeviceResumePointer("dev");

        Assert.Equal(episode.ToString(), itemId);
        Assert.Equal(DeviceQueueManager.DeviceResumeSource.LastPlayed, source);
    }

    [Fact]
    public void GetDeviceResumePointer_NullStamps_QueuePointerWins()
    {
        // Pre-JF-619 persisted files carry no stamps: the audio-biased queue pointer
        // must keep winning (the "riprendi after an interrupted song" semantics).
        var stopped = Guid.NewGuid();
        var watched = Guid.NewGuid();
        var queue = _manager.GetOrCreateQueue("dev");
        queue.CurrentItemId = stopped.ToString();
        queue.CurrentPositionTicks = TimeSpan.FromSeconds(30).Ticks;
        queue.LastPlayedItemId = watched.ToString();

        var (itemId, source) = _manager.GetDeviceResumePointer("dev");

        Assert.Equal(stopped.ToString(), itemId);
        Assert.Equal(DeviceQueueManager.DeviceResumeSource.QueuePointer, source);
    }

    [Fact]
    public void GetDeviceResumePointer_OnlyOneStoreRecorded_WinsIt()
    {
        var only = Guid.NewGuid();
        var queue = _manager.GetOrCreateQueue("dev2");
        queue.LastPlayedItemId = only.ToString();

        var (itemId, source) = _manager.GetDeviceResumePointer("dev2");
        Assert.Equal(only.ToString(), itemId);
        Assert.Equal(DeviceQueueManager.DeviceResumeSource.LastPlayed, source);

        var (none, _) = _manager.GetDeviceResumePointer("unknown-device");
        Assert.Null(none);
    }

    /// <summary>
    /// JF-568 legacy shape: a queue file persisted by a pre-JF-568 plugin carries
    /// no route member, so the read yields null (readers keep the kind-based
    /// classification) and the unknown-member JSON still deserializes.
    /// </summary>
    [Fact]
    public void GetLastPlayedSnapshot_LegacyFileWithoutRoute_NullRoute()
    {
        var itemId = Guid.NewGuid();
        string dir = TestHelpers.CreateRegisteredTempDir("dq-legacy");
        File.WriteAllText(
            Path.Combine(dir, "queue_legacy.json"),
            $"{{\"itemIds\":[],\"currentIndex\":-1,\"repeatMode\":\"None\",\"playbackOrder\":\"Default\","
                + $"\"lastModifiedUtc\":\"2026-09-01T00:00:00Z\",\"currentPositionTicks\":0,"
                + $"\"itemPositionState\":{{}},\"activeLaunchBaseMs\":{{}},\"pendingLaunchBaseMs\":{{}},"
                + $"\"lastPlayedItemId\":\"{itemId}\"}}");

        using var manager = new DeviceQueueManager(dir, _logger);
        Assert.Equal(itemId.ToString(), manager.GetLastPlayedItemId("legacy"));
        Assert.Null(manager.GetLastPlayedSnapshot("legacy").Route);
    }

    /// <summary>
    /// Forward-compat shape (JF-568 constraint): a queue file a NEWER plugin wrote
    /// carries a route name this plugin does not know; the read degrades to null
    /// (legacy semantics) instead of throwing.
    /// </summary>
    [Fact]
    public void GetLastPlayedSnapshot_UnknownRouteName_NullRoute()
    {
        _manager.GetOrCreateQueue("dev").LastPlayedItemId = Guid.NewGuid().ToString();
        _manager.GetOrCreateQueue("dev").LastPlayedLaunchRoute = "Hologram";

        Assert.Null(_manager.GetLastPlayedSnapshot("dev").Route);
    }

    // =====================================================================
    // JF-858: the segment-observed last-played stamp refresh
    // =====================================================================

    /// <summary>
    /// JF-858 LINK gate: a segment fetch for a key NO device linked (the anonymous
    /// fetch shape: a stale token-gated URL from before a restart) refreshes
    /// nothing - the aged stamp keeps its age.
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_NoLink_LeavesStampUntouched_JF858()
    {
        string item = Guid.NewGuid().ToString();
        _manager.RecordLastPlayed("dev", item, DeviceQueueManager.LaunchRoute.VideoApp);
        TestHelpers.BackdateLastPlayedStamp(_manager, "dev", TimeSpan.FromDays(3));
        DateTime backdated = _manager.GetQueue("dev")!.LastPlayedWrittenAt!.Value;

        _manager.RefreshLastPlayedStampForStream(item);

        Assert.Equal(backdated, _manager.GetQueue("dev")!.LastPlayedWrittenAt);
    }

    /// <summary>
    /// JF-858 core refresh: a linked device whose stamp aged past the refresh
    /// interval but is still within the recency window gets its stamp refreshed
    /// to now while the ledger ENTRY (item id and route) stays exactly as the
    /// launch wrote it - only the freshness stamp moves.
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_LinkedAgedStamp_RefreshesStampKeepsEntry_JF858()
    {
        string item = Guid.NewGuid().ToString();
        _manager.RecordLastPlayed("dev", item, DeviceQueueManager.LaunchRoute.VideoApp);
        TestHelpers.BackdateLastPlayedStamp(
            _manager, "dev", DeviceQueueManager.LastPlayedStampRefreshInterval + TimeSpan.FromMinutes(5));
        _manager.RecordVideoAudioStreamLink("dev", item, item);

        _manager.RefreshLastPlayedStampForStream(item);

        (string? itemId, DeviceQueueManager.LaunchRoute? route, DateTime? writtenAt) =
            _manager.GetLastPlayedSnapshot("dev");
        Assert.Equal(item, itemId);
        Assert.Equal(DeviceQueueManager.LaunchRoute.VideoApp, route);
        Assert.NotNull(writtenAt);
        Assert.True(
            writtenAt.Value > DateTime.UtcNow - TimeSpan.FromMinutes(1),
            "the stamp was refreshed to now");
        Assert.True(DeviceQueueManager.IsWithinLastPlayedRecencyWindow(writtenAt));
    }

    /// <summary>
    /// JF-858 key-format contract: the link's stream key and the segment fetch's
    /// item id land on ONE dictionary comparison through the shared map-key rule
    /// (dashed at the writer, "N" at the fetch - both normalize to the same key).
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_KeyFormatNormalization_MatchesDashedAgainstN_JF858()
    {
        Guid streamId = Guid.NewGuid();
        _manager.RecordLastPlayed("dev", streamId.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);
        TestHelpers.BackdateLastPlayedStamp(
            _manager, "dev", DeviceQueueManager.LastPlayedStampRefreshInterval + TimeSpan.FromMinutes(5));
        _manager.RecordVideoAudioStreamLink("dev", streamId.ToString("N"), streamId.ToString());

        _manager.RefreshLastPlayedStampForStream(streamId.ToString());

        DateTime? refreshed = _manager.GetQueue("dev")!.LastPlayedWrittenAt;
        Assert.NotNull(refreshed);
        Assert.True(refreshed.Value > DateTime.UtcNow - TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// JF-858 THROTTLE gate: a stamp younger than the refresh interval is left
    /// alone, so per-segment fetches (every few seconds) coalesce into one persist
    /// cadence instead of one write per segment.
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_YoungStampThrottle_LeavesStamp_JF858()
    {
        string item = Guid.NewGuid().ToString();
        _manager.RecordLastPlayed("dev", item, DeviceQueueManager.LaunchRoute.VideoApp);
        TestHelpers.BackdateLastPlayedStamp(
            _manager, "dev", DeviceQueueManager.LastPlayedStampRefreshInterval - TimeSpan.FromMinutes(1));
        _manager.RecordVideoAudioStreamLink("dev", item, item);
        DateTime throttled = _manager.GetQueue("dev")!.LastPlayedWrittenAt!.Value;

        _manager.RefreshLastPlayedStampForStream(item);

        Assert.Equal(throttled, _manager.GetQueue("dev")!.LastPlayedWrittenAt);
    }

    /// <summary>
    /// JF-858 LEDGER-MATCH gate: the stale link of an older launch must not
    /// freshen the entry a LATER launch recorded (that launch's own link or route
    /// governs its stamp); only the observation of the stream the ledger still
    /// names refreshes it.
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_LedgerNamesOtherItem_NoRefresh_JF858()
    {
        string linkedItem = Guid.NewGuid().ToString();
        _manager.RecordLastPlayed("dev", Guid.NewGuid().ToString(), DeviceQueueManager.LaunchRoute.Audio);
        TestHelpers.BackdateLastPlayedStamp(_manager, "dev", TimeSpan.FromDays(3));
        _manager.RecordVideoAudioStreamLink("dev", linkedItem, linkedItem);
        DateTime backdated = _manager.GetQueue("dev")!.LastPlayedWrittenAt!.Value;

        _manager.RefreshLastPlayedStampForStream(linkedItem);

        Assert.Equal(backdated, _manager.GetQueue("dev")!.LastPlayedWrittenAt);
    }

    /// <summary>
    /// JF-858 null-stamp policy: a null stamp (the pre-JF-619 legacy tie) is
    /// deliberately NOT refreshed - the window read already treats null as
    /// within-window, and writing a stamp would flip
    /// GetDeviceResumePointer's null-stamp tie rule.
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_NullStampLegacyTie_NoRefresh_JF858()
    {
        string item = Guid.NewGuid().ToString();
        DeviceQueue queue = _manager.GetOrCreateQueue("dev");
        queue.LastPlayedItemId = item;
        queue.LastPlayedLaunchRoute = "VideoApp";
        queue.LastPlayedWrittenAt = null;
        _manager.RecordVideoAudioStreamLink("dev", item, item);

        _manager.RefreshLastPlayedStampForStream(item);

        Assert.Null(_manager.GetQueue("dev")!.LastPlayedWrittenAt);
    }

    /// <summary>
    /// JF-858 reclaim: a cleared device's dead link is dropped by the refresh walk
    /// (its only reclaim opportunity), and the walk must NOT resurrect the cleared
    /// queue - the read is GetQueue, never GetOrCreateQueue.
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_ClearedQueue_DropsLinkAndRecreatesNothing_JF858()
    {
        string item = Guid.NewGuid().ToString();
        _manager.RecordLastPlayed("dev", item, DeviceQueueManager.LaunchRoute.VideoApp);
        _manager.RecordVideoAudioStreamLink("dev", item, item);
        _manager.Clear("dev");

        _manager.RefreshLastPlayedStampForStream(item);

        Assert.Null(_manager.GetQueue("dev"));
    }

    /// <summary>
    /// JF-858 stateful-write verification: the refreshed stamp actually lands in
    /// the persisted queue file (fire the debounce, reload a manager from the same
    /// directory, read the stamp back).
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_PersistRoundTrip_SurvivesReload_JF858()
    {
        string item = Guid.NewGuid().ToString();
        _manager.RecordLastPlayed("dev", item, DeviceQueueManager.LaunchRoute.VideoApp);
        TestHelpers.BackdateLastPlayedStamp(
            _manager, "dev", DeviceQueueManager.LastPlayedStampRefreshInterval + TimeSpan.FromMinutes(5));
        _manager.RecordVideoAudioStreamLink("dev", item, item);
        _manager.RefreshLastPlayedStampForStream(item);
        DateTime refreshed = _manager.GetQueue("dev")!.LastPlayedWrittenAt!.Value;
        _manager.FirePersistForTest("dev");

        using var reloaded = new DeviceQueueManager(_tempDir, _logger);
        Assert.Equal(refreshed, reloaded.GetQueue("dev")!.LastPlayedWrittenAt);
    }

    /// <summary>
    /// JF-858 WINDOW gate (code-review F2): segment requests are anonymous, so a
    /// SIBLING device playing the same stream cannot be told from this device; the
    /// window bound keeps the refresh an EXTENSION of a within-window session and
    /// never a RESURRECTION. Two devices linked to the same stream key with
    /// matching ledger entries: the live device's past-interval stamp refreshes,
    /// the idle device's days-aged stamp does not.
    /// </summary>
    [Fact]
    public void RefreshLastPlayedStampForStream_CrossDeviceSameStream_IdleAgedDeviceNotResurrected_JF858()
    {
        string item = Guid.NewGuid().ToString();
        _manager.RecordLastPlayed("live-dev", item, DeviceQueueManager.LaunchRoute.VideoApp);
        _manager.RecordLastPlayed("idle-dev", item, DeviceQueueManager.LaunchRoute.VideoApp);
        TestHelpers.BackdateLastPlayedStamp(
            _manager, "live-dev", DeviceQueueManager.LastPlayedStampRefreshInterval + TimeSpan.FromMinutes(5));
        TestHelpers.BackdateLastPlayedStamp(_manager, "idle-dev", TimeSpan.FromDays(3));
        _manager.RecordVideoAudioStreamLink("live-dev", item, item);
        _manager.RecordVideoAudioStreamLink("idle-dev", item, item);
        DateTime idleBackdated = _manager.GetQueue("idle-dev")!.LastPlayedWrittenAt!.Value;

        _manager.RefreshLastPlayedStampForStream(item);

        Assert.True(
            _manager.GetQueue("live-dev")!.LastPlayedWrittenAt!.Value > DateTime.UtcNow - TimeSpan.FromMinutes(1),
            "the live device's past-interval stamp refreshed");
        Assert.Equal(idleBackdated, _manager.GetQueue("idle-dev")!.LastPlayedWrittenAt);
    }

    /// <summary>
    /// JF-858 structural invariant (code-review F3): the refresh interval must
    /// stay strictly under the recency window, or a live stream's stamp would age
    /// past the window between refreshes and silently reopen the mid-playback
    /// belt residual this mechanism exists to close. The throttle pins seed their
    /// boundaries from the interval alone, so THIS pin is the only guard of the
    /// relationship between the two constants.
    /// </summary>
    [Fact]
    public void LastPlayedStampRefreshInterval_StaysWithinTheRecencyWindow_JF858()
    {
        Assert.True(
            DeviceQueueManager.LastPlayedStampRefreshInterval < DeviceQueueManager.LastPlayedRecencyWindow,
            "the refresh interval must stay strictly under the recency window (a live stream's stamp never ages past interval + one segment cadence)");
    }

    // =====================================================================
    // Stream-launch ownership + event-device alias (JF-918, upstream issue #43)
    // =====================================================================

    /// <summary>
    /// The Sonos shape (issue #43): intents arrive from the voice endpoint
    /// ("voice-dev") and AudioPlayer events from a second playback endpoint
    /// ("playback-dev") that holds no state of its own. The alias must attribute
    /// the event to the device whose directive launched the stream. Also pins
    /// the UPGRADE shape: a pre-fix empty queue file for the playback endpoint
    /// (old event-side writes; no items, no ledger) must not disqualify it.
    /// </summary>
    [Fact]
    public void ResolveDeviceAlias_ForeignTokenNoOwnState_ReturnsLaunchDevice_JF918()
    {
        string item1 = Guid.NewGuid().ToString();
        string item2 = Guid.NewGuid().ToString();
        _manager.SetQueue("voice-dev", new List<string> { item1, item2 }, currentIndex: 0);
        _manager.RecordLaunchBase("voice-dev", item1, 0, enqueued: false);

        // The pre-fix on-disk shape: an empty queue entry for the event device.
        _manager.GetOrCreateQueue("playback-dev");
        Assert.Empty(_manager.GetQueue("playback-dev")!.ItemIds);

        string alias = _manager.ResolveDeviceAlias("playback-dev", item1);

        Assert.Equal("voice-dev", alias);
    }

    /// <summary>
    /// The multi-Echo household guard: a REAL device that has its own queue must
    /// never be re-attributed to another device, even when the token names an
    /// item another device launched. The shared item is launched by echo1 ONLY:
    /// stamping it from echo2 too would short-circuit on owner==requester and
    /// leave the queue leg untested (code-review JF-918 finding 3).
    /// </summary>
    [Fact]
    public void ResolveDeviceAlias_RequesterOwnsAQueue_ReturnsSelf_JF918()
    {
        string sharedItem = Guid.NewGuid().ToString();
        _manager.SetQueue("echo1", new List<string> { sharedItem }, currentIndex: 0);
        _manager.RecordLaunchBase("echo1", sharedItem, 0, enqueued: false);
        _manager.SetQueue("echo2", new List<string> { Guid.NewGuid().ToString() }, currentIndex: 0);

        string alias = _manager.ResolveDeviceAlias("echo2", sharedItem);

        Assert.Equal("echo2", alias);
    }

    /// <summary>
    /// The single-song displacement guard: a real device that EVER launched
    /// anything holds a non-empty ledger, which keeps it owning its own late
    /// terminal events even after the ledger advances past the token's item
    /// (the single-slot transience that motivated the ledger-EMPTY gate leg;
    /// code-review JF-918 finding 2).
    /// </summary>
    [Fact]
    public void ResolveDeviceAlias_RequesterHoldsALedger_ReturnsSelf_JF918()
    {
        string item = Guid.NewGuid().ToString();
        string otherItem = Guid.NewGuid().ToString();
        _manager.RecordLastPlayed("echo1", otherItem, DeviceQueueManager.LaunchRoute.Audio);
        _manager.RecordLaunchBase("echo2", item, 0, enqueued: false);

        string alias = _manager.ResolveDeviceAlias("echo1", item);

        Assert.Equal("echo1", alias);
    }

    /// <summary>
    /// No token, an unparsable token, or a token nobody launched: the requester
    /// is returned unchanged. An empty requester id is also returned unchanged.
    /// </summary>
    [Fact]
    public void ResolveDeviceAlias_UnknownOrMissingSignals_ReturnsSelf_JF918()
    {
        string item = Guid.NewGuid().ToString();
        _manager.SetQueue("voice-dev", new List<string> { item }, currentIndex: 0);
        _manager.RecordLaunchBase("voice-dev", item, 0, enqueued: false);

        Assert.Equal("playback-dev", _manager.ResolveDeviceAlias("playback-dev", null));
        Assert.Equal("playback-dev", _manager.ResolveDeviceAlias("playback-dev", string.Empty));
        Assert.Equal("playback-dev", _manager.ResolveDeviceAlias("playback-dev", "not-a-guid"));
        Assert.Equal("playback-dev", _manager.ResolveDeviceAlias("playback-dev", Guid.NewGuid().ToString()));
        Assert.Equal(string.Empty, _manager.ResolveDeviceAlias(string.Empty, item));
    }

    /// <summary>
    /// Ownership is written on EVERY AudioPlayer.Play directive, Enqueue
    /// included (RecordLaunchBase fires for both behaviors at the launch
    /// chokepoint). Without the Enqueue leg the alias would die at the track-1
    /// to track-2 boundary: track 2's stream was enqueued by the event path,
    /// not launched by an intent. Also pins the unchanged-value short-circuit
    /// re-stamping ownership (a repeated identical directive refreshes it).
    /// </summary>
    [Fact]
    public void ResolveDeviceAlias_EnqueuedDirectiveAndReissue_KeepOwnershipFresh_JF918()
    {
        string item1 = Guid.NewGuid().ToString();
        string item2 = Guid.NewGuid().ToString();
        _manager.SetQueue("voice-dev", new List<string> { item1, item2 }, currentIndex: 0);
        _manager.RecordLaunchBase("voice-dev", item1, 0, enqueued: false);
        _manager.RecordLaunchBase("voice-dev", item1, 0, enqueued: false);

        _manager.RecordLaunchBase("voice-dev", item2, 0, enqueued: true);

        Assert.Equal("voice-dev", _manager.ResolveDeviceAlias("playback-dev", item1));
        Assert.Equal("voice-dev", _manager.ResolveDeviceAlias("playback-dev", item2));
    }

    /// <summary>
    /// A composite sleep token ("{guid}|sleep:{ticks}") names the same item
    /// through the shared codec; the alias must resolve it like the bare id
    /// (a raw Guid.TryParse would strand every sleep-scoped stream).
    /// </summary>
    [Fact]
    public void ResolveDeviceAlias_CompositeSleepToken_ResolvesThroughCodec_JF918()
    {
        string item = Guid.NewGuid().ToString();
        _manager.SetQueue("voice-dev", new List<string> { item }, currentIndex: 0);
        _manager.RecordLaunchBase("voice-dev", item, 0, enqueued: false);

        string alias = _manager.ResolveDeviceAlias("playback-dev", item + "|sleep:900000000");

        Assert.Equal("voice-dev", alias);
    }

    /// <summary>
    /// Clear is the canonical reclaim for every device-keyed side map (the
    /// JF-739/JF-858 discipline): resetting the launch device must drop its
    /// ownership entries too, so a reset device stops attracting foreign events.
    /// </summary>
    [Fact]
    public void Clear_SweepsStreamOwnershipOfClearedDevice_JF918()
    {
        string item = Guid.NewGuid().ToString();
        _manager.SetQueue("voice-dev", new List<string> { item }, currentIndex: 0);
        _manager.RecordLaunchBase("voice-dev", item, 0, enqueued: false);

        _manager.Clear("voice-dev");

        Assert.Equal("playback-dev", _manager.ResolveDeviceAlias("playback-dev", item));
    }

    /// <summary>
    /// The bounded-sweep pin (the caps idiom): entries past the TTL are dropped
    /// by the next write once the map is over the cap, while the fresh entry
    /// survives. Seeds the cap pressure and the aging from the constants
    /// themselves so a cap or TTL change cannot silently degrade the pin.
    /// </summary>
    [Fact]
    public void StampStreamOwner_TtlSweepAtCapPressure_DropsExpiredKeepsFresh_JF918()
    {
        var fakeTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _manager.SetTimeForTest(fakeTime);
        string staleItem = Guid.NewGuid().ToString();
        _manager.SetQueue("voice-dev", new List<string> { staleItem }, currentIndex: 0);
        _manager.RecordLaunchBase("voice-dev", staleItem, 0, enqueued: false);

        // Age the stale entry past the TTL, then push the map over the cap so
        // the next write's sweep actually runs.
        fakeTime.Advance(DeviceQueueManager.StreamOwnerTtl + TimeSpan.FromMinutes(1));
        for (int i = 0; i < DeviceQueueManager.MaxStreamOwnerEntries; i++)
        {
            _manager.RecordLaunchBase("filler-dev", Guid.NewGuid().ToString(), 0, enqueued: false);
        }

        string freshItem = Guid.NewGuid().ToString();
        _manager.RecordLaunchBase("voice-dev", freshItem, 0, enqueued: false);

        Assert.Equal("playback-dev", _manager.ResolveDeviceAlias("playback-dev", staleItem));
        Assert.Equal("voice-dev", _manager.ResolveDeviceAlias("playback-dev", freshItem));
    }
}
