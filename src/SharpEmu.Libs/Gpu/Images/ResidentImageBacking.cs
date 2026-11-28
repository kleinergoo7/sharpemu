// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.Gpu.Images;

// A texture streamed into its address range maps only its resident mips. A tiled chain puts
// the mip tail and small levels at the start and level 0 at the end, so the resident part is
// a backed prefix. The GPU samples only resident levels; the unmapped rest reads as zero.
internal static class ResidentImageBacking
{
    private const ulong Page = 1UL << 12;

    // SHARPEMU_IMAGE_BACKING_HOLES=1 (default off): unmapped pages anywhere after the first are zero-filled instead of
    // failing. Games sample images whose backing has a backed page after a hole, and that failure is
    // fatal.
    private static readonly bool AllowHoles =
        Environment.GetEnvironmentVariable("SHARPEMU_IMAGE_BACKING_HOLES") == "1";

    // Reads image bytes from CPU-visible backing or PRT backing. A streamed texture's image holds only its
    // resident levels and its upload reads only their bytes, so an unmapped byte inside them is an error,
    // not a level to zero; SHARPEMU_IMAGE_BACKING_HOLES=1 still zero-fills the unmapped pages instead.
    internal static bool TryRead(IGuestBackedSpace backing, ulong address, Span<byte> destination) =>
        backing.TryReadBacking(address, destination) ||
        KernelMemoryCompatExports.TryReadPrtBacking(backing, address, destination) ||
        AllowHoles && TryReadResidentPrefix(backing, address, destination, allowHoles: true);

    // A GPU-direct display buffer can be registered without any CPU-visible
    // backing: the guest renders into it and the display reads it on the GPU
    // side. When the first flip happens before any render, there are no guest
    // bytes to upload, so present a cleared frame instead of treating the
    // entire range as a fatal read error. A streamed image can instead map
    // only a resident prefix of its range: copy those guest bytes and let the
    // unmapped tail read as zero, as uncommitted pages do on the GPU. Both
    // fallbacks stay strict about backed bytes: a backed page after a hole is
    // an error, not an empty mip tail, and an unreadable backed byte is never
    // replaced with a zero.
    internal static bool TryReadOrZeroIfUnbacked(IGuestBackedSpace backing, ulong address, Span<byte> destination) =>
        TryRead(backing, address, destination) ||
        TryReadResidentPrefix(backing, address, destination, allowHoles: false) ||
        ZeroIfUnbacked(backing, address, destination);

    private static bool ZeroIfUnbacked(IGuestBackedSpace backing, ulong address, Span<byte> destination)
    {
        var size = (ulong)destination.Length;
        if (size == 0)
        {
            return false;
        }

        // Zero-fill only when no byte of the range is backed. A range with an
        // unbacked head but a backed tail still holds real bytes, so it must
        // fall through to the fatal read instead of being silently cleared.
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

    // Copies the backed prefix page by page and zero-fills the unmapped tail. A backed page
    // after a hole is not a mip chain, so it is rejected unless allowHoles; neither is a
    // backed page whose bytes cannot be read, since those bytes cannot be replaced.
    internal static bool TryReadResidentPrefix(IGuestBackedSpace backing, ulong address, Span<byte> destination) =>
        TryReadResidentPrefix(backing, address, destination, AllowHoles);

    internal static bool TryReadResidentPrefix(IGuestBackedSpace backing, ulong address, Span<byte> destination, bool allowHoles)
    {
        var size = (ulong)destination.Length;
        if (size == 0 || !backing.IsBackedRange(address, 1))
        {
            return false;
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

            if (!backed)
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
