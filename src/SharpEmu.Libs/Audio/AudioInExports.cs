// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Audio;

public static class AudioInExports
{
    private const int AudioInErrorNotOpened = unchecked((int)0x80260109);
    private const int AudioInErrorInvalidSize = unchecked((int)0x80260102);
    private const int AudioInErrorInvalidFreq = unchecked((int)0x80260103);
    private const int AudioInErrorInvalidType = unchecked((int)0x80260104);
    private const int AudioInErrorInvalidParam = unchecked((int)0x80260106);

    private static readonly bool TraceEnabled =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_AUDIOIN"), "1", StringComparison.Ordinal);

    [SysAbiExport(
        Nid = "BohEAQ7DlUE",
        ExportName = "sceAudioInGetSilentState",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioIn")]
    public static int GetSilentState(CpuContext ctx) =>
        // No AudioIn ports can be opened until an input backend is implemented.
        ctx.SetReturn(unchecked((int)0x80260101));

    [SysAbiExport(
        Nid = "5NE8Sjc7VC8",
        ExportName = "sceAudioInOpen",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioIn")]
    public static int Open(CpuContext ctx)
    {
        // ABI: sceAudioInOpen(userId, type, index, len, freq, param). `param` is the
        // S16 format selector, not a pointer (S16Mono = 0, S16Stereo = 2).
        var userId = unchecked((int)ctx[CpuRegister.Rdi]);
        var type = unchecked((uint)ctx[CpuRegister.Rsi]);
        var index = unchecked((uint)ctx[CpuRegister.Rdx]);
        var length = unchecked((uint)ctx[CpuRegister.Rcx]);
        var frequency = unchecked((uint)ctx[CpuRegister.R8]);
        var format = unchecked((uint)ctx[CpuRegister.R9]);

        if (length == 0 || length > 2048)
        {
            Trace($"open rejected userId={userId} size={length} result=INVALID_SIZE");
            return ctx.SetReturn(AudioInErrorInvalidSize);
        }

        if (format is not (0 or 2))
        {
            Trace($"open rejected userId={userId} format={format} result=INVALID_PARAM");
            return ctx.SetReturn(AudioInErrorInvalidParam);
        }

        if (frequency is not (16000 or 48000))
        {
            Trace($"open rejected userId={userId} freq={frequency} result=INVALID_FREQ");
            return ctx.SetReturn(AudioInErrorInvalidFreq);
        }

        if (type is not (0 or 1 or 5))
        {
            Trace($"open rejected userId={userId} type={type} result=INVALID_TYPE");
            return ctx.SetReturn(AudioInErrorInvalidType);
        }

        // No AudioIn ports can be opened until an input backend is implemented.
        Trace($"open userId={userId} type={type} index={index} size={length} freq={frequency} format={format} result=NOT_OPENED");
        return ctx.SetReturn(AudioInErrorNotOpened);
    }

    [SysAbiExport(
        Nid = "Jh6WbHhnI68",
        ExportName = "sceAudioInClose",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioIn")]
    public static int Close(CpuContext ctx)
    {
        var handle = unchecked((int)ctx[CpuRegister.Rdi]);
        if (handle <= 0)
        {
            // Handles are positive; anything else was never issued by Open.
            Trace($"close rejected handle={handle}");
            return ctx.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        // Nothing can be open while Open always fails, so a well-formed handle
        // is valid-but-not-open rather than a stale handle.
        Trace($"close handle={handle} result=NOT_OPENED");
        return ctx.SetReturn(AudioInErrorNotOpened);
    }

    private static void Trace(string message)
    {
        if (!TraceEnabled)
        {
            return;
        }

        Console.Error.WriteLine($"[LOADER][TRACE] audioin.{message}");
    }
}
