// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class VideoOutInternalModeTests
{
    private const int InvalidValue = unchecked((int)0x80290001);
    private const int InvalidHandle = unchecked((int)0x8029000B);
    private const ulong MemoryBase = 0x1_0000_0000;
    private const ulong ModeAddress = MemoryBase + 0x100;

    public VideoOutInternalModeTests()
    {
        VideoOutExports.ResetInternalModeForTests();
    }

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void ModeSetAny_FillsTheModeTemplate(Generation generation)
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x4000);
        var context = new CpuContext(memory, generation);
        context[CpuRegister.Rdi] = ModeAddress;
        context[CpuRegister.Rsi] = 32;

        Assert.Equal(0, VideoOutExports.VideoOutModeSetAny(context));

        Span<byte> template = stackalloc byte[32];
        Assert.True(memory.TryRead(ModeAddress, template));
        Assert.Equal(32u, BinaryPrimitives.ReadUInt32LittleEndian(template));
        Assert.All(template[4..].ToArray(), value => Assert.Equal(0xFF, value));
        Assert.Equal(32UL, VideoOutExports.ModeSetAnySelection);
    }

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void ModeSetAny_RejectsAMissingTemplate(Generation generation)
    {
        var context = new CpuContext(new FakeCpuMemory(MemoryBase, 0x4000), generation);
        context[CpuRegister.Rdi] = 0;
        context[CpuRegister.Rsi] = 32;

        Assert.Equal(InvalidValue, VideoOutExports.VideoOutModeSetAny(context));
        Assert.Equal(0UL, VideoOutExports.ModeSetAnySelection);
    }

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void ConfigureOutputMode_ValidatesTheAbiAndRecordsColorimetry(Generation generation)
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x4000);
        var context = new CpuContext(memory, generation);
        context[CpuRegister.Rdi] = 255;
        context[CpuRegister.Rsi] = 0;
        context[CpuRegister.Rdx] = 0;
        var handle = VideoOutExports.VideoOutOpen(context);
        Assert.True(handle > 0);

        Span<byte> mode = stackalloc byte[32];
        mode.Fill(0xFF);
        BinaryPrimitives.WriteUInt32LittleEndian(mode, 32);
        mode[6] = 0xFF; // Any
        Assert.True(memory.TryWrite(ModeAddress, mode));

        context[CpuRegister.Rdi] = unchecked((ulong)handle);
        context[CpuRegister.Rsi] = 0;
        context[CpuRegister.Rdx] = ModeAddress;
        context[CpuRegister.Rcx] = 0;
        context[CpuRegister.R8] = 32;
        context[CpuRegister.R9] = 0;
        Assert.Equal(0, VideoOutExports.VideoOutConfigureOutputMode(context));
        Assert.Equal(0xFFUL, VideoOutExports.ConfigureOutputModeSelection);

        mode[6] = 12; // Bt2020PQ
        Assert.True(memory.TryWrite(ModeAddress, mode));
        Assert.Equal(0, VideoOutExports.VideoOutConfigureOutputMode(context));
        Assert.Equal(12UL, VideoOutExports.ConfigureOutputModeSelection);

        mode[6] = 7; // not a supported colorimetry
        Assert.True(memory.TryWrite(ModeAddress, mode));
        Assert.Equal(InvalidValue, VideoOutExports.VideoOutConfigureOutputMode(context));

        mode[6] = 0xFF;
        Assert.True(memory.TryWrite(ModeAddress, mode));
        context[CpuRegister.Rsi] = 1;
        Assert.Equal(InvalidValue, VideoOutExports.VideoOutConfigureOutputMode(context));

        context[CpuRegister.Rsi] = 0;
        context[CpuRegister.Rdi] = 0x7FFFFFF;
        Assert.Equal(InvalidHandle, VideoOutExports.VideoOutConfigureOutputMode(context));
    }
}
