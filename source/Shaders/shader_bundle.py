import copy
from pathlib import Path
import UnityPy


def write_bundle(game, shader_data, asset_name, shader_name, cab):
    shaders = Path(__file__).resolve().parent
    # A UnityFS file with just a shader, its container entry and their type trees.
    bundle = UnityPy.load(str(game / "lib/chara/bo_hair_b_000_00.unity3d")).file
    contents = next(iter(bundle.files.values()))
    asset = next(o for o in contents.objects.values() if o.type.name == "AssetBundle")
    shader = next(o for o in contents.objects.values() if o.type.name == "Shader")
    assets = asset.read()
    assets.m_Name = assets.m_AssetBundleName = "al_fluidcontinuity_" + asset_name
    pointer = copy.copy(assets.m_PreloadTable[0])
    pointer.m_FileID = 0
    pointer.m_PathID = 2
    info = copy.copy(assets.m_Container[0][1])
    info.preloadIndex = 0
    info.preloadSize = 1
    info.asset = pointer
    assets.m_Container = [("assets/" + asset_name + ".shader", info)]
    assets.m_PreloadTable = [pointer]
    assets.m_Dependencies = []
    assets.save()
    shader.set_raw_data(shader_data)
    shader.path_id = 2
    contents.objects = {1: asset, 2: shader}
    contents.types = [asset.serialized_type, shader.serialized_type]
    asset.type_id = 0
    shader.type_id = 1
    contents.externals = []
    contents.script_types = []
    contents.ref_types = []
    bundle.files = {cab: contents}
    out = shaders / (asset_name + ".bundle")
    out.write_bytes(bundle.save(packer="lz4"))
    check = UnityPy.load(str(out))
    decoded = next(o.read() for o in check.objects if o.type.name == "Shader")
    assert decoded.m_ParsedForm.m_Name == shader_name
    print(out.name, out.stat().st_size)
