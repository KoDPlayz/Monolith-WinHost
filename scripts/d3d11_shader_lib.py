import ctypes
import os
import re
import shutil
import struct
import subprocess
import lz4.block

# Exact Unity 2021.3.29f1 native constant buffer layouts (from UnityShaderVariables.cginc,
# verified byte-exact against sharedassets0.assets Skybox/Procedural:
#   UnityPerFrame=368 (unity_MatrixVP@272), UnityPerDraw=176 (unity_ObjectToWorld@0),
#   UnityLighting=768 (_WorldSpaceLightPos0@0)).
NATIVE_UNITY_CBS = {
    "UnityPerCamera": {
        "size": 144,
        "members": {
            "_Time": 0,
            "_SinTime": 16,
            "_CosTime": 32,
            "unity_DeltaTime": 48,
            "_WorldSpaceCameraPos": 64,
            "_ProjectionParams": 80,
            "_ScreenParams": 96,
            "_ZBufferParams": 112,
            "unity_OrthoParams": 128,
        },
    },
    "UnityPerCameraRare": {
        "size": 352,
        "members": {
            "unity_CameraWorldClipPlanes": 0,
            "unity_CameraProjection": 96,
            "unity_CameraInvProjection": 160,
            "unity_WorldToCamera": 224,
            "unity_CameraToWorld": 288,
        },
    },
    "UnityLighting": {
        "size": 768,
        "members": {
            "_WorldSpaceLightPos0": 0,
            "_LightPositionRange": 16,
            "_LightProjectionParams": 32,
            "unity_4LightPosX0": 48,
            "unity_4LightPosY0": 64,
            "unity_4LightPosZ0": 80,
            "unity_4LightAtten0": 96,
            "unity_LightColor": 112,
            "unity_LightPosition": 240,
            "unity_LightAtten": 368,
            "unity_SpotDirection": 496,
            "unity_SHAr": 624,
            "unity_SHAg": 640,
            "unity_SHAb": 656,
            "unity_SHBr": 672,
            "unity_SHBg": 688,
            "unity_SHBb": 704,
            "unity_SHC": 720,
            "unity_OcclusionMaskSelector": 736,
            "unity_ProbesOcclusion": 752,
        },
    },
    "UnityShadows": {
        "size": 416,
        "members": {
            "unity_ShadowSplitSpheres": 0,
            "unity_ShadowSplitSqRadii": 64,
            "unity_LightShadowBias": 80,
            "_LightSplitsNear": 96,
            "_LightSplitsFar": 112,
            "unity_WorldToShadow": 128,
            "_LightShadowData": 384,
            "unity_ShadowFadeCenterAndType": 400,
        },
    },
    "UnityPerDraw": {
        "size": 176,
        "members": {
            "unity_ObjectToWorld": 0,
            "unity_WorldToObject": 64,
            "unity_LODFade": 128,
            "unity_WorldTransformParams": 144,
            "unity_RenderingLayer": 160,
        },
    },
    "UnityPerFrame": {
        "size": 368,
        "members": {
            "glstate_lightmodel_ambient": 0,
            "unity_AmbientSky": 16,
            "unity_AmbientEquator": 32,
            "unity_AmbientGround": 48,
            "unity_IndirectSpecColor": 64,
            "glstate_matrix_projection": 80,
            "unity_MatrixV": 144,
            "unity_MatrixInvV": 208,
            "unity_MatrixVP": 272,
            "unity_ShadowColor": 352,
        },
    },
    "UnityFog": {
        "size": 32,
        "members": {
            "unity_FogColor": 0,
            "unity_FogParams": 16,
        },
    },
}
NATIVE_MEMBER_TO_CB = {}
# Step 45 confirmed: even with live `cbuffer Globals : register(b0)` in fxc DXBC RDEF,
# global UnityPerDraw/UnityPerFrame still crash at UnityPlayer+0x6885B3 (0xC0000005).
# Keep the 5 safe native CBs globally.
for _cbn in ("UnityPerCamera", "UnityLighting", "UnityShadows", "UnityPerCameraRare", "UnityFog"):
    for _mn, _moff in NATIVE_UNITY_CBS[_cbn]["members"].items():
        NATIVE_MEMBER_TO_CB[_mn] = (_cbn, _moff)

_REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
BIN_DIR = os.path.join(_REPO_ROOT, "tools", "d3d11_shaders")


def _resolve_tool(name: str) -> str:
    local = os.path.join(BIN_DIR, name)
    if os.path.isfile(local):
        return local
    found = shutil.which(name)
    if found:
        return found
    return local


GLSLANG = _resolve_tool("glslangValidator.exe")
SPIRV_CROSS = _resolve_tool("spirv-cross.exe")

# Load Windows built-in d3dcompiler_47.dll (ships with Windows 10/11 in System32; zero SDK dependency)
_d3dcompiler = None


def _get_d3dcompiler():
    global _d3dcompiler
    if _d3dcompiler is None:
        _d3dcompiler = ctypes.WinDLL("d3dcompiler_47.dll")
        _d3dcompiler.D3DCompile.argtypes = [
            ctypes.c_char_p,   # pSrcData
            ctypes.c_size_t,   # SrcDataSize
            ctypes.c_char_p,   # pSourceName
            ctypes.c_void_p,   # pDefines
            ctypes.c_void_p,   # pInclude
            ctypes.c_char_p,   # pEntrypoint
            ctypes.c_char_p,   # pTarget
            ctypes.c_uint,     # Flags1
            ctypes.c_uint,     # Flags2
            ctypes.POINTER(ctypes.c_void_p),  # ppCode
            ctypes.POINTER(ctypes.c_void_p),  # ppErrorMsgs
        ]
        _d3dcompiler.D3DCompile.restype = ctypes.c_long
    return _d3dcompiler


def _blob_bytes_and_release(blob_ptr: ctypes.c_void_p) -> bytes:
    if not blob_ptr.value:
        return b""
    vtbl = ctypes.cast(blob_ptr.value, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))).contents
    get_ptr = ctypes.WINFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p)(vtbl[3])
    get_sz = ctypes.WINFUNCTYPE(ctypes.c_size_t, ctypes.c_void_p)(vtbl[4])
    release = ctypes.WINFUNCTYPE(ctypes.c_ulong, ctypes.c_void_p)(vtbl[2])
    ptr = get_ptr(blob_ptr.value)
    sz = get_sz(blob_ptr.value)
    out = ctypes.string_at(ptr, sz)
    release(blob_ptr.value)
    return out


def compile_hlsl_to_dxbc(hlsl_src: str, profile: str, stage: str, source_name: str = "shader.hlsl") -> bytes:
    """Compile HLSL5 source to DXBC bytecode using Windows built-in d3dcompiler_47.dll."""
    d3dc = _get_d3dcompiler()
    src_bytes = hlsl_src.encode("utf-8")
    code_blob = ctypes.c_void_p()
    err_blob = ctypes.c_void_p()
    # D3DCOMPILE_OPTIMIZATION_LEVEL1 = 0 (matches fxc.exe default /O1)
    hr = d3dc.D3DCompile(
        src_bytes,
        len(src_bytes),
        source_name.encode("utf-8"),
        None,
        None,
        b"main",
        profile.encode("ascii"),
        0,
        0,
        ctypes.byref(code_blob),
        ctypes.byref(err_blob),
    )
    err_txt = _blob_bytes_and_release(err_blob).decode("utf-8", errors="replace").strip() if err_blob.value else ""
    if hr != 0 or not code_blob.value:
        _blob_bytes_and_release(code_blob)
        raise RuntimeError(f"D3DCompile failed ({stage}, hr=0x{hr & 0xFFFFFFFF:X}): {err_txt}")
    return _blob_bytes_and_release(code_blob)

BLOB_VERSION = 202012090  # 0x0C0A75BA (Unity 2021.3.29f1)
GPU_PROG_D3D11_VS = 15
GPU_PROG_D3D11_FS = 17

# ---------------------------------------------------------------------------
# Binary packing helpers (Unity 2021.3.29f1 SerializedShader format)
# ---------------------------------------------------------------------------

def align4(n: int) -> int:
    return (n + 3) & ~3

def pack_str(s: str) -> bytes:
    raw = s.encode("utf-8")
    pad = (4 - (len(raw) & 3)) & 3
    return struct.pack("<I", len(raw)) + raw + (b"\x00" * pad)

def encode_param_blob(cbuffers, bindings=None, textures=(), buffers=(), uavs=(), samplers=()):
    """Encode a Unity 2021.3.29f1 parameter blob (byte-exact verified against
    unity_builtin_extra UI/Default, Sprites/Default, Legacy Shaders/Diffuse,
    and input/shader.ab Character/Character & Game/WaterAdvance).

    Single unified binding list after the CB definitions:
      uint32 numBindings = len(textures) + len(cb_bindings)
      Texture binding (type=0): pack_str(name), uint32[4](0, t_index, s_index, dim)
        dim encoding = (TextureDimension << 1) | multiSampled: 2D=4, 3D=6, Cube=8, 2DArray=10
      CB binding (type=1):      pack_str(name), uint32[3](1, b_index, array_size)
    """
    out = bytearray()
    out += struct.pack(
        "<6I",
        BLOB_VERSION,
        1 + len(cbuffers),
        0,  # reserved
        0,  # reserved
        0,  # reserved
        0,  # reserved
    )
    for cb in cbuffers:
        out += pack_str(cb["name"])
        out += struct.pack("<II", cb["size"], len(cb["params"]))
        for p in cb["params"]:
            out += pack_str(p["name"])
            out += struct.pack(
                "<6I",
                p.get("type", 0),
                p.get("rows", 1),
                p.get("cols", 4),
                p.get("is_matrix", 0),
                p.get("array_size", 0),
                p.get("offset", 0),
            )
        struct_params = cb.get("struct_params", ())
        out += struct.pack("<I", len(struct_params))
        for sp in struct_params:
            out += pack_str(sp["name"])
            out += struct.pack(
                "<IIII",
                sp.get("index", 0),
                sp.get("array_size", 0),
                sp.get("struct_size", 0),
                len(sp["members"]),
            )
            for mp in sp["members"]:
                out += pack_str(mp["name"])
                out += struct.pack(
                    "<6I",
                    mp.get("type", 0),
                    mp.get("rows", 1),
                    mp.get("cols", 4),
                    mp.get("is_matrix", 0),
                    mp.get("array_size", 0),
                    mp.get("offset", 0),
                )

    if bindings is None:
        bindings = [
            {"name": cb["name"], "is_cb": 1, "index": cb.get("binding", idx), "array_size": 0}
            for idx, cb in enumerate(cbuffers)
        ]

    # Unified bindings list: textures (m_Type=0, 16B) + constant buffers (m_Type=1, 12B)
    out += struct.pack("<I", len(textures) + len(bindings))
    for tex in textures:
        out += pack_str(tex["name"])
        out += struct.pack(
            "<IIII",
            0,  # m_Type = 0 (Texture)
            tex.get("index", 0),
            tex.get("sampler", tex.get("index", 0)),
            tex.get("dim", 4),
        )
    for b in bindings:
        out += pack_str(b["name"])
        out += struct.pack(
            "<III",
            b.get("is_cb", 1),  # m_Type = 1 (ConstantBuffer)
            b.get("index", 0),
            b.get("array_size", 0),
        )
    return bytes(out)

def build_vs_footer_from_dxbc(dxbc_bytes: bytes) -> bytes:
    """Build exact Unity 2021.3.29f1 VS vertex-channel binding footer from DXBC ISGN.
    Verified byte-exact against Skybox/Procedural, UI/Default, Sprites/Default,
    GUI/Text Shader, Hidden/BlitCopy, Hidden/Internal-Colored, Hidden/Internal-ScreenSpaceShadows,
    and Legacy Shaders/Diffuse.
    """
    chan_map = {
        ("POSITION", 0):     (0, 0),
        ("NORMAL", 0):       (1, 1),
        ("TANGENT", 0):      (2, 2),
        ("COLOR", 0):        (3, 3),
        ("TEXCOORD", 0):     (4, 5),
        ("TEXCOORD", 1):     (5, 6),
        ("TEXCOORD", 2):     (6, 7),
        ("TEXCOORD", 3):     (7, 8),
        ("TEXCOORD", 4):     (8, 9),
        ("TEXCOORD", 5):     (9, 10),
        ("TEXCOORD", 6):     (10, 11),
        ("TEXCOORD", 7):     (11, 12),
        ("BLENDWEIGHT", 0):  (12, 13),
        ("BLENDINDICES", 0): (13, 14),
    }
    mask = 0
    bindings = []
    if len(dxbc_bytes) >= 32 and dxbc_bytes[:4] == b"DXBC":
        nc = struct.unpack_from("<I", dxbc_bytes, 28)[0]
        for ci in range(nc):
            co = struct.unpack_from("<I", dxbc_bytes, 32 + 4 * ci)[0]
            if dxbc_bytes[co:co + 4] == b"ISGN":
                body = dxbc_bytes[co + 8:co + 8 + struct.unpack_from("<I", dxbc_bytes, co + 4)[0]]
                cnt, _ = struct.unpack_from("<II", body, 0)
                seen = set()
                for i in range(cnt):
                    no, sidx, _sv, _ct, _reg, _m, _rw = struct.unpack_from("<IIIIIBB", body, 8 + 24 * i)
                    snm = body[no:body.find(b"\x00", no)].decode("utf-8", "replace").upper()
                    pair = chan_map.get((snm, sidx))
                    if pair is not None and pair[0] not in seen:
                        seen.add(pair[0])
                        mask |= (1 << pair[0])
                        bindings.append(pair)
                break
    if not bindings:
        mask = 1
        bindings = [(0, 0)]
    bindings.sort(key=lambda pair: pair[0])
    out = bytearray(b"\x00\x00" + struct.pack("<II", mask, len(bindings)))
    for src_ch, dst_slot in bindings:
        out += struct.pack("<II", src_ch, dst_slot)
    return bytes(out)

def encode_dxbc_subprogram_blob(stage: str, dxbc_bytes: bytes, keywords=(), stats=(0, 0, 0, 0)):
    """Encode a Unity 2021.3.29f1 platform=4 DXBC subprogram blob (type=15 VS / type=17 FS).
    Exact verified layout from sharedassets0.assets & unity_builtin_extra:
      uint32 version = 202012090
      uint32 gpuProgramType (15=VS, 17=FS)
      4 x uint32 stats (ALU, TEX, Flow, TempReg)
      uint32 numKeywords + [pack_str(k) for k in keywords]
      uint32 codeLen (= 38 + len(dxbc_bytes))
      bytes[38] prefix: VS = 02 00 04 00 + 34 zero bytes, FS = 02 01 01 01 + 34 zero bytes
      bytes dxbc_bytes
      footer: VS = vertex-channel binding table from DXBC ISGN, FS = 10B (2B pad + u64(0))
      4-byte aligned total length
    """
    is_vs = (stage == "vert")
    prog_type = GPU_PROG_D3D11_VS if is_vs else GPU_PROG_D3D11_FS
    prefix = (b"\x02\x00\x04\x00" if is_vs else b"\x02\x01\x01\x01") + (b"\x00" * 34)
    footer = (
        build_vs_footer_from_dxbc(dxbc_bytes)
        if is_vs
        else b"\x00\x00" + struct.pack("<Q", 0)
    )

    out = bytearray()
    out += struct.pack("<6I", BLOB_VERSION, prog_type, stats[0], stats[1], stats[2], stats[3])
    out += struct.pack("<I", len(keywords))
    for kw in keywords:
        out += pack_str(kw)
    out += struct.pack("<I", len(prefix) + len(dxbc_bytes))
    out += prefix
    out += dxbc_bytes
    out += footer
    pad = (4 - (len(out) & 3)) & 3
    if pad:
        out += b"\x00" * pad
    return bytes(out)

def build_platform_segment(entries):
    """Build a single-segment Unity 2021.3 compressedBlob for a platform.
    Returns (compressed_bytes, decompressed_length).
    """
    count = len(entries)
    dir_size = 4 + 12 * count
    cur_off = dir_size
    dir_bytes = bytearray(struct.pack("<I", count))
    body = bytearray()
    for eb in entries:
        dir_bytes += struct.pack("<III", cur_off, len(eb), 0)
        body += eb
        cur_off += len(eb)
    raw = bytes(dir_bytes + body)
    comp = lz4.block.compress(raw, store_size=False)
    return comp, len(raw)

# ---------------------------------------------------------------------------
# GLSL -> SPIR-V -> HLSL -> DXBC helpers
# ---------------------------------------------------------------------------

def normalize_unity_param_name(glsl_name: str):
    """Convert HLSLcc GLSL uniform name to Unity parameter name & matrix flag.
    - 'hlslcc_mtx4x4unity_ObjectToWorld' -> ('unity_ObjectToWorld', True)
    - '_40_hlslcc_mtx4x4unity_ObjectToWorld' -> ('unity_ObjectToWorld', True)
    - '_123_Foo' -> ('Foo', False)
    """
    is_mtx = False
    name = glsl_name
    m = re.match(r"^_\d+_(.+)$", name)
    if m:
        name = m.group(1)
    if name.startswith("hlslcc_mtx4x4"):
        name = name[len("hlslcc_mtx4x4"):]
        is_mtx = True
    return name, is_mtx

def split_vs_fs(combined: str):
    m = re.search(r"^\s*#ifdef\s+FRAGMENT\b", combined, re.MULTILINE)
    if not m:
        raise RuntimeError("Could not find #ifdef FRAGMENT")
    vraw = combined[:m.start()]
    fraw = combined[m.start():]
    vraw = re.sub(r"^\s*#ifdef\s+VERTEX\s*\r?\n", "", vraw, count=1)
    vraw = re.sub(r"\r?\n\s*#endif\s*$", "\n", vraw.rstrip()) + "\n"
    fraw = re.sub(r"^\s*#ifdef\s+FRAGMENT\s*\r?\n", "", fraw, count=1)
    fraw = re.sub(r"\r?\n\s*#endif\s*$", "\n", fraw.rstrip()) + "\n"
    return vraw, fraw

def preprocess_glsl_for_d3d11(src: str, stage: str, varying_locs: dict):
    """Wrap loose uniforms into std140 Globals, assign explicit locations/bindings,
    and return (processed_glsl, globals_params_meta, samplers_meta).
    """
    lines = src.splitlines()
    loose_uniforms = []
    globals_params = []
    native_cb_uniforms = {}  # cb_name -> list of GLSL lines
    native_cb_params = {}    # cb_name -> list of param meta dicts
    samplers = []
    used_ubo_bindings = set()
    for ln in lines:
        for bm in re.finditer(r"(?:UNITY_BINDING\s*\(\s*(\d+)\s*\)|layout\s*\([^)]*binding\s*=\s*(\d+)[^)]*\)\s*uniform\b)", ln):
            idx_str = bm.group(1) or bm.group(2)
            if idx_str is not None:
                used_ubo_bindings.add(int(idx_str))

    globals_binding = 0
    while globals_binding in used_ubo_bindings:
        globals_binding += 1

    next_sampler_binding = 1
    used_sampler_bindings = set()
    next_in_loc = 0
    next_out_loc = 0
    used_in_locs = set()
    used_out_locs = set()
    cur_cb_offset = 0

    sampler_re = re.compile(
        r"^\s*(?:UNITY_LOCATION\(\s*(\d+)\s*\)\s+)?(?:UNITY_UNIFORM\s+)?uniform\s+(?:(?:lowp|mediump|highp)\s+)?((?:i|u)?sampler\w+)\s+(\w+)\s*;"
    )
    loose_uni_re = re.compile(r"^\s*(?:UNITY_UNIFORM\s+)?uniform\s+(?!.*\{)(.+;)\s*$")
    uni_parse_re = re.compile(
        r"^(?:(?:lowp|mediump|highp)\s+)?(\w+)\s+(\w+)(?:\s*\[\s*(\d+)\s*\])?\s*;$"
    )
    io_re = re.compile(
        r"^(\s*(?:(?:flat|smooth|noperspective|centroid)\s+)?)(in|out)\s+((?:(?:lowp|mediump|highp)\s+)?\w+)\s+(\w+)(\s*\[[^\]]*\])?\s*;"
    )
    layout_io_re = re.compile(
        r"^\s*layout\s*\([^)]*location\s*=\s*(\d+)[^)]*\)\s*(?:(?:flat|smooth|noperspective|centroid)\s+)?(in|out)\s+"
    )

    for ln in lines:
        ml = layout_io_re.match(ln)
        if ml:
            loc = int(ml.group(1))
            if ml.group(2) == "in":
                used_in_locs.add(loc)
            else:
                used_out_locs.add(loc)

    def alloc_loc(used, cursor):
        while cursor in used:
            cursor += 1
        used.add(cursor)
        return cursor, cursor + 1

    header_lines = ["#version 310 es"]
    if stage == "frag":
        header_lines.append("precision highp float;")
        header_lines.append("precision highp int;")

    body_lines = []
    inside_ubo = False
    ubo_depth = 0

    for ln in lines:
        stripped = ln.strip()
        if stripped.startswith("#version") or stripped.startswith("#extension GL_EXT_shader_texture_lod"):
            continue
        if stripped.startswith("UNITY_BINDING(") or ("uniform" in stripped and "{" in stripped):
            inside_ubo = True
            ubo_depth += ln.count("{") - ln.count("}")
            body_lines.append(ln)
            if ubo_depth <= 0:
                inside_ubo = False
                ubo_depth = 0
            continue
        if inside_ubo:
            ubo_depth += ln.count("{") - ln.count("}")
            body_lines.append(ln)
            if ubo_depth <= 0:
                inside_ubo = False
                ubo_depth = 0
            continue

        ms = sampler_re.match(ln)
        if ms:
            orig_loc, stype, sname = ms.group(1), ms.group(2), ms.group(3)
            # In D3D11, t/s register banks are separate from b (cbuffer) registers!
            # Keep sampler bindings tightly packed in 0..15 so fxc never exceeds s15.
            if orig_loc is not None and int(orig_loc) < 16 and int(orig_loc) not in used_sampler_bindings:
                b = int(orig_loc)
            else:
                b = 0
                while b in used_sampler_bindings:
                    b += 1
            used_sampler_bindings.add(b)
            samplers.append({"binding": b, "type": stype, "name": sname})
            body_lines.append(f"layout(binding = {b}) uniform highp {stype} {sname};")
            continue

        mu = loose_uni_re.match(ln)
        if mu:
            decl = mu.group(1).strip()
            mp = uni_parse_re.match(decl)
            if mp:
                gtype, gname, garr = mp.group(1), mp.group(2), int(mp.group(3) or 0)
                unity_name, is_mtx = normalize_unity_param_name(gname)
                if is_mtx:
                    rows, cols, ptype, sz, arr_sz = 4, 4, 0, 64, 0
                    cur_cb_offset = (cur_cb_offset + 15) & ~15
                elif gtype in ("vec4", "ivec4", "uvec4"):
                    count = max(1, garr)
                    rows, cols, ptype, sz, arr_sz = 1, 4, (5 if gtype != "vec4" else 0), 16 * count, garr
                    cur_cb_offset = (cur_cb_offset + 15) & ~15
                elif gtype in ("vec3", "ivec3"):
                    count = max(1, garr)
                    rows, cols, ptype, sz, arr_sz = 1, 3, (5 if gtype != "vec3" else 0), 16 * count, garr
                    cur_cb_offset = (cur_cb_offset + 15) & ~15
                elif gtype in ("vec2", "ivec2"):
                    count = max(1, garr)
                    rows, cols, ptype, sz, arr_sz = 1, 2, (5 if gtype != "vec2" else 0), (16 if garr else 8) * count, garr
                    cur_cb_offset = (cur_cb_offset + 7) & ~7
                else:
                    count = max(1, garr)
                    rows, cols, ptype, sz, arr_sz = 1, 1, (5 if gtype in ("int", "uint", "bool") else 0), (16 if garr else 4) * count, garr
                pinfo = {
                    "name": unity_name,
                    "type": ptype,
                    "rows": rows,
                    "cols": cols,
                    "is_matrix": 1 if is_mtx else 0,
                    "array_size": arr_sz,
                    "offset": cur_cb_offset,
                }
                if unity_name in NATIVE_MEMBER_TO_CB:
                    ncb, noff = NATIVE_MEMBER_TO_CB[unity_name]
                    pinfo["offset"] = noff
                    native_cb_uniforms.setdefault(ncb, []).append(f"    {decl}")
                    native_cb_params.setdefault(ncb, []).append(pinfo)
                else:
                    globals_params.append(pinfo)
                    cur_cb_offset += sz
                    loose_uniforms.append(f"    {decl}")
            else:
                loose_uniforms.append(f"    {decl}")
            continue

        if "layout(" not in ln:
            mio = io_re.match(ln)
            if mio:
                prefix, qual, typ, vname, arr = mio.group(1), mio.group(2), mio.group(3), mio.group(4), mio.group(5) or ""
                if stage == "vert" and qual == "out":
                    if vname in varying_locs:
                        loc = varying_locs[vname]
                    else:
                        loc, next_out_loc = alloc_loc(used_out_locs, next_out_loc)
                        varying_locs[vname] = loc
                    used_out_locs.add(loc)
                    body_lines.append(f"layout(location = {loc}) {prefix}{qual} {typ} {vname}{arr};")
                    continue
                elif stage == "frag" and qual == "in":
                    if vname in varying_locs:
                        loc = varying_locs[vname]
                    else:
                        loc, next_in_loc = alloc_loc(used_in_locs, next_in_loc)
                        varying_locs[vname] = loc
                    used_in_locs.add(loc)
                    body_lines.append(f"layout(location = {loc}) {prefix}{qual} {typ} {vname}{arr};")
                    continue
                elif stage == "vert" and qual == "in":
                    loc, next_in_loc = alloc_loc(used_in_locs, next_in_loc)
                    body_lines.append(f"layout(location = {loc}) {prefix}{qual} {typ} {vname}{arr};")
                    continue
                elif stage == "frag" and qual == "out":
                    loc, next_out_loc = alloc_loc(used_out_locs, next_out_loc)
                    body_lines.append(f"layout(location = {loc}) {prefix}{qual} {typ} {vname}{arr};")
                    continue

        body_lines.append(ln)

    ubo_blocks = []
    if loose_uniforms:
        used_ubo_bindings.add(globals_binding)
        ubo_blocks += [f"layout(std140, binding = {globals_binding}) uniform Globals {{"] + loose_uniforms + ["};"]
    native_cb_bindings = {}
    for ncb in sorted(native_cb_uniforms):
        nbind = 0
        while nbind in used_ubo_bindings:
            nbind += 1
        used_ubo_bindings.add(nbind)
        native_cb_bindings[ncb] = nbind
        ubo_blocks += [f"layout(std140, binding = {nbind}) uniform {ncb} {{"] + native_cb_uniforms[ncb] + ["};"]
    if ubo_blocks:
        insert_idx = 0
        for idx, bl in enumerate(body_lines):
            st = bl.strip()
            if st.startswith("void main") or st.startswith("layout(") or st.startswith("in ") or st.startswith("out "):
                insert_idx = idx
                break
        body_lines = body_lines[:insert_idx] + ubo_blocks + body_lines[insert_idx:]

    # Inject live reference into generated HLSL right before fxc (see compile_glsl_to_dxbc).

    full_glsl = "\n".join(header_lines + body_lines) + "\n"
    full_glsl = re.sub(r"\bgl_InstanceID\b", "gl_InstanceIndex", full_glsl)
    full_glsl = re.sub(r"\bgl_VertexID\b", "gl_VertexIndex", full_glsl)
    if stage == "vert" and re.search(r"hlslcc_mtx4x4unity_MatrixVP\[\d+\]\.xyww\b", full_glsl):
        # GLES3 far-plane trick (.xyww -> z/w = 1.0) overwrites the entire scene
        # under D3D11 Reverse-Z (near=1.0, far=0.0, DepthFunc=GreaterEqual).
        # Map final clip-space Z to 0.0 while preserving x, y, w verbatim.
        full_glsl = re.sub(
            r"(\bgl_Position\s*=\s*)(\w+)(\s*;)",
            r"\1vec4(\2.xy, 0.0, \2.w)\3",
            full_glsl,
        )
    if stage == "vert":
        # D3D11 Reverse-Z fog fix: shaders using _FogParams copy clip-space gl_Position.z
        # (which is ~near=0.298 on D3D11 Reverse-Z instead of view-space meters!) into a
        # fog varying (vs_TEXCOORD*.x). Replace ONLY that varying copy with .w (true
        # view-space depth in meters) while leaving gl_Position.z untouched.
        if re.search(r"(\bgl_Position\s*=\s*(\w+)\s*;[\s\S]{0,1200}\bvs_TEXCOORD\d+\.x\s*=\s*\2\.)z(\s*;)", full_glsl):
            full_glsl = re.sub(
                r"(\bgl_Position\s*=\s*(\w+)\s*;[\s\S]{0,1200}\bvs_TEXCOORD\d+\.x\s*=\s*\2\.)z(\s*;)",
                r"\1w\3",
                full_glsl,
            )
        if re.search(r"(\bgl_Position\.xyw\s*=\s*(\w+)\.xyw\s*;[\s\S]{0,200}\bgl_Position\.z\s*=\s*\2\.x\s*;[\s\S]{0,80}\bvs_TEXCOORD\d+\.x\s*=\s*\2\.)x(\s*;)", full_glsl):
            full_glsl = re.sub(
                r"(\bgl_Position\.xyw\s*=\s*(\w+)\.xyw\s*;[\s\S]{0,200}\bgl_Position\.z\s*=\s*\2\.x\s*;[\s\S]{0,80}\bvs_TEXCOORD\d+\.x\s*=\s*\2\.)x(\s*;)",
                r"\1w\3",
                full_glsl,
            )
        # Keep Hidden/ShadowmapReplace's original +0.0001 bias: verified via main_d3d11.rdc
        # (EID 49/71) that ShadowCamera's unity_MatrixVP and Character's _ShadowVPMatrix
        # both use normal-Z depth polarity (smaller = closer, larger = farther).

    cb_size = (cur_cb_offset + 15) & ~15
    cb_meta = []
    if globals_params:
        cb_meta.append({"name": "$Globals", "size": cb_size, "params": globals_params, "binding": globals_binding})
    elif native_cb_params:
        # Unity 2021.3.29f1 D3D11 requires $Globals at slot 0 when native Unity CBs are present.
        cb_meta.append({"name": "$Globals", "size": 16, "params": [], "binding": globals_binding})
    for ncb in sorted(native_cb_params):
        cb_meta.append({
            "name": ncb,
            "size": NATIVE_UNITY_CBS[ncb]["size"],
            "params": native_cb_params[ncb],
            "binding": native_cb_bindings[ncb],
        })
    return full_glsl, cb_meta, samplers

def map_vs_input_semantic(var_name: str):
    """Map Unity HLSLcc VS input variable names to D3D11 semantics."""
    if re.match(r"^in_POSITION0?$", var_name):
        return "POSITION"
    m = re.match(r"^in_(POSITION|NORMAL|TANGENT|COLOR|TEXCOORD|BLENDWEIGHT|BLENDINDICES)(\d*)$", var_name)
    if m:
        base, idx = m.group(1), m.group(2)
        if base in ("NORMAL", "TANGENT") and idx in ("", "0"):
            return base
        return f"{base}{idx}"
    return None

def map_varying_semantic(var_name: str):
    """Map HLSLcc VS output / FS input varying names deterministically."""
    m = re.match(r"^vs_(TEXCOORD|COLOR|NORMAL|TANGENT|POSITION)(\d*)$", var_name)
    if m:
        return f"{m.group(1)}{m.group(2)}"
    return None

def align_hlsl_varying_registers(hlsl_src: str, stage: str) -> str:
    """Sort and pad TEXCOORD<N> varyings in SPIRV_Cross_Output (VS) / SPIRV_Cross_Input (FS)
    so fxc.exe assigns every TEXCOORD<k> strictly to hardware register o<k> / v<k>.
    Prevents register-shift bugs when FS drops an unused VS varying (e.g. Effect/Effect).
    """
    struct_name = "SPIRV_Cross_Output" if stage == "vert" else "SPIRV_Cross_Input"
    pat = re.compile(rf"(struct\s+{struct_name}\s*\{{)([^}}]*)(\}};)")
    m = pat.search(hlsl_src)
    if not m:
        return hlsl_src
    header, body, footer = m.groups()
    tc_re = re.compile(r"^\s*[^;]*:\s*TEXCOORD(\d+)\s*;\s*$")
    tc_members = {}
    other_members = []
    for ln in body.splitlines():
        st = ln.strip()
        if not st:
            continue
        mt = tc_re.match(ln)
        if mt:
            idx = int(mt.group(1))
            tc_members[idx] = ln
        else:
            other_members.append(ln)
    if not tc_members:
        return hlsl_src
    max_tc = max(tc_members.keys())
    # Also ensure we don't collide if a member is SV_Position/etc. (kept in other_members at end)
    new_lines = []
    for k in range(max_tc + 1):
        if k in tc_members:
            new_lines.append(tc_members[k])
        else:
            new_lines.append(f"    float4 _bb_pad_tc{k} : TEXCOORD{k};")
    new_lines.extend(other_members)
    new_struct = header + "\n" + "\n".join(new_lines) + "\n" + footer
    return hlsl_src[:m.start()] + new_struct + hlsl_src[m.end():]


def rewrite_hlsl_semantics(hlsl_src: str, stage: str):
    """Rewrite VS input semantics to Unity D3D11 semantics while preserving spirv-cross's
    collision-free layout(location=N) TEXCOORD<N> semantics for VS outputs / FS inputs,
    and align TEXCOORD<k> strictly to register o<k> / v<k>.
    """
    if stage == "vert":
        out = []
        decl_re = re.compile(r"^(\s*(?:[\w<>,]+\s+)+)(\w+)(\s*:\s*)TEXCOORD(\d+)(\s*;.*)$")
        for ln in hlsl_src.splitlines():
            md = decl_re.match(ln)
            if md:
                prefix, vname, colon, _old_idx, suffix = md.groups()
                new_sem = map_vs_input_semantic(vname)
                if new_sem:
                    ln = f"{prefix}{vname}{colon}{new_sem}{suffix}"
            out.append(ln)
        hlsl_src = "\n".join(out) + "\n"
    return align_hlsl_varying_registers(hlsl_src, stage)

def glsl_sampler_to_unity_dim(stype: str) -> int:
    """Unity 2021.3 encoded m_Dim = (TextureDimension << 1)."""
    if "2DArray" in stype:
        return 10  # 5 << 1
    if "Cube" in stype:
        return 8   # 4 << 1
    if "3D" in stype:
        return 6   # 3 << 1
    return 4       # 2 << 1 (2D)

def cap_hlsl_sampler_slots(hlsl_src: str):
    """Cap SamplerState register(sN) bindings to s0..s15 (D3D11 hardware limit).
    Keep all Texture* : register(tN) slots intact, drop extra s16+ SamplerState declarations,
    and alias references to an existing sampler bound to s0..s15.
    Returns (patched_hlsl, sampler_alias_slot_map).
    """
    samp_decl_re = re.compile(
        r"^(\s*SamplerState\s+(\w+)\s*:\s*register\(s(\d+)\)\s*;\s*)$"
    )
    valid_samplers = []   # list of (slot, sampler_var_name)
    dropped_samplers = [] # list of (line_idx, sampler_var_name, slot)
    lines = hlsl_src.splitlines()
    for idx, ln in enumerate(lines):
        m = samp_decl_re.match(ln)
        if m:
            svar = m.group(2)
            slot = int(m.group(3))
            if slot < 16:
                valid_samplers.append((slot, svar))
            else:
                dropped_samplers.append((idx, svar, slot))

    if not dropped_samplers or not valid_samplers:
        return hlsl_src, {}

    # Prefer aliasing to __DissolutionTex_sampler, then __MainTex_sampler, else lowest s0..s15 slot
    valid_samplers.sort(key=lambda item: item[0])
    target_slot, target_svar = valid_samplers[0]
    for pref in ("__DissolutionTex_sampler", "__MainTex_sampler"):
        for slot, svar in valid_samplers:
            if svar == pref:
                target_slot, target_svar = slot, svar
                break
        else:
            continue
        break

    drop_indices = {idx for idx, _, _ in dropped_samplers}
    alias_vars = {}
    alias_slots = {}
    for _, svar, _ in dropped_samplers:
        alias_vars[svar] = target_svar
        # Match spirv-cross naming _<texName>_sampler -> <texName>
        if svar.startswith("_") and svar.endswith("_sampler"):
            alias_slots[svar[1:-len("_sampler")]] = target_slot

    out_lines = []
    for idx, ln in enumerate(lines):
        if idx in drop_indices:
            continue
        for old_var, new_var in alias_vars.items():
            if old_var in ln:
                ln = re.sub(rf"\b{re.escape(old_var)}\b", new_var, ln)
        out_lines.append(ln)
    return "\n".join(out_lines) + "\n", alias_slots

def parse_hlsl_tex_registers(hlsl_src: str, samplers_meta, sampler_alias_slots=None):
    """Match spirv-cross emitted Texture* : register(tN) and SamplerState : register(sM) slots."""
    t_map = {}
    s_map = {}
    alias_map = sampler_alias_slots or {}
    for m in re.finditer(r"Texture\w*\s+(\w+)\s*:\s*register\(t(\d+)\)\s*;", hlsl_src):
        t_map[m.group(1)] = int(m.group(2))
    for m in re.finditer(r"SamplerState\s+_(\w+)_sampler\s*:\s*register\(s(\d+)\)\s*;", hlsl_src):
        s_map[m.group(1)] = int(m.group(2))
    textures = []
    for sm in samplers_meta:
        sname = sm["name"]
        t_idx = t_map.get(sname, sm["binding"])
        if sname in s_map:
            s_idx = s_map[sname]
        elif sname in alias_map:
            s_idx = alias_map[sname]
        else:
            s_idx = min(t_idx, 15)
        textures.append({
            "name": sname,
            "index": t_idx,
            "sampler": s_idx,
            "dim": glsl_sampler_to_unity_dim(sm["type"]),
        })
    return textures

def build_platform_segments(entries, max_seg_bytes=8 * 1024 * 1024):
    """Build single- or multi-segment Unity 2021.3 compressedBlob for a platform.
    Returns (combined_compressed_bytes, offsets_list, comp_lens_list, decomp_lens_list).
    """
    count = len(entries)
    dir_size = 4 + 12 * count
    # Segment 0 always holds the directory table (plus small payloads if total fits in 1 segment)
    total_body = sum(len(e) for e in entries)
    if dir_size + total_body <= max_seg_bytes:
        comp, dlen = build_platform_segment(entries)
        return comp, [0], [len(comp)], [dlen]

    # Multi-segment layout: seg[0] = directory only, seg[1..K] = entry bodies
    seg_bodies = []
    cur_buf = bytearray()
    cur_seg_idx = 1
    dir_bytes = bytearray(struct.pack("<I", count))
    for eb in entries:
        if cur_buf and (len(cur_buf) + len(eb) > max_seg_bytes):
            seg_bodies.append(bytes(cur_buf))
            cur_buf = bytearray()
            cur_seg_idx += 1
        dir_bytes += struct.pack("<III", len(cur_buf), len(eb), cur_seg_idx)
        cur_buf += eb
    if cur_buf:
        seg_bodies.append(bytes(cur_buf))

    all_raw = [bytes(dir_bytes)] + seg_bodies
    out = bytearray()
    offsets, comp_lens, decomp_lens = [], [], []
    for raw in all_raw:
        comp = lz4.block.compress(raw, store_size=False)
        offsets.append(len(out))
        comp_lens.append(len(comp))
        decomp_lens.append(len(raw))
        out += comp
    return bytes(out), offsets, comp_lens, decomp_lens

def apply_hlsl_cb_registers(hlsl_src: str, cb_meta):
    """Sync cb_meta binding indices to the exact register(bN) emitted by spirv-cross."""
    cb_regs = {}
    for m in re.finditer(r"cbuffer\s+(\w+)\s*:\s*register\(b(\d+)\)", hlsl_src):
        cb_regs[m.group(1)] = int(m.group(2))
    for cb in cb_meta:
        key = "Globals" if cb["name"] == "$Globals" else cb["name"]
        if key in cb_regs:
            cb["binding"] = cb_regs[key]
    return cb_meta

def apply_hlsl_cb_packoffsets(hlsl_src: str, cb_meta):
    """Overwrite cb_meta param offsets with exact HLSL packoffset(cN[.xyzw]) values
    emitted by spirv-cross (fixes std140 vs HLSL float3+float packing mismatches),
    while keeping cb_size safe against 16-byte slot writes and never shrinking below
    the original std140/RDEF size (prevents Unity heap-buffer overflows at cb_size tail).
    """
    comp_off = {"x": 0, "y": 4, "z": 8, "w": 12}
    member_re = re.compile(
        r"^\s*(?:row_major\s+|column_major\s+)?([A-Za-z_]\w*)\s+([A-Za-z_]\w*)(?:\s*\[\s*(\d+)\s*\])?\s*:\s*packoffset\(c(\d+)(?:\.([xyzw]))?\)\s*;"
    )
    cb_blocks = {}
    for m in re.finditer(r"cbuffer\s+(\w+)\s*:\s*register\(b\d+\)\s*\{([^}]*)\}", hlsl_src):
        cb_name = m.group(1)
        body = m.group(2)
        offsets = {}
        max_end = 0
        for ln in body.splitlines():
            mp = member_re.match(ln)
            if not mp:
                continue
            htype, hvar, harr, hreg, hcomp = mp.groups()
            arr_len = int(harr) if harr else 0
            off = int(hreg) * 16 + comp_off.get(hcomp or "x", 0)
            norm_name, _is_mtx = normalize_unity_param_name(hvar)
            offsets[norm_name] = off
            offsets[norm_name.lstrip("_")] = off

            # Reserve full 16-byte slot tail for scalars/vectors (Unity can write 16B Vector4 slots)
            if htype.endswith("4x4"):
                end_sz = (16 * 4) * max(1, arr_len)
            elif htype.endswith("4"):
                end_sz = 16 * max(1, arr_len)
            elif htype.endswith("3"):
                end_sz = 16 * max(1, arr_len)
            elif htype.endswith("2"):
                end_sz = 16 * max(1, arr_len)
            else:
                end_sz = 16 * max(1, arr_len)
            if off + end_sz > max_end:
                max_end = off + end_sz
        cb_blocks[cb_name] = (offsets, (max_end + 15) & ~15)

    for cb in cb_meta:
        key = "Globals" if cb["name"] == "$Globals" else cb["name"]
        if key not in cb_blocks:
            continue
        orig_cb_size = int(cb.get("size", 0))
        offsets, safe_hlsl_size = cb_blocks[key]
        max_param_end = 0
        for p in cb.get("params", []):
            pname = p.get("name", "")
            if pname in offsets:
                p["offset"] = offsets[pname]
            elif pname.lstrip("_") in offsets:
                p["offset"] = offsets[pname.lstrip("_")]
            poff = int(p["offset"])
            assert poff >= 0 and (poff % 4) == 0, f"Invalid offset {poff} for {pname}"
            if p.get("is_matrix"):
                pslot = 64 * max(1, int(p.get("array_size", 0)))
            else:
                pslot = 16 * max(1, int(p.get("array_size", 0)))
            if poff + pslot > max_param_end:
                max_param_end = poff + pslot

        new_size = max(orig_cb_size, safe_hlsl_size, (max_param_end + 15) & ~15)
        new_size = (new_size + 15) & ~15
        assert new_size >= orig_cb_size, f"CB {cb['name']} shrank: {orig_cb_size} -> {new_size}"
        assert new_size >= max_param_end, f"CB {cb['name']} too small: {new_size} < {max_param_end}"
        cb["size"] = new_size
    return cb_meta

def parse_hlsl_instancing_cbuffers(hlsl_src: str, cb_meta):
    """Parse UnityInstancing_* struct-array cbuffers directly from spirv-cross HLSL
    and append them to cb_meta so Unity binds b0/b1/b2 for GPU-instanced draws.
    Exact verified layout from input/shader.ab (Game/GrassAlaphaTest, MultiSceneStandardMergeMaps).
    """
    existing_names = {cb["name"] for cb in cb_meta}
    # 1. Parse all struct definitions
    structs = {}
    for sm in re.finditer(r"struct\s+(\w+)\s*\{([^}]*)\}\s*;", hlsl_src):
        sname, sbody = sm.groups()
        members = []
        off = 0
        for ln in sbody.splitlines():
            mm = re.match(r"^\s*(float4|float3|float2|float|int|uint)\s+(\w+)(?:\s*\[\s*(\d+)\s*\])?\s*;", ln)
            if not mm:
                continue
            htype, hvar, harr = mm.groups()
            arr_n = int(harr) if harr else 0
            norm_name, is_mtx = normalize_unity_param_name(hvar)
            if is_mtx and htype == "float4" and arr_n == 4:
                off = (off + 15) & ~15
                members.append({
                    "name": norm_name,
                    "type": 0,
                    "rows": 4,
                    "cols": 4,
                    "is_matrix": 1,
                    "array_size": 0,
                    "offset": off,
                })
                off += 64
            elif htype == "float4":
                off = (off + 15) & ~15
                cnt = max(1, arr_n)
                members.append({
                    "name": norm_name,
                    "type": 0,
                    "rows": 1,
                    "cols": 4,
                    "is_matrix": 0,
                    "array_size": arr_n,
                    "offset": off,
                })
                off += 16 * cnt
            elif htype == "float3":
                off = (off + 15) & ~15
                cnt = max(1, arr_n)
                members.append({
                    "name": norm_name,
                    "type": 0,
                    "rows": 1,
                    "cols": 3,
                    "is_matrix": 0,
                    "array_size": arr_n,
                    "offset": off,
                })
                off += 16 * cnt
            elif htype == "float2":
                off = (off + 7) & ~7
                cnt = max(1, arr_n)
                members.append({
                    "name": norm_name,
                    "type": 0,
                    "rows": 1,
                    "cols": 2,
                    "is_matrix": 0,
                    "array_size": arr_n,
                    "offset": off,
                })
                off += (16 if arr_n else 8) * cnt
            else:
                ptype = 5 if htype in ("int", "uint") else 0
                cnt = max(1, arr_n)
                members.append({
                    "name": norm_name,
                    "type": ptype,
                    "rows": 1,
                    "cols": 1,
                    "is_matrix": 0,
                    "array_size": arr_n,
                    "offset": off,
                })
                off += (16 if arr_n else 4) * cnt
        if members:
            structs[sname] = (members, (off + 15) & ~15)

    # 2. Match cbuffers referencing struct arrays (UnityInstancing_*)
    for cm in re.finditer(r"cbuffer\s+(\w+)\s*:\s*register\(b(\d+)\)\s*\{([^}]*)\}", hlsl_src):
        cb_name, b_reg_s, body = cm.groups()
        if cb_name == "Globals" or cb_name in NATIVE_UNITY_CBS or cb_name in existing_names:
            continue
        b_reg = int(b_reg_s)
        sp_list = []
        max_cb_sz = 0
        for ln in body.splitlines():
            am = re.match(r"^\s*(\w+)\s+(\w+)\s*\[\s*(\d+)\s*\]\s*:\s*packoffset\(c(\d+)(?:\.[xyzw])?\)\s*;", ln)
            if not am:
                continue
            stype, svar, arr_s, reg_s = am.groups()
            if stype not in structs:
                continue
            arr_n = int(arr_s)
            base_off = int(reg_s) * 16
            members, st_size = structs[stype]
            norm_arr_name, _ = normalize_unity_param_name(svar)
            sp_list.append({
                "name": norm_arr_name,
                "index": base_off,
                "array_size": arr_n,
                "struct_size": st_size,
                "members": members,
            })
            end_sz = base_off + arr_n * st_size
            if end_sz > max_cb_sz:
                max_cb_sz = end_sz
        if sp_list:
            cb_meta.append({
                "name": cb_name,
                "size": (max_cb_sz + 15) & ~15,
                "params": [],
                "struct_params": sp_list,
                "binding": b_reg,
            })
            existing_names.add(cb_name)
    return cb_meta


def apply_native_unity_cb_packoffsets(hlsl_src: str) -> str:
    """Rewrite `: packoffset(cN);` inside native Unity CBs (UnityPerCamera, UnityPerDraw,
    UnityPerFrame, UnityLighting, UnityShadows, UnityPerCameraRare, UnityFog) to their exact
    Unity 2021.3.29f1 native byte offsets, leaving `$Globals` densely packed.
    """
    member_re = re.compile(
        r"^(\s*(?:row_major\s+|column_major\s+)?[A-Za-z_]\w*\s+([A-Za-z_]\w*)(?:\s*\[\s*\d+\s*\])?\s*:\s*packoffset\()c\d+(?:\.[xyzw])?(\)\s*;.*)$"
    )
    def rewrite_block(m):
        cb_name = m.group(2)
        if cb_name not in NATIVE_UNITY_CBS:
            return m.group(0)
        members = NATIVE_UNITY_CBS[cb_name]["members"]
        header, body, footer = m.group(1), m.group(3), m.group(4)
        out_lines = []
        for ln in body.splitlines():
            mp = member_re.match(ln)
            if not mp:
                out_lines.append(ln)
                continue
            prefix, hvar, suffix = mp.groups()
            norm_name, _is_mtx = normalize_unity_param_name(hvar)
            if norm_name in members:
                noff = members[norm_name]
            elif ("_" + norm_name) in members:
                noff = members["_" + norm_name]
            else:
                out_lines.append(ln)
                continue
            out_lines.append(f"{prefix}c{noff // 16}{suffix}")
        return header + "\n".join(out_lines) + footer

    return re.sub(
        r"(cbuffer\s+(\w+)\s*:\s*register\(b\d+\)\s*\{)([^}]*)(\})",
        rewrite_block,
        hlsl_src,
    )

def compile_glsl_to_dxbc(glsl_src: str, stage: str, out_prefix: str, varying_locs: dict):
    """Full pipeline: GLSL -> preprocess -> glslangValidator -V -> spirv-cross -> rewrite semantics -> native Unity CBs -> fxc DXBC."""
    proc_glsl, cb_meta, samplers = preprocess_glsl_for_d3d11(glsl_src, stage, varying_locs)
    glsl_p = out_prefix + ".glsl"
    spv_p = out_prefix + ".spv"
    hlsl_p = out_prefix + ".hlsl"
    dxbc_p = out_prefix + ".dxbc"
    with open(glsl_p, "w", encoding="utf-8") as fp:
        fp.write(proc_glsl)

    r1 = subprocess.run([GLSLANG, "-V", "-S", stage, glsl_p, "-o", spv_p], capture_output=True, text=True)
    if r1.returncode != 0:
        raise RuntimeError(f"glslang failed ({stage}): {r1.stdout}\n{r1.stderr}")

    r2 = subprocess.run([SPIRV_CROSS, spv_p, "--hlsl", "--shader-model", "50", "--output", hlsl_p], capture_output=True, text=True)
    if r2.returncode != 0:
        raise RuntimeError(f"spirv-cross failed ({stage}): {r2.stdout}\n{r2.stderr}")

    with open(hlsl_p, "r", encoding="utf-8", errors="replace") as fp:
        hlsl_raw = fp.read()
    hlsl_fixed = rewrite_hlsl_semantics(hlsl_raw, stage)
    hlsl_fixed = apply_native_unity_cb_packoffsets(hlsl_fixed)
    hlsl_fixed, sampler_alias_slots = cap_hlsl_sampler_slots(hlsl_fixed)
    with open(hlsl_p, "w", encoding="utf-8") as fp:
        fp.write(hlsl_fixed)

    textures = parse_hlsl_tex_registers(hlsl_fixed, samplers, sampler_alias_slots)
    cb_meta = apply_hlsl_cb_registers(hlsl_fixed, cb_meta)
    cb_meta = apply_hlsl_cb_packoffsets(hlsl_fixed, cb_meta)
    cb_meta = parse_hlsl_instancing_cbuffers(hlsl_fixed, cb_meta)

    profile = "vs_5_0" if stage == "vert" else "ps_5_0"
    dxbc_bytes = compile_hlsl_to_dxbc(hlsl_fixed, profile, stage, os.path.basename(hlsl_p))
    with open(dxbc_p, "wb") as fp:
        fp.write(dxbc_bytes)

    return {
        "dxbc": dxbc_bytes,
        "hlsl": hlsl_fixed,
        "cb_meta": cb_meta,
        "samplers": samplers,
        "textures": textures,
        "spv_size": os.path.getsize(spv_p),
    }
