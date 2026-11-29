// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Numerics;
using SharpEmu.GnmMode.Gpu;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.GnmMode.Shaders;

// A PS4-only bridge for GCN thin-1D and thin-2D (macrotiled) surfaces. AGC's
// linear texture cache must see the result in guest-backed memory, not an
// ordinary private mapping.
internal sealed class GcnSampledImageDetiler(
    ICpuMemory memory,
    Func<ulong, ulong?> allocate,
    Func<ulong, ulong, bool>? release = null,
    ulong maxScratchBytes = GcnSampledImageDetiler.MaxScratchBytes)
{
    private const int MaxTextureBytes = 64 * 1024 * 1024;
    private const ulong MaxScratchBytes = 1024UL * 1024 * 1024;
    private const int MaxReclaimsPerCall = 64;
    private const int MaxSynchronizationTraces = 32;
    private const long SynchronizationSummaryInterval = 1000;
    private const int SampleCount = 16;
    private const int SampleBytes = 64;
    private const int MaxVerifyInterval = 16;

    // GB_MACROTILE_MODE LUT for tile 14 (Thin2DThin): one sample, pipe config
    // P8_32x32_16x16, bank width 1, 256-byte pipe interleave. The index is the
    // log2 of the single-sample microtile (64 * bytes per element).
    private static ReadOnlySpan<byte> MacroBankHeights => [4, 2, 1, 1, 1];
    private static ReadOnlySpan<byte> MacroBanks => [16, 16, 16, 16, 8];
    private static ReadOnlySpan<byte> MacroAspects => [4, 2, 2, 2, 1];

    private static readonly ConcurrentDictionary<ulong, byte> SynchronizedSources = new();
    private static long _synchronized;
    private static long _epoch;

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<ShadowKey, Shadow> _shadows = new();
    private readonly ConcurrentDictionary<ShadowKey, GpuShadow> _gpuShadows = new();
    private readonly ConcurrentDictionary<ulong, ShadowKey> _shadowKeys = new();
    private readonly ConcurrentDictionary<ShadowKey, ulong> _preparedShadows = new();
    private readonly ConcurrentDictionary<ulong, ShadowKey> _preparedKeys = new();
    private ulong _reservedBytes;
    // Every reclaimable scratch reservation (prepared, CPU shadow or GPU shadow)
    // with its size and reservation tick. Guarded by _gate.
    private readonly Dictionary<ulong, (ulong Size, long Tick)> _reservations = new();
    // GPU shadow addresses and when they were last referenced, so idle shadows
    // can be reclaimed without racing in-flight GPU work.
    private readonly ConcurrentDictionary<ulong, long> _gpuShadowLastUse = new();
    // Shadow addresses a caller is using right now. Reclaim must not release them: the GPU
    // detile writes into the destination outside _gate, and a 1 s idle timer is not a fence.
    private readonly HashSet<ulong> _inFlight = new();
    // Every address ever handed out as detile scratch. A normalized descriptor can still
    // name one after reclaim released it; the source address is then re-resolved instead
    // of binding unbacked memory.
    private readonly ConcurrentDictionary<ulong, byte> _knownShadowAddresses = new();

    private readonly record struct ShadowKey(ulong Source, uint Width, uint Height, uint Pitch, uint Layers, uint SourceLayers, uint Levels,
        bool Pow2, GuestPixelFormat Format, bool Thick, bool Macro);

    private readonly record struct Shadow(ulong Address, ulong Sample, ulong Content, long Epoch, long Verified, int Interval);

    private readonly record struct GpuShadow(ulong Address, Geometry Geometry, GuestBufferCache.ContentMark Source);

    internal static void AdvanceEpoch() => Interlocked.Increment(ref _epoch);

    public bool TryDetile(ReadOnlySpan<uint> words, uint width, uint height, uint pitch, uint layers, uint levels,
        bool pow2, GuestPixelFormat format, out ulong destination, out string failure, bool deferPreparation = false,
        bool allowPreparation = true, uint sourceLayers = 0)
    {
        destination = 0;
        failure = "";
        // A GCN T# base is encoded in 256-byte units across W0 and W1[5:0].
        var baseAddress = ((ulong)words[0] | ((ulong)words[1] & 63) << 32) << 8;
        var tile = (words[3] >> 20) & 31;
        var macro = tile == 14;
        if (baseAddress == 0)
        {
            failure = macro
                ? $"gcn-tile14-invalid-address:width={width},pitch={pitch},layers={layers},levels={levels}"
                : $"gcn-tile13-invalid-footprint:width={width},pitch={pitch},layers={layers},levels={levels}";
            return false;
        }
        var key = new ShadowKey(baseAddress, width, height, pitch, layers, sourceLayers == 0 ? layers : sourceLayers, levels, pow2, format,
            tile == 19, macro);
        var geometry = GeometryOf(key);
        if (geometry.Failure is { } invalid)
        {
            failure = invalid;
            return false;
        }
        return deferPreparation
            ? Reserve(key, geometry, allowPreparation, out destination, out failure)
            : Resolve(key, geometry, out destination, out failure);
    }

    private bool Reserve(ShadowKey key, Geometry geometry, bool allowPreparation, out ulong destination, out string failure)
    {
        destination = 0;
        failure = "";
        if (_preparedShadows.TryGetValue(key, out destination))
            return true;
        if (!allowPreparation)
            throw new SerialResolveRequiredException("gcn image backing allocation");
        Span<byte> probe = stackalloc byte[1];
        if (!memory.CanRead(key.Source, geometry.SourceBytes) &&
            (!memory.TryRead(key.Source, probe) || !memory.TryRead(key.Source + geometry.SourceBytes - 1, probe)))
        {
            failure = $"gcn-tile13-source-unreadable:0x{key.Source:X16}+0x{geometry.SourceBytes:X}";
            return false;
        }
        lock (_gate)
        {
            if (_preparedShadows.TryGetValue(key, out destination))
                return true;
            var size = (geometry.DestinationBytes + 0x3FFFUL) & ~0x3FFFUL;
            if (_reservedBytes + size > maxScratchBytes && !TryReclaim(size))
            {
                failure = $"gcn-tile13-backing-unavailable:0x{size:X}";
                return false;
            }
            if (allocate(size) is not { } address || address == 0 || (address & 0xFF) != 0)
            {
                failure = $"gcn-tile13-backing-unavailable:0x{size:X}";
                return false;
            }
            _reservedBytes += size;
            _reservations[address] = (size, Environment.TickCount64);
            _preparedKeys[address] = key;
            _preparedShadows[key] = destination = address;
            _knownShadowAddresses.TryAdd(address, 0);
            return true;
        }
    }

    // Reclaims scratch reservations until `needed` bytes fit again. Callers
    // must hold _gate. Cold CPU shadows go first (unverified across a submit
    // boundary, so the ordered-preparation protocol cannot still reference
    // them), then the oldest prepared reservations (re-preparable on demand).
    // Every eviction releases the guest memory and invalidates normalizations,
    // the same protocol as a moved shadow. Without a release delegate, or
    // when nothing cold remains, the budget failure is preserved loudly.
    private bool TryReclaim(ulong needed)
    {
        if (release is null)
            return false;
        var epoch = Volatile.Read(ref _epoch);
        var evicted = 0;
        var reclaimedBytes = 0UL;
        Span<ulong> evictedAddresses = stackalloc ulong[8];
        var evictedAddressCount = 0;
        while (_reservedBytes + needed > maxScratchBytes && evicted < MaxReclaimsPerCall)
        {
            var oldestKey = default(ShadowKey);
            var oldestVerified = long.MaxValue;
            var found = false;
            foreach (var entry in _shadows)
            {
                if (epoch - entry.Value.Verified < 2 || entry.Value.Verified >= oldestVerified ||
                    _inFlight.Contains(entry.Value.Address))
                    continue;
                oldestVerified = entry.Value.Verified;
                oldestKey = entry.Key;
                found = true;
            }
            if (!found)
                break;
            // Revalidate: a lock-free verification may have refreshed it.
            if (!_shadows.TryGetValue(oldestKey, out var current) || epoch - current.Verified < 2)
                continue;
            if (!ReleaseReservation(current.Address, out var size))
                break;
            _shadows.TryRemove(oldestKey, out _);
            if (evictedAddressCount < evictedAddresses.Length)
                evictedAddresses[evictedAddressCount++] = current.Address;
            reclaimedBytes += size;
            evicted++;
        }
        while (_reservedBytes + needed > maxScratchBytes && evicted < MaxReclaimsPerCall)
        {
            var oldestAddress = 0UL;
            var oldestTick = long.MaxValue;
            var found = false;
            foreach (var entry in _reservations)
            {
                if (!_preparedKeys.ContainsKey(entry.Key) || entry.Value.Tick >= oldestTick ||
                    _inFlight.Contains(entry.Key))
                    continue;
                oldestTick = entry.Value.Tick;
                oldestAddress = entry.Key;
                found = true;
            }
            if (!found)
                break;
            if (!_preparedKeys.TryGetValue(oldestAddress, out var key))
                continue;
            if (!ReleaseReservation(oldestAddress, out var size))
                break;
            _preparedShadows.TryRemove(key, out _);
            _preparedKeys.TryRemove(oldestAddress, out _);
            foreach (var gpu in _gpuShadows)
                if (gpu.Value.Address == oldestAddress)
                    _gpuShadows.TryRemove(gpu.Key, out _);
            _gpuShadowLastUse.TryRemove(oldestAddress, out _);
            if (evictedAddressCount < evictedAddresses.Length)
                evictedAddresses[evictedAddressCount++] = oldestAddress;
            reclaimedBytes += size;
            evicted++;
        }
        while (_reservedBytes + needed > maxScratchBytes && evicted < MaxReclaimsPerCall)
        {
            var oldestGpuAddress = 0UL;
            var oldestGpuUse = long.MaxValue;
            var oldestGpuKey = default(ShadowKey);
            var foundGpu = false;
            var now = Environment.TickCount64;
            foreach (var entry in _gpuShadows)
            {
                var address = entry.Value.Address;
                if (!_gpuShadowLastUse.TryGetValue(address, out var used) || now - used < 1000 ||
                    _preparedKeys.ContainsKey(address) || _inFlight.Contains(address) || used >= oldestGpuUse)
                    continue;
                oldestGpuUse = used;
                oldestGpuAddress = address;
                oldestGpuKey = entry.Key;
                foundGpu = true;
            }
            if (!foundGpu)
                break;
            if (!ReleaseReservation(oldestGpuAddress, out var size))
                break;
            _gpuShadows.TryRemove(oldestGpuKey, out _);
            _gpuShadowLastUse.TryRemove(oldestGpuAddress, out _);
            if (evictedAddressCount < evictedAddresses.Length)
                evictedAddresses[evictedAddressCount++] = oldestGpuAddress;
            reclaimedBytes += size;
            evicted++;
        }
        if (evicted > 0)
        {
            GcnImageDescriptor.InvalidateNormalizations(NormalizationInvalidation.DetileMoved);
            Console.Error.WriteLine($"[GPU][WARN] GCN detile scratch reclaimed: evicted={evicted} " +
                $"reclaimed_bytes=0x{reclaimedBytes:X} reserved_bytes=0x{_reservedBytes:X} " +
                $"budget=0x{maxScratchBytes:X} evicted_addr=[{string.Join(",", evictedAddresses[..evictedAddressCount].ToArray().Select(static address => $"0x{address:X}"))}]; " +
                "evicted textures re-detile on demand.");
        }
        return _reservedBytes + needed <= maxScratchBytes;
    }

    // Drops one reservation: removes every tracking entry, releases the guest
    // memory, and subtracts the budget. A failed release keeps the accounting
    // untouched so the budget never claims memory it does not own.
    private bool ReleaseReservation(ulong address, out ulong size)
    {
        size = 0;
        if (address == 0 || release is null || _inFlight.Contains(address) ||
            !_reservations.TryGetValue(address, out var reservation))
            return false;
        if (!release(address, reservation.Size))
            return false;
        _reservations.Remove(address);
        _shadowKeys.TryRemove(address, out _);
        _reservedBytes -= reservation.Size;
        size = reservation.Size;
        return true;
    }

    internal bool Prepare(ReadOnlySpan<uint> words)
    {
        if (words.Length < 2)
            return true;
        var address = ((ulong)words[0] | ((ulong)words[1] & 63) << 32) << 8;
        bool releasedShadow;
        lock (_gate)
        {
            releasedShadow = !_reservations.ContainsKey(address) && _knownShadowAddresses.ContainsKey(address);
        }

        if (releasedShadow)
        {
            // This descriptor was normalized to scratch that reclaim has since released.
            // Re-normalize from the source rather than bind unbacked memory.
            GcnImageDescriptor.InvalidateNormalizations(NormalizationInvalidation.DetileMoved);
            return false;
        }

        if (_preparedKeys.TryGetValue(address, out var prepared))
        {
            if (_gpuShadows.TryGetValue(prepared, out var existing) && existing.Address == address && existing.Source.Buffer is not null)
            {
                _gpuShadowLastUse[address] = Environment.TickCount64;
                if (GnmGpuWrites.Buffers is not { } buffers)
                    return false;
                return !buffers.ContentsChangedSince(prepared.Source, existing.Geometry.SourceBytes, existing.Source) ||
                    TryDetileOnGpu(prepared, existing.Geometry, out _, address);
            }
            return Resolve(prepared, GeometryOf(prepared), out var destination, out _, address) && destination == address;
        }
        if (!_shadowKeys.TryGetValue(address, out var key))
            return true;
        var gpu = _gpuShadows.TryGetValue(key, out var gpuShadow) && gpuShadow.Address == address;
        if (gpu)
        {
            _gpuShadowLastUse[address] = Environment.TickCount64;
            if (GnmGpuWrites.Buffers is not { } buffers || gpuShadow.Source.Buffer is not null &&
                !buffers.ContentsChangedSince(key.Source, gpuShadow.Geometry.SourceBytes, gpuShadow.Source))
                return true;
            return TryDetileOnGpu(key, gpuShadow.Geometry, out _);
        }
        if (!Resolve(key, GeometryOf(key), out var resolved, out _) || resolved != address)
        {
            GcnImageDescriptor.InvalidateNormalizations(NormalizationInvalidation.DetileMiss);
            return false;
        }
        return true;
    }

    private static int NextVerifyInterval(in ShadowKey key, int interval) =>
        interval * 2 < MaxVerifyInterval ? interval * 2 : MaxVerifyInterval / 2 + (int)((uint)key.GetHashCode() % MaxVerifyInterval);

    internal bool IsPrepared(ReadOnlySpan<uint> words, bool ordered, out ulong source, out ulong sourceBytes)
    {
        var preparation = CheckPrepared(words, ordered, out source, out sourceBytes);
        if (preparation == TexturePreparation.Ready)
            return true;
        if (!ordered)
            GnmImageProfile.Unprepared(preparation);
        return false;
    }

    private TexturePreparation CheckPrepared(ReadOnlySpan<uint> words, bool ordered, out ulong source, out ulong sourceBytes)
    {
        source = sourceBytes = 0;
        if (words.Length < 2)
            return TexturePreparation.Ready;
        var address = ((ulong)words[0] | ((ulong)words[1] & 63) << 32) << 8;
        var prepared = _preparedKeys.TryGetValue(address, out var key);
        if (!prepared && !_shadowKeys.TryGetValue(address, out key))
            return TexturePreparation.Ready;
        var geometry = GeometryOf(key);
        source = key.Source;
        sourceBytes = geometry.SourceBytes;
        if (geometry.Failure is not null)
            return TexturePreparation.Geometry;
        if (_gpuShadows.TryGetValue(key, out var gpuShadow) && gpuShadow.Address == address)
        {
            if (GnmGpuWrites.Buffers is not { } buffers)
                return prepared ? TexturePreparation.GpuShadowChanged : TexturePreparation.Ready;
            if (gpuShadow.Source.Buffer is not { } owner)
                return TexturePreparation.GpuShadowChanged;
            var unchanged = ordered
                ? !buffers.ContentsChangedSince(key.Source, gpuShadow.Geometry.SourceBytes, gpuShadow.Source)
                : owner.GpuWrites == gpuShadow.Source.Writes;
            return unchanged ? TexturePreparation.Ready : TexturePreparation.GpuShadowChanged;
        }
        if (GnmGpuWrites.Overlap(key.Source, geometry.SourceBytes))
            return TexturePreparation.GpuWritten;
        if (!_shadows.TryGetValue(key, out var current) || current.Address != address)
            return TexturePreparation.NoShadow;
        var epoch = Volatile.Read(ref _epoch);
        if (current.Epoch == epoch)
            return TexturePreparation.Ready;
        if (TrySample(key.Source, geometry.SourceBytes, out var sample) && current.Sample == sample &&
            epoch - current.Verified < current.Interval && _shadows.TryUpdate(key, current with { Epoch = epoch }, current))
            return TexturePreparation.Ready;
        return TexturePreparation.StaleEpoch;
    }

    private Geometry GeometryOf(in ShadowKey key) => _geometries.GetOrAdd(
        new GeometryKey(key.Width, key.Height, key.Pitch, key.Layers, key.SourceLayers, key.Levels, key.Pow2, key.Format, key.Thick, key.Macro), BuildGeometry);

    private bool Resolve(ShadowKey key, Geometry geometry, out ulong destination, out string failure, ulong preparedAddress = 0)
    {
        destination = 0;
        failure = "";
        var baseAddress = key.Source;
        var sourceBytes = geometry.SourceBytes;
        var destBytes = geometry.DestinationBytes;
        var elementBytes = geometry.ElementBytes;
        var gpuWritten = GnmGpuWrites.Overlap(baseAddress, sourceBytes);
        if (gpuWritten)
        {
            if (_gpuShadows.TryGetValue(key, out var shadow) && shadow.Source.Buffer is not null &&
                (preparedAddress == 0 || shadow.Address == preparedAddress))
            {
                destination = shadow.Address;
                _gpuShadowLastUse[shadow.Address] = Environment.TickCount64;
                GnmImageProfile.GpuReused();
                return true;
            }
            if (SubmissionScheduler.ThrowsOnFatal)
            {
                GnmImageProfile.Abandoned();
                throw new SubmissionScheduler.AbandonedWorkException(
                    $"A GCN thin-1D texture reads GPU-written memory: 0x{baseAddress:X16}+0x{sourceBytes:X}.");
            }
            if (TryDetileOnGpu(key, geometry, out destination, preparedAddress))
                return true;
            if (GnmGpuWrites.Buffers?.TrySynchronizeCpuRead(baseAddress, sourceBytes) != true)
            {
                failure = $"gcn-tile13-source-sync-failed:0x{baseAddress:X16}+0x{sourceBytes:X}";
                return false;
            }
            if (GnmDiagnostics.LogImages)
            {
                var synchronized = Interlocked.Increment(ref _synchronized);
                if (SynchronizedSources.TryAdd(baseAddress, 0) && SynchronizedSources.Count <= MaxSynchronizationTraces)
                    Console.Error.WriteLine($"[GNMMODE][TRACE] GCN thin-1D texture 0x{baseAddress:X16}+0x{sourceBytes:X} " +
                        $"{key.Width}x{key.Height} {key.Format} is read back from GPU writes before detiling.");
                if (synchronized % SynchronizationSummaryInterval == 0)
                    Console.Error.WriteLine($"[GNMMODE][TRACE] GCN thin-1D readbacks: {synchronized} from " +
                        $"{SynchronizedSources.Count} textures; latest 0x{baseAddress:X16}.");
            }
        }

        var epoch = Volatile.Read(ref _epoch);
        // Published entries are immutable; ordinary cache reads need no allocation gate.
        if (!gpuWritten && _shadows.TryGetValue(key, out var current) && current.Epoch == epoch &&
            (preparedAddress == 0 || current.Address == preparedAddress))
        {
            destination = current.Address;
            GnmImageProfile.DetileHit();
            return true;
        }
        if (!TrySample(baseAddress, sourceBytes, out var sample))
        {
            failure = $"gcn-tile13-source-unreadable:0x{baseAddress:X16}+0x{sourceBytes:X}";
            return false;
        }
        if (!gpuWritten && _shadows.TryGetValue(key, out var cached) && (preparedAddress == 0 || cached.Address == preparedAddress) && cached.Sample == sample &&
            epoch - cached.Verified < cached.Interval && _shadows.TryUpdate(key, cached with { Epoch = epoch }, cached))
        {
            destination = cached.Address;
            GnmImageProfile.DetileHit();
            return true;
        }

        var hashStart = GnmImageProfile.Start();
        using var sourceOwner = MemoryPool<byte>.Shared.Rent((int)sourceBytes);
        var source = sourceOwner.Memory.Span[..(int)sourceBytes];
        if (!memory.TryRead(baseAddress, source))
        {
            failure = $"gcn-tile13-source-unreadable:0x{baseAddress:X16}+0x{sourceBytes:X}";
            return false;
        }
        var content = XxHash3.HashToUInt64(source);
        GnmImageProfile.Hashed(hashStart, sourceBytes);
        if (_shadows.TryGetValue(key, out cached) && (preparedAddress == 0 || cached.Address == preparedAddress) && cached.Content == content &&
            _shadows.TryUpdate(key, cached with
            {
                Sample = sample, Epoch = epoch, Verified = epoch,
                Interval = NextVerifyInterval(key, cached.Interval),
            }, cached))
        {
            destination = cached.Address;
            return true;
        }

        var detileStart = GnmImageProfile.Start();
        var linear = new byte[(int)destBytes];
        var sourceMemory = sourceOwner.Memory[..(int)sourceBytes];
        var tileElements = key.Thick ? 256u : 64u;
        uint macroBankHeight = 0, macroBanks = 0, macroAspect = 0;
        if (key.Macro)
        {
            var macroIndex = BitOperations.Log2(elementBytes);
            macroBankHeight = MacroBankHeights[macroIndex];
            macroBanks = MacroBanks[macroIndex];
            macroAspect = MacroAspects[macroIndex];
        }
        for (var index = 0; index < geometry.Transfers.Length; index++)
        {
            var transfer = geometry.Transfers[index];
            var layer = (uint)(index % key.Layers);
            var macroLevel = (geometry.MacroLevelMask & (1u << (index / (int)key.Layers))) != 0;
            DetileTransfer(key, sourceMemory, linear, transfer, layer, macroLevel, elementBytes,
                macroBankHeight, macroBanks, macroAspect, tileElements);
        }
        GnmImageProfile.CpuDetiled(detileStart);

        return StoreShadow(key, sample, content, epoch, destBytes, linear, out destination, out failure, preparedAddress);
    }

    // Rows of one transfer write disjoint linear spans, so a large level can
    // spread its band copies across cores while the command thread waits.
    private const ulong ParallelDetileBytes = 1UL << 20;
    private const int ParallelDetileBands = 8;
    private static readonly bool ParallelDetileProfileEnabled =
        Environment.GetEnvironmentVariable("SHARPEMU_PROFILE_PERFORMANCE") == "1";
    private static long _parallelDetileCalls;
    private static long _parallelDetileBytes;
    private static int _parallelDetileMaxBands;

    private static void DetileTransfer(ShadowKey key, Memory<byte> source, byte[] linear, in TileTransfer transfer,
        uint layer, bool macroLevel, uint elementBytes, uint macroBankHeight, uint macroBanks, uint macroAspect, uint tileElements)
    {
        var rowBytes = (ulong)transfer.Width * elementBytes;
        if (transfer.Height > 1 && rowBytes * transfer.Height >= ParallelDetileBytes)
        {
            var rows = (int)transfer.Height;
            var bands = Math.Min(Math.Min(ParallelDetileBands, Environment.ProcessorCount), rows);
            if (ParallelDetileProfileEnabled)
            {
                var calls = Interlocked.Increment(ref _parallelDetileCalls);
                Interlocked.Add(ref _parallelDetileBytes, (long)(rowBytes * (ulong)transfer.Height));
                if (bands > _parallelDetileMaxBands)
                {
                    _parallelDetileMaxBands = bands;
                }

                if (calls % 64 == 0)
                {
                    Console.Error.WriteLine(
                        $"[GPU][PERF] parallel-detile calls={calls} bytes=0x{Interlocked.Read(ref _parallelDetileBytes):X} " +
                        $"max_bands={_parallelDetileMaxBands} rows={rows} width={transfer.Width}");
                }
            }

            var local = transfer;
            Parallel.For(0, bands, band =>
            {
                var start = (uint)((ulong)rows * (uint)band / (uint)bands);
                var end = (uint)((ulong)rows * (uint)(band + 1) / (uint)bands);
                DetileRows(key, source.Span, linear, local, layer, macroLevel, elementBytes,
                    macroBankHeight, macroBanks, macroAspect, tileElements, start, end);
            });
            return;
        }
        DetileRows(key, source.Span, linear, transfer, layer, macroLevel, elementBytes,
            macroBankHeight, macroBanks, macroAspect, tileElements, 0, transfer.Height);
    }

    private static void DetileRows(ShadowKey key, ReadOnlySpan<byte> source, byte[] linear, in TileTransfer transfer,
        uint layer, bool macroLevel, uint elementBytes, uint macroBankHeight, uint macroBanks, uint macroAspect,
        uint tileElements, uint yStart, uint yEnd)
    {
        // BC addressing counts 4x4 blocks, not individual texels. Thin microtiles
        // contain 8x8 elements in Morton order, independently of element size.
        for (var y = yStart; y < yEnd; y++)
        for (var x = 0u; x < transfer.Width; x++)
        {
            var morton = (x & 1) | ((y & 1) << 1) | ((x & 2) << 1) |
                ((y & 2) << 2) | ((x & 4) << 2) | ((y & 4) << 3);
            if (key.Thick)
            {
                var z = transfer.SurfaceZ;
                var low = elementBytes switch
                {
                    1 or 2 => (x & 1) | ((y & 1) << 1) | ((x & 2) << 1) | ((y & 2) << 2) | ((z & 1) << 4),
                    4 => (x & 1) | ((y & 1) << 1) | ((x & 2) << 1) | ((z & 1) << 3) | ((y & 2) << 3),
                    _ => (x & 1) | ((y & 1) << 1) | ((z & 1) << 2) | ((x & 2) << 2) | ((y & 2) << 3),
                };
                morton = low | ((z & 2) << 4) | ((x & 4) << 4) | ((y & 4) << 5);
            }
            ulong from;
            if (macroLevel)
                from = transfer.TiledOffset + Thin2DThinAddress(transfer, x, y, layer, elementBytes,
                    macroBankHeight, macroBanks, macroAspect);
            else
            {
                var tile = (ulong)(y >> 3) * (transfer.TiledWidth >> 3) + (x >> 3);
                from = transfer.TiledOffset + (tile * tileElements + morton) * elementBytes;
            }
            var to = (int)(transfer.LinearOffset + ((ulong)y * transfer.Pitch + x) * elementBytes);
            source.Slice((int)from, (int)elementBytes).CopyTo(linear.AsSpan(to, (int)elementBytes));
        }
    }

    private readonly record struct GeometryKey(uint Width, uint Height, uint Pitch, uint Layers, uint SourceLayers, uint Levels, bool Pow2,
        GuestPixelFormat Format, bool Thick, bool Macro);

    private sealed record Geometry(ulong SourceBytes, ulong DestinationBytes, TileTransfer[] Transfers, uint ElementBytes,
        uint MacroLevelMask, string? Failure);

    private readonly ConcurrentDictionary<GeometryKey, Geometry> _geometries = new();

    private static Geometry Invalid(string failure) => new(0, 0, [], 0, 0, failure);

    private static Geometry BuildGeometry(GeometryKey geometryKey)
    {
        var (width, height, pitch, layers, sourceLayers, levels, pow2, format, thick, macro) = geometryKey;
        if (!TileGeometry.TryGetElementLayout(format, out var element))
            return Invalid($"gcn-tile13-unsupported-format:{format}");
        if (width == 0 || height == 0 || pitch < width || layers == 0 || sourceLayers < layers ||
            levels is 0 or > TiledSurfaceLayout.MaxLevels)
            return Invalid($"gcn-tile13-invalid-footprint:width={width},pitch={pitch},layers={layers},levels={levels}");
        if (thick && (levels != 1 || element.TexelWidth != 1 || element.TexelHeight != 1 || element.Bytes is not (1 or 2 or 4 or 8 or 16)))
            return Invalid($"gcn-tile19-unsupported-footprint:format={format},levels={levels}");
        if (macro && !BitOperations.IsPow2(element.Bytes))
            return Invalid($"gcn-tile14-unsupported-footprint:format={format},levels={levels}");
        if (thick)
            sourceLayers = (sourceLayers + 3) & ~3u;

        // Thin2DThin is macrotiled: level 0 always uses whole macro tiles and a
        // smaller level only does so once it reaches one macro tile in both axes.
        uint macroWidth = 0, macroHeight = 0, bankHeight = 0, banks = 0;
        if (macro)
        {
            var index = BitOperations.Log2(element.Bytes);
            bankHeight = MacroBankHeights[index];
            banks = MacroBanks[index];
            macroWidth = 8u * 8u * MacroAspects[index];
            macroHeight = 8u * bankHeight * banks / MacroAspects[index];
        }

        Span<ulong> sourceOffsets = stackalloc ulong[(int)levels];
        Span<uint> sourcePitches = stackalloc uint[(int)levels];
        Span<uint> sourceHeights = stackalloc uint[(int)levels];
        var sourceBytes = 0UL;
        var macroLevelMask = 0u;
        for (var level = 0; level < levels; level++)
        {
            var levelPitch = Math.Max(((pitch >> level) + element.TexelWidth - 1) / element.TexelWidth, 1);
            var levelHeight = Math.Max(((height >> level) + element.TexelHeight - 1) / element.TexelHeight, 1);
            if (pow2)
            {
                levelPitch = BitOperations.RoundUpToPowerOf2(levelPitch);
                levelHeight = BitOperations.RoundUpToPowerOf2(levelHeight);
            }
            var alignedPitch = (levelPitch + 7) & ~7u;
            var alignedHeight = (levelHeight + 7) & ~7u;
            if (macro && (level == 0 || levelPitch >= macroWidth && levelHeight >= macroHeight))
            {
                alignedPitch = (levelPitch + macroWidth - 1) & ~(macroWidth - 1);
                alignedHeight = (levelHeight + macroHeight - 1) & ~(macroHeight - 1);
                macroLevelMask |= 1u << level;
            }
            else
            {
                while ((ulong)alignedPitch * alignedHeight * element.Bytes * (thick ? 4u : 1u) % 256 != 0)
                    alignedPitch += 8;
            }
            sourceOffsets[level] = sourceBytes;
            sourcePitches[level] = alignedPitch;
            sourceHeights[level] = alignedHeight;
            sourceBytes += (ulong)alignedPitch * alignedHeight * element.Bytes * sourceLayers;
        }

        var spans = new TileLevelSpan[TiledSurfaceLayout.MaxLevels];
        var padded = new TilePaddedSize[TiledSurfaceLayout.MaxLevels];
        if (!TileGeometry.TryGetTextureSize(format, width, height, levels, GuestTileMode.Linear, out var total, spans, padded))
            return Invalid($"gcn-tile13-linear-layout-unsupported:format={format}");
        var destBytes = (ulong)total.Size * layers;
        if (sourceBytes > MaxTextureBytes || destBytes > MaxTextureBytes)
            return Invalid($"gcn-tile13-invalid-footprint:width={width},pitch={pitch},layers={layers},levels={levels}");

        var elementsWidth = Math.Max((width + element.TexelWidth - 1) / element.TexelWidth, 1);
        var elementsHeight = Math.Max((height + element.TexelHeight - 1) / element.TexelHeight, 1);
        var transfers = new TileTransfer[levels * layers];
        for (var level = 0; level < levels; level++)
        {
            var levelWidth = Math.Max((elementsWidth + (1u << level) - 1) >> level, 1);
            var levelRows = Math.Max((elementsHeight + (1u << level) - 1) >> level, 1);
            var targetPitch = padded[level].Width / element.TexelWidth;
            if (targetPitch < levelWidth || (ulong)targetPitch * levelRows * element.Bytes != spans[level].Size)
                return Invalid($"gcn-tile13-linear-layout-mismatch:level={level},pitch={targetPitch},rows={levelRows},size={spans[level].Size}");
            var sliceBytes = (ulong)sourcePitches[level] * sourceHeights[level] * element.Bytes;
            var macroLevel = (macroLevelMask & (1u << level)) != 0;
            for (var layer = 0u; layer < layers; layer++)
                transfers[level * layers + layer] = new TileTransfer
                {
                    Kind = macroLevel ? TileBlockKind.GcnThin2DThin : TileBlockKind.GcnThin1D,
                    BytesPerElement = element.Bytes,
                    // The macro address equation already leaps one whole slice
                    // per array index; only micro levels add a raw slice stride.
                    TiledOffset = sourceOffsets[level] + (thick ? layer & ~3u : macroLevel ? 0u : layer) * sliceBytes,
                    TiledSize = sliceBytes * (thick ? 4u : 1u),
                    LinearOffset = spans[level].Offset + (ulong)layer * total.Size,
                    LinearSize = spans[level].Size,
                    Width = Math.Min(levelWidth, sourcePitches[level]),
                    Height = Math.Min(levelRows, sourceHeights[level]),
                    Depth = 1,
                    Pitch = targetPitch,
                    TiledWidth = sourcePitches[level],
                    TiledHeight = sourceHeights[level],
                    SurfaceZ = thick ? layer & 3u : macroLevel ? layer : 0u,
                };
        }
        return new Geometry(sourceBytes, destBytes, transfers, element.Bytes, macroLevelMask, null);
    }

    private static uint BitAt(uint value, int index) => (value >> index) & 1u;

    // One element of a Thin2DThin macro tile. The low 8 bits hold the 8x8
    // microtile element, the next three the pipe, the next bankBits the bank
    // (rotated per array slice), and the remaining bits the offset above the
    // pipe interleave. Tile split is never reached for one-sample thin modes:
    // 64 * bytes <= min(1024, max(256, 2 * 64 * bytes)) for bytes 1..16.
    internal static ulong MacroTiledOffset(in TileTransfer transfer, uint x, uint y, uint layer, uint bytes)
    {
        var index = BitOperations.Log2(bytes);
        return transfer.TiledOffset + Thin2DThinAddress(transfer, x, y, layer, bytes,
            MacroBankHeights[index], MacroBanks[index], MacroAspects[index]);
    }

    private static ulong Thin2DThinAddress(in TileTransfer transfer, uint x, uint y, uint slice,
        uint bytes, uint bankHeight, uint banks, uint aspect)
    {
        var microBytes = 64u * bytes;
        var macroPitch = 8u * 8u * aspect;
        var macroHeight = 8u * bankHeight * banks / aspect;
        var macroTileBytes = (ulong)microBytes * (macroPitch / 8u) * (macroHeight / 8u) / (8u * banks);
        var macroTilesPerRow = transfer.TiledWidth / macroPitch;
        var macroOffset = ((ulong)(y / macroHeight) * macroTilesPerRow + x / macroPitch) * macroTileBytes;
        var sliceBytes = (ulong)macroTilesPerRow * (transfer.TiledHeight / macroHeight) * macroTileBytes;
        var morton = (x & 1) | ((y & 1) << 1) | ((x & 2) << 1) |
            ((y & 2) << 2) | ((x & 4) << 2) | ((y & 4) << 3);
        var total = sliceBytes * slice + macroOffset + (ulong)morton * bytes +
            (ulong)((y / 8u) % bankHeight) * microBytes;

        var tx = x / 8u;
        var ty = y / 8u;
        var pipe = (BitAt(tx, 0) ^ BitAt(ty, 0) ^ BitAt(tx, 1)) |
            ((BitAt(tx, 1) ^ BitAt(ty, 1)) << 1) |
            ((BitAt(tx, 2) ^ BitAt(ty, 2)) << 2);
        var bx = x / (8u * 8u);
        var by = y / 8u / bankHeight;
        uint bank = banks switch
        {
            16 => (BitAt(bx, 0) ^ BitAt(by, 3)) |
                  ((BitAt(bx, 1) ^ BitAt(by, 2) ^ BitAt(by, 3)) << 1) |
                  ((BitAt(bx, 2) ^ BitAt(by, 1)) << 2) |
                  ((BitAt(bx, 3) ^ BitAt(by, 0)) << 3),
            8 => (BitAt(bx, 0) ^ BitAt(by, 2)) |
                 ((BitAt(bx, 1) ^ BitAt(by, 1) ^ BitAt(by, 2)) << 1) |
                 ((BitAt(bx, 2) ^ BitAt(by, 0)) << 2),
            4 => (BitAt(bx, 0) ^ BitAt(by, 1)) | ((BitAt(bx, 1) ^ BitAt(by, 0)) << 1),
            _ => BitAt(bx, 0) ^ BitAt(by, 0),
        };
        bank ^= ((banks / 2u) - 1u) * slice;
        bank &= banks - 1u;
        return (total & 0xFFu) | ((ulong)pipe << 8) | ((ulong)bank << 11) |
            ((total >> 8) << (11 + (int)BitOperations.Log2(banks)));
    }

    private bool StoreShadow(ShadowKey key, ulong sample, ulong content, long epoch, ulong destBytes, byte[] linear,
        out ulong destination, out string failure, ulong preparedAddress)
    {
        destination = 0;
        failure = "";
        lock (_gate)
        {
            var hasShadow = _shadows.TryGetValue(key, out var shadow);
            if (hasShadow && shadow.Content == content && (preparedAddress == 0 || shadow.Address == preparedAddress))
            {
                _shadows[key] = shadow with { Sample = sample, Epoch = epoch, Verified = epoch };
                destination = shadow.Address;
                return true;
            }
            var allocationSize = (destBytes + 0x3FFFUL) & ~0x3FFFUL;
            if (preparedAddress != 0 && _reservations.ContainsKey(preparedAddress))
                shadow = new Shadow(preparedAddress, sample, content, epoch, epoch, 1);
            else if (hasShadow && _reservations.TryGetValue(shadow.Address, out var current) &&
                current.Size == allocationSize)
            {
                // Same key, same geometry, same allocation size: rewrite the
                // existing allocation in place. No budget change, no move, and
                // the address stays valid for every existing reference.
                _reservations[shadow.Address] = (current.Size, Environment.TickCount64);
                shadow = new Shadow(shadow.Address, sample, content, epoch, epoch, 1);
            }
            else if (!hasShadow || _reservedBytes + allocationSize <= maxScratchBytes)
            {
                if (_reservedBytes + allocationSize > maxScratchBytes && !TryReclaim(allocationSize))
                {
                    failure = $"gcn-tile13-scratch-limit:0x{_reservedBytes:X}+0x{allocationSize:X}";
                    return false;
                }
                var address = allocate(allocationSize);
                if (!address.HasValue || address == 0 || (address.Value & 0xFF) != 0)
                {
                    failure = $"gcn-tile13-direct-allocation-failed:0x{allocationSize:X}";
                    return false;
                }
                shadow = new Shadow(address.Value, sample, content, epoch, epoch, 1);
                _reservedBytes += allocationSize;
                _reservations[address.Value] = (allocationSize, Environment.TickCount64);
                _shadowKeys[address.Value] = key;
            }
            if (!memory.TryWrite(shadow.Address, linear))
            {
                failure = $"gcn-tile13-shadow-unwritable:0x{shadow.Address:X16}+0x{destBytes:X}";
                return false;
            }
            _shadows[key] = shadow with { Sample = sample, Content = content, Epoch = epoch, Verified = epoch, Interval = 1 };
            destination = shadow.Address;
            return true;
        }
    }

    private bool TryDetileOnGpu(ShadowKey key, Geometry geometry, out ulong destination, ulong preparedAddress = 0)
    {
        destination = 0;
        // The GPU tiler carries the microtile and Thin2DThin macro equations;
        // thick (tile19) surfaces still read back and detile on the CPU.
        if (key.Thick || GnmGpuWrites.Buffers is not { ImageCache: { } images } buffers)
            return false;
        ulong address;
        lock (_gate)
        {
            if (preparedAddress != 0 && _reservations.ContainsKey(preparedAddress))
                address = preparedAddress;
            else if (_gpuShadows.TryGetValue(key, out var shadow) && _reservations.ContainsKey(shadow.Address))
                address = shadow.Address;
            else
            {
                var allocationSize = (geometry.DestinationBytes + 0x3FFFUL) & ~0x3FFFUL;
                if (_reservedBytes + allocationSize > maxScratchBytes && !TryReclaim(allocationSize))
                    return false;
                if (allocate(allocationSize) is not { } allocated ||
                    allocated == 0 || (allocated & 0xFF) != 0)
                    return false;
                address = allocated;
                _reservedBytes += allocationSize;
                _shadowKeys[address] = key;
                _reservations[address] = (allocationSize, Environment.TickCount64);
                _knownShadowAddresses.TryAdd(address, 0);
            }
            _gpuShadows[key] = new GpuShadow(address, geometry, default);
            _gpuShadowLastUse[address] = Environment.TickCount64;
            _inFlight.Add(address);
        }

        try
        {
            if (!images.TryDetileMemory(key.Source, geometry.SourceBytes, address, (geometry.DestinationBytes + 3) & ~3UL,
                    geometry.Transfers))
                return false;
        }
        finally
        {
            lock (_gate)
                _inFlight.Remove(address);
        }

        lock (_gate)
            _gpuShadows[key] = new GpuShadow(address, geometry, buffers.MarkContents(key.Source, geometry.SourceBytes));
        GnmImageProfile.GpuDetiled();
        destination = address;
        return true;
    }

    private bool TrySample(ulong address, ulong size, out ulong sample)
    {
        sample = 0;
        Span<byte> bytes = stackalloc byte[SampleCount * SampleBytes];
        var span = Math.Max(size, SampleBytes) - SampleBytes;
        var filled = 0;
        for (var index = 0; index < SampleCount; index++)
        {
            var offset = span * (ulong)index / (SampleCount - 1) & ~3UL;
            var length = (int)Math.Min((ulong)SampleBytes, size - offset);
            if (!memory.TryRead(address + offset, bytes.Slice(filled, length)))
                return false;
            filled += length;
        }
        sample = XxHash3.HashToUInt64(bytes[..filled]);
        return true;
    }
}
