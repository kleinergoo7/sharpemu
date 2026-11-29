// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.Gpu.Images;

// A texture streamed into its address range maps only its resident mips. A tiled chain puts
// the mip tail and small levels at the start and level 0 at the end, so the resident part is
// a backed prefix. The GPU samples only resident levels; the unmapped rest reads as zero.
// Exact reads use TryRead; uploads use TryReadOrZeroHoles, which zero-fills every unmapped
// page as an uncommitted page does on the GPU.
internal static class ResidentImageBacking
{
    private const ulong Page = 1UL << 12;

    // SHARPEMU_IMAGE_BACKING_HOLES=1 (default off): unmapped pages anywhere after the first are zero-filled instead of
    // failing for the exact read path. Image uploads always zero-fill holes, independently of this opt-in.
    private static readonly bool AllowHoles =
        Environment.GetEnvironmentVariable("SHARPEMU_IMAGE_BACKING_HOLES") == "1";

    private const int MaxWarnedRanges = 1024;

    private static readonly ConcurrentDictionary<(ulong Address, ulong Size), byte> WarnedHoleRanges = new();

    // The exact full-range read is shared by the strict path and the upload path. A partial
    // backing must never look like a complete read; each caller handles it differently.
    private static bool TryReadExact(IGuestBackedSpace backing, ulong address, Span<byte> destination) =>
        backing.TryReadBacking(address, destination) ||
        KernelMemoryCompatExports.TryReadPrtBacking(backing, address, destination);

    // Reads image bytes from CPU-visible backing or PRT backing. A streamed texture's image holds only its
    // resident levels and its upload reads only their bytes, so an unmapped byte inside them is an error,
    // not a level to zero; SHARPEMU_IMAGE_BACKING_HOLES=1 still zero-fills the unmapped pages instead.
    internal static bool TryRead(IGuestBackedSpace backing, ulong address, Span<byte> destination) =>
        TryReadExact(backing, address, destination) ||
        AllowHoles && TryReadResidentPrefix(backing, address, destination, allowHoles: true);

    // Image uploads feed the GPU, where an unmapped (uncommitted or sparse) page reads as zero.
    // Copy every backed page and zero-fill every hole, including a backed page after a hole and
    // an unbacked tail, and report the hole once per range. Only a backed page whose bytes
    // cannot be read fails: real guest bytes cannot be replaced with a zero fill.
    internal static bool TryReadOrZeroHoles(IGuestBackedSpace backing, ulong address, Span<byte> destination) =>
        TryReadExact(backing, address, destination) ||
        ZeroIfUnbacked(backing, address, destination) ||
        TryReadZeroingHoles(backing, address, destination);

    private static bool ZeroIfUnbacked(IGuestBackedSpace backing, ulong address, Span<byte> destination)
    {
        var size = (ulong)destination.Length;
        if (size == 0)
        {
            return false;
        }

        // A range outside the ordinary backing map can still be PRT-resident.
        if (KernelMemoryCompatExports.TryReadPrtBacking(backing, address, destination))
        {
            return true;
        }

        // Zero-fill only when no byte of the range is backed. A range with an
        // unbacked head but a backed tail still holds real bytes, so it falls
        // through to the per-page upload fallback instead of being cleared whole.
        for (ulong offset = 0; offset < size;)
        {
            var chunk = Math.Min(Page - ((address + offset) & (Page - 1)), size - offset);
            if (backing.IsBackedRange(address + offset, chunk))
            {
                return false;
            }

            offset += chunk;
        }

        destination.Clear();
        return true;
    }

    private static bool TryReadZeroingHoles(IGuestBackedSpace backing, ulong address, Span<byte> destination)
    {
        var size = (ulong)destination.Length;
        if (size == 0)
        {
            return false;
        }

        var backedPages = 0;
        var holePages = 0;
        ulong holeBytes = 0;
        for (ulong offset = 0; offset < size;)
        {
            var chunk = Math.Min(Page - ((address + offset) & (Page - 1)), size - offset);
            var target = destination.Slice((int)offset, (int)chunk);
            if (backing.IsBackedRange(address + offset, chunk))
            {
                // The page holds real guest bytes. A read that fails here must reach the
                // caller as a failed upload, not become a zeroed hole.
                if (!backing.TryReadBacking(address + offset, target))
                {
                    return false;
                }

                backedPages++;
            }
            else if (KernelMemoryCompatExports.TryReadPrtBacking(backing, address + offset, target))
            {
                // A page outside the ordinary backing map can still be PRT-resident; read it
                // rather than treating real texels as a hole.
                backedPages++;
            }
            else
            {
                target.Clear();
                holePages++;
                holeBytes += chunk;
            }

            offset += chunk;
        }

        if (holeBytes != 0)
        {
            WarnHolesOnce(address, size, backedPages, holePages, holeBytes);
        }

        return true;
    }

    private static void WarnHolesOnce(ulong address, ulong size, int backedPages, int holePages, ulong holeBytes)
    {
        if (WarnedHoleRanges.Count >= MaxWarnedRanges || !WarnedHoleRanges.TryAdd((address, size), 0))
        {
            return;
        }

        Console.Error.WriteLine(
            $"[GPU][WARN] Image upload zero-filled unmapped guest pages: address=0x{address:X16} size=0x{size:X16} " +
            $"backed_pages={backedPages} zeroed_pages={holePages} zeroed_bytes=0x{holeBytes:X16}; " +
            "unmapped pages read as zero on the GPU, backed pages were copied.");
    }

    // Copies the backed prefix page by page and zero-fills the unmapped tail. A backed page
    // after a hole is not a mip chain, so it is rejected unless allowHoles; neither is a
    // backed page whose bytes cannot be read, since those bytes cannot be replaced.
    internal static bool TryReadResidentPrefix(IGuestBackedSpace backing, ulong address, Span<byte> destination) =>
        TryReadResidentPrefix(backing, address, destination, AllowHoles);

    internal static bool TryReadResidentPrefix(IGuestBackedSpace backing, ulong address, Span<byte> destination, bool allowHoles)
    {
        var size = (ulong)destination.Length;
        if (size == 0)
        {
            return false;
        }

        if (!backing.IsBackedRange(address, 1))
        {
            // The prefix has no ordinary backing; a PRT-resident range is still readable.
            return KernelMemoryCompatExports.TryReadPrtBacking(backing, address, destination);
        }

        var resident = true;
        for (ulong offset = 0; offset < size;)
        {
            var chunk = Math.Min(Page - ((address + offset) & (Page - 1)), size - offset);
            var target = destination.Slice((int)offset, (int)chunk);
            var backed = backing.IsBackedRange(address + offset, chunk);
            if (backed && !resident && !allowHoles)
            {
                return false;
            }

            if (!backed && KernelMemoryCompatExports.TryReadPrtBacking(backing, address + offset, target))
            {
                // A PRT-resident page outside the backing map holds real texels.
                resident = false;
            }
            else if (!backed)
            {
                resident = false;
                target.Clear();
            }
            else
            {
                // The page holds real guest bytes. A read that fails here must
                // reach the caller as a failed upload, not become a zeroed hole.
                if (!backing.TryReadBacking(address + offset, target))
                {
                    return false;
                }

                resident = true;
            }

            offset += chunk;
        }

        return true;
    }
}
