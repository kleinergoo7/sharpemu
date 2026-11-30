// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu;

// A GCN T# that names a linear-repacked volume must normalize and resolve as a whole:
// such a volume is commonly 32x32x32 with a 32-texel row pitch.
public sealed class GnmImageDescriptorNormalizationTests
{
    // The hash only keys the descriptor traces, so the fixture uses a neutral value.
    private const ulong ShaderHash = 0x0123456789ABCDEF;

    // A linear-repacked volume descriptor for a neutral base address 0x12340000: W3 type
    // Color3D (10), 32x32, tile 8, W4 pitch 32 and 31 (32 slices).
    private static readonly uint[] LinearVolume =
        [0x00123400, 0x00A00000, 0x0007C01F, 0xA4800FAC, 0x0003E01F, 0, 0, 0];

    // The shader shape the guest binds a sampled volume with.
    private static readonly ShaderImageShape VolumeShape =
        new(Volume: true, Arrayed: false, Cube: false, Storage: false, DynamicMip: false, TextureNumericClass.Float);

    private static readonly ShaderImageShape TwoDimensionalShape =
        new(Volume: false, Arrayed: false, Cube: false, Storage: false, DynamicMip: false, TextureNumericClass.Float);

    [Fact]
    public void ALinearVolumeDescriptorSurvivesNormalization()
    {
        var normalized = GcnImageDescriptor.Normalize(LinearVolume, ShaderStage.Pixel, ShaderHash, "regression");

        Assert.Equal(0x00123400u, normalized[0]);
        Assert.Equal(10u, normalized[3] >> 28);
        Assert.Equal(31u, normalized[4] & 0x1FFF);
    }

    [Fact]
    public void ALinearTwoDimensionalDescriptorStillSurvivesNormalization()
    {
        // Same layout with W3 type Color2D (9): the pre-existing supported case.
        uint[] words = [.. LinearVolume];
        words[3] = 0x94800FAC; // type 9 instead of 10

        var normalized = GcnImageDescriptor.Normalize(words, ShaderStage.Pixel, ShaderHash, "regression");

        Assert.Equal(0x00123400u, normalized[0]);
        Assert.Equal(9u, normalized[3] >> 28);
    }

    private static TextureRequestResolution Resolve(ReadOnlySpan<uint> raw, in ShaderImageShape shape)
    {
        var normalized = GcnImageDescriptor.Normalize(raw, ShaderStage.Pixel, ShaderHash, "regression");
        Assert.Equal(0x00123400u, normalized[0]);
        return GcnImageDescriptor.ResolveTexture(normalized, shape, ShaderHash, 3);
    }

    // The depth-aware sizing: a 32x32x32 RGBA8 linear volume covers all 131072 guest bytes,
    // not one 4096-byte slice, and the transfer copies one region per slice.
    [Fact]
    public void AResolvedLinearVolumeCoversEveryDepthSlice()
    {
        var description = Resolve(LinearVolume, VolumeShape).Request.Description;

        Assert.True(description.IsVolume);
        Assert.Equal(0x0000000012340000UL, description.Data.Address);
        Assert.Equal(0x0000000000020000UL, description.Data.Size);
        Assert.Equal(32u, description.Extent.Width);
        Assert.Equal(32u, description.Extent.Height);
        Assert.Equal(32u, description.Extent.Depth);
        Assert.Equal(32u, description.Pitch);
        Assert.Equal(32u, description.TransferLayers);
        Assert.Equal(0x0000000000020000UL, description.MipLayout[0].Size);
        Assert.Equal(32u, description.MipLayout[0].Pitch);

        var layout = TextureTransferLayout.Compute(description.GuestFormat, description.Extent.Width,
            description.Extent.Height, description.Resources.Levels, description.TransferLayers,
            description.TileMode, description.Data.Size, allowDepthTile: false, volume: true,
            owner: "regression", description.Pitch);
        Assert.Equal(0x1000UL, layout.SliceStride);
        var copies = layout.BuildCopies();
        Assert.Equal(32, copies.Count);
        Assert.Equal(0x0000000000020000UL, TextureTransferLayout.CopyFootprint(copies, layout.Element));
    }

    // A padded row pitch of 48 texels keeps the guest span row-major: 48 * 32 * 32 * 4.
    [Fact]
    public void AResolvedLinearVolumeUsesItsPaddedRowPitch()
    {
        // GCN W4[26:13] carries the row pitch in texels; W4[12:0] the slice count.
        uint[] padded = [.. LinearVolume];
        padded[4] = (padded[4] & 0x1FFFu) | (47u << 13);

        var description = Resolve(padded, VolumeShape).Request.Description;

        Assert.True(description.IsVolume);
        Assert.Equal(32u, description.Extent.Depth);
        Assert.Equal(48u, description.Pitch);
        Assert.Equal(0x0000000000030000UL, description.Data.Size);
        Assert.Equal(0x0000000000030000UL, description.MipLayout[0].Size);
    }

    // An ordinary linear 2D texture is unchanged: one slice, extent-derived span.
    [Fact]
    public void AResolvedLinearTwoDimensionalTextureStaysOneSlice()
    {
        uint[] twoDimensional = [.. LinearVolume];
        twoDimensional[3] = 0x94800FAC;  // type 9
        twoDimensional[4] = 31u << 13;   // keep the 32-texel pitch, no slices

        var description = Resolve(twoDimensional, TwoDimensionalShape).Request.Description;

        Assert.False(description.IsVolume);
        Assert.Equal(1u, description.Extent.Depth);
        Assert.Equal(1u, description.TransferLayers);
        Assert.Equal(32u, description.Pitch);
        Assert.Equal(0x0000000000001000UL, description.Data.Size);
        Assert.Equal(0x0000000000001000UL, description.MipLayout[0].Size);
    }
}
