// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

internal static class KernelPthreadState
{
    private const int ThreadObjectSize = 0x1000;

    private static readonly ConcurrentDictionary<ulong, ThreadIdentity> Threads = new();
    private static readonly object HandleCleanupGate = new();
    private static Action<ulong>[] _handleCleanup = [];
    private static readonly byte[] ZeroThreadObject = new byte[ThreadObjectSize];
    private static long _nextUniqueThreadId = 1;

    [ThreadStatic]
    private static ulong _currentThreadHandle;

    // The identity table only ever gains entries: once the current host
    // thread has ensured the bound guest handle, repeating the
    // ConcurrentDictionary lookup on every lock/unlock/trylock from the
    // same guest thread is pure overhead. The cache is keyed by handle, so
    // a thread switch on this host thread re-ensures exactly once.
    [ThreadStatic]
    private static ulong _lastEnsuredGuestThreadHandle;

    // A guest thread exit removes its identity so a reused handle starts fresh. Every host
    // thread's handle cache must notice that removal, not just the thread that exited.
    private static long _identityGeneration;

    [ThreadStatic]
    private static long _lastEnsuredGeneration;

    [ThreadStatic]
    private static ulong _currentThreadUniqueId;

    internal readonly record struct ThreadIdentity(ulong UniqueId, string Name);

    internal static ulong GetCurrentThreadHandle()
    {
        var guestThreadHandle = GuestThreadExecution.CurrentGuestThreadHandle;
        // Prefer the bound guest handle even when it is not yet in Threads.
        // Falling through to a synthetic ThreadStatic handle while a guest
        // thread is bound causes mutex owner mismatches (unlock PERM → hang).
        if (guestThreadHandle != 0)
        {
            var generation = Volatile.Read(ref _identityGeneration);
            if (_lastEnsuredGuestThreadHandle != guestThreadHandle ||
                _lastEnsuredGeneration != generation)
            {
                EnsureGuestThreadIdentity(guestThreadHandle);
                _lastEnsuredGuestThreadHandle = guestThreadHandle;
                _lastEnsuredGeneration = generation;
            }
            return guestThreadHandle;
        }

        EnsureCurrentThreadRegistered();
        return _currentThreadHandle;
    }

    internal static ulong GetCurrentThreadUniqueId()
    {
        var guestThreadHandle = GuestThreadExecution.CurrentGuestThreadHandle;
        if (guestThreadHandle != 0)
        {
            var uniqueId = EnsureGuestThreadIdentity(guestThreadHandle).UniqueId;
            GuestFastPath.PublishThreadUniqueId(guestThreadHandle, uniqueId);
            return uniqueId;
        }

        EnsureCurrentThreadRegistered();
        GuestFastPath.PublishThreadUniqueId(_currentThreadHandle, _currentThreadUniqueId);
        return _currentThreadUniqueId;
    }

    internal static string DescribeThreadHandle(ulong threadHandle)
    {
        if (threadHandle == 0)
        {
            return "none";
        }

        return TryGetThreadIdentity(threadHandle, out var identity)
            ? $"0x{threadHandle:X16}('{identity.Name}')"
            : $"0x{threadHandle:X16}";
    }

    internal static ulong CreateThreadHandle(string name)
    {
        var uniqueId = unchecked((ulong)Interlocked.Increment(ref _nextUniqueThreadId));
        return AllocateThreadHandle(uniqueId, name);
    }

    internal static bool TryGetThreadIdentity(ulong threadHandle, out ThreadIdentity identity)
    {
        return Threads.TryGetValue(threadHandle, out identity);
    }

    internal static bool TryGetCurrentThreadIdentity(
        out ulong threadHandle,
        out ThreadIdentity identity)
    {
        threadHandle = GuestThreadExecution.CurrentGuestThreadHandle;
        if (threadHandle != 0 && TryGetThreadIdentity(threadHandle, out identity))
        {
            return true;
        }

        threadHandle = _currentThreadHandle;
        if (threadHandle != 0 && TryGetThreadIdentity(threadHandle, out identity))
        {
            return true;
        }

        identity = default;
        return false;
    }

    // A guest thread that has exited must not keep its name or unique id: the guest observes
    // the unique id through scePthreadGetthreadid, and a handle that is later reused for a new
    // thread must not inherit the dead thread's identity or mutex ownership.
    internal static void ForgetThreadHandle(ulong threadHandle)
    {
        if (threadHandle == 0)
        {
            return;
        }

        Threads.TryRemove(threadHandle, out _);
        if (_lastEnsuredGuestThreadHandle == threadHandle)
        {
            _lastEnsuredGuestThreadHandle = 0;
        }

        Interlocked.Increment(ref _identityGeneration);

        Action<ulong>[] cleanup;
        lock (HandleCleanupGate)
        {
            cleanup = _handleCleanup;
        }

        foreach (var action in cleanup)
        {
            try
            {
                action(threadHandle);
            }
            catch (Exception)
            {
                // One stale per-thread registration must not prevent the thread table cleanup.
            }
        }
    }

    internal static void RegisterThreadHandleCleanup(Action<ulong> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        lock (HandleCleanupGate)
        {
            if (Array.IndexOf(_handleCleanup, cleanup) < 0)
            {
                _handleCleanup = [.. _handleCleanup, cleanup];
            }
        }
    }

    private static ThreadIdentity EnsureGuestThreadIdentity(ulong guestThreadHandle)
    {
        if (Threads.TryGetValue(guestThreadHandle, out var existing))
        {
            return existing;
        }

        var uniqueId = unchecked((ulong)Interlocked.Increment(ref _nextUniqueThreadId));
        var identity = new ThreadIdentity(uniqueId, $"Guest-0x{guestThreadHandle:X}");
        return Threads.GetOrAdd(guestThreadHandle, identity);
    }

    private static void EnsureCurrentThreadRegistered()
    {
        if (_currentThreadHandle != 0)
        {
            return;
        }

        var uniqueId = unchecked((ulong)Interlocked.Increment(ref _nextUniqueThreadId));
        var name = $"Thread-{uniqueId:X}";
        _currentThreadHandle = AllocateThreadHandle(uniqueId, name);
        _currentThreadUniqueId = uniqueId;

        // Let the native pthread_getspecific stub answer on host threads the
        // guest scheduler does not own, using the very handle this method just
        // made authoritative for them.
        GuestFastPath.BindHostThread(_currentThreadHandle);
    }

    private static ulong AllocateThreadHandle(ulong uniqueId, string name)
    {
        var pointer = Marshal.AllocHGlobal(ThreadObjectSize);
        Marshal.Copy(ZeroThreadObject, 0, pointer, ThreadObjectSize);
        // A pthread starts with its kernel thread id, which titles read through the pthread_t.
        Marshal.WriteInt64(pointer, unchecked((long)uniqueId));

        var handle = unchecked((ulong)pointer.ToInt64());
        Threads[handle] = new ThreadIdentity(uniqueId, string.IsNullOrWhiteSpace(name) ? $"Thread-{uniqueId:X}" : name);

        return handle;
    }
}
