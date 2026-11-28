// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

internal readonly record struct BufferRetirementPlan(
    ulong LatestEligibleTick, int MaximumBufferCount, bool DownloadDirtyBuffers);

// Collection ticks measure cache activity, not elapsed time.
internal sealed class BufferRetirementPolicy
{
    private ulong _collectionThreshold = 1024UL * 1024 * 1024;
    private ulong _criticalThreshold = 2048UL * 1024 * 1024;

    public ulong CurrentTick { get; private set; }

    public void SetThresholds(ulong collectionThreshold, ulong criticalThreshold)
    {
        _collectionThreshold = collectionThreshold;
        _criticalThreshold = criticalThreshold;
    }

    public bool TryBeginCollection(ulong usedMemory, out BufferRetirementPlan plan)
    {
        var tick = CurrentTick++;
        plan = default;
        if (usedMemory < _collectionThreshold)
        {
            return false;
        }

        var downloadDirtyBuffers = usedMemory >= _criticalThreshold;
        var minimumAge = downloadDirtyBuffers ? 80UL : 160UL;
        // Under critical pressure the retirements must keep pace with a streaming title.
        var maximum = downloadDirtyBuffers
            ? (int)Math.Min(192UL, 64UL + (usedMemory - _criticalThreshold) / (8UL << 20))
            : 32;
        plan = new BufferRetirementPlan(
            tick - Math.Min(minimumAge, tick), maximum, downloadDirtyBuffers);
        return true;
    }
}
