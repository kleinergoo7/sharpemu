// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class RecordingHost
    {
        // Comma-separated hashes, so one run can compare several passes of a chain.
        private static readonly ulong[] _snapshotPixelHashes = ParseHashes("SHARPEMU_SNAPSHOT_PIXEL_HASH");
        // Draws of a matched hash to pass before snapshotting, so a steady-state frame can be
        // captured instead of the first draws after a transition.
        private static readonly int _snapshotPixelSkip = ParseSkip("SHARPEMU_SNAPSHOT_PIXEL_SKIP");
        private readonly string _imageSnapshotSession = Guid.NewGuid().ToString("N");
        private readonly Dictionary<ulong, int> _imageSnapshotCounts = new();
        private readonly Dictionary<int, ulong> _imageSnapshotSequences = new();
        private int _nextImageSnapshotSequence;
        // Comma-separated hashes, so one run can compare several candidate producers.
        private static readonly ulong[] _snapshotComputeHashes = ParseHashes("SHARPEMU_SNAPSHOT_COMPUTE_HASH");
        // Dispatches of a matched hash to pass before snapshotting, so a steady-state dispatch is
        // captured instead of the first ones after a transition.
        private static readonly int _snapshotComputeSkip = ParseSkip("SHARPEMU_SNAPSHOT_COMPUTE_SKIP");

        // Hashes are hexadecimal with an optional 0x prefix; a malformed token is ignored.
        private static ulong[] ParseHashes(string name)
        {
            var raw = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(raw)) return [];
            var values = new List<ulong>();
            foreach (var text in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var span = text.AsSpan();
                if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) span = span[2..];
                if (ulong.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) && value != 0)
                    values.Add(value);
            }
            return [.. values];
        }

        private static int ParseSkip(string name) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var skip) && skip is > 0 and <= 4096 ? skip : 0;
        private readonly Dictionary<ulong, int> _computeSnapshotCounts = new();
        private int _computeSnapshotCount;

        int IRenderHost.BeginComputeImageSnapshot(IPreparedBindings bindings)
        {
            if (_snapshotComputeHashes.Length == 0 || bindings is not PreparedStageBindings prepared) return 0;
            var hash = prepared.Program.Hash;
            if (Array.IndexOf(_snapshotComputeHashes, hash) < 0) return 0;
            _computeSnapshotCounts.TryGetValue(hash, out var count);
            if (count < _snapshotComputeSkip)
            {
                _computeSnapshotCounts[hash] = count + 1;
                return 0;
            }
            if (count - _snapshotComputeSkip >= 2) return 0;
            if (_worker) throw Serial("image snapshot", resumable: true);
            _computeSnapshotCounts[hash] = count + 1;
            var sequence = ++_computeSnapshotCount;
            SaveComputeImages(sequence, prepared, after: false);
            return sequence;
        }

        void IRenderHost.EndComputeImageSnapshot(int sequence, IPreparedBindings bindings)
        {
            if (sequence != 0 && bindings is PreparedStageBindings prepared)
                SaveComputeImages(sequence, prepared, after: true);
        }

        private void SaveComputeImages(int sequence, PreparedStageBindings prepared, bool after)
        {
            for (var index = 0; index < prepared.Textures.Length; index++)
            {
                var texture = prepared.Textures[index];
                if (after && !texture.IsStorage) continue;
                var phase = after ? "after" : "before";
                var path = Path.Combine(SharpEmuPaths.DataRoot, "user", "logs", "image-snapshots",
                    _imageSnapshotSession, $"{prepared.Program.Hash:X16}-compute-{sequence}-{phase}-image-{index}");
                if (texture.CachedImage is { } image)
                    _imageCache.SaveDiagnosticImage(image, path);
                else Console.Error.WriteLine($"[GPU][WARN] ImageSnapshot compute image={index} has no cached image.");
            }
        }

        int IRenderHost.BeginImageSnapshot(IPreparedBindings? bindings)
        {
            if (_snapshotPixelHashes.Length == 0 ||
                bindings is not PreparedStageBindings prepared) return 0;
            var hash = prepared.Program.Hash;
            if (Array.IndexOf(_snapshotPixelHashes, hash) < 0) return 0;
            _imageSnapshotCounts.TryGetValue(hash, out var count);
            if (count < _snapshotPixelSkip)
            {
                _imageSnapshotCounts[hash] = count + 1;
                return 0;
            }
            if (count - _snapshotPixelSkip >= 2) return 0;
            if (_worker) throw Serial("image snapshot", resumable: true);
            _imageSnapshotCounts[hash] = count + 1;
            var sequence = ++_nextImageSnapshotSequence;
            _imageSnapshotSequences[sequence] = hash;
            var dumped = new HashSet<ResourceSlotIdentifier>();
            for (var index = 0; index < prepared.Textures.Length; index++)
            {
                var texture = prepared.Textures[index];
                if (texture.CachedImage is { } image && dumped.Add(texture.ImageIdentifier))
                    _imageCache.SaveDiagnosticImage(image, SnapshotPath(hash, sequence, $"input-{index}"));
                else if (texture.CachedImage is null)
                    Console.Error.WriteLine($"[GPU][WARN] ImageSnapshot input={index} has no cached image.");
            }
            return sequence;
        }

        void IRenderHost.EndImageSnapshot(int sequence, ReadOnlySpan<ColorTargetState> targets)
        {
            if (sequence == 0 ||
                !_imageSnapshotSequences.Remove(sequence, out var hash)) return;
            foreach (var target in targets)
                _imageCache.SaveDiagnosticImage(_imageCache.GetImage(target.Image), SnapshotPath(hash, sequence, $"output-{target.Slot}"));
        }

        private string SnapshotPath(ulong hash, int sequence, string label) => Path.Combine(SharpEmuPaths.DataRoot,
            "user", "logs", "image-snapshots", _imageSnapshotSession, $"{hash:X16}-{sequence}-{label}");
    }
}
