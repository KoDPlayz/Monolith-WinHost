"""Incremental in-place converter that upgrades an existing GLES3 Black Beacon install for DirectX 11.

CLI:
  python convert_existing_d3d11.py --game-dir <Game> [--workers N]

Outputs structured progress lines for the launcher:
  PROGRESS:textures:<done>/<total>
  PROGRESS:shaders:start
  PROGRESS:shaders:done
  ERROR:<message>
"""
import argparse
import concurrent.futures
import datetime
import hashlib
import json
import os
import subprocess
import sys
import time

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import UnityPy
import d3d11_texture_fix

MANIFEST_NAME = ".d3d11_manifest.json"
READY_NAME = ".d3d11_ready"
BUNDLE_REL = os.path.join("BBWinHost_Data", "StreamingAssets", "assetbundles")


def load_manifest(path: str) -> dict:
    if not os.path.isfile(path):
        return {}
    try:
        with open(path, "r", encoding="utf-8") as fp:
            data = json.load(fp)
        return data if isinstance(data, dict) else {}
    except Exception:
        return {}


def save_manifest(path: str, data: dict):
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as fp:
        json.dump(data, fp)
    os.replace(tmp, path)


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fp:
        while True:
            chunk = fp.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest().lower()


def convert_one_bundle(args):
    full_path, fn = args
    try:
        # Read into memory so UnityPy never holds an open OS file handle on Windows during os.replace()
        with open(full_path, "rb") as fp:
            raw = fp.read()
        env = UnityPy.load(raw)
        counts, failed = d3d11_texture_fix.convert_d3d11_textures(env)
        total_changed = counts["Texture2D"] + counts["Cubemap"] + counts["Texture3D"]
        if total_changed > 0:
            out_bytes = env.file.save(packer="lz4")
            del env, raw
            tmp_path = full_path + ".d3d11.tmp"
            with open(tmp_path, "wb") as fp:
                fp.write(out_bytes)
            os.replace(tmp_path, full_path)
        st = os.stat(full_path)
        return fn, [st.st_size, st.st_mtime_ns], total_changed, len(failed), None
    except Exception as ex:
        return fn, None, 0, 0, str(ex)


def main():
    t0 = time.time()
    ap = argparse.ArgumentParser(description="Convert existing Black Beacon game bundles + shader.ab for DirectX 11.")
    ap.add_argument("--game-dir", required=True, help="Path to installed Game directory (containing BBWinHost.exe)")
    ap.add_argument("--workers", type=int, default=max(2, min(10, os.cpu_count() or 4)), help="Parallel workers")
    args = ap.parse_args()

    game_dir = os.path.abspath(args.game_dir)
    ab_dir = os.path.join(game_dir, BUNDLE_REL)
    if not os.path.isdir(ab_dir):
        print(f"ERROR: AssetBundle folder not found: {ab_dir}", flush=True)
        raise SystemExit(1)

    manifest_path = os.path.join(ab_dir, MANIFEST_NAME)
    manifest = load_manifest(manifest_path)

    all_abs = sorted(
        fn for fn in os.listdir(ab_dir)
        if fn.lower().endswith(".ab") and fn.lower() != "shader.ab" and os.path.isfile(os.path.join(ab_dir, fn))
    )
    total = len(all_abs)
    todo = []
    skipped = 0
    for fn in all_abs:
        full_path = os.path.join(ab_dir, fn)
        st = os.stat(full_path)
        sig = [st.st_size, st.st_mtime_ns]
        if manifest.get(fn) == sig:
            skipped += 1
        else:
            todo.append((full_path, fn))

    done = skipped
    converted_bundles = 0
    converted_textures = 0
    errors = []

    print(f"PROGRESS:textures:{done}/{total}", flush=True)

    if todo:
        with concurrent.futures.ProcessPoolExecutor(max_workers=args.workers) as ex:
            since_save = 0
            for fn, new_sig, chg, fail_cnt, err in ex.map(convert_one_bundle, todo, chunksize=8):
                done += 1
                since_save += 1
                if err:
                    errors.append((fn, err))
                else:
                    manifest[fn] = new_sig
                    if chg > 0:
                        converted_bundles += 1
                        converted_textures += chg
                if done == total or done % 25 == 0 or len(todo) <= 50:
                    print(f"PROGRESS:textures:{done}/{total}", flush=True)
                if since_save >= 200:
                    save_manifest(manifest_path, manifest)
                    since_save = 0
        save_manifest(manifest_path, manifest)

    # Stage 2: Shaders (shader.ab)
    shader_ab = os.path.join(ab_dir, "shader.ab")
    if not os.path.isfile(shader_ab):
        print(f"ERROR: shader.ab not found: {shader_ab}", flush=True)
        raise SystemExit(1)

    sh_stat = os.stat(shader_ab)
    sh_sig = [sh_stat.st_size, sh_stat.st_mtime_ns]
    # Only compile platform=4 D3D11 shaders when shader.ab is still mobile-only (< 20 MB).
    # Never re-append onto an already-compiled dual-backend shader.ab even if the manifest was deleted.
    need_shaders = (sh_stat.st_size < 20_000_000)
    if need_shaders:
        print("PROGRESS:shaders:start", flush=True)
        shader_script = os.path.join(SCRIPT_DIR, "build_shader_ab_d3d11.py")
        cmd = [
            sys.executable,
            shader_script,
            "--in", shader_ab,
            "--out", shader_ab,
            "--workers", str(args.workers),
        ]
        res = subprocess.run(cmd)
        if res.returncode != 0:
            print(f"ERROR: Shader compilation failed (exit code {res.returncode})", flush=True)
            raise SystemExit(res.returncode)
        sh_stat = os.stat(shader_ab)
        manifest["shader.ab"] = [sh_stat.st_size, sh_stat.st_mtime_ns]
        save_manifest(manifest_path, manifest)
        print("PROGRESS:shaders:done", flush=True)
    else:
        print("PROGRESS:shaders:done", flush=True)

    if errors:
        print(f"ERROR: {len(errors)} bundle(s) failed during texture conversion (first: {errors[0][0]}: {errors[0][1]})", flush=True)
        raise SystemExit(1)

    ready_path = os.path.join(game_dir, READY_NAME)
    ready_payload = {
        "converted_utc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "shader_ab_size": sh_stat.st_size,
        "shader_ab_sha256": sha256_file(shader_ab),
        "bundles_total": total,
        "bundles_skipped": skipped,
        "bundles_converted": converted_bundles,
        "textures_converted": converted_textures,
        "elapsed_sec": round(time.time() - t0, 2),
    }
    tmp_ready = ready_path + ".tmp"
    with open(tmp_ready, "w", encoding="utf-8") as fp:
        json.dump(ready_payload, fp, indent=2)
    os.replace(tmp_ready, ready_path)

    print(
        f"DONE: total={total} skipped={skipped} converted_bundles={converted_bundles} "
        f"converted_textures={converted_textures} shader_size={sh_stat.st_size} elapsed={time.time()-t0:.2f}s",
        flush=True,
    )


if __name__ == "__main__":
    main()
