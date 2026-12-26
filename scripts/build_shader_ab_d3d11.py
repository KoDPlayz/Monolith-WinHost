import argparse
import collections
import concurrent.futures
import hashlib
import json
import os
import struct
import sys
import tempfile
import time
import lz4.block
import UnityPy

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from d3d11_shader_lib import (
    GPU_PROG_D3D11_FS,
    GPU_PROG_D3D11_VS,
    build_platform_segments,
    compile_glsl_to_dxbc,
    encode_dxbc_subprogram_blob,
    encode_param_blob,
    split_vs_fs,
)

IN_BUNDLE = ""
OUT_BUNDLE = ""
CACHE_DIR = ""
REPORT_MD = ""

def decomp_seg(cb, off, clen, dlen):
    raw = cb[off:off + clen]
    return raw if clen == dlen else lz4.block.decompress(raw, uncompressed_size=dlen)

def extract_keywords_and_glsl(eb):
    """Extract keywords list and combined GLSL string from a platform=9 type=4 blob."""
    pos = 24  # skip version, etype, 4 stats u32s
    if pos + 4 > len(eb):
        return [], ""
    num_kw = struct.unpack_from("<I", eb, pos)[0]
    pos += 4
    kws = []
    if num_kw <= 128:
        for _ in range(num_kw):
            if pos + 4 > len(eb):
                break
            kl = struct.unpack_from("<I", eb, pos)[0]
            pos += 4
            if kl > 256 or pos + kl > len(eb):
                break
            kws.append(eb[pos:pos + kl].decode("utf-8", errors="replace"))
            pos += (kl + 3) & ~3
    gp = eb.find(b"#ifdef VERTEX", pos)
    if gp == -1:
        gp = eb.find(b"#ifdef VERTEX")
    if gp == -1:
        return kws, ""
    slen = struct.unpack_from("<I", eb, gp - 4)[0] if gp >= 4 else len(eb) - gp
    code = eb[gp:gp + slen].split(b"\x00", 1)[0].decode("utf-8", errors="replace")
    return kws, code

def compile_stage_cached(task):
    """task = (sha1_hex, stage, glsl_src, varying_locs_json)."""
    h, stage, glsl_src, vlocs_dict = task
    dxbc_path = os.path.join(CACHE_DIR, f"{h}.dxbc")
    meta_path = os.path.join(CACHE_DIR, f"{h}.json")
    if os.path.exists(dxbc_path) and os.path.exists(meta_path):
        with open(dxbc_path, "rb") as fp:
            dxbc = fp.read()
        with open(meta_path, "r", encoding="utf-8") as fp:
            meta = json.load(fp)
        return h, True, dxbc, meta, None

    prefix = os.path.join(CACHE_DIR, h)
    try:
        vlocs = dict(vlocs_dict)
        res = compile_glsl_to_dxbc(glsl_src, stage, prefix, vlocs)
        meta = {
            "cb_meta": res["cb_meta"],
            "textures": res["textures"],
            "spv_size": res["spv_size"],
            "dxbc_size": len(res["dxbc"]),
        }
        with open(meta_path, "w", encoding="utf-8") as fp:
            json.dump(meta, fp)
        # Clean intermediate .glsl/.spv/.hlsl to keep cache lean? Keep .dxbc + .json only
        for ext in (".glsl", ".spv", ".hlsl"):
            p = prefix + ext
            if os.path.exists(p):
                os.remove(p)
        return h, True, res["dxbc"], meta, None
    except Exception as ex:
        err_msg = str(ex).strip().replace("\r", "")
        return h, False, None, None, err_msg

def main():
    global IN_BUNDLE, OUT_BUNDLE, CACHE_DIR, REPORT_MD
    ap = argparse.ArgumentParser(description="Compile dual-backend [4, 9] D3D11 + GLES3 shaders into shader.ab.")
    ap.add_argument("--in", dest="in_bundle", required=True, help="Input shader.ab path")
    ap.add_argument("--out", dest="out_bundle", required=True, help="Output shader.ab path (may equal --in)")
    ap.add_argument("--workers", type=int, default=max(2, min(10, os.cpu_count() or 4)), help="Parallel worker threads")
    ap.add_argument("--cache-dir", default="", help="Optional persistent DXBC cache directory")
    ap.add_argument("--report", default="", help="Optional markdown report path")
    args = ap.parse_args()

    IN_BUNDLE = os.path.abspath(args.in_bundle)
    OUT_BUNDLE = os.path.abspath(args.out_bundle)
    REPORT_MD = os.path.abspath(args.report) if args.report else ""

    os.makedirs(os.path.dirname(OUT_BUNDLE), exist_ok=True)
    tmp_cache_obj = None
    if args.cache_dir:
        CACHE_DIR = os.path.abspath(args.cache_dir)
        os.makedirs(CACHE_DIR, exist_ok=True)
    else:
        tmp_cache_obj = tempfile.TemporaryDirectory(prefix="bb_d3d11_shader_cache_")
        CACHE_DIR = tmp_cache_obj.name

    try:
        _run_build(args.workers)
    finally:
        if tmp_cache_obj is not None:
            tmp_cache_obj.cleanup()


def _run_build(workers: int):
    t0 = time.time()
    print(f"Loading {IN_BUNDLE} ...")
    env = UnityPy.load(IN_BUNDLE)
    shader_objs = [o for o in env.objects if o.type.name == "Shader"]
    print(f"Found {len(shader_objs)} Shader objects.")

    # Pass 1: Read all shaders & collect unique (VS, FS) GLSL sources + deterministic varying location maps
    shader_data = []
    vs_tasks = {}  # sha1 -> (sha1, 'vert', vraw, {})
    fs_tasks = {}  # sha1 -> (sha1, 'frag', fraw, vlocs)
    blob_to_pair = {}  # (shader_idx, p9_blob_idx) -> (vs_hash, fs_hash, kws)

    for s_idx, obj in enumerate(shader_objs):
        tree = obj.read_typetree()
        name = tree.get("m_ParsedForm", {}).get("m_Name") or tree.get("m_Name") or f"<shader_{s_idx}>"
        plats = tree.get("platforms", [])
        if 9 not in plats:
            shader_data.append((obj, tree, name, None))
            continue
        p9_i = plats.index(9)
        orig_cb = bytes(tree["compressedBlob"])
        ol9 = tree["offsets"][p9_i] if isinstance(tree["offsets"][p9_i], list) else [tree["offsets"][p9_i]]
        cl9 = tree["compressedLengths"][p9_i] if isinstance(tree["compressedLengths"][p9_i], list) else [tree["compressedLengths"][p9_i]]
        dl9 = tree["decompressedLengths"][p9_i] if isinstance(tree["decompressedLengths"][p9_i], list) else [tree["decompressedLengths"][p9_i]]
        segs = [decomp_seg(orig_cb, ol9[i], cl9[i], dl9[i]) for i in range(len(ol9))]
        seg0 = segs[0]
        cnt = struct.unpack_from("<I", seg0, 0)[0]

        p9_type4_map = {}  # blobIdx -> (vs_hash, fs_hash, kws)
        for bi in range(cnt):
            eo, el, es = struct.unpack_from("<III", seg0, 4 + 12 * bi)
            if es >= len(segs) or eo + el > len(segs[es]):
                continue
            eb = segs[es][eo:eo + el]
            if len(eb) < 8:
                continue
            _ver, etype = struct.unpack_from("<II", eb, 0)
            if etype != 4:
                continue
            kws, code = extract_keywords_and_glsl(eb)
            if not code:
                continue
            try:
                vraw, fraw = split_vs_fs(code)
            except Exception:
                continue

            # Compute deterministic varying locations from VS outputs first
            # (hash includes vlocs for FS so matching pairs always agree!)
            from d3d11_shader_lib import preprocess_glsl_for_d3d11
            vlocs = {}
            preprocess_glsl_for_d3d11(vraw, "vert", vlocs)

            vh = hashlib.sha1(vraw.encode("utf-8")).hexdigest()
            fh_key = fraw + "\n//VLOCS:" + json.dumps(vlocs, sort_keys=True)
            fh = hashlib.sha1(fh_key.encode("utf-8")).hexdigest()

            if vh not in vs_tasks:
                vs_tasks[vh] = (vh, "vert", vraw, {})
            if fh not in fs_tasks:
                fs_tasks[fh] = (fh, "frag", fraw, vlocs)
            p9_type4_map[bi] = (vh, fh, kws)

        shader_data.append((obj, tree, name, (p9_i, ol9, cl9, dl9, orig_cb, p9_type4_map)))

    t_scan = time.time() - t0
    print(f"Scan done in {t_scan:.1f}s: unique VS={len(vs_tasks)}, unique FS={len(fs_tasks)}")

    # Pass 2: Compile unique VS and FS in parallel with disk cache
    workers = max(4, os.cpu_count() or 8)
    print(f"Compiling unique shaders using {workers} threads ...")
    compiled = {}  # hash -> (ok, dxbc, meta, err)
    all_tasks = list(vs_tasks.values()) + list(fs_tasks.values())
    done_cnt = 0
    vs_ok = vs_fail = fs_ok = fs_fail = 0
    err_buckets = collections.Counter()
    err_samples = {}

    t_comp0 = time.time()
    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as ex:
        futs = {ex.submit(compile_stage_cached, tk): tk for tk in all_tasks}
        for fut in concurrent.futures.as_completed(futs):
            tk = futs[fut]
            h, stage = tk[0], tk[1]
            _, ok, dxbc, meta, err = fut.result()
            compiled[h] = (ok, dxbc, meta, err)
            done_cnt += 1
            if stage == "vert":
                if ok: vs_ok += 1
                else: vs_fail += 1
            else:
                if ok: fs_ok += 1
                else: fs_fail += 1
            if not ok and err:
                # Bucket by first ERROR/error line
                sig = err.splitlines()[0][:140]
                for eln in err.splitlines():
                    if "ERROR:" in eln or "error X" in eln:
                        sig = eln.strip()[:140]
                        break
                err_buckets[sig] += 1
                if sig not in err_samples:
                    err_samples[sig] = f"{stage} {h[:10]}: {err[:280]}"
            if done_cnt % 250 == 0 or done_cnt == len(all_tasks):
                print(f"  Progress: {done_cnt}/{len(all_tasks)} (VS {vs_ok}/{vs_ok+vs_fail}, FS {fs_ok}/{fs_ok+fs_fail}, elapsed {time.time()-t_comp0:.1f}s)")

    # Pass 3: Pack platform=4 alongside intact platform=9 for every shader
    print("Packing platform=4 segments into output/shader.ab ...")
    shaders_complete = 0
    shaders_partial = 0
    shaders_failed = 0
    shader_failures = []

    for obj, tree, name, info in shader_data:
        if info is None:
            shaders_failed += 1
            shader_failures.append((name, "no platform=9"))
            continue
        p9_i, ol9, cl9, dl9, orig_cb, p9_type4_map = info
        if not p9_type4_map:
            shaders_failed += 1
            shader_failures.append((name, "no GLSL type=4 entries"))
            continue

        # Build deduplicated platform=4 param blobs & DXBC blobs per shader
        p4_entries = []
        param_blob_cache = {}   # (stage, sha1(param_bytes)) -> entryIdx
        dxbc_blob_cache = {}    # (stage, hash, tuple(kws)) -> entryIdx
        pair_to_p4 = {}         # p9_blob_idx -> (vs_p_idx, vs_d_idx, fs_p_idx, fs_d_idx)
        ok_pairs = 0
        fail_pairs = 0

        for p9_bi, (vh, fh, kws) in p9_type4_map.items():
            v_ok, v_dxbc, v_meta, _ = compiled[vh]
            f_ok, f_dxbc, f_meta, _ = compiled[fh]
            if not (v_ok and f_ok):
                fail_pairs += 1
                continue

            # VS param blob
            vp_bytes = encode_param_blob(v_meta["cb_meta"], textures=v_meta["textures"])
            vpk = ("v", hashlib.sha1(vp_bytes).digest())
            if vpk not in param_blob_cache:
                param_blob_cache[vpk] = len(p4_entries)
                p4_entries.append(vp_bytes)
            vp_idx = param_blob_cache[vpk]

            # VS DXBC blob
            kw_t = tuple(kws)
            vdk = ("v", vh, kw_t)
            if vdk not in dxbc_blob_cache:
                dxbc_blob_cache[vdk] = len(p4_entries)
                p4_entries.append(encode_dxbc_subprogram_blob("vert", v_dxbc, keywords=kws))
            vd_idx = dxbc_blob_cache[vdk]

            # FS param blob
            fp_bytes = encode_param_blob(f_meta["cb_meta"], textures=f_meta["textures"])
            fpk = ("f", hashlib.sha1(fp_bytes).digest())
            if fpk not in param_blob_cache:
                param_blob_cache[fpk] = len(p4_entries)
                p4_entries.append(fp_bytes)
            fp_idx = param_blob_cache[fpk]

            # FS DXBC blob
            fdk = ("f", fh, kw_t)
            if fdk not in dxbc_blob_cache:
                dxbc_blob_cache[fdk] = len(p4_entries)
                p4_entries.append(encode_dxbc_subprogram_blob("frag", f_dxbc, keywords=kws))
            fd_idx = dxbc_blob_cache[fdk]

            pair_to_p4[p9_bi] = (vp_idx, vd_idx, fp_idx, fd_idx)
            ok_pairs += 1

        if ok_pairs == 0:
            shaders_failed += 1
            shader_failures.append((name, f"0/{ok_pairs+fail_pairs} variants compiled"))
            continue

        p4_cb, p4_offs, p4_cls, p4_dls = build_platform_segments(p4_entries)
        shift = len(p4_cb)
        new_ol9 = [o + shift for o in ol9]

        tree["platforms"] = [4, 9]
        tree["offsets"] = [p4_offs, new_ol9]
        tree["compressedLengths"] = [p4_cls, cl9]
        tree["decompressedLengths"] = [p4_dls, dl9]
        tree["stageCounts"] = [2, 1]
        tree["compressedBlob"] = p4_cb + orig_cb

        # Update m_ParsedForm subprograms for tier 3
        for ss in tree["m_ParsedForm"].get("m_SubShaders", []):
            for ps in ss.get("m_Passes", []):
                pv = ps.get("progVertex", {})
                pf = ps.get("progFragment", {})
                while len(pv.get("m_PlayerSubPrograms", [])) < 4:
                    pv["m_PlayerSubPrograms"].append([])
                while len(pv.get("m_ParameterBlobIndices", [])) < 4:
                    pv["m_ParameterBlobIndices"].append([])
                while len(pf.get("m_PlayerSubPrograms", [])) < 4:
                    pf["m_PlayerSubPrograms"].append([])
                while len(pf.get("m_ParameterBlobIndices", [])) < 4:
                    pf["m_ParameterBlobIndices"].append([])

                old_v_subs = pv["m_PlayerSubPrograms"][3]
                old_v_pidx = pv["m_ParameterBlobIndices"][3]
                new_v_subs = []
                new_v_pidx = []
                new_f_subs = []
                new_f_pidx = []
                for sp in old_v_subs:
                    bidx = sp.get("m_BlobIndex")
                    if bidx in pair_to_p4:
                        vp_i, vd_i, fp_i, fd_i = pair_to_p4[bidx]
                        kw_i = list(sp.get("m_KeywordIndices", []))
                        req = sp.get("m_ShaderRequirements", 33)
                        new_v_subs.append({
                            "m_BlobIndex": vd_i,
                            "m_KeywordIndices": kw_i,
                            "m_ShaderRequirements": req,
                            "m_GpuProgramType": GPU_PROG_D3D11_VS,
                        })
                        new_v_pidx.append(vp_i)
                        new_f_subs.append({
                            "m_BlobIndex": fd_i,
                            "m_KeywordIndices": kw_i,
                            "m_ShaderRequirements": req,
                            "m_GpuProgramType": GPU_PROG_D3D11_FS,
                        })
                        new_f_pidx.append(fp_i)
                pv["m_PlayerSubPrograms"][3] = new_v_subs + old_v_subs
                pv["m_ParameterBlobIndices"][3] = new_v_pidx + old_v_pidx
                pf["m_PlayerSubPrograms"][3] = new_f_subs + pf["m_PlayerSubPrograms"][3]
                pf["m_ParameterBlobIndices"][3] = new_f_pidx + pf["m_ParameterBlobIndices"][3]

                # Step 55: Clear stale GLES3 m_CommonParameters so Unity uses our verified
                # platform=4 parameter blobs exclusively (fixes cross-CB collisions such as
                # Scene/TeamBackground _ProjectionParams@0 overwriting unity_ObjectToWorld@0).
                for prog in (pv, pf):
                    cp = prog.get("m_CommonParameters")
                    if isinstance(cp, dict):
                        for k in (
                            "m_VectorParams",
                            "m_MatrixParams",
                            "m_TextureParams",
                            "m_BufferParams",
                            "m_ConstantBuffers",
                            "m_ConstantBufferBindings",
                            "m_UAVParams",
                            "m_Samplers",
                        ):
                            if k in cp:
                                cp[k] = []

        obj.save_typetree(tree)
        if fail_pairs == 0:
            shaders_complete += 1
        else:
            shaders_partial += 1
            shader_failures.append((name, f"partial {ok_pairs}/{ok_pairs+fail_pairs} variants"))

    tmp_out = OUT_BUNDLE + ".tmp"
    with open(tmp_out, "wb") as fp:
        fp.write(env.file.save(packer="lz4"))
    os.replace(tmp_out, OUT_BUNDLE)
    out_size = os.path.getsize(OUT_BUNDLE)
    total_time = time.time() - t0
    print(f"Saved {OUT_BUNDLE} ({out_size:,} bytes) in {total_time:.1f}s")

    # Pass 4: UnityPy verification on output/shader.ab
    print("Verifying output/shader.ab with UnityPy ...")
    env2 = UnityPy.load(OUT_BUNDLE)
    v_shaders = [o for o in env2.objects if o.type.name == "Shader"]
    p4_covered = 0
    sample_names = {
        "Character/Character",
        "Character/Monster",
        "Scene/SceneStandardMergeMaps",
        "Scene/MultiSceneStandardMergeMaps",
        "Game/GrassAlaphaTest",
        "Scene/SimpleGrassAlphaTest",
        "Effect/EffectGPU",
        "UI/FadeText",
        "Game/WaterAdvance",
        "Effect/Effect",
        "TextMeshPro/Mobile/Distance Field",
    }
    sample_lines = []
    for o in v_shaders:
        t2 = o.read_typetree()
        nm = t2.get("m_ParsedForm", {}).get("m_Name") or t2.get("m_Name")
        if 4 in t2.get("platforms", []):
            p4_covered += 1
        if nm in sample_names:
            cb2 = bytes(t2["compressedBlob"])
            ol = t2["offsets"][0]
            cl = t2["compressedLengths"][0]
            dl = t2["decompressedLengths"][0]
            segs = [decomp_seg(cb2, ol[i], cl[i], dl[i]) for i in range(len(ol))]
            cnt = struct.unpack_from("<I", segs[0], 0)[0]
            dxbc_ok = 0
            dxbc_bad = 0
            for i in range(cnt):
                eo, el, es = struct.unpack_from("<III", segs[0], 4 + 12 * i)
                eb = segs[es][eo:eo + el]
                _ver, et = struct.unpack_from("<II", eb, 0)
                if et in (15, 17):
                    dp = eb.find(b"DXBC")
                    if dp != -1 and dp + struct.unpack_from("<I", eb, dp + 24)[0] <= len(eb):
                        dxbc_ok += 1
                    else:
                        dxbc_bad += 1
            sample_lines.append(
                f"| `{nm}` | `{t2['platforms']}` | `{len(ol)}` | {cnt:,} | {dxbc_ok:,} | {dxbc_bad} |"
            )

    md = []
    md.append("# Step 5 — Full `shader.ab` Dual-Backend (`[4, 9]`) Build Report")
    md.append("")
    md.append("## 1. Build Summary")
    md.append(f"- Input: `{IN_BUNDLE}` (`{os.path.getsize(IN_BUNDLE):,}` bytes)")
    md.append(f"- Output: **`{OUT_BUNDLE}`** (`{out_size:,}` bytes)")
    md.append(f"- Total build time: **`{total_time:.1f}s`** (scan `{t_scan:.1f}s`, compile+pack `{total_time-t_scan:.1f}s`)")
    md.append(f"- Workers: `{workers}` threads (disk cache under `O:\\BlackBeaconD3D11\\cache\\`)")
    md.append(f"- Total shaders: **`{len(v_shaders)}`**")
    md.append(f"  - Complete `platform=4`: **`{shaders_complete}`**")
    md.append(f"  - Partial `platform=4`: **`{shaders_partial}`**")
    md.append(f"  - Failed (no `platform=4`): **`{shaders_failed}`**")
    md.append(f"- Unique VS compiled: **`{vs_ok}` OK / `{vs_fail}` failed** (of `{len(vs_tasks)}`)")
    md.append(f"- Unique FS compiled: **`{fs_ok}` OK / `{fs_fail}` failed** (of `{len(fs_tasks)}`)")
    md.append("")
    md.append("## 2. UnityPy Verification (`output/shader.ab`)")
    md.append(f"- Reloaded shader count: **`{len(v_shaders)}`**")
    md.append(f"- Shaders containing `platform=4`: **`{p4_covered}/{len(v_shaders)}`**")
    md.append("")
    md.append("| Shader | `platforms` | P4 Segments | P4 Entries | DXBC OK | DXBC Bad |")
    md.append("|---|---|---:|---:|---:|---:|")
    md.extend(sample_lines)
    md.append("")
    if err_buckets:
        md.append("## 3. Grouped Compile Error Summary")
        md.append("| Count | Error Signature |")
        md.append("|---:|---|")
        for sig, cnt in err_buckets.most_common(25):
            md.append(f"| {cnt} | `{sig}` |")
        md.append("")
        md.append("### Sample Error Details")
        for sig, _ in err_buckets.most_common(10):
            md.append(f"- `{err_samples[sig]}`")
        md.append("")
    if shader_failures:
        md.append("## 4. Partial / Failed Shaders")
        for nm, reason in shader_failures:
            md.append(f"- `{nm}`: {reason}")
        md.append("")

    if REPORT_MD:
        os.makedirs(os.path.dirname(REPORT_MD), exist_ok=True)
        with open(REPORT_MD, "w", encoding="utf-8") as fp:
            fp.write("\n".join(md) + "\n")
        print(f"Wrote report -> {REPORT_MD}")
    print(f"FINAL: shaders complete={shaders_complete}, partial={shaders_partial}, failed={shaders_failed} | VS {vs_ok}/{len(vs_tasks)}, FS {fs_ok}/{len(fs_tasks)}")

if __name__ == "__main__":
    main()
