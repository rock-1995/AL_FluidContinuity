"""Build a surface shader bundle on Windows with UnityPy and AL's Direct3D shader layout."""
from pathlib import Path
import argparse
import ctypes as ct
import struct
import copy
import UnityPy
from shader_bundle import write_bundle
from UnityPy.helpers.CompressionHelper import decompress_lz4, compress_lz4

parser=argparse.ArgumentParser(description=__doc__)
parser.add_argument('game',type=Path,help='AL installation directory')
parser.add_argument('--slime-highlight', action='store_true', help='build the translucent particle highlight instead of the hair film')
args=parser.parse_args()
game=args.game
highlight=args.slime_highlight
asset_name='slimehighlight' if highlight else 'hairfilm'
shaders=Path(__file__).resolve().parent
def u32(n): return struct.pack('<I',n)

def compile_ps(expr):
    src=(shaders/('SlimeHighlight.hlsl' if highlight else 'HairFilm.hlsl')).read_bytes()+b'''
    Texture2D film : register(t1);
    SamplerState sampler0 : register(s2);
    cbuffer Globals : register(b0) {
        float4 light : packoffset(c5); float4 lightColor : packoffset(c6);
        float3 camera : packoffset(c25);
    };
    cbuffer UnityPerMaterial : register(b5) {
        float4 tint : packoffset(c3);
        float highlightStrength : packoffset(c6.y);
        float shadeFloor : packoffset(c6.z);
    };
    float4 main(float2 uv : TEXCOORD0, float3 world : TEXCOORD1, float3 normal : TEXCOORD2) : SV_Target {
        return EXPR;
    }
    '''.replace(b'EXPR',expr)
    dll=ct.WinDLL('d3dcompiler_47')
    code=ct.c_void_p();err=ct.c_void_p()
    def bytesof(p):
        vt=ct.cast(p,ct.POINTER(ct.POINTER(ct.c_void_p))).contents
        data=ct.WINFUNCTYPE(ct.c_void_p,ct.c_void_p)(vt[3])(p)
        size=ct.WINFUNCTYPE(ct.c_size_t,ct.c_void_p)(vt[4])(p)
        return ct.string_at(data,size)
    res=dll.D3DCompile(src,len(src),None,None,None,b'main',b'ps_4_0',1<<15,0,ct.byref(code),ct.byref(err))
    if res: raise RuntimeError(bytesof(err))
    return bytesof(code)

env=UnityPy.load(str(game/'AmanatsuLocation_Data/globalgamemanagers.assets'))
stock=next(o for o in env.objects if o.type.name=='Shader' and o.read().m_ParsedForm.m_Name=='Universal Render Pipeline/Lit')
m=stock.read(); s=m.m_ParsedForm
s.m_Name="AL Fluid Continuity/Slime Highlight" if highlight else "AL Fluid Continuity/Hair Film"
s.m_FallbackName='';s.m_CustomEditorName='';s.m_CustomEditorForRenderPipelines=[]
s.m_SubShaders=s.m_SubShaders[:1]; sub=s.m_SubShaders[0];sub.m_Passes=sub.m_Passes[:1];p=sub.m_Passes[0]; st=p.m_State
sub.m_Tags.tags=[('RenderPipeline','UniversalPipeline'),('Queue','Transparent'),('RenderType','Transparent')]
st.m_Tags.tags=sub.m_Tags.tags.copy()
p.m_Tags.tags=[('LightMode','UniversalForward')]
st.m_Name='Film';p.m_HasInstancingVariant=False;s.m_KeywordNames=[];s.m_KeywordFlags=[]
p.m_SerializedKeywordStateMask=[];p.m_SerializedDynamicBranchKeywordMask=[]
props={v.m_Name:v for v in s.m_PropInfo.m_Props}
base,color,scalar=props['_BaseMap'],props['_BaseColor'],props['_Surface']
s.m_PropInfo.m_Props=[base,color]
for key,default in [('_DepthTest',4),('_DepthBias',-1),('_ColorMask',15)]:
    prop=copy.copy(scalar);prop.m_Name=prop.m_Description=key;prop.m_DefValue_0_=default;s.m_PropInfo.m_Props.append(prop)
def state(param,value,name='<noninit>'):param.name=name;param.val=float(value)
state(st.zWrite,1);state(st.zTest,4,'_DepthTest');state(st.culling,2);state(st.offsetFactor,-1);state(st.offsetUnits,-1,'_DepthBias')
blend=st.rtBlend0
for param,val in [(blend.srcBlend,5),(blend.destBlend,10),(blend.srcBlendAlpha,1),(blend.destBlendAlpha,10),(blend.blendOp,0),(blend.blendOpAlpha,0)]:state(param,val)
state(blend.colMask,15,'_ColorMask')
blob=bytes(m.compressedBlob)
segments=[decompress_lz4(blob[o:o+c],l) for o,c,l in zip(m.offsets[0],m.compressedLengths[0],m.decompressedLengths[0])]
def get(i):
    off,size,block=struct.unpack_from('<3I',segments[0],4+i*12)
    return segments[block][off:off+size]
prep=copy.deepcopy(p); ps=prep.m_State;ps.m_Name='Prepare';prep.m_Tags.tags=[('LightMode','PrepareHairFilm')]
for prop,value in [(ps.zWrite,0),(ps.zTest,8),(ps.culling,0),(ps.offsetFactor,0),(ps.offsetUnits,0),(ps.rtBlend0.colMask,15),(ps.rtBlend0.srcBlend,1),(ps.rtBlend0.destBlend,0),(ps.rtBlend0.srcBlendAlpha,1),(ps.rtBlend0.destBlendAlpha,0)]:state(prop,value)
if highlight:
    # Bind the strength to the donor's scalar at byte 100 in UnityPerMaterial.
    # Both the shader property and Unity's constant-buffer metadata need its name.
    smoothness_index=dict(p.m_NameIndices)['_Smoothness']
    material_buffer=next(b for b in p.progFragment.m_CommonParameters.m_ConstantBuffers if b.m_NameIndex==dict(p.m_NameIndices)['UnityPerMaterial'])
    strength_param=next(v for v in material_buffer.m_VectorParams if v.m_NameIndex==smoothness_index and v.m_Index==100)
    p.m_NameIndices=[('_HighlightStrength' if name=='_Smoothness' else name, index) for name,index in p.m_NameIndices]
    shade_index=max(index for _,index in p.m_NameIndices)+1
    p.m_NameIndices.append(('_FluidShadeFloor',shade_index))
    assert all(v.m_Index!=104 for v in material_buffer.m_VectorParams)
    shade_param=copy.copy(strength_param)
    shade_param.m_NameIndex=shade_index
    shade_param.m_Index=104
    material_buffer.m_VectorParams.append(shade_param)
    material_buffer.m_VectorParams.sort(key=lambda param: param.m_Index)
    strength=copy.copy(scalar)
    strength.m_Name=strength.m_Description='_HighlightStrength'
    strength.m_DefValue_0_=1
    shade=copy.copy(scalar)
    shade.m_Name=shade.m_Description='_FluidShadeFloor'
    shade.m_DefValue_0_=.25
    s.m_PropInfo.m_Props=[color,strength,shade]
    st.m_Name='Highlight'
    for prop,value in [(st.zWrite,0),(st.zTest,4),(st.offsetFactor,0),(st.offsetUnits,0),(blend.colMask,15)]:
        state(prop,value)
    stages=[(p.progVertex,20,None),(p.progFragment,4771,b'SlimeHighlight(world,normal,camera,light,lightColor.rgb,tint,highlightStrength,shadeFloor)')]
else:
    sub.m_Passes.append(prep)
    stages=[(p.progVertex,20,None),(p.progFragment,4771,b'FilmColor(film,sampler0,uv,world,normal,camera,light.xyz,lightColor.rgb,tint)'),(prep.progVertex,20,None),(prep.progFragment,4771,b'PrepareFilm(film.Sample(sampler0,uv),tint.a)')]
parts=[]
for stage,chosen,expr in stages:
    variants=stage.m_PlayerSubPrograms[3];i=next(i for i,v in enumerate(variants) if v.m_BlobIndex==chosen)
    v=variants[i];params=get(stage.m_ParameterBlobIndices[3][i]);binary=get(chosen)
    # Both serialized programs have one keyword-free variant. Strip the donor
    # keyword list from the vertex program as well as the fragment program.
    dx=binary.index(b'DXBC')
    oldlen=struct.unpack_from('<I',binary,dx+24)[0]; oldsize=struct.unpack_from('<I',binary,dx-42)[0]
    assert oldsize==oldlen+38
    dxbc=compile_ps(expr) if expr else binary[dx:dx+oldlen]
    body=binary[dx-38:dx]+dxbc
    binary=binary[:24]+u32(0)+u32(len(body))+body
    binary+=bytes((-len(binary))%4)+get(chosen)[(dx+oldlen+3)&~3:]
    v.m_KeywordIndices=[];v.m_BlobIndex=len(parts)+1
    stage.m_SerializedKeywordStateMask=[]
    stage.m_PlayerSubPrograms=[[],[],[],[v]];stage.m_ParameterBlobIndices=[[],[],[],[len(parts)]]
    parts.extend([params,binary])
index=u32(len(parts)); payload=b''
for part in parts:
    index+=struct.pack('<3I',4+12*len(parts)+len(payload),len(part),0)
    payload+=part
data=index+payload;z=compress_lz4(data)
m.offsets=[[0]];m.compressedLengths=[[len(z)]];m.decompressedLengths=[[len(data)]];m.compressedBlob=list(z)
m.m_Dependencies=[];m.m_NonModifiableTextures=[]
if highlight:
    from slime_shadow import append_shadow
    append_shadow(game, m)
m.save()

cab='CAB-b37d5a92a59e447a809e56f5de553ea5' if highlight else 'CAB-5d37f183aa694138ab32573f11942dbe'
write_bundle(game, stock.data, asset_name, s.m_Name, cab)
