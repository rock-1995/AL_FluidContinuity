"""Add adjustable scene sampling and tint alpha to AL/Obi's native forward pass."""
import argparse
from copy import copy
import ctypes
import re
import struct
from pathlib import Path

import UnityPy
from UnityPy.helpers.CompressionHelper import compress_lz4, decompress_lz4
from shader_bundle import write_bundle


REFLECTION_FADE_NAME = "_FluidReflectionFade"
REFLECTION_FADE_OFFSET = 120  # UnityPerMaterial c7.z


def uint(data, offset):
    return struct.unpack_from("<I", data, offset)[0]


def disassemble(program):
    dll = ctypes.WinDLL("d3dcompiler_47")
    obj = ctypes.c_void_p()
    if dll.D3DDisassemble(program, len(program), 0, None, ctypes.byref(obj)):
        raise ValueError("Invalid Direct3D shader")
    table = ctypes.cast(obj, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))).contents
    try:
        address = ctypes.WINFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p)(table[3])(obj)
        return ctypes.string_at(address).decode("ascii")
    finally:
        ctypes.WINFUNCTYPE(ctypes.c_ulong, ctypes.c_void_p)(table[2])(obj)


def checksum(program):
    # DXBC uses the MD5 compression function with a container-specific final block.
    data = program[20:]
    size = len(data)
    split = size - size % 64
    prefix, remainder = data[:split], data[split:]
    if len(remainder) >= 56:
        prefix += remainder + b"\x80" + bytes(63 - len(remainder))
        final = bytes(56)
    else:
        final = remainder + b"\x80" + bytes(55 - len(remainder))
    blocks = prefix + struct.pack("<I", size * 8) + final + struct.pack("<I", size * 2 | 1)
    context = ctypes.create_string_buffer(128)
    md5 = ctypes.WinDLL("advapi32")
    md5.MD5Init(context)
    state = bytes(context).index(struct.pack("<4I", 0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476))
    md5.MD5Update(context, blocks, len(blocks))
    return bytes(context)[state:state + 16]


def patch_forward(program):
    assert program[4:20] == checksum(program)
    original = disassemble(program)
    # The native RGB calculation clamps the scene sample by _FluidColor.rgb.
    clamp = re.search(r"^min r0\.xyz, r0\.xyzx, cb(\d+)\[1\]\.xyzx$", original, re.MULTILINE)
    temps = re.search(r"^dcl_temps (\d+)$", original, re.MULTILINE)
    assert clamp and temps
    register = int(clamp[1])
    temp = int(temps[1])
    chunks = [uint(program, 32 + 4*i) for i in range(uint(program, 28))]
    instructions = next(c for c in chunks if program[c:c+4] in (b"SHEX", b"SHDR"))
    end = instructions + 8 + uint(program, instructions + 4)
    clamp_tokens = struct.pack("<8I", 0x08000033, 0x00100072, 0, 0x00100246, 0, 0x00208246, register, 1)
    after_clamp = program.index(clamp_tokens, instructions + 16, end) + len(clamp_tokens)
    temp_count = program.index(struct.pack("<2I", 0x02000068, temp), instructions + 16, after_clamp) + 4
    # Lerp from the clamped scene sample to the liquid tint before the existing
    # shadow, rim and highlight math. A zero fade preserves the native sample.
    blend = struct.pack("<19I",
        # add rTemp.xyz, cb[register][1].xyzx, -r0.xyzx
        0x09000000, 0x00100072, temp, 0x00208246, register, 1, 0x80100246, 0x41, 0,
        # mad r0.xyz, cb[register][7].zzzz, rTemp.xyzx, r0.xyzx
        0x0A000032, 0x00100072, 0, 0x00208AA6, register, REFLECTION_FADE_OFFSET // 16, 0x00100246, temp, 0x00100246, 0)
    opaque = struct.pack("<6I", 0x05000036, 0x00102082, 0, 0x4001, 0x3f800000, 0x0100003e)
    assert program[end-len(opaque):end] == opaque
    # mov o0.w, cb[register][1].w in place of mov o0.w, 1.0, followed by ret.
    tinted = struct.pack("<7I", 0x06000036, 0x00102082, 0, 0x0020803a, register, 1, 0x0100003e)
    output = bytearray(program[:after_clamp] + blend + program[after_clamp:end-len(opaque)] + tinted + program[end:])
    added = len(output) - len(program)
    for pos, extra in ((24, added), (instructions+4, added), (instructions+12, added//4), (temp_count, 1)):
        struct.pack_into("<I", output, pos, uint(program, pos)+extra)
    for i, offset in enumerate(chunks):
        if offset >= end:
            struct.pack_into("<I", output, 32+4*i, offset+added)
    output[4:20] = checksum(bytes(output))
    expected = original.replace(temps[0], f"dcl_temps {temp + 1}").replace(
        clamp[0], f"{clamp[0]}\nadd r{temp}.xyz, cb{register}[1].xyzx, -r0.xyzx"
                  f"\nmad r0.xyz, cb{register}[7].zzzz, r{temp}.xyzx, r0.xyzx").replace(
        "mov o0.w, l(1.000000)", f"mov o0.w, cb{register}[1].w")
    assert disassemble(bytes(output)) == expected
    return bytes(output)


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("game", type=Path)
game = parser.parse_args().game
env = UnityPy.load(str(game / "AmanatsuLocation_Data/globalgamemanagers.assets"))
stock = next(o for o in env.objects if o.type.name == "Shader" and o.read().m_ParsedForm.m_Name == "AL/Obi")
shader = stock.read()
form = shader.m_ParsedForm
form.m_Name = "AL Fluid Continuity/Slime Reflection"
form.m_FallbackName = ""
form.m_CustomEditorName = ""
form.m_CustomEditorForRenderPipelines = []
sub = form.m_SubShaders[0]
forward = next(p for p in sub.m_Passes if p.m_State.m_Name == "Forward")
sub.m_Passes = [forward]
names = dict(forward.m_NameIndices)
uniforms = next(c for c in forward.progFragment.m_CommonParameters.m_ConstantBuffers if c.m_NameIndex == names["UnityPerMaterial"])
assert any(p.m_NameIndex == names["_FluidColor"] and p.m_Index == 16 for p in uniforms.m_VectorParams)
assert uniforms.m_Size == 128 and all(p.m_Index < REFLECTION_FADE_OFFSET for p in uniforms.m_VectorParams)
fade_index = max(names.values()) + 1
forward.m_NameIndices.append((REFLECTION_FADE_NAME, fade_index))
fade_uniform = copy(next(p for p in uniforms.m_VectorParams if p.m_NameIndex == names["_FluidHighlightPower"]))
fade_uniform.m_NameIndex = fade_index
fade_uniform.m_Index = REFLECTION_FADE_OFFSET
uniforms.m_VectorParams.append(fade_uniform)
properties = form.m_PropInfo.m_Props
fade_property = copy(next(p for p in properties if p.m_Name == "_NormalScale"))
fade_property.m_Name = fade_property.m_Description = REFLECTION_FADE_NAME
fade_property.m_DefValue_0_ = 0
properties.append(fade_property)
fragment_indices = {v.m_BlobIndex for v in forward.progFragment.m_PlayerSubPrograms[3]}
assert shader.platforms == [4] and len(shader.offsets[0]) == 1
data = decompress_lz4(bytes(shader.compressedBlob), shader.decompressedLengths[0][0])
count = uint(data, 0)
index = bytearray(struct.pack("<I", count))
payload = bytearray()
for i in range(count):
    offset, size, segment = struct.unpack_from("<3I", data, 4+12*i)
    assert segment == 0
    part = data[offset:offset+size]
    if i in fragment_indices:
        start = part.index(b"DXBC")
        length = uint(part, start+24)
        assert uint(part, start-42) == length+38
        edited = patch_forward(part[start:start+length])
        part = part[:start-42] + struct.pack("<I", len(edited)+38) + part[start-38:start] + edited + part[start+length:]
    index.extend(struct.pack("<3I", 4+12*count+len(payload), len(part), 0))
    payload.extend(part)
raw = bytes(index + payload)
packed = compress_lz4(raw)
shader.compressedBlob = list(packed)
shader.compressedLengths = [[len(packed)]]
shader.decompressedLengths = [[len(raw)]]
from slime_shadow import append_shadow
append_shadow(game, shader)
shader.save()
write_bundle(game, stock.data, "slimereflection", form.m_Name, "CAB-1044fb69ea3a4b95bb7a39c2ed1043f4")
