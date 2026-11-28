// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;

namespace SharpEmu.Libs.VideoOut;

// Opt-in host/guest memory trend logging. The render loop checks ShouldLog before collecting
// any snapshot data, so the disabled path only reads a static bool and allocates nothing.
internal static class MemoryDiagnostics
{
    private static readonly bool s_enabled =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_MEMORY"), "1", StringComparison.Ordinal);
    private static Process? s_process;
    private static long s_nextLogTick;

    internal readonly record struct Snapshot(
        ulong BufferBytes,
        ulong ImageBytes,
        int LiveDeviceAllocations,
        int PeakDeviceAllocations,
        int PendingGpuSubmissions,
        int PendingCommandSubmissions,
        int PendingPublications,
        int PendingImageDestroys,
        int BufferCount,
        int ImageCount,
        int BufferOwnerBlocks,
        ulong HostBufferCachedBytes,
        int ArenaChunks,
        int PipelineCount,
        int ShaderModuleCount,
        int SamplerCount,
        int BindlessRegionCount,
        int BindlessEntryCount,
        ulong ImageDestroyPendingBytes);

    internal static bool ShouldLog(long now)
    {
        if (!s_enabled || now < s_nextLogTick) return false;
        s_nextLogTick = now + 1000;
        return true;
    }

    internal static void Log(GpuDeviceInfo device, in Snapshot snapshot)
    {
        var (budget, usage) = GuestImageCache.SelectBudget(
            device.ReadLocalBudget(), device.DxgiBudget?.Read() ?? default);
        var rss = ReadRss();
        var managedHeap = GC.GetTotalMemory(forceFullCollection: false);
        var genInfo = GC.GetGCMemoryInfo().GenerationInfo;
        ulong gen0 = genInfo.Length > 0 ? (ulong)genInfo[0].SizeAfterBytes : 0;
        ulong gen1 = genInfo.Length > 1 ? (ulong)genInfo[1].SizeAfterBytes : 0;
        ulong gen2 = genInfo.Length > 2 ? (ulong)genInfo[2].SizeAfterBytes : 0;
        ulong gen2Frag = genInfo.Length > 2 ? (ulong)genInfo[2].FragmentationAfterBytes : 0;
        Console.Error.WriteLine(
            $"[GPU][MEM] rss_bytes={rss} managed_heap_bytes={managedHeap} gen0_bytes={gen0} gen1_bytes={gen1} gen2_bytes={gen2} gen2_frag_bytes={gen2Frag} " +
            $"guest_buffer_bytes={snapshot.BufferBytes} guest_image_bytes={snapshot.ImageBytes} " +
            $"live_device_allocations={snapshot.LiveDeviceAllocations} " +
            $"peak_device_allocations={snapshot.PeakDeviceAllocations} " +
            $"device_budget_bytes={budget} device_usage_bytes={usage} " +
            $"pending_gpu_submissions={snapshot.PendingGpuSubmissions} " +
            $"pending_command_submissions={snapshot.PendingCommandSubmissions} " +
            $"pending_publications={snapshot.PendingPublications} " +
            $"pending_image_destroys={snapshot.PendingImageDestroys} " +
            $"guest_buffer_count={snapshot.BufferCount} guest_image_count={snapshot.ImageCount} " +
            $"buffer_owner_blocks={snapshot.BufferOwnerBlocks} " +
            $"host_buffer_cached_bytes={snapshot.HostBufferCachedBytes} arena_chunks={snapshot.ArenaChunks} " +
            $"pipeline_count={snapshot.PipelineCount} shader_module_count={snapshot.ShaderModuleCount} " +
            $"sampler_count={snapshot.SamplerCount} bindless_region_count={snapshot.BindlessRegionCount} " +
            $"bindless_entry_count={snapshot.BindlessEntryCount} " +
            $"image_destroy_pending_bytes={snapshot.ImageDestroyPendingBytes}");
    }

    private static long ReadRss()
    {
        try
        {
            var process = s_process ??= Process.GetCurrentProcess();
            process.Refresh();
            return process.WorkingSet64;
        }
        catch (Exception)
        {
            // Memory reporting is diagnostic only and must not take down the presenter.
            return 0;
        }
    }
}
