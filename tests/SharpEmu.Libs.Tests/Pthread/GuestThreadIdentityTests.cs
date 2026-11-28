// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Pthread;

/// <summary>
/// A guest thread's pthread_t identity must not outlive the guest thread. A reused handle that
/// kept the dead thread's unique id gives the new thread the old mutex ownership.
/// </summary>
public sealed class GuestThreadIdentityTests
{
    [Fact]
    public void ExitedGuestThreadHandleGetsAFreshIdentityWhenReused()
    {
        var handle = KernelPthreadState.CreateThreadHandle("first");
        var previous = GuestThreadExecution.EnterGuestThread(handle);
        try
        {
            Assert.Equal(handle, KernelPthreadState.GetCurrentThreadHandle());
            Assert.True(KernelPthreadState.TryGetThreadIdentity(handle, out var first));
            Assert.Equal("first", first.Name);

            // The guest thread exits. This host thread still caches the binding.
            KernelPthreadState.ForgetThreadHandle(handle);
            Assert.False(KernelPthreadState.TryGetThreadIdentity(handle, out _));

            // Reusing the handle for another guest thread must re-ensure a fresh identity
            // instead of trusting the stale cache (wrong unique id / mutex owner).
            Assert.Equal(handle, KernelPthreadState.GetCurrentThreadHandle());
            Assert.True(KernelPthreadState.TryGetThreadIdentity(handle, out var second));
            Assert.NotEqual(first.UniqueId, second.UniqueId);
        }
        finally
        {
            GuestThreadExecution.RestoreGuestThread(previous);
            KernelPthreadState.ForgetThreadHandle(handle);
        }
    }
}
