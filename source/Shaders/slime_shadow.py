"""Append URP's native shadow geometry pass with opaque coverage."""
import copy
import ctypes as ct
import struct
import UnityPy
from UnityPy.helpers.CompressionHelper import decompress_lz4, compress_lz4

def programs(shader):
    blob = bytes(shader.compressedBlob)
    segments = [decompress_lz4(blob[o:o+c], n) for o,c,n in zip(
        shader.offsets[0], shader.compressedLengths[0], shader.decompressedLengths[0])]
    result = []
    for i in range(struct.unpack_from('<I', segments[0])[0]):
        offset, size, segment = struct.unpack_from('<3I', segments[0], 4+12*i)
        result.append(segments[segment][offset:offset+size])
    return result

def compile_shadow():
    source = b'''
    float4 main(float4 position : SV_Position) : SV_Target {
        return 0;
    }
    '''
    code = ct.c_void_p(); error = ct.c_void_p()
    def read(obj):
        table = ct.cast(obj, ct.POINTER(ct.POINTER(ct.c_void_p))).contents
        data = ct.WINFUNCTYPE(ct.c_void_p,ct.c_void_p)(table[3])(obj)
        size = ct.WINFUNCTYPE(ct.c_size_t,ct.c_void_p)(table[4])(obj)
        value = ct.string_at(data,size)
        ct.WINFUNCTYPE(ct.c_ulong,ct.c_void_p)(table[2])(obj)
        return value
    result = ct.WinDLL('d3dcompiler_47').D3DCompile(source,len(source),None,None,None,
        b'main',b'ps_4_0',1<<15,0,ct.byref(code),ct.byref(error))
    if result: raise RuntimeError(read(error))
    return read(code)

def append_shadow(game, shader):
    env = UnityPy.load(str(game/'AmanatsuLocation_Data/globalgamemanagers.assets'))
    donor = next(o.read() for o in env.objects if o.type.name=='Shader' and
        o.read().m_ParsedForm.m_Name=='Universal Render Pipeline/Lit')
    old = programs(donor); parts = programs(shader)
    form = shader.m_ParsedForm
    shadow = copy.deepcopy(next(p for p in donor.m_ParsedForm.m_SubShaders[0].m_Passes
        if p.m_State.m_Name=='ShadowCaster'))
    keyword = '_CASTING_PUNCTUAL_LIGHT_SHADOW'
    if keyword not in form.m_KeywordNames:
        form.m_KeywordNames.append(keyword)
        form.m_KeywordFlags.append(donor.m_ParsedForm.m_KeywordFlags[58])
    keyword_index = form.m_KeywordNames.index(keyword)
    if not any(p.m_Name=='_BaseColor' for p in form.m_PropInfo.m_Props):
        form.m_PropInfo.m_Props.append(copy.deepcopy(next(p for p in donor.m_ParsedForm.m_PropInfo.m_Props if p.m_Name=='_BaseColor')))
    # Keep the native pass layout, light bias and light-space transform.
    # The replacement fragment keeps every covered sample, ignoring liquid alpha.
    for stage_name, variants in [('progVertex', [(5753, []), (5765, [keyword])]),
                                  ('progFragment', [(5786, [])])]:
        stage = getattr(shadow, stage_name); selected=[]; params=[]
        for chosen, keywords in variants:
            i = next(i for i,v in enumerate(stage.m_PlayerSubPrograms[3]) if v.m_BlobIndex==chosen)
            variant = copy.deepcopy(stage.m_PlayerSubPrograms[3][i])
            binary = old[chosen]; dx = binary.index(b'DXBC')
            size = struct.unpack_from('<I', binary, dx+24)[0]
            assert struct.unpack_from('<I',binary,dx-42)[0]==size+38
            dxbc = compile_shadow() if stage_name=='progFragment' else binary[dx:dx+size]
            header = binary[:24] + struct.pack('<I', len(keywords))
            for name in keywords:
                encoded = name.encode(); header += struct.pack('<I',len(encoded))+encoded
                header += bytes(-len(header)%4)
            body = binary[dx-38:dx]+dxbc
            changed = header+struct.pack('<I',len(body))+body
            changed += bytes(-len(changed)%4)+binary[(dx+size+3)&~3:]
            params.append(len(parts)); variant.m_BlobIndex=len(parts)+1
            variant.m_KeywordIndices=[keyword_index] if keywords else []
            parts.extend([old[stage.m_ParameterBlobIndices[3][i]], changed]); selected.append(variant)
        stage.m_PlayerSubPrograms=[[],[],[],selected]
        stage.m_ParameterBlobIndices=[[],[],[],params]
        stage.m_SerializedKeywordStateMask=[]
    shadow.m_SerializedKeywordStateMask=[]; shadow.m_SerializedDynamicBranchKeywordMask=[]
    shadow.m_HasInstancingVariant=False
    shadow.m_State.culling.name='<noninit>';shadow.m_State.culling.val=0
    form.m_SubShaders[0].m_Passes.append(shadow)
    index=struct.pack('<I',len(parts)); payload=b''
    for part in parts:
        index+=struct.pack('<3I',4+12*len(parts)+len(payload),len(part),0);payload+=part
    raw=index+payload; packed=compress_lz4(raw)
    shader.offsets=[[0]];shader.compressedLengths=[[len(packed)]]
    shader.decompressedLengths=[[len(raw)]];shader.compressedBlob=list(packed)
