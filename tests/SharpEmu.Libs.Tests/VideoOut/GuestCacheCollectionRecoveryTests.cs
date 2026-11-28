// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class GuestCacheCollectionRecoveryTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan = fixture.Vulkan;

    [Fact]
    public async Task RunGuestCacheCollectionEvictsBeforeOneSuccessfulRetry()
    {
        if (_vulkan is null) return;
        using var fatal = new FatalScope();
        var stages = new List<string>();
        var presenter = CreatePressurePresenter(stages, persistentFailure: false);
        try
        {
            var device = (LoggingTickDevice)presenter.Harness.Worker.Device;
            await RunBounded(presenter, () => presenter.InvokeMethod("RunGuestCacheCollection", false));

            Assert.Equal(
                new[] { "initial_wait", "image_eviction", "buffer_eviction", "submission_collection", "explicit_wait" },
                stages);
            Assert.Equal(2, device.Log.Count(entry => entry == "submit 2"));
            Assert.False(presenter.GetField<bool>("_deviceLost"));
            Assert.Empty(fatal.Messages);
        }
        finally
        {
            await DisposeBounded(presenter);
        }
    }

    [Fact]
    public async Task RunGuestCacheCollectionPersistentRetryFailureMarksLostAndReturns()
    {
        if (_vulkan is null) return;
        using var fatal = new FatalScope();
        var stages = new List<string>();
        var presenter = CreatePressurePresenter(stages, persistentFailure: true, submitFailure: "ErrorDeviceLost");
        try
        {
            var device = (LoggingTickDevice)presenter.Harness.Worker.Device;
            await RunBounded(presenter, () => presenter.InvokeMethod("RunGuestCacheCollection", false));

            Assert.Equal(new[] { "initial_wait", "image_eviction", "buffer_eviction", "submission_collection" }, stages);
            // Genuine device loss makes the scheduler refuse the retry submit.
            Assert.Equal(1, device.Log.Count(entry => entry == "submit 2"));
            Assert.True(presenter.GetField<bool>("_deviceLost"));
            Assert.Empty(fatal.Messages);

            // Let the harness finish its now-abandoned recording during disposal.
            device.FailSubmit = false;
        }
        finally
        {
            // Genuine device loss cannot run the scheduler's GPU drains on dispose.
            await DisposeAfterProductionShutdownBounded(presenter);
        }
    }

    [Fact]
    public async Task RunGuestCacheCollectionPersistentOomDropsTheFrameAndKeepsTheDevice()
    {
        if (_vulkan is null) return;
        using var fatal = new FatalScope();
        var stages = new List<string>();
        var presenter = CreatePressurePresenter(stages, persistentFailure: true);
        try
        {
            var device = (LoggingTickDevice)presenter.Harness.Worker.Device;
            await RunBounded(presenter, () => presenter.InvokeMethod("RunGuestCacheCollection", false));

            Assert.Equal(new[] { "initial_wait", "image_eviction", "buffer_eviction", "submission_collection" }, stages);
            Assert.Equal(2, device.Log.Count(entry => entry == "submit 2"));
            // Submit OOM is recoverable: drop the frame instead of losing the device.
            Assert.False(presenter.GetField<bool>("_deviceLost"));
            Assert.Empty(fatal.Messages);

            device.FailSubmit = false;
        }
        finally
        {
            await DisposeBounded(presenter);
        }
    }

    [Fact]
    public async Task RunGuestCacheCollectionReportsAnEvictionStageFailureAtThatStage()
    {
        if (_vulkan is null) return;
        using var fatal = new FatalScope();
        var stages = new List<string>();
        var presenter = CreatePressurePresenter(stages, persistentFailure: false);
        try
        {
            var device = (LoggingTickDevice)presenter.Harness.Worker.Device;
            presenter.SetField("GuestCacheCollectionStageForTest", (Action<string>)(stage =>
            {
                stages.Add(stage);
                if (stage == "image_eviction")
                {
                    throw new SubmissionScheduler.DeviceLostException(
                        "image eviction submit failed", deviceLost: true);
                }
            }));

            var previousError = Console.Error;
            using var output = new StringWriter();
            Console.SetError(TextWriter.Synchronized(output));
            try
            {
                await RunBounded(presenter, () => presenter.InvokeMethod("RunGuestCacheCollection", false));
            }
            finally
            {
                Console.SetError(previousError);
            }

            Assert.Equal(new[] { "initial_wait", "image_eviction" }, stages);
            Assert.Single(device.Log, entry => entry == "submit 2");
            Assert.True(presenter.GetField<bool>("_deviceLost"));
            Assert.Contains("stage=image_eviction", output.ToString());
            Assert.DoesNotContain("stage=explicit_wait", output.ToString());
            Assert.Empty(fatal.Messages);
            device.FailSubmit = false;
        }
        finally
        {
            await DisposeBounded(presenter);
        }
    }

    [Fact]
    public async Task DirectBatchFailureClosesTheBatchAndPersistentFailureStillAllowsDispose()
    {
        if (_vulkan is null) return;
        using var fatal = new FatalScope();
        var presenter = new PresenterUnderTest(_vulkan!);
        try
        {
            var device = (LoggingTickDevice)presenter.Harness.Worker.Device;
            var resourceType = PresenterUnderTest.PresenterType.DeclaringType!
                .GetNestedType("SubmissionUploadResources", BindingFlags.NonPublic)!;
            var resource = Activator.CreateInstance(resourceType, nonPublic: true)!;
            var batch = presenter.GetField<IList>("_batchResources");
            batch.Add(resource);
            device.FailSubmit = true;
            device.SubmitFailure = "ErrorOutOfDeviceMemory";

            await RunBounded(presenter, () =>
            {
                presenter.InvokeMethod("EnsureBatchedGuestCommands");
                Assert.Throws<SubmissionScheduler.DeviceLostException>(
                    () => presenter.InvokeMethod("FlushGuestBatch", false));
                Assert.False(presenter.GetField<bool>("_batchOpen"));
            });

            Assert.Empty(batch);
            Assert.Equal(0UL, presenter.GetField<ulong>("_submitTimeline"));
            Assert.Empty(presenter.GetField<IEnumerable>("_pendingGuestSubmissions"));
            var spare = presenter.GetField<ICollection>("_spareSubmissionResources");
            Assert.Same(resource, spare.Cast<object>().Single());
            Assert.Single(device.Log, entry => entry == "submit 1");
        }
        finally
        {
            // Keep FailSubmit set: teardown must tolerate the persistent OOM path.
            Assert.True(((LoggingTickDevice)presenter.Harness.Worker.Device).FailSubmit);
            await DisposeBounded(presenter);
        }

        Assert.Empty(fatal.Messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PresenterDeviceLossDisposeCompletesWithoutGpuDrains(bool keepValidRecording)
    {
        if (_vulkan is null) return;
        using var fatal = new FatalScope();
        var presenter = new PresenterUnderTest(_vulkan!);
        try
        {
            var device = (LoggingTickDevice)presenter.Harness.Worker.Device;
            device.FailSubmit = true;
            device.SubmitFailure = "ErrorDeviceLost";
            await RunBounded(presenter, () =>
            {
                var scheduler = presenter.Harness.Scheduler;
                Assert.Throws<SubmissionScheduler.DeviceLostException>(() => scheduler.Flush());
                if (keepValidRecording)
                {
                    scheduler.BeginCommand();
                }

                Assert.Equal(keepValidRecording, !scheduler.Current.IsInvalid);
            });
            var logLength = device.Log.Length;

            await RunBounded(presenter, () => presenter.InvokeMethod("ShutdownScheduler"));

            Assert.Equal(logLength, device.Log.Length);
            Assert.Equal(keepValidRecording, !presenter.Harness.Scheduler.Current.IsInvalid);
            Assert.True(device.FailSubmit);
            Assert.True(presenter.GetField<bool>("_deviceLost"));
            Assert.Empty(fatal.Messages);
            presenter.Harness.MarkShutDown();
        }
        finally
        {
            await DisposeAfterProductionShutdownBounded(presenter);
        }
    }

    private static async Task RunBounded(PresenterUnderTest presenter, Action action)
    {
        var run = Task.Run(() => presenter.Run(action));
        Assert.True(await SchedulingTestSupport.CompletesWithin(run, 5000));
        await run;
    }

    private static async Task DisposeBounded(PresenterUnderTest presenter)
    {
        var dispose = Task.Run(presenter.Dispose);
        Assert.True(await SchedulingTestSupport.CompletesWithin(dispose, 5000));
        await dispose;
    }

    private static async Task DisposeAfterProductionShutdownBounded(PresenterUnderTest presenter)
    {
        var dispose = Task.Run(() =>
        {
            presenter.Harness.MarkShutDown();
            presenter.GetField<DescriptorHeap>("_descriptorHeap").Dispose();
            presenter.Samplers.Dispose();
            presenter.HostBuffers.Dispose();
            presenter.InvokeMethod("DestroyRenderPipelines");
            presenter.Harness.Dispose();
        });
        Assert.True(await SchedulingTestSupport.CompletesWithin(dispose, 5000));
        await dispose;
    }

    private PresenterUnderTest CreatePressurePresenter(
        List<string> stages, bool persistentFailure, string submitFailure = "ErrorOutOfDeviceMemory")
    {
        var presenter = new PresenterUnderTest(_vulkan!);
        var device = (LoggingTickDevice)presenter.Harness.Worker.Device;
        presenter.Harness.Images.SetCollectionThresholds(0UL, 0UL, 0UL, 0UL);
        presenter.SetField("GuestCacheCollectionStageForTest", (Action<string>)stages.Add);
        presenter.Run(() =>
        {
            var scheduler = presenter.Harness.Scheduler;
            Assert.Equal(1UL, scheduler.Submit());
            scheduler.Wait(1);
            scheduler.BeginCommand();
            presenter.InvokeMethod("EnsureBatchedGuestCommands");
            device.FailSubmit = persistentFailure;
            device.FailSubmitTimes = persistentFailure ? 0 : 1;
            device.SubmitFailure = submitFailure;
            Assert.Equal(2UL, (ulong)presenter.InvokeMethod("FlushGuestBatch", true)!);
        });
        return presenter;
    }
}
