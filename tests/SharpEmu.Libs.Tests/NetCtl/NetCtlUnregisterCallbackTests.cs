// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Network;
using Xunit;

namespace SharpEmu.Libs.Tests.NetCtl;

/// <summary>
/// Unregister must operate on the same callback store as register: the NP not-registered
/// code and a store-less stub previously reported success/not-registered for ids it never
/// held, so a title's teardown never released its registration.
/// </summary>
public sealed class NetCtlUnregisterCallbackTests
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const int NotRegistered = unchecked((int)0x80412104);

    private static uint Register(CpuContext ctx, FakeCpuMemory memory, ulong function)
    {
        var idAddress = MemoryBase + 0x100;
        ctx[CpuRegister.Rdi] = function;
        ctx[CpuRegister.Rsi] = 0x2000;
        ctx[CpuRegister.Rdx] = idAddress;
        Assert.Equal(0, NetCtlExports.NetCtlRegisterCallback(ctx));
        Span<byte> id = stackalloc byte[4];
        Assert.True(memory.TryRead(idAddress, id));
        return BinaryPrimitives.ReadUInt32LittleEndian(id);
    }

    [Fact]
    public void UnregisterCallback_ReleasesTheRegistrationStoredByRegister()
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x1000);
        var ctx = new CpuContext(memory, Generation.Gen4);
        NetCtlExports.ResetRuntimeState();
        try
        {
            var id = Register(ctx, memory, 0x1234);
            ctx[CpuRegister.Rdi] = id;
            Assert.Equal(0, NetCtlExports.NetCtlUnregisterCallback(ctx));

            // The slot is free again: unregistering it a second time reports the NetCtl
            // not-registered code, and register can reuse the id.
            Assert.Equal(NotRegistered, NetCtlExports.NetCtlUnregisterCallback(ctx));
            Assert.Equal(id, Register(ctx, memory, 0x5678));
        }
        finally
        {
            NetCtlExports.ResetRuntimeState();
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(8)]
    public void UnregisterCallback_RejectsIdsThatWereNeverIssued(int id)
    {
        var context = new CpuContext(new FakeCpuMemory(MemoryBase, 0x1000), Generation.Gen4);
        context[CpuRegister.Rdi] = unchecked((ulong)id);

        Assert.Equal(unchecked((int)0x80412107), NetCtlExports.NetCtlUnregisterCallback(context));
    }

    [Fact]
    public void ResetRuntimeState_ForgetsRegistrationsBetweenLaunches()
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x1000);
        var ctx = new CpuContext(memory, Generation.Gen4);
        NetCtlExports.ResetRuntimeState();
        try
        {
            var id = Register(ctx, memory, 0x1234);
            NetCtlExports.ResetRuntimeState();
            ctx[CpuRegister.Rdi] = id;
            Assert.Equal(NotRegistered, NetCtlExports.NetCtlUnregisterCallback(ctx));
        }
        finally
        {
            NetCtlExports.ResetRuntimeState();
        }
    }
}
