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

    internal static void Note(RegisterBanks banks, string kind, ulong count)
    {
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
