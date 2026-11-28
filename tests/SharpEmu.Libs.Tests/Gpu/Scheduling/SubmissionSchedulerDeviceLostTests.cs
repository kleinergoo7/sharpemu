// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Scheduling;

[Collection(SchedulingStateCollection.Name)]
public sealed class SubmissionSchedulerDeviceLostTests
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type PresenterType = typeof(VulkanVideoPresenter).GetNestedType("Presenter", BindingFlags.NonPublic)!;

    [Theory]
    [InlineData("ErrorDeviceLost", true)]
    [InlineData("vkQueueSubmit2 failed: ErrorDeviceLost, tick=3", true)]
    [InlineData("ErrorOutOfDeviceMemory", true)]
    [InlineData("ErrorOutOfHostMemory", true)]
    [InlineData("radv: Not enough memory for submission", true)]
    [InlineData("VK_SUCCESS", false)]
    [InlineData("ErrorInitializationFailed", false)]
    [InlineData("", false)]
    public void DeviceLostMappingOnlyMatchesSubmitOutOfMemory(string failure, bool expected)
    {
        Assert.Equal(expected, SubmissionScheduler.IsDeviceLostFailure(failure));
    }

    [Theory]
    [InlineData("ErrorDeviceLost")]
    [InlineData("ErrorOutOfDeviceMemory")]
    [InlineData("ErrorOutOfHostMemory")]
    public void SubmitMapsOutOfMemoryToCatchableThrow(string failureName)
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice { SubmitFailure = failureName, FailSubmit = true };
        using var scheduler = NewActiveScheduler(device);

        var failure = Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.Submit());

        Assert.Contains(failureName, failure.Message);
        Assert.Equal(failureName == "ErrorDeviceLost", failure.DeviceLost);
        Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.Wait(1));
        Assert.Empty(fatal.Messages);
        device.FailSubmit = false;
        device.CompleteOnSubmit = true;
    }

    [Fact]
    public void KnownDeviceLossGuardsSubmissionAndFinishBeforeDeviceAccess()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice { FailSubmit = true, SubmitFailure = "ErrorDeviceLost" };
        var scheduler = NewActiveScheduler(device);

        Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.Submit());
        var logLength = device.Log.Length;

        Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.FlushDeferred([]));
        Assert.Throws<SubmissionScheduler.DeviceLostException>(scheduler.Finish);
        Assert.Equal(logLength, device.Log.Length);
        Assert.Empty(fatal.Messages);
        scheduler.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WaitingOnAFailedTickAfterDeviceLossPreservesTheLossFlag(bool deferred)
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice();
        var scheduler = NewActiveScheduler(device);
        if (deferred)
        {
            scheduler.FlushDeferred([]);
        }

        device.FailSubmit = true;
        device.SubmitFailure = "ErrorDeviceLost";
        if (deferred)
        {
            Assert.Throws<SubmissionScheduler.DeviceLostException>(scheduler.SubmitDeferred);
        }
        else
        {
            Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.Submit());
        }

        var failure = Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.Wait(1));
        Assert.True(failure.DeviceLost);
        Assert.Empty(fatal.Messages);
        scheduler.Dispose();
    }

    [Fact]
    public void SubmitDeferredMapsOutOfMemoryToCatchableThrowAndKeepsDeferredForRetry()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var worker = scheduler.CreateRecordingBuffer(new RecordingRenderingState());
        scheduler.BeginRecording(worker);
        scheduler.EndRecording(worker);

        Assert.Equal(1UL, scheduler.FlushDeferred([worker]));
        Assert.Empty(device.Submits);

        device.FailSubmitTimes = 1;
        device.SubmitFailure = "ErrorOutOfDeviceMemory";
        var failure = Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.SubmitDeferred());

        Assert.Contains("ErrorOutOfDeviceMemory", failure.Message);
        Assert.False(failure.DeviceLost);
        Assert.Empty(fatal.Messages);
        Assert.Empty(device.Submits);

        // The deferred queue is untouched by the failure, so the retry resubmits
        // the same buffers exactly once.
        scheduler.SubmitDeferred();

        var submit = Assert.Single(device.Submits);
        Assert.Equal(1UL, submit.Tick);
        Assert.Equal(2, submit.Buffers.Length);
        Assert.Empty(fatal.Messages);
    }

    [Fact]
    public void EnsureSubmittedFlushesOnlyTheDeferredBuffers()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var worker = scheduler.CreateRecordingBuffer(new RecordingRenderingState());
        scheduler.BeginRecording(worker);
        scheduler.EndRecording(worker);

        Assert.Equal(1UL, scheduler.FlushDeferred([worker]));
        Assert.Empty(device.Submits);

        scheduler.EnsureSubmitted(1);

        var submit = Assert.Single(device.Submits);
        Assert.Equal(1UL, submit.Tick);
        Assert.Equal(new[] { "b0", "b4" }, submit.Buffers.Select(device.Name));
        Assert.False(scheduler.Current.IsInvalid);
    }

    [Fact]
    public void EighthDeferredSubmitFailureIsRetryableAndWakesCompletionAfterSuccess()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice();
        var completions = 0;
        var priorityCompletions = 0;
        var scheduler = new SubmissionScheduler(device, new RecordingRenderingState(),
            completed: _ => Interlocked.Increment(ref completions));
        scheduler.Begin(new SubmissionContext());
        try
        {
            for (var index = 1; index < 8; index++)
            {
                Assert.Equal((ulong)index, scheduler.FlushDeferred([]));
                if (index == 1)
                {
                    // Gate an early deferred tick, then let later ticks advance the batch watermark.
                    scheduler.QueuePriorityCompletionAction(() => Interlocked.Increment(ref priorityCompletions));
                }
            }

            Assert.Empty(device.Submits);
            device.FailSubmitTimes = 1;
            device.SubmitFailure = "ErrorOutOfHostMemory";

            Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.FlushDeferred([]));
            Assert.True(scheduler.Current.IsInvalid);
            Assert.Empty(device.Submits);
            Assert.Equal(0, completions);
            Assert.Equal(0, priorityCompletions);

            device.CompleteOnSubmit = true;
            scheduler.EnsureSubmitted(8);

            var submit = Assert.Single(device.Submits);
            Assert.Equal(8UL, submit.Tick);
            Assert.Equal(8, submit.Buffers.Length);
            Assert.True(WaitUntil(() => Volatile.Read(ref completions) == 8));
            Assert.Equal(1, Volatile.Read(ref priorityCompletions));
            Assert.Empty(fatal.Messages);
        }
        finally
        {
            device.FailSubmit = false;
            device.CompleteOnSubmit = true;
            scheduler.Dispose();
        }
    }

    [Fact]
    public async Task ShutdownAfterEighthDeferredFailureAbandonsTheUnsignalledBatch()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice();
        var completions = 0;
        var scheduler = new SubmissionScheduler(device, new RecordingRenderingState(),
            completed: _ => Interlocked.Increment(ref completions));
        scheduler.Begin(new SubmissionContext());
        try
        {
            for (var index = 1; index < 8; index++)
            {
                scheduler.FlushDeferred([]);
            }

            device.FailSubmit = true;
            device.SubmitFailure = "ErrorOutOfDeviceMemory";
            Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.FlushDeferred([]));

            var shutdown = Task.Run(scheduler.Shutdown);
            Assert.True(await CompletesWithin(shutdown, 5000));
            await shutdown;

            Assert.Equal(0, completions);
            Assert.DoesNotContain("wait 8", device.Log);
            Assert.True(scheduler.Current.IsInvalid);
            Assert.False(scheduler.PriorityWorkerAlive);
            Assert.Empty(fatal.Messages);
        }
        finally
        {
            device.FailSubmit = false;
            scheduler.Dispose();
        }
    }

    [Fact]
    public async Task ShutdownAfterPersistentSubmitFailureWaitsOnlyForSuccessfulWork()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        var scheduler = NewActiveScheduler(device);
        Assert.Equal(1UL, scheduler.Submit());
        scheduler.BeginCommand();

        device.FailSubmit = true;
        device.SubmitFailure = "ErrorOutOfHostMemory";
        var priorityRan = false;
        var deferredRan = false;
        scheduler.QueuePriorityCompletionAction(() => priorityRan = true);
        scheduler.QueueCompletionAction(() => deferredRan = true);

        var shutdown = Task.Run(scheduler.Shutdown);
        Assert.True(await CompletesWithin(shutdown, 5000));
        await shutdown;

        Assert.False(priorityRan);
        Assert.False(deferredRan);
        Assert.DoesNotContain("wait 2", device.Log);
        Assert.True(scheduler.Current.IsInvalid);
        Assert.False(scheduler.PriorityWorkerAlive);
        Assert.Empty(fatal.Messages);
        scheduler.Dispose();
    }

    [Fact]
    public async Task ShutdownAfterDeviceLostSubmitDoesNotQueryOrWaitTheTimeline()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        var scheduler = NewActiveScheduler(device);
        scheduler.Submit();
        scheduler.BeginCommand();

        device.FailSubmit = true;
        device.SubmitFailure = "ErrorDeviceLost";
        device.ReadFailure = "ErrorDeviceLost";
        device.WaitFailure = "ErrorDeviceLost";
        var priorityRan = false;
        scheduler.QueuePriorityCompletionAction(() => priorityRan = true);
        var loss = Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.Submit());
        Assert.True(loss.DeviceLost);
        var logLength = device.Log.Length;

        var shutdown = Task.Run(scheduler.Shutdown);
        Assert.True(await CompletesWithin(shutdown, 5000));
        await shutdown;

        Assert.False(priorityRan);
        Assert.Equal(logLength, device.Log.Length);
        Assert.True(scheduler.Current.IsInvalid);
        Assert.False(scheduler.PriorityWorkerAlive);
        Assert.Empty(fatal.Messages);
        scheduler.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PriorityTimelineDeviceLossIsCatchableAndShutdownSkipsTheDevice(bool failRead)
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice();
        var completions = 0;
        var scheduler = new SubmissionScheduler(device, new RecordingRenderingState(),
            completed: _ => Interlocked.Increment(ref completions));
        scheduler.Begin(new SubmissionContext());
        device.ReadFailure = failRead ? "ErrorDeviceLost" : null;
        device.WaitFailure = failRead ? null : "ErrorDeviceLost";
        var priorityRan = false;
        scheduler.QueuePriorityCompletionAction(() => priorityRan = true);

        scheduler.Submit();
        var drain = Task.Run(scheduler.WaitForAllPriorityOperations);
        Assert.True(await CompletesWithin(drain, 5000));
        await drain;

        Assert.False(priorityRan);
        Assert.Equal(0, Volatile.Read(ref completions));
        var waitFailure = Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.Wait(1));
        Assert.True(waitFailure.DeviceLost);
        var logLength = device.Log.Length;

        var shutdown = Task.Run(scheduler.Shutdown);
        Assert.True(await CompletesWithin(shutdown, 5000));
        await shutdown;

        Assert.Equal(logLength, device.Log.Length);
        Assert.False(scheduler.PriorityWorkerAlive);
        Assert.Empty(fatal.Messages);
        scheduler.Dispose();
    }

    [Fact]
    public async Task DeviceLossClearingThePriorityQueueWakesABlockedWaiter()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice();
        var scheduler = NewActiveScheduler(device);
        var priorityRan = false;
        scheduler.QueuePriorityCompletionAction(() => priorityRan = true);
        var waiter = Task.Run(scheduler.WaitForAllPriorityOperations);
        Assert.False(await CompletesWithin(waiter, 50));

        device.ReadFailure = "ErrorDeviceLost";
        Assert.Throws<SubmissionScheduler.DeviceLostException>(scheduler.RunCompletedOperations);
        Assert.True(await CompletesWithin(waiter, 5000));
        await waiter;

        Assert.False(priorityRan);
        var shutdown = Task.Run(scheduler.Shutdown);
        Assert.True(await CompletesWithin(shutdown, 5000));
        await shutdown;
        Assert.False(scheduler.PriorityWorkerAlive);
        Assert.Empty(fatal.Messages);
        scheduler.Dispose();
    }

    [Fact]
    public async Task ShutdownDoesNotSwallowANonOutOfMemoryFatal()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice { FailSubmit = true, SubmitFailure = "ErrorInitializationFailed" };
        var scheduler = NewActiveScheduler(device);
        var priorityRan = false;
        scheduler.QueuePriorityCompletionAction(() => priorityRan = true);

        var shutdown = Task.Run(scheduler.Shutdown);
        Assert.True(await CompletesWithin(shutdown, 5000));
        var failure = Assert.Throws<SchedulerFatalException>(() => shutdown.GetAwaiter().GetResult());

        Assert.Contains("ErrorInitializationFailed", failure.Message);
        Assert.Equal(failure.Message, fatal.Messages.Single());
        Assert.False(priorityRan);
        Assert.True(scheduler.Current.IsInvalid);
        Assert.False(scheduler.PriorityWorkerAlive);
        scheduler.Dispose();
    }

    [Fact]
    public void UnknownTickWaitStaysFatal()
    {
        using var fatal = new FatalScope();
        var device = new FakeTickDevice { FailSubmit = true, SubmitFailure = "ErrorDeviceLost" };
        using var scheduler = NewActiveScheduler(device);

        // Invariant violations (ticks that were never issued) must not become catchable.
        Assert.Throws<SchedulerFatalException>(() => scheduler.Wait(scheduler.CurrentTick + 5));
        Assert.Single(fatal.Messages);
        device.FailSubmit = false;
        device.CompleteOnSubmit = true;
    }

    [Fact]
    public void PresenterMarksTypedSchedulerDeviceLoss()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var failure = new SubmissionScheduler.DeviceLostException(
            "vkQueueSubmit2 failed: ErrorDeviceLost, tick=1", deviceLost: true);
        Assert.True(TryMarkDeviceLost(presenter, failure));
        Assert.True((bool)Get(presenter, "_deviceLost"));
    }

    [Theory]
    [InlineData("vkQueueSubmit2 failed: ErrorOutOfDeviceMemory, tick=2")]
    [InlineData("vkQueueSubmit2 failed: ErrorOutOfHostMemory, tick=3")]
    public void PresenterKeepsTheDeviceForRecoverableSubmitOom(string message)
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var failure = new SubmissionScheduler.DeviceLostException(message, deviceLost: false);
        Assert.False(TryMarkDeviceLost(presenter, failure));
        Assert.False((bool)Get(presenter, "_deviceLost"));
    }

    [Theory]
    [InlineData("allocation failed with ErrorOutOfDeviceMemory")]
    [InlineData("allocation failed with ErrorOutOfHostMemory")]
    [InlineData("radv: Not enough memory for allocation")]
    [InlineData("vkQueueSubmit failed with ErrorDeviceLost")]
    [InlineData("ErrorInitializationFailed")]
    public void PresenterDoesNotInferDeviceLossFromExceptionMessages(string message)
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);

        Assert.False(TryMarkDeviceLost(presenter, new InvalidOperationException(message)));
        Assert.False((bool)Get(presenter, "_deviceLost"));
    }

    private static object Get(object target, string name) =>
        target.GetType().GetField(name, InstanceMembers)!.GetValue(target)!;

    private static bool TryMarkDeviceLost(object presenter, Exception exception) =>
        (bool)PresenterType.GetMethod("TryMarkDeviceLost", InstanceMembers)!.Invoke(presenter, [exception])!;
}
