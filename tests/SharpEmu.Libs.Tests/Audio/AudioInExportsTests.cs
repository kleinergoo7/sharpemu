// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Audio;
using Xunit;

namespace SharpEmu.Libs.Tests.Audio;

public sealed class AudioInExportsTests
{
    private const int NotOpened = unchecked((int)0x80260109);
    private const int InvalidSize = unchecked((int)0x80260102);
    private const int InvalidFreq = unchecked((int)0x80260103);
    private const int InvalidType = unchecked((int)0x80260104);
    private const int InvalidParam = unchecked((int)0x80260106);
    private const int InvalidArgument = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void Open_WithValidArguments_ReportsNotOpened(Generation generation)
    {
        var context = new CpuContext(new FakeCpuMemory(0x1_0000_0000, 0x1000), generation);
        // ABI: userId, type=General, index, len, freq, format=S16Mono.
        context[CpuRegister.Rdi] = 0;
        context[CpuRegister.Rsi] = 1;
        context[CpuRegister.Rdx] = 0;
        context[CpuRegister.Rcx] = 256;
        context[CpuRegister.R8] = 48000;
        context[CpuRegister.R9] = 0;

        Assert.Equal(NotOpened, AudioInExports.Open(context));
    }

    [Theory]
    [InlineData(Generation.Gen4, 0)]
    [InlineData(Generation.Gen4, 1)]
    [InlineData(Generation.Gen4, 2)]
    [InlineData(Generation.Gen4, 3)]
    [InlineData(Generation.Gen4, 4)]
    [InlineData(Generation.Gen5, 0)]
    [InlineData(Generation.Gen5, 1)]
    [InlineData(Generation.Gen5, 2)]
    [InlineData(Generation.Gen5, 3)]
    [InlineData(Generation.Gen5, 4)]
    public void Open_RejectsInvalidArguments(Generation generation, int badField)
    {
        var context = new CpuContext(new FakeCpuMemory(0x1_0000_0000, 0x1000), generation);
        context[CpuRegister.Rdi] = 0;
        context[CpuRegister.Rsi] = 1;
        context[CpuRegister.Rdx] = 0;
        context[CpuRegister.Rcx] = 256;
        context[CpuRegister.R8] = 48000;
        context[CpuRegister.R9] = 0;

        var expected = badField switch
        {
            0 => InvalidSize,
            1 => InvalidSize,
            2 => InvalidFreq,
            3 => InvalidParam,
            _ => InvalidType,
        };
        switch (badField)
        {
            case 0:
                context[CpuRegister.Rcx] = 0;
                break;
            case 1:
                context[CpuRegister.Rcx] = 2049;
                break;
            case 2:
                context[CpuRegister.R8] = 44100;
                break;
            case 3:
                context[CpuRegister.R9] = 1;
                break;
            default:
                context[CpuRegister.Rsi] = 3;
                break;
        }

        Assert.Equal(expected, AudioInExports.Open(context));
    }

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void Close_WithInvalidHandle_ReportsInvalidArgument(Generation generation)
    {
        var context = new CpuContext(new FakeCpuMemory(0x1_0000_0000, 0x1000), generation);
        context[CpuRegister.Rdi] = 0;

        Assert.Equal(InvalidArgument, AudioInExports.Close(context));
    }

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void Close_WithWellFormedHandle_ReportsNotOpened(Generation generation)
    {
        var context = new CpuContext(new FakeCpuMemory(0x1_0000_0000, 0x1000), generation);
        context[CpuRegister.Rdi] = 1;

        Assert.Equal(NotOpened, AudioInExports.Close(context));
    }
}
