// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;

namespace SharpEmu.Libs.Gpu.Rendering;

/// <summary>
/// Opt-in draw census: one line per unique (pixel program, colour target 0,
/// target format, render-target mask) a frame submits, so a title whose
/// viewport stays a constant colour can show whether the world draws run and
/// which image they write. A line means the draw was submitted, before target
/// validation, so it is not proof the draw executed. Bounded, and a single
/// static check when disabled.
/// </summary>
internal static class DrawCensus
{
    private static readonly bool Enabled = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_LOG_DRAW_CENSUS"),
        "1",
        StringComparison.Ordinal);

    private const int ReportLimit = 1024;
    private static readonly Dictionary<(ulong Program, ulong Target, uint Info, uint Mask), long> Counts = new();
    private static readonly object Gate = new();
    private static int _reported;

    // Ordered, bounded trace of the draws that touch one of a list of pixel
    // programs, with every colour target slot and its blend state, so a frame's
    // render-resource order can be read directly. Off unless a line budget is set.
    private static readonly int TargetTraceLimit = ParseInt("SHARPEMU_LOG_DRAW_TARGETS");
    // The submit counter and the millisecond gate are decimal; the address lists are hexadecimal.
    private static readonly long TargetTraceAfter = ParseInt("SHARPEMU_LOG_DRAW_TARGETS_AFTER");
    private static readonly long TargetTraceAfterMs = ParseInt("SHARPEMU_LOG_DRAW_TARGETS_AFTER_MS");
    private static readonly long TargetTraceStart = Environment.TickCount64;
    private static readonly ulong[] TargetTracePrograms = ParseAddresses("SHARPEMU_LOG_DRAW_TARGETS_PS");
    private static readonly ulong[] TargetTraceImages = ParseAddresses("SHARPEMU_LOG_DRAW_TARGETS_ADDRESS");
    private static long _drawSequence;
    private static int _targetTraces;
    private static int _targetTraceReported;

    private static int ParseInt(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0 ? value : 0;

    private static ulong[] ParseAddresses(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var values = new List<ulong>();
        foreach (var text in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var span = text.AsSpan();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) span = span[2..];
            if (ulong.TryParse(span, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var value)) values.Add(value);
        }
        return [.. values];
    }

    private static void TraceTargets(ulong submitId, RegisterBanks banks, string kind, ulong count)
    {
        if (TargetTraceLimit == 0) return;
        if (Interlocked.Exchange(ref _targetTraceReported, 1) == 0)
        {
            if (TargetTracePrograms.Length == 0 && TargetTraceImages.Length == 0)
                Console.Error.WriteLine("[DRAWTGT] no selector: set SHARPEMU_LOG_DRAW_TARGETS_PS or " +
                    "SHARPEMU_LOG_DRAW_TARGETS_ADDRESS, or no draw line will be written.");
            Console.Error.WriteLine($"[DRAWTGT] enabled limit={TargetTraceLimit} afterMs={TargetTraceAfterMs} " +
                $"after={TargetTraceAfter} ps=[{string.Join(',', TargetTracePrograms.Select(static value => $"0x{value:X16}"))}] " +
                $"addresses=[{string.Join(',', TargetTraceImages.Select(static value => $"0x{value:X16}"))}]");
        }
        if ((long)submitId < TargetTraceAfter || Environment.TickCount64 - TargetTraceStart < TargetTraceAfterMs) return;
        var program = banks.Shader.Pixel.Address;
        var matchesProgram = Array.IndexOf(TargetTracePrograms, program) >= 0;
        var matchesImage = false;
        if (TargetTraceImages.Length != 0)
        {
            for (var slot = 0; slot < banks.Context.ColorTargets.Length && slot < 4; slot++)
                if (Array.IndexOf(TargetTraceImages, banks.Context.ColorTargets[slot].BaseAddress) >= 0)
                {
                    matchesImage = true;
                    break;
                }
        }
        if (!matchesProgram && !matchesImage) return;
        int sequence;
        lock (Gate)
        {
            if (_targetTraces >= TargetTraceLimit) return;
            _targetTraces++;
            sequence = (int)++_drawSequence;
        }

        var targets = new List<string>();
        for (var slot = 0; slot < banks.Context.ColorTargets.Length && slot < 4; slot++)
        {
            var target = banks.Context.ColorTargets[slot];
            var mask = banks.Context.RenderTargetMaskForSlot((uint)slot);
            if (target.BaseAddress == 0) continue;
            var blend = banks.Context.BlendControls[slot];
            targets.Add(
                $"s{slot}=0x{target.BaseAddress:X16}:info=0x{target.Info:X8}:mask=0x{mask:X}" +
                $":blend={(blend.Enable ? 1 : 0)},{blend.ColorSourceFactor},{blend.ColorDestinationFactor}," +
                $"{blend.ColorFunction},{blend.AlphaSourceFactor},{blend.AlphaDestinationFactor},{blend.AlphaFunction}" +
                $":fastClear={(target.FastClear ? 1 : 0)}");
        }

        Console.Error.WriteLine($"[DRAWTGT] seq={sequence} submit={submitId} kind={kind} count={count} " +
            $"ps=0x{program:X16} {string.Join(' ', targets)}");
    }

    internal static void Note(ulong submitId, RegisterBanks banks, string kind, ulong count)
    {
        TraceTargets(submitId, banks, kind, count);
        if (!Enabled)
        {
            return;
        }

        var program = banks.Shader.Pixel.Address;
        var target = banks.Context.ColorTargets[0];
        var mask = banks.Context.RenderTargetMaskForSlot(0);
        var key = (program, target.BaseAddress, target.Info, mask);
        long seen;
        lock (Gate)
        {
            if (Counts.TryGetValue(key, out seen))
            {
                Counts[key] = ++seen;
            }
            else
            {
                // Key variety is unbounded in a long session; stop growing the map.
                if (Counts.Count >= 4096)
                {
                    return;
                }

                seen = 1;
                Counts[key] = 1;
            }

            if (seen != 1 || _reported >= ReportLimit)
            {
                return;
            }

            _reported++;
        }

        Console.Error.WriteLine(
            $"[DRAWCENSUS] {kind} count={count} ps=0x{program:X16} target=0x{target.BaseAddress:X16} " +
            $"info=0x{target.Info:X8} mask=0x{mask:X} fastClear={target.FastClear} " +
            $"clear=0x{target.ClearWord0:X8} layout={(int)target.Layout} " +
            $"number={(int)target.NumberType} order={(int)target.Order}");
    }
}
