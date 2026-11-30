// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// VOP3 source modifiers decide the sign and magnitude of the value an instruction consumes.
// A deferred lighting pass builds its attenuation as v_mad_f32(v, light, -x) followed by 1.0 - y;
// consuming the addend without its negation turns 1.0 + v into 1.0 - v and clamps to black.
public sealed class Gen5FloatModifierTests
{
    // GLSL.std.450 instruction numbers used by these tests.
    private const uint GlslFAbs = 4;
    private const uint GlslFma = 50;

    [Fact]
    public void ANegatedAddendIsSubtracted()
    {
        // v_mad_f32 v1, s5, v9, -5.0: the negate mask names the addend (source 2), so the
        // shader must negate that literal and not another operand.
        var mad = new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, "VMadF32", [0u, 0u],
            [Gen5Operand.Scalar(5), Gen5Operand.Vector(9), Literal(5.0f)],
            [Gen5Operand.Vector(1)], new Gen5Vop3Control(0, Negate(2), 0, false, 0, null));

        var instructions = Compile(Program(mad, EndProgram(8)));
        var glsl = GlslImport(instructions);
        var negate = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.FNegate);
        Assert.Equal(FiveBits, ConstantValue(instructions, negate.Operands[2]));
        var fused = Assert.Single(instructions, instruction =>
            instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[2] == glsl && instruction.Operands[3] == GlslFma);
        Assert.Equal(negate.Operands[1], fused.Operands[6]);
    }

    [Fact]
    public void AnAbsoluteAndNegatedSourceIsMinusAbs()
    {
        // v_add_f32 v1, v1, -|5.0|: both masks name source 1, so the addend must become
        // -(abs(5.0)) while the first operand stays a plain register read.
        var add = new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, "VAddF32", [0u, 0u],
            [Gen5Operand.Vector(1), Literal(5.0f)],
            [Gen5Operand.Vector(1)], new Gen5Vop3Control(Absolute(1), Negate(1), 0, false, 0, null));

        var instructions = Compile(Program(add, EndProgram(8)));
        var glsl = GlslImport(instructions);
        var absolute = Assert.Single(instructions, instruction =>
            instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[2] == glsl && instruction.Operands[3] == GlslFAbs);
        Assert.Equal(FiveBits, ConstantValue(instructions, absolute.Operands[4]));
        var negate = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.FNegate);
        Assert.Equal(absolute.Operands[1], negate.Operands[2]);

        var sum = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.FAdd);
        Assert.Equal(negate.Operands[1], sum.Operands[3]);
        Assert.NotEqual(negate.Operands[1], sum.Operands[2]);
    }

    private const uint FiveBits = 0x40A00000u;

    private static Gen5Operand Literal(float value) =>
        new(Gen5OperandKind.LiteralConstant, BitConverter.SingleToUInt32Bits(value));

    // The literal bits behind an SPIR-V id, so a modifier can be proven to hit its own operand.
    private static uint ConstantValue(IReadOnlyList<(SpirvOp Opcode, uint[] Operands)> instructions, uint valueId)
    {
        var id = valueId;
        for (var guard = 0; guard < 4; guard++)
        {
            var conversion = instructions.FirstOrDefault(instruction =>
                (instruction.Opcode == SpirvOp.Bitcast || instruction.Opcode == SpirvOp.CopyObject) &&
                instruction.Operands[1] == id);
            if (conversion.Opcode is not (SpirvOp.Bitcast or SpirvOp.CopyObject)) break;
            id = conversion.Operands[2];
        }

        return Assert.Single(instructions, instruction =>
            instruction.Opcode == SpirvOp.Constant && instruction.Operands[1] == id).Operands[2];
    }

    // AbsoluteMask and NegateMask are per-source bit masks.
    private static uint Absolute(int source) => 1u << source;

    private static uint Negate(int source) => 1u << source;

    private static List<(SpirvOp Opcode, uint[] Operands)> Compile(Gen5ShaderProgram program)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(Request(program), out var shader, out var error), error);
        return Read(shader.Spirv);
    }

    private static uint GlslImport(IReadOnlyList<(SpirvOp Opcode, uint[] Operands)> instructions) =>
        Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.ExtInstImport &&
            Literal(instruction.Operands.AsSpan(1)) == "GLSL.std.450").Operands[0];

    private static string Literal(ReadOnlySpan<uint> words)
    {
        var bytes = new byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), words[index]);
        var length = Array.IndexOf(bytes, (byte)0);
        return Encoding.ASCII.GetString(bytes, 0, length < 0 ? bytes.Length : length);
    }

    private static List<(SpirvOp Opcode, uint[] Operands)> Read(byte[] bytes)
    {
        var words = new uint[bytes.Length / sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
            words[index] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)));
        var result = new List<(SpirvOp, uint[])>();
        for (var index = 5; index < words.Length;)
        {
            var count = (int)(words[index] >> 16);
            Assert.InRange(count, 1, words.Length - index);
            result.Add(((SpirvOp)(words[index] & 0xFFFF), words.AsSpan(index + 1, count - 1).ToArray()));
            index += count;
        }
        return result;
    }
}
