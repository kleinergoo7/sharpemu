// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

// This partial identifies Vulkan device-loss failures.
internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private static void Check(Result result, string operation)
        {
            if (result == Result.ErrorDeviceLost)
            {
                throw new VulkanDeviceLostException(operation);
            }

            if (result != Result.Success)
            {
                throw new InvalidOperationException($"{operation} failed with {result}.");
            }
        }

        // Typed so the frame-boundary catch can recognize device loss without
        // depending on the exact wording of the exception message.
        private sealed class VulkanDeviceLostException(string operation)
            : InvalidOperationException($"{operation} failed with {Result.ErrorDeviceLost}.");

        // A submit failure that carries Vulkan out-of-memory is recoverable: the logical
        // device is still usable and only the current frame must be dropped.
        private static bool IsRecoverableSubmitOom(Exception exception) =>
            exception is SubmissionScheduler.DeviceLostException { DeviceLost: false };

        private bool TryMarkDeviceLost(Exception exception)
        {
            // Only typed failures may mark the device lost. Allocation and invariant exceptions
            // can mention Vulkan error names without representing loss of the logical device.
            // An out-of-memory submit failure also arrives as DeviceLostException so the
            // recovery block can handle it, but it is not loss of the logical device.
            if (exception is SubmissionScheduler.DeviceLostException scheduler && !scheduler.DeviceLost)
            {
                return false;
            }

            if (exception is not SubmissionScheduler.DeviceLostException &&
                exception is not VulkanDeviceLostException)
            {
                return false;
            }

            Volatile.Write(ref _deviceLost, true);
            if (!_deviceLostLogged)
            {
                _deviceLostLogged = true;
                var submit = string.IsNullOrEmpty(_lastSubmitDebugName)
                    ? "submit=<none>"
                    : $"submit={_lastSubmitDebugName}";
                Console.Error.WriteLine(
                    "[LOADER][ERROR] Vulkan device lost; dropping subsequent guest GPU work. " +
                    $"{submit} {exception.Message}");
            }

            return true;
        }
    }
}
