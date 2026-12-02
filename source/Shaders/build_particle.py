"""Build the normal-particle lighting shader from the checked 0.1.35 layout.

The legacy bundles remain unchanged for camera-pour contact materials. The
normal particle shader uses a single forward pass for every mirror setting.
"""
import argparse
import copy
import ctypes as ct
import struct
from pathlib import Path
import UnityPy
from UnityPy.helpers.CompressionHelper import compress_lz4
from shader_bundle import write_bundle
from slime_shadow import programs


def string(value):
    data = value.encode()
    return struct.pack('<I', len(data)) + data + bytes(-len(data) % 4)


def rename_parameter(data, before, after):
    old = string(before)
    assert data.count(old) == 1, before
    return data.replace(old, string(after))


def compile_pixel(source):
    def consume(obj):
        vt = ct.cast(obj, ct.POINTER(ct.POINTER(ct.c_void_p))).contents
        address = ct.WINFUNCTYPE(ct.c_void_p, ct.c_void_p)(vt[3])(obj)
        length = ct.WINFUNCTYPE(ct.c_size_t, ct.c_void_p)(vt[4])(obj)
        result = ct.string_at(address, length)
        ct.WINFUNCTYPE(ct.c_ulong, ct.c_void_p)(vt[2])(obj)
        return result
    code = ct.c_void_p()
    error = ct.c_void_p()
    result = ct.WinDLL('d3dcompiler_47').D3DCompile(
        source, len(source), None, None, None, b'main', b'ps_4_0', 1 << 15, 0,
        ct.byref(code), ct.byref(error))
    message = consume(error) if error else b''
    if result:
        raise RuntimeError(message.decode())
    return consume(code)


def signature(code, tag):
    """Read the SM4 signature actually compiled into the DXBC container."""
    count = struct.unpack_from('<I', code, 28)[0]
    for offset in struct.unpack_from('<' + 'I' * count, code, 32):
        if code[offset:offset + 4] != tag:
            continue
        data = code[offset + 8:]
        result = []
        for i in range(struct.unpack_from('<I', data)[0]):
            name, index, system, kind, register, mask, used = struct.unpack_from('<5I2B', data, 8 + 24 * i)
            semantic = data[name:data.index(b'\0', name)].decode().upper()
            result.append((semantic, index, system, kind, register, mask, used))
        return result
    raise ValueError('Missing shader signature ' + repr(tag))


def verify_linkage(vertex, pixel):
    outputs = signature(vertex, b'OSGN')
    for semantic, index, system, kind, register, mask, used in signature(pixel, b'ISGN'):
        # D3D12 also validates declared inputs optimized out of the PS body.
        assert any(item[:5] == (semantic, index, system, kind, register)
                   and item[5] & mask == mask for item in outputs), (
            f'Pixel input {semantic}{index} at register {register} does not match the vertex output')


def dxbc(binary):
    start = binary.index(b'DXBC')
    length = struct.unpack_from('<I', binary, start + 24)[0]
    return binary[start:start + length]


def replace_program(binary, code):
    start = binary.index(b'DXBC')
    length = struct.unpack_from('<I', binary, start + 24)[0]
    assert struct.unpack_from('<I', binary, start - 42)[0] == length + 38
    body = binary[start - 38:start] + code
    changed = binary[:start - 42] + struct.pack('<I', len(body)) + body
    return changed + bytes(-len(changed) % 4) + binary[(start + length + 3) & ~3:]


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('game', type=Path)
game = parser.parse_args().game
shaders = Path(__file__).resolve().parent
obj = next(o for o in UnityPy.load(str(shaders / 'slimehighlight.bundle')).objects
           if o.type.name == 'Shader')
shader = obj.read()
form = shader.m_ParsedForm
form.m_Name = 'AL Fluid Continuity/Particle Fluid'
forward = form.m_SubShaders[0].m_Passes[0]
parts = programs(shader)
fragment = forward.progFragment
parameter_index = fragment.m_ParameterBlobIndices[3][0]

# The donor's variant-specific _Metallic parameter was still bound to byte
# 104, overwriting _FluidShadeFloor when Obi submitted its per-draw block.
# Give this slot exactly one name in both forms of binding metadata.
parts[parameter_index] = rename_parameter(parts[parameter_index], '_Metallic', '_ParticleReflection')
parts[parameter_index] = rename_parameter(parts[parameter_index], '_BaseMap', '_CameraOpaqueTexture')
forward.m_NameIndices = [('_ParticleReflection' if name == '_FluidShadeFloor' else name, index)
                         for name, index in forward.m_NameIndices]
names = dict(forward.m_NameIndices)
material = next(b for b in fragment.m_CommonParameters.m_ConstantBuffers
                if b.m_NameIndex == names['UnityPerMaterial'])
material.m_VectorParams = [p for p in material.m_VectorParams if p.m_Index != 104]
refraction_id = max(names.values()) + 1
forward.m_NameIndices.append(('_ParticleRefraction', refraction_id))
refraction = copy.deepcopy(next(p for p in material.m_VectorParams if p.m_Index == 100))
refraction.m_NameIndex = refraction_id
refraction.m_Index = 108
material.m_VectorParams.append(refraction)
material.m_VectorParams.sort(key=lambda p: p.m_Index)

props = form.m_PropInfo.m_Props
reflection = next(p for p in props if p.m_Name == '_FluidShadeFloor')
reflection.m_Name = reflection.m_Description = '_ParticleReflection'
reflection.m_DefValue_0_ = 0
refraction_prop = copy.deepcopy(reflection)
refraction_prop.m_Name = refraction_prop.m_Description = '_ParticleRefraction'
refraction_prop.m_DefValue_0_ = .01
props.append(refraction_prop)

binary_index = fragment.m_PlayerSubPrograms[3][0].m_BlobIndex
binary = parts[binary_index]
code = compile_pixel((shaders / 'SlimeHighlight.hlsl').read_bytes() + b'\n' +
                     (shaders / 'ParticleFluid.hlsl').read_bytes())
vertex = parts[forward.progVertex.m_PlayerSubPrograms[3][0].m_BlobIndex]
verify_linkage(dxbc(vertex), code)
parts[binary_index] = replace_program(binary, code)

# The inherited shadow program has the same linkage fault: its position
# input omitted the donor's leading UV register. Correct only this ordinary
# particle bundle, leaving the legacy fluid/hair bundles byte-for-byte intact.
shadow = next(p for p in form.m_SubShaders[0].m_Passes if p.m_State.m_Name == 'ShadowCaster')
shadow_code = compile_pixel(b'''
    float4 main(float2 uv : TEXCOORD0, float4 position : SV_Position) : SV_Target {
        return 0;
    }
''')
for variant in shadow.progVertex.m_PlayerSubPrograms[3]:
    verify_linkage(dxbc(parts[variant.m_BlobIndex]), shadow_code)
for variant in shadow.progFragment.m_PlayerSubPrograms[3]:
    parts[variant.m_BlobIndex] = replace_program(parts[variant.m_BlobIndex], shadow_code)
index = struct.pack('<I', len(parts))
payload = b''
for part in parts:
    index += struct.pack('<3I', 4 + 12 * len(parts) + len(payload), len(part), 0)
    payload += part
raw = index + payload
packed = compress_lz4(raw)
shader.offsets = [[0]]
shader.compressedLengths = [[len(packed)]]
shader.decompressedLengths = [[len(raw)]]
shader.compressedBlob = list(packed)
shader.save()
write_bundle(game, obj.data, 'particlefluid', form.m_Name,
             'CAB-fb29c51d7aa8444db2c5e1b5b69d8380')
