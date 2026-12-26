import argparse
import json
import os
import shutil
import ssl
import subprocess
import sys
import urllib.error
import urllib.request
import zipfile


KEY_HEX = "5f6c4e3f3a3f233f3f3f3f663f1a3f3f"
HOTUPDATE_BUNDLES = (
    "b0f3320fb81556f2c9d6fbb8b7f17f30.ab",
    "7e7a3c98bff5941d4742e962f0956d51.ab",
)


def ensure_python_deps():
    deps = [("UnityPy", "UnityPy"), ("lz4", "lz4"), ("Crypto", "pycryptodome"), ("etcpak", "etcpak")]
    missing = []
    for mod, pkg in deps:
        try:
            __import__(mod)
        except ImportError:
            missing.append(pkg)
    if missing:
        print(f"[Installer] Installing missing Python packages: {', '.join(missing)}")
        subprocess.check_call([sys.executable, "-m", "pip", "install", "--quiet", *missing])


def check_dotnet(tools_dir):
    winpatcher = os.path.join(tools_dir, "WinPatcher", "WinPatcher.exe")
    if os.path.exists(winpatcher) and os.path.getsize(winpatcher) > 10 * 1024 * 1024:
        return
    try:
        res = subprocess.run(["dotnet", "--list-runtimes"], capture_output=True, text=True)
        if res.returncode == 0 and "Microsoft.NETCore.App 9." in res.stdout:
            return
        print("[Installer] Warning: .NET 9 runtime not detected in 'dotnet --list-runtimes'. If WinPatcher/CriWarePatcher fail, install .NET 9 Desktop/Runtime.")
    except FileNotFoundError:
        print("[Installer] Warning: 'dotnet' CLI not found on PATH. Ensure .NET 9 runtime is installed for WinPatcher/CriWarePatcher.")


# Seconds one GitHub request may take; the release JSON is tiny and the zip a few MB, so this only trips on a dead connection.
DOWNLOAD_TIMEOUT_SECONDS = 30

# Name sent as the User-Agent; the GitHub API rejects requests that have none.
DOWNLOAD_USER_AGENT = "BlackBeaconPublic-Installer"


def curl_download(url):
    """Fetch url with curl.exe and return the body bytes; raises RuntimeError with curl's message on failure.

    curl.exe ships with Windows 10 and 11 and checks certificates against the Windows certificate store through schannel.
    """
    try:
        res = subprocess.run(
            ["curl.exe", "-fsSL", "--max-time", str(DOWNLOAD_TIMEOUT_SECONDS * 4), "-A", DOWNLOAD_USER_AGENT, url],
            capture_output=True,
        )
    except FileNotFoundError:
        raise RuntimeError(f"curl.exe is not available to retry the download of {url}")
    if res.returncode != 0:
        raise RuntimeError(f"curl.exe could not download {url}: {res.stderr.decode('utf-8', 'replace').strip()}")
    return res.stdout


def download_url(url, dest_path=None):
    """Fetch url and return the body bytes, also writing them to dest_path when one is given.

    Python's own TLS comes first. When it fails on a certificate or connection error the download is retried with curl.exe. Why: the installer
    failed with CERTIFICATE_VERIFY_FAILED ("unable to get issuer certificate") on a machine where Windows itself trusted GitHub, and Python
    only sees the certificates already in the Windows store while curl.exe asks Windows to build the chain.
    """
    request = urllib.request.Request(url, headers={"User-Agent": DOWNLOAD_USER_AGENT})
    try:
        with urllib.request.urlopen(request, timeout=DOWNLOAD_TIMEOUT_SECONDS) as resp:
            body = resp.read()
    except (urllib.error.URLError, ssl.SSLError) as ex:
        print(f"[Installer] Download of {url} failed in Python ({ex}); retrying with curl.exe...")
        body = curl_download(url)
    if dest_path:
        with open(dest_path, "wb") as fp:
            fp.write(body)
    return body


def ensure_il2cpp_dumper(tools_dir):
    dumper_dir = os.path.join(tools_dir, "Il2CppDumper")
    dumper_exe = os.path.join(dumper_dir, "Il2CppDumper.exe")
    if os.path.exists(dumper_exe):
        return dumper_exe

    print("[Installer] Il2CppDumper.exe not found; downloading latest release from GitHub...")
    os.makedirs(dumper_dir, exist_ok=True)
    rel = json.loads(download_url("https://api.github.com/repos/Perfare/Il2CppDumper/releases/latest").decode("utf-8"))
    zip_url = None
    for asset in rel.get("assets", []):
        name = asset.get("name", "").lower()
        if name.endswith(".zip") and "win" in name and "net6" not in name and "net7" not in name and "net8" not in name:
            zip_url = asset["browser_download_url"]
            break
    if not zip_url:
        for asset in rel.get("assets", []):
            name = asset.get("name", "").lower()
            if name.endswith(".zip") and "net" not in name:
                zip_url = asset["browser_download_url"]
                break
    if not zip_url:
        for asset in rel.get("assets", []):
            name = asset.get("name", "").lower()
            if name.endswith(".zip"):
                zip_url = asset["browser_download_url"]
                break
    if not zip_url:
        raise RuntimeError("Could not find Windows zip asset in Il2CppDumper latest release.")

    zip_path = os.path.join(dumper_dir, "il2cppdumper.zip")
    download_url(zip_url, zip_path)
    with zipfile.ZipFile(zip_path, "r") as zf:
        zf.extractall(dumper_dir)
    os.remove(zip_path)
    if not os.path.exists(dumper_exe):
        for root, _, files in os.walk(dumper_dir):
            if "Il2CppDumper.exe" in files:
                return os.path.join(root, "Il2CppDumper.exe")
        raise RuntimeError("Il2CppDumper.exe not found after extracting release zip.")
    return dumper_exe


def pick_file_dialog(title, filter_str):
    ps = (
        "Add-Type -AssemblyName System.Windows.Forms; "
        "$f = New-Object System.Windows.Forms.OpenFileDialog; "
        f"$f.Title = '{title}'; $f.Filter = '{filter_str}'; "
        "if ($f.ShowDialog() -eq 'OK') { Write-Output $f.FileName }"
    )
    res = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True)
    return res.stdout.strip()


def pick_folder_dialog(title):
    ps = (
        "Add-Type -AssemblyName System.Windows.Forms; "
        "$f = New-Object System.Windows.Forms.FolderBrowserDialog; "
        f"$f.Description = '{title}'; "
        "if ($f.ShowDialog() -eq 'OK') { Write-Output $f.SelectedPath }"
    )
    res = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True)
    return res.stdout.strip()


def extract_hotupdate_dlls(apk_path, cdn_dir, out_dir):
    import UnityPy

    UnityPy.set_assetbundle_decrypt_key(bytes.fromhex(KEY_HEX))
    os.makedirs(out_dir, exist_ok=True)
    zf = zipfile.ZipFile(apk_path, "r")
    extracted = 0

    for ab_name in HOTUPDATE_BUNDLES:
        raw = None
        apk_entry = f"assets/assetbundles/{ab_name}"
        if apk_entry in zf.namelist():
            raw = zf.open(apk_entry).read()
        if cdn_dir and os.path.isdir(cdn_dir):
            for root, dirs, files in os.walk(cdn_dir):
                dirs[:] = [d for d in dirs if d.lower() not in ("apk", "win64_assetbundles", "game", "blackbeaconpublic")]
                if ab_name in files:
                    with open(os.path.join(root, ab_name), "rb") as fp:
                        raw = fp.read()
                    break
        if raw is None:
            continue

        env = UnityPy.load(raw)
        for obj in env.objects:
            if obj.type.name == "TextAsset":
                d = obj.read()
                if d.m_Name.lower().endswith(".dll"):
                    b = d.m_Script.encode("utf-8", "surrogateescape") if isinstance(d.m_Script, str) else bytes(d.m_Script)
                    with open(os.path.join(out_dir, d.m_Name), "wb") as fp:
                        fp.write(b)
                    extracted += 1
    zf.close()
    print(f"[Installer] Extracted {extracted} hot-update DLLs from bundles.")
    if extracted == 0:
        raise RuntimeError("Failed to extract any hot-update DLLs from APK/CDN bundles.")


def validate_cdn_dir(cdn_dir):
    if not cdn_dir or not os.path.isdir(cdn_dir):
        raise SystemExit(f"ERROR: Game Data / CDN folder not found: {cdn_dir or '<empty>'}")

    ab_files = [
        fn for fn in os.listdir(cdn_dir)
        if fn.lower().endswith(".ab") and os.path.isfile(os.path.join(cdn_dir, fn))
    ]
    missing = []
    if len(ab_files) == 0:
        missing.append(".ab files (0 found)")
    required_files = ("CriWare.acf", "bgm_main.acb", "6712a05740da999dbb9427c4fbb05d64.ab")
    for req in required_files:
        if not os.path.isfile(os.path.join(cdn_dir, req)):
            missing.append(req)

    if missing:
        hint = ""
        if len(ab_files) == 0:
            for sub in ("assetbundles", "cdn", "data"):
                sub_path = os.path.join(cdn_dir, sub)
                if os.path.isdir(sub_path):
                    try:
                        if any(
                            fn.lower().endswith(".ab") and os.path.isfile(os.path.join(sub_path, fn))
                            for fn in os.listdir(sub_path)
                        ):
                            hint = f" (try subfolder: {sub_path})"
                            break
                    except OSError:
                        pass
        raise SystemExit(f"ERROR: Invalid Game Data / CDN folder '{cdn_dir}'. Missing: {', '.join(missing)}{hint}")

    print(f"[Installer] CDN folder OK: {len(ab_files)} .ab files, {', '.join(required_files)} found in {cdn_dir}")


def main():
    repo_root = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
    ap = argparse.ArgumentParser(description="Black Beacon PC Port Installer")
    ap.add_argument("--apk", default="", help="Path to Cerulean Eternity patched BlackBeacon_Global.apk")
    ap.add_argument("--cdn", default="", help="Path to Cerulean Eternity patched game data / CDN folder")
    ap.add_argument("--criware", default="", help="Folder containing cri_ware_unity.dll and cri_mana_vpx.dll")
    ap.add_argument("--skip-criware", action="store_true", help="Proceed without CRIWARE DLLs (audio/video disabled)")
    ap.add_argument("--out", default=os.path.join(repo_root, "Game"), help="Output directory for playable PC build")
    ap.add_argument("--workers", type=int, default=min(10, os.cpu_count() or 4))
    args = ap.parse_args()

    apk_path = args.apk
    if not apk_path:
        print("Select Cerulean Eternity's patched .apk file...")
        apk_path = pick_file_dialog("Select Patched BlackBeacon_Global.apk", "APK files (*.apk)|*.apk")
        if not apk_path:
            apk_path = input("Enter path to patched .apk: ").strip().strip('"')
    if not apk_path or not os.path.isfile(apk_path):
        raise SystemExit(f"ERROR: APK file not found: {apk_path}")

    cdn_dir = args.cdn
    if not cdn_dir:
        print("Select Cerulean Eternity's patched game data / CDN folder...")
        cdn_dir = pick_folder_dialog("Select Patched Game Data / CDN Folder")
        if not cdn_dir:
            cdn_dir = input("Enter path to patched game data folder: ").strip().strip('"')
    validate_cdn_dir(cdn_dir)

    cri_dir = args.criware
    if not cri_dir and not args.skip_criware:
        print("Select folder containing cri_ware_unity.dll and cri_mana_vpx.dll (Cancel to skip)...")
        cri_dir = pick_folder_dialog("Select Folder Containing cri_ware_unity.dll & cri_mana_vpx.dll")
        if not cri_dir:
            cri_dir = input("Enter path to CRIWARE DLLs folder (or press Enter to skip): ").strip().strip('"')

    cri_unity = os.path.join(cri_dir, "cri_ware_unity.dll") if cri_dir else ""
    cri_vpx = os.path.join(cri_dir, "cri_mana_vpx.dll") if cri_dir else ""
    has_criware = bool(cri_dir and os.path.isfile(cri_unity) and os.path.isfile(cri_vpx))
    if cri_dir and not has_criware:
        raise SystemExit(f"ERROR: Both cri_ware_unity.dll and cri_mana_vpx.dll must exist in {cri_dir}")
    if not has_criware:
        print("[Installer] WARNING: CRIWARE DLLs not provided/skipped. In-game audio and .usm video playback will be disabled.")

    ensure_python_deps()
    tools_dir = os.path.join(repo_root, "tools")
    check_dotnet(tools_dir)
    dumper_exe = ensure_il2cpp_dumper(tools_dir)
    winpatcher_exe = os.path.join(tools_dir, "WinPatcher", "WinPatcher.exe")
    cripatcher_exe = os.path.join(tools_dir, "CriWarePatcher", "CriWarePatcher.exe")

    out_dir = os.path.abspath(args.out)
    runtime_dir = os.path.join(repo_root, "runtime")
    work_dir = os.path.join(out_dir, "_work")
    data_dir = os.path.join(out_dir, "BBWinHost_Data")
    bundles_dir = os.path.join(data_dir, "StreamingAssets", "assetbundles")

    print(f"[Installer] Staging clean host runtime -> {out_dir}")
    os.makedirs(out_dir, exist_ok=True)
    shutil.copytree(runtime_dir, out_dir, dirs_exist_ok=True)

    if has_criware:
        plugins_dir = os.path.join(data_dir, "Plugins", "x86_64")
        os.makedirs(plugins_dir, exist_ok=True)
        shutil.copy2(cri_unity, os.path.join(plugins_dir, "cri_ware_unity.dll"))
        shutil.copy2(cri_vpx, os.path.join(plugins_dir, "cri_mana_vpx.dll"))
        print("[Installer] Copied cri_ware_unity.dll & cri_mana_vpx.dll into Plugins/x86_64/")

    os.makedirs(work_dir, exist_ok=True)
    libil2cpp_path = os.path.join(work_dir, "libil2cpp.so")
    metadata_path = os.path.join(work_dir, "global-metadata.dat")
    apk_ggm_path = os.path.join(work_dir, "apk_globalgamemanagers")
    dump_out_dir = os.path.join(work_dir, "il2cpp_out")
    hot_out_dir = os.path.join(work_dir, "hotupdate")

    with zipfile.ZipFile(apk_path, "r") as zf:
        for arc, dst in (
            ("lib/arm64-v8a/libil2cpp.so", libil2cpp_path),
            ("assets/bin/Data/Managed/Metadata/global-metadata.dat", metadata_path),
            ("assets/bin/Data/globalgamemanagers", apk_ggm_path),
        ):
            with zf.open(arc) as src_fp, open(dst, "wb") as dst_fp:
                shutil.copyfileobj(src_fp, dst_fp)

    print("[Installer] Running Il2CppDumper...")
    os.makedirs(dump_out_dir, exist_ok=True)
    cfg_path = os.path.join(os.path.dirname(dumper_exe), "config.json")
    if os.path.exists(cfg_path):
        try:
            cfg = json.load(open(cfg_path, "r", encoding="utf-8"))
            cfg["RequireAnyKey"] = False
            json.dump(cfg, open(cfg_path, "w", encoding="utf-8"), indent=2)
        except Exception:
            pass
    dres = subprocess.run(
        [dumper_exe, libil2cpp_path, metadata_path, dump_out_dir],
        input="\n",
        text=True,
    )
    dummy_dir = os.path.join(dump_out_dir, "DummyDll")
    if not os.path.isdir(dummy_dir) or not os.path.exists(os.path.join(dummy_dir, "CriWare.dll")):
        raise RuntimeError(f"Il2CppDumper did not produce DummyDll at {dummy_dir} (exit={dres.returncode})")

    extract_hotupdate_dlls(apk_path, cdn_dir, hot_out_dir)

    scripts_dir = os.path.join(repo_root, "scripts")
    print("[Installer] Repacking AssetBundles for Win64...")
    repack_cmd = [
        sys.executable, os.path.join(scripts_dir, "bulk_repack_win64.py"),
        "--apk", apk_path,
        "--out", bundles_dir,
        "--workers", str(args.workers),
    ]
    if cdn_dir:
        repack_cmd.extend(["--cdn", cdn_dir])
    subprocess.check_call(repack_cmd)

    print("[Installer] Injecting and patching Managed assemblies...")
    inject_cmd = [
        sys.executable, os.path.join(scripts_dir, "inject_managed.py"),
        "--hotupdate", hot_out_dir,
        "--dummy", dummy_dir,
        "--data-dir", data_dir,
        "--winpatcher", winpatcher_exe,
        "--criwarepatcher", cripatcher_exe,
        "--bundles-dir", bundles_dir,
    ]
    if has_criware:
        inject_cmd.extend(["--criware-native", os.path.join(data_dir, "Plugins", "x86_64", "cri_ware_unity.dll")])
    subprocess.check_call(inject_cmd)

    win_ggm = os.path.join(data_dir, "globalgamemanagers")
    print("[Installer] Migrating Unity TagManager & rendering settings...")
    subprocess.check_call([sys.executable, os.path.join(scripts_dir, "migrate_tagmanager.py"), "--apk-ggm", apk_ggm_path, "--win-ggm", win_ggm])
    subprocess.check_call([sys.executable, os.path.join(scripts_dir, "sync_rendering_settings.py"), "--apk-ggm", apk_ggm_path, "--win-ggm", win_ggm])

    with open(os.path.join(out_dir, "Launch_BlackBeacon.bat"), "w", encoding="ascii") as fp:
        fp.write('@echo off\r\nstart "" "%~dp0BBWinHost.exe" -force-gles -logFile "%~dp0player.log"\r\n')
    with open(os.path.join(out_dir, "Launch_BlackBeacon_Debug.bat"), "w", encoding="ascii") as fp:
        fp.write('@echo off\r\nstart "" "%~dp0BBWinHost.exe" -force-gles -bb-debug -logFile "%~dp0player.log"\r\n')

    shutil.rmtree(work_dir, ignore_errors=True)
    print(f"\n[Installer] Installation complete! Launch via:\n  {os.path.join(out_dir, 'Launch_BlackBeacon.bat')}")


if __name__ == "__main__":
    main()
