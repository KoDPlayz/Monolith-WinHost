"""Convert mobile-compressed Texture2D, Cubemap, and Texture3D assets in a loaded UnityPy bundle to D3D11-native formats.

Combines the proven conversions into a single pass inside bulk_repack_win64.py's pc_form():
  - Texture2D (ClassID 28): ASTC/ETC/ETC2/EAC -> DXT5 (if W,H % 4 == 0) or RGBA32 (1-mip, via etcpak).
  - Cubemap   (ClassID 89): ASTC/ETC/ETC2/EAC/PVRTC (6-face) -> full-mip RGBA32 (via texture2ddecoder + Pillow).
  - Texture3D (ClassID 117): GraphicsFormat 110..146 -> full-mip R8G8B8A8_UNorm (8) or SRGB (4).

NOTE: Run AFTER hdr_texture_fix.convert_hdr_textures(env) so ASTC HDR (66..71) textures are already
converted losslessly to RGBAHalf (17) and skipped here.
"""
import math
import os
import etcpak
import texture2ddecoder as t2d
from PIL import Image
from UnityPy.enums import TextureFormat

D3D11_TEX_FIX_VERSION = 1

MOBILE_TEX2D_FORMATS = {
    TextureFormat.ETC_RGB4.value,       # 34
    TextureFormat.EAC_R.value,          # 41
    TextureFormat.EAC_R_SIGNED.value,   # 42
    TextureFormat.EAC_RG.value,         # 43
    TextureFormat.EAC_RG_SIGNED.value,  # 44
    TextureFormat.ETC2_RGB.value,       # 45
    TextureFormat.ETC2_RGBA1.value,     # 46
    TextureFormat.ETC2_RGBA8.value,     # 47
    TextureFormat.ASTC_RGB_4x4.value,   # 48
    TextureFormat.ASTC_RGB_5x5.value,   # 49
    TextureFormat.ASTC_RGB_6x6.value,   # 50
    TextureFormat.ASTC_RGB_8x8.value,   # 51
    TextureFormat.ASTC_RGB_10x10.value, # 52
    TextureFormat.ASTC_RGB_12x12.value, # 53
    TextureFormat.ASTC_RGBA_4x4.value,  # 54
    TextureFormat.ASTC_RGBA_5x5.value,  # 55
    TextureFormat.ASTC_RGBA_6x6.value,  # 56
    TextureFormat.ASTC_RGBA_8x8.value,  # 57
    TextureFormat.ASTC_RGBA_10x10.value,# 58
    TextureFormat.ASTC_RGBA_12x12.value,# 59
}
MOBILE_TEX2D_FORMATS.update(range(66, 72))  # ASTC HDR fallback if hdr_texture_fix left one unchanged

MOBILE_CUBEMAP_FORMATS = set(MOBILE_TEX2D_FORMATS) | {
    TextureFormat.PVRTC_RGB2.value,   # 30
    TextureFormat.PVRTC_RGBA2.value,  # 31
    TextureFormat.PVRTC_RGB4.value,   # 32
    TextureFormat.PVRTC_RGBA4.value,  # 33
}

ASTC_BLOCK = {
    48: (4, 4), 54: (4, 4), 66: (4, 4),
    49: (5, 5), 55: (5, 5), 67: (5, 5),
    50: (6, 6), 56: (6, 6), 68: (6, 6),
    51: (8, 8), 57: (8, 8), 69: (8, 8),
    52: (10, 10), 58: (10, 10), 70: (10, 10),
    53: (12, 12), 59: (12, 12), 71: (12, 12),
}

MOBILE_GFX_FORMATS = set(range(110, 147))

GFX_FORMAT_SPEC = {
    110: ("eacr", 4, 4, 8, False),
    111: ("eacr_s", 4, 4, 8, False),
    112: ("eacrg", 4, 4, 16, False),
    113: ("eacrg_s", 4, 4, 16, False),
    114: ("etc2", 4, 4, 8, True),
    115: ("etc2", 4, 4, 8, False),
    116: ("etc2a1", 4, 4, 8, True),
    117: ("etc2a1", 4, 4, 8, False),
    118: ("etc2a8", 4, 4, 16, True),
    119: ("etc2a8", 4, 4, 16, False),
    120: ("etc1", 4, 4, 8, True),
    121: ("etc1", 4, 4, 8, False),
    122: ("etc1", 4, 4, 8, False),
    123: ("etc2", 4, 4, 8, False),
    124: ("etc2a8", 4, 4, 16, False),
    125: ("pvrtc2", 8, 4, 8, True),
    126: ("pvrtc2", 8, 4, 8, False),
    127: ("pvrtc4", 4, 4, 8, True),
    128: ("pvrtc4", 4, 4, 8, False),
    129: ("pvrtc2", 8, 4, 8, True),
    130: ("pvrtc4", 4, 4, 8, True),
    131: ("astc", 4, 4, 16, True),
    132: ("astc", 4, 4, 16, False),
    133: ("astc", 5, 5, 16, True),
    134: ("astc", 6, 6, 16, False),
    135: ("astc", 6, 6, 16, True),
    136: ("astc", 6, 6, 16, False),
    137: ("astc", 8, 8, 16, True),
    138: ("astc", 8, 8, 16, False),
    139: ("astc", 10, 10, 16, True),
    140: ("astc", 10, 10, 16, False),
    141: ("astc", 12, 12, 16, True),
    142: ("astc", 12, 12, 16, False),
    143: ("astc", 4, 4, 16, False),
    144: ("astc", 5, 5, 16, False),
    145: ("astc", 6, 6, 16, False),
    146: ("astc", 8, 8, 16, False),
}


def _read_stream_data(obj, sd: dict) -> bytes:
    path = sd.get("path", "") or ""
    offset = int(sd.get("offset", 0))
    size = int(sd.get("size", 0))
    if not path or size <= 0:
        return b""
    res_name = os.path.basename(path)
    files = getattr(obj.assets_file.parent, "files", {}) or {}
    reader = files.get(res_name)
    if reader is None:
        low = res_name.lower()
        for k, v in files.items():
            if k.lower() == low:
                reader = v
                break
    if reader is None:
        raise FileNotFoundError(f"Stream resource not found: {res_name}")
    reader.Position = offset
    return reader.read_bytes(size)


def _decode_raw_to_rgba_img(raw_slice: bytes, w: int, h: int, fmt: int) -> Image.Image:
    if fmt in ASTC_BLOCK:
        bw, bh = ASTC_BLOCK[fmt]
        bgra = t2d.decode_astc(raw_slice, w, h, bw, bh)
    elif fmt == TextureFormat.ETC_RGB4.value:
        bgra = t2d.decode_etc1(raw_slice, w, h)
    elif fmt == TextureFormat.ETC2_RGB.value:
        bgra = t2d.decode_etc2(raw_slice, w, h)
    elif fmt == TextureFormat.ETC2_RGBA1.value:
        bgra = t2d.decode_etc2a1(raw_slice, w, h)
    elif fmt == TextureFormat.ETC2_RGBA8.value:
        bgra = t2d.decode_etc2a8(raw_slice, w, h)
    elif fmt == TextureFormat.EAC_R.value:
        bgra = t2d.decode_eacr(raw_slice, w, h)
    elif fmt == TextureFormat.EAC_R_SIGNED.value:
        bgra = t2d.decode_eacr_signed(raw_slice, w, h)
    elif fmt == TextureFormat.EAC_RG.value:
        bgra = t2d.decode_eacrg(raw_slice, w, h)
    elif fmt == TextureFormat.EAC_RG_SIGNED.value:
        bgra = t2d.decode_eacrg_signed(raw_slice, w, h)
    elif fmt in (TextureFormat.PVRTC_RGB2.value, TextureFormat.PVRTC_RGBA2.value):
        bgra = t2d.decode_pvrtc(raw_slice, w, h, True)
    elif fmt in (TextureFormat.PVRTC_RGB4.value, TextureFormat.PVRTC_RGBA4.value):
        bgra = t2d.decode_pvrtc(raw_slice, w, h, False)
    else:
        raise ValueError(f"Unsupported mobile format {fmt}")
    return Image.frombytes("RGBA", (w, h), bgra, "raw", "BGRA")


def _decode_gfx_slice_rgba(raw_slice: bytes, w: int, h: int, kind: str, bw: int, bh: int) -> bytes:
    if kind == "astc":
        bgra = t2d.decode_astc(raw_slice, w, h, bw, bh)
    elif kind == "etc1":
        bgra = t2d.decode_etc1(raw_slice, w, h)
    elif kind == "etc2":
        bgra = t2d.decode_etc2(raw_slice, w, h)
    elif kind == "etc2a1":
        bgra = t2d.decode_etc2a1(raw_slice, w, h)
    elif kind == "etc2a8":
        bgra = t2d.decode_etc2a8(raw_slice, w, h)
    elif kind == "eacr":
        bgra = t2d.decode_eacr(raw_slice, w, h)
    elif kind == "eacr_s":
        bgra = t2d.decode_eacr_signed(raw_slice, w, h)
    elif kind == "eacrg":
        bgra = t2d.decode_eacrg(raw_slice, w, h)
    elif kind == "eacrg_s":
        bgra = t2d.decode_eacrg_signed(raw_slice, w, h)
    elif kind == "pvrtc2":
        bgra = t2d.decode_pvrtc(raw_slice, w, h, True)
    elif kind == "pvrtc4":
        bgra = t2d.decode_pvrtc(raw_slice, w, h, False)
    else:
        raise ValueError(f"Unknown decoder kind: {kind}")
    return Image.frombytes("RGBA", (w, h), bgra, "raw", "BGRA").tobytes()


def _build_face_mip_chain(img0: Image.Image, target_mips: int) -> tuple[bytes, int]:
    w, h = img0.size
    chunks = []
    cur = img0
    mip_cnt = 0
    while mip_cnt < max(1, target_mips):
        chunks.append(cur.tobytes())
        mip_cnt += 1
        if w == 1 and h == 1:
            break
        w = max(1, w // 2)
        h = max(1, h // 2)
        cur = img0.resize((w, h), Image.LANCZOS)
    return b"".join(chunks), mip_cnt


def _convert_tex2d(obj) -> bool:
    t = obj.read()
    orig_fmt = int(t.m_TextureFormat)
    if orig_fmt not in MOBILE_TEX2D_FORMATS:
        return False
    w, h = int(t.m_Width), int(t.m_Height)
    if w <= 0 or h <= 0:
        return False

    img = t.image.convert("RGBA")
    img_bu = img.transpose(Image.FLIP_TOP_BOTTOM)
    rgba_bytes = img_bu.tobytes()

    if (w % 4 == 0) and (h % 4 == 0):
        enc_bytes = etcpak.compress_to_dxt5(rgba_bytes, w, h)
        target_fmt = TextureFormat.DXT5.value
    else:
        enc_bytes = rgba_bytes
        target_fmt = TextureFormat.RGBA32.value

    t.m_TextureFormat = target_fmt
    t.m_MipCount = 1
    t.m_CompleteImageSize = len(enc_bytes)
    t.image_data = enc_bytes
    if hasattr(t, "m_StreamData") and t.m_StreamData is not None:
        t.m_StreamData.offset = 0
        t.m_StreamData.size = 0
        t.m_StreamData.path = ""
    t.save()
    return True


def _convert_cubemap(obj) -> bool:
    tt = obj.read_typetree()
    fmt = int(tt.get("m_TextureFormat", -1))
    if fmt not in MOBILE_CUBEMAP_FORMATS:
        return False
    if int(tt.get("m_ImageCount", 0)) != 6:
        return False
    w = int(tt.get("m_Width", 0))
    h = int(tt.get("m_Height", 0))
    orig_mips = int(tt.get("m_MipCount", 1))
    comp_sz = int(tt.get("m_CompleteImageSize", 0))
    if w <= 0 or h <= 0 or comp_sz <= 0:
        return False

    raw = bytes(tt.get("image data", b""))
    sd = tt.get("m_StreamData", {}) or {}
    if len(raw) == 0:
        raw = _read_stream_data(obj, sd)
    if len(raw) < 6 * comp_sz:
        raise ValueError(f"Cubemap '{tt.get('m_Name')}' raw len {len(raw)} < 6 * compSz ({6 * comp_sz})")

    face_chains = []
    gen_mips = 1
    for fi in range(6):
        face_raw = raw[fi * comp_sz : (fi + 1) * comp_sz]
        img0 = _decode_raw_to_rgba_img(face_raw, w, h, fmt)
        chain, mc = _build_face_mip_chain(img0, orig_mips)
        face_chains.append(chain)
        gen_mips = mc

    new_data = b"".join(face_chains)
    single_face_sz = len(face_chains[0])
    tt["m_TextureFormat"] = TextureFormat.RGBA32.value  # 4
    tt["m_CompleteImageSize"] = single_face_sz
    tt["m_ImageCount"] = 6
    tt["m_MipCount"] = gen_mips
    tt["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}
    tt["image data"] = list(new_data) if isinstance(tt.get("image data"), list) else new_data
    obj.save_typetree(tt)
    return True


def _convert_tex3d(obj) -> bool:
    tt = obj.read_typetree()
    fmt = int(tt.get("m_Format", -1))
    if fmt not in MOBILE_GFX_FORMATS:
        return False
    spec = GFX_FORMAT_SPEC.get(fmt)
    if spec is None:
        raise ValueError(f"No spec for GraphicsFormat {fmt} in '{tt.get('m_Name')}'")
    kind, bw, bh, bsz, is_srgb = spec

    W = int(tt["m_Width"])
    H = int(tt["m_Height"])
    D = int(tt["m_Depth"])
    mips = int(tt["m_MipCount"])
    raw = bytes(tt.get("image data", b""))
    sd = tt.get("m_StreamData", {}) or {}
    if len(raw) == 0 and int(sd.get("size", 0)) > 0:
        raw = _read_stream_data(obj, sd)

    exp_comp = sum(math.ceil(max(1, W >> m) / bw) * math.ceil(max(1, H >> m) / bh) * bsz * max(1, D >> m) for m in range(mips))
    if exp_comp != len(raw):
        raise ValueError(f"Texture3D '{tt.get('m_Name')}' compressed size mismatch: expected {exp_comp}, got {len(raw)}")

    pos = 0
    out_chunks = []
    for m in range(mips):
        w = max(1, W >> m)
        h = max(1, H >> m)
        d = max(1, D >> m)
        ssz = math.ceil(w / bw) * math.ceil(h / bh) * bsz
        for _ in range(d):
            out_chunks.append(_decode_gfx_slice_rgba(raw[pos : pos + ssz], w, h, kind, bw, bh))
            pos += ssz

    new_data = b"".join(out_chunks)
    target_gfx_fmt = 4 if (is_srgb or int(tt.get("m_ColorSpace", 0)) == 1) else 8
    tt["m_Format"] = target_gfx_fmt
    tt["m_DataSize"] = len(new_data)
    tt["image data"] = list(new_data) if isinstance(tt.get("image data"), list) else new_data
    tt["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}
    obj.save_typetree(tt)
    return True


def convert_d3d11_textures(env) -> tuple[dict, list]:
    """Convert all mobile-compressed Texture2D, Cubemap, and Texture3D assets in `env` to D3D11-native formats.

    Returns (counts_dict, failed_list[(name, error)]). Individual texture errors do not abort the bundle.
    """
    counts = {"Texture2D": 0, "Cubemap": 0, "Texture3D": 0}
    failed = []
    for obj in env.objects:
        tname = obj.type.name
        if tname not in ("Texture2D", "Cubemap", "Texture3D"):
            continue
        try:
            if tname == "Texture2D":
                if _convert_tex2d(obj):
                    counts["Texture2D"] += 1
            elif tname == "Cubemap":
                if _convert_cubemap(obj):
                    counts["Cubemap"] += 1
            elif tname == "Texture3D":
                if _convert_tex3d(obj):
                    counts["Texture3D"] += 1
        except Exception as ex:
            failed.append((f"{tname}:{obj.path_id}", str(ex)))
    return counts, failed
