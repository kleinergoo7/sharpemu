// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.VideoOut;

// Internal PS4 SDK helpers that only tune mode-selection policy for the guest.
// The emulator already presents the mode configured through sceVideoOutSetBufferAttribute
// and the flips, so accepting them keeps the guest from acting on a stale return value.
public static partial class VideoOutExports
{
    private static readonly object _internalModeGate = new();
    private static ulong _modeSetAnySelection;
    private static ulong _configureOutputModeSelection;

    internal static ulong ModeSetAnySelection
    {
        get
        {
            lock (_internalModeGate)
            {
                return _modeSetAnySelection;
            }
        }
    }

    internal static ulong ConfigureOutputModeSelection
    {
        get
        {
            lock (_internalModeGate)
            {
                return _configureOutputModeSelection;
            }
        }
    }

    internal static void ResetRuntimeState()
    {
        lock (_internalModeGate)
        {
            _modeSetAnySelection = 0;
            _configureOutputModeSelection = 0;
        }
    }

    internal static void ResetInternalModeForTests() => ResetRuntimeState();

    // ModeSetAny_ fills a caller-supplied 32-byte Mode template with 0xFF, then stamps
    // its size field. ABI: (Mode* mode, u32 size).
    [SysAbiExport(
        Nid = "pjkDsgxli6c",
        ExportName = "sceVideoOutModeSetAny_",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutModeSetAny(CpuContext ctx)
    {
        var modeAddress = ctx[CpuRegister.Rdi];
        var size = unchecked((uint)ctx[CpuRegister.Rsi]);
        if (modeAddress == 0 || size == 0 || size > 0x100)
        {
            return ctx.SetReturn(OrbisVideoOutErrorInvalidValue);
        }

        Span<byte> template = stackalloc byte[(int)size];
        template.Fill(0xFF);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(template, size);
        if (!ctx.Memory.TryWrite(modeAddress, template))
        {
            return ctx.SetReturn(OrbisVideoOutErrorInvalidAddress);
        }

        lock (_internalModeGate)
        {
            _modeSetAnySelection = size;
        }

        TraceVideoOut($"videoout.mode_set_any mode=0x{modeAddress:X} size={size}");
        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
    }

    // ConfigureOutputMode_ ABI: (handle, reserved, Mode* mode, options, size_mode,
    // size_options). Only reserved and the colorimetry are interpreted; 0xFF (Any)
    // and 12 (Bt2020PQ) are the modes the reference accepts.
    [SysAbiExport(
        Nid = "N1bEoJ4SRw4",
        ExportName = "sceVideoOutConfigureOutputMode_",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceVideoOut")]
    public static int VideoOutConfigureOutputMode(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        var reserved = unchecked((uint)ctx[CpuRegister.Rsi]);
        var modeAddress = ctx[CpuRegister.Rdx];
        var sizeMode = unchecked((uint)ctx[CpuRegister.R8]);
        if (reserved != 0 || modeAddress == 0 || sizeMode < 32)
        {
            return ctx.SetReturn(OrbisVideoOutErrorInvalidValue);
        }

        lock (_stateGate)
        {
            if (!_ports.ContainsKey(handle))
            {
                return ctx.SetReturn(OrbisVideoOutErrorInvalidHandle);
            }
        }

        // Mode: u32 size; u8 encoding; u8 range; u8 colorimetry; u8 depth; ...
        Span<byte> colorimetry = stackalloc byte[1];
        if (!ctx.Memory.TryRead(modeAddress + 6, colorimetry) ||
            (colorimetry[0] != 0xFF && colorimetry[0] != 12))
        {
            return ctx.SetReturn(OrbisVideoOutErrorInvalidValue);
        }

        lock (_internalModeGate)
        {
            _configureOutputModeSelection = colorimetry[0];
        }

        TraceVideoOut($"videoout.configure_output_mode handle={handle} colorimetry={colorimetry[0]}");
        return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_OK);
    }
}
